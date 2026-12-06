using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace QemuLauncher.Core.Qemu;

/// <summary>
/// Shares the VM's serial console with terminal programs (SmarTTY, PuTTY, telnet) over Telnet on a local
/// port. QEMU's TCP serial port takes one client, and the program holds that connection for the built-in
/// console window and the log; this server passes everything on, so any number of terminals and the
/// console window work at the same time. Each client first gets everything the guest printed so far.
/// Listens on 127.0.0.1 only: the console is not reachable from other computers.
/// </summary>
public sealed class TelnetConsoleServer : IDisposable
{
    /// <summary>Output queued for a client that does not read it; past this the client is dropped.</summary>
    public const int MaxQueuedBytes = 8 << 20;

    private readonly SerialConsole _console;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _sync = new();
    private readonly List<TcpClient> _clients = [];
    private bool _disposed;

    /// <summary>Starts listening on 127.0.0.1:<paramref name="port"/> (0 = any free port).</summary>
    /// <exception cref="SocketException">The port is taken.</exception>
    public TelnetConsoleServer(SerialConsole console, int port = 0)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentOutOfRangeException.ThrowIfNegative(port);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, IPEndPoint.MaxPort);
        _console = console;
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptAsync();
    }

    public int Port { get; }

    /// <summary>Terminals connected right now.</summary>
    public int ClientCount
    {
        get
        {
            lock (_sync)
            {
                return _clients.Count;
            }
        }
    }

    /// <summary>The address to give a terminal program, e.g. 127.0.0.1:50123.</summary>
    public string Address => $"127.0.0.1:{Port}";

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var client in _clients)
            {
                client.Dispose();
            }

            _clients.Clear();
        }

        _stop.Cancel();
        _listener.Stop();
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
            {
                return;
            }

            lock (_sync)
            {
                if (_disposed)
                {
                    client.Dispose();
                    return;
                }

                _clients.Add(client);
            }

            _ = ServeAsync(client);
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        client.NoDelay = true;
        var stream = client.GetStream();
        var output = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
        long queued = 0;
        using var done = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);

        void OnOutput(byte[] data)
        {
            var escaped = TelnetCodec.Escape(data);
            if (Interlocked.Add(ref queued, escaped.Length) > MaxQueuedBytes)
            {
                done.Cancel();
                return;
            }

            output.Writer.TryWrite(escaped);
        }

        output.Writer.TryWrite(TelnetCodec.Greeting);
        var history = _console.Attach(OnOutput);
        output.Writer.TryWrite(TelnetCodec.Escape(history));
        try
        {
            var writing = WriteAsync(stream, output.Reader, sent => Interlocked.Add(ref queued, -sent), done.Token);
            var reading = ReadAsync(stream, output.Writer, done.Token);
            await Task.WhenAny(writing, reading).ConfigureAwait(false);
            done.Cancel();
        }
        finally
        {
            _console.Detach(OnOutput);
            output.Writer.TryComplete();
            lock (_sync)
            {
                _clients.Remove(client);
            }

            client.Dispose();
        }
    }

    private static async Task WriteAsync(NetworkStream stream, ChannelReader<byte[]> output, Action<long> sent, CancellationToken token)
    {
        try
        {
            while (await output.WaitToReadAsync(token).ConfigureAwait(false))
            {
                // Sends what has piled up in one write (fewer packets during fast output).
                using var batch = new MemoryStream();
                while (batch.Length < 256 * 1024 && output.TryRead(out var data))
                {
                    batch.Write(data);
                }

                sent(batch.Length);

                await stream.WriteAsync(batch.GetBuffer().AsMemory(0, (int)batch.Length), token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException or OperationCanceledException)
        {
        }
    }

    private async Task ReadAsync(NetworkStream stream, ChannelWriter<byte[]> output, CancellationToken token)
    {
        var codec = new TelnetCodec();
        var buffer = new byte[4096];
        var reply = new List<byte>();
        while (true)
        {
            int read;
            try
            {
                read = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException or OperationCanceledException)
            {
                return;
            }

            if (read == 0)
            {
                return;
            }

            reply.Clear();
            var data = codec.Decode(buffer.AsSpan(0, read), reply);
            if (reply.Count > 0)
            {
                output.TryWrite([.. reply]);
            }

            if (data.Length > 0)
            {
                await _console.SendAsync(data, token).ConfigureAwait(false);
            }
        }
    }
}
