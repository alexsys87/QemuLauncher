using System.Net.Sockets;

namespace QemuLauncher.Core.Qemu;

/// <summary>
/// The guest's serial console served by QEMU on a local TCP port ("-serial tcp:…,server=on,wait=on"). The
/// connection lives as long as the VM, independent of any window: everything the guest prints is kept (the
/// last <see cref="HistoryLimit"/> bytes) and written to a log file, so a console window can be opened,
/// closed and opened again at any time without losing output.
/// </summary>
public sealed class SerialConsole : IDisposable
{
    /// <summary>Bytes of output kept for a console window that is opened later.</summary>
    public const int HistoryLimit = 1 << 20;

    private readonly int _port;
    private readonly object _sync = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Action<byte[]>> _listeners = [];
    private readonly FileStream? _log;
    private readonly SemaphoreSlim _writing = new(1, 1);
    private byte[] _history = new byte[64 * 1024];
    private int _historyLength;
    private TcpClient? _client;
    private NetworkStream? _stream;

    public SerialConsole(int port, string? logPath)
    {
        _port = port;
        if (logPath is not null)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(logPath))!);
                _log = new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log = null;
            }
        }
    }

    /// <summary>Raised (on a thread-pool thread) when the connection to QEMU is made or lost.</summary>
    public event EventHandler? ConnectionChanged;

    public int Port => _port;

    public bool IsConnected
    {
        get
        {
            lock (_sync)
            {
                return _stream is not null;
            }
        }
    }

    /// <summary>
    /// Connects to QEMU (retrying while <paramref name="keepTrying"/> is true: QEMU needs a moment to open
    /// the port) and reads until the connection ends.
    /// </summary>
    public async Task RunAsync(Func<bool> keepTrying, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keepTrying);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        var token = linked.Token;
        while (!token.IsCancellationRequested && keepTrying())
        {
            var client = new TcpClient { NoDelay = true };
            try
            {
                await client.ConnectAsync(System.Net.IPAddress.Loopback, _port, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or IOException)
            {
                client.Dispose();
                try
                {
                    await Task.Delay(100, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                continue;
            }
            catch (OperationCanceledException)
            {
                client.Dispose();
                return;
            }

            var stream = client.GetStream();
            lock (_sync)
            {
                _client = client;
                _stream = stream;
            }

            ConnectionChanged?.Invoke(this, EventArgs.Empty);
            await ReadAsync(stream, token).ConfigureAwait(false);
            lock (_sync)
            {
                _client = null;
                _stream = null;
            }

            client.Dispose();
            ConnectionChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Adds a listener for new output and returns everything received so far, atomically: no byte is
    /// missed or delivered twice.
    /// </summary>
    public byte[] Attach(Action<byte[]> listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        lock (_sync)
        {
            _listeners.Add(listener);
            return _history.AsSpan(0, _historyLength).ToArray();
        }
    }

    public void Detach(Action<byte[]> listener)
    {
        lock (_sync)
        {
            _listeners.Remove(listener);
        }
    }

    /// <summary>Everything received so far (at most <see cref="HistoryLimit"/> bytes).</summary>
    public byte[] History()
    {
        lock (_sync)
        {
            return _history.AsSpan(0, _historyLength).ToArray();
        }
    }

    /// <summary>Sends keystrokes or pasted text to the guest; false when QEMU is not connected.</summary>
    public async Task<bool> SendAsync(byte[] data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        NetworkStream? stream;
        lock (_sync)
        {
            stream = _stream;
        }

        if (stream is null || data.Length == 0)
        {
            return false;
        }

        // The console window and any number of Telnet clients type at the same time: one write at a time.
        try
        {
            await _writing.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return false;
        }

        try
        {
            await stream.WriteAsync(data, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException or OperationCanceledException)
        {
            return false;
        }
        finally
        {
            _writing.Release();
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        lock (_sync)
        {
            _stream?.Dispose();
            _client?.Dispose();
            _stream = null;
            _client = null;
            _log?.Dispose();
        }

        _stop.Dispose();
    }

    private async Task ReadAsync(NetworkStream stream, CancellationToken token)
    {
        var buffer = new byte[16 * 1024];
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

            var data = buffer.AsSpan(0, read).ToArray();
            Action<byte[]>[] listeners;
            lock (_sync)
            {
                Remember(data);
                try
                {
                    _log?.Write(data);
                    _log?.Flush();
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                }

                listeners = [.. _listeners];
            }

            foreach (var listener in listeners)
            {
                listener(data);
            }
        }
    }

    private void Remember(byte[] data)
    {
        if (data.Length >= HistoryLimit)
        {
            _history = data.AsSpan(data.Length - HistoryLimit).ToArray();
            _historyLength = HistoryLimit;
            return;
        }

        int needed = _historyLength + data.Length;
        if (needed > HistoryLimit)
        {
            // Drops the oldest bytes (whole lines where possible, so the history starts cleanly).
            int drop = needed - HistoryLimit;
            int newline = _history.AsSpan(drop, _historyLength - drop).IndexOf((byte)'\n');
            if (newline >= 0 && newline < 4096)
            {
                drop += newline + 1;
            }

            Buffer.BlockCopy(_history, drop, _history, 0, _historyLength - drop);
            _historyLength -= drop;
        }

        if (_historyLength + data.Length > _history.Length)
        {
            Array.Resize(ref _history, Math.Min(HistoryLimit, Math.Max(_history.Length * 2, _historyLength + data.Length)));
        }

        Buffer.BlockCopy(data, 0, _history, _historyLength, data.Length);
        _historyLength += data.Length;
    }
}
