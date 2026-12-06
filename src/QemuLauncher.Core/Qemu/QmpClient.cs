using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace QemuLauncher.Core.Qemu;

public sealed class QmpException : Exception
{
    public QmpException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}

/// <summary>
/// Minimal QEMU Machine Protocol client over TCP (-qmp tcp:127.0.0.1:PORT,server=on,wait=off):
/// greeting, qmp_capabilities, then one command at a time. Asynchronous events are skipped.
/// </summary>
public sealed class QmpClient : IDisposable, IAsyncDisposable
{
    private readonly TcpClient _tcp;
    private readonly StreamReader _reader;
    private readonly Stream _stream;
    private readonly SemaphoreSlim _lock = new(1, 1);

    private QmpClient(TcpClient tcp)
    {
        _tcp = tcp;
        _stream = tcp.GetStream();
        _reader = new StreamReader(_stream, new UTF8Encoding(false), false, 4096, leaveOpen: true);
    }

    /// <summary>The "QMP" object of the greeting (QEMU version and capabilities).</summary>
    public JsonNode? Greeting { get; private set; }

    public static async Task<QmpClient> ConnectAsync(int port, CancellationToken cancellationToken = default)
    {
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            await tcp.ConnectAsync("127.0.0.1", port, cancellationToken).ConfigureAwait(false);
            var client = new QmpClient(tcp);
            var greeting = await client.ReadMessageAsync(cancellationToken).ConfigureAwait(false);
            client.Greeting = greeting["QMP"] ?? throw new QmpException("The peer is not a QMP server.");
            await client.ExecuteAsync("qmp_capabilities", null, cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    /// <summary>Connects, retrying while QEMU is still starting.</summary>
    public static async Task<QmpClient> ConnectWithRetryAsync(int port, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            try
            {
                return await ConnectAsync(port, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or IOException && DateTime.UtcNow < deadline)
            {
                await Task.Delay(200, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Runs a command and returns its "return" value; QMP errors become <see cref="QmpException"/>.</summary>
    public async Task<JsonNode?> ExecuteAsync(string command, JsonObject? arguments = null, CancellationToken cancellationToken = default)
    {
        var request = new JsonObject { ["execute"] = command };
        if (arguments is not null)
        {
            request["arguments"] = arguments;
        }

        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var bytes = Encoding.UTF8.GetBytes(request.ToJsonString() + "\r\n");
            await _stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            while (true)
            {
                var message = await ReadMessageAsync(cancellationToken).ConfigureAwait(false);
                if (message["event"] is not null)
                {
                    continue;
                }

                if (message["error"] is { } error)
                {
                    throw new QmpException($"{command}: {error["desc"]?.GetValue<string>() ?? error.ToJsonString()}");
                }

                if (message.ContainsKey("return"))
                {
                    return message["return"];
                }
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>ACPI power button: the guest OS shuts down by itself.</summary>
    public Task SystemPowerdownAsync(CancellationToken cancellationToken = default) => ExecuteAsync("system_powerdown", null, cancellationToken);

    public Task SystemResetAsync(CancellationToken cancellationToken = default) => ExecuteAsync("system_reset", null, cancellationToken);

    public Task PauseAsync(CancellationToken cancellationToken = default) => ExecuteAsync("stop", null, cancellationToken);

    public Task ResumeAsync(CancellationToken cancellationToken = default) => ExecuteAsync("cont", null, cancellationToken);

    /// <summary>Ends QEMU immediately (like pulling the plug).</summary>
    public async Task QuitAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await ExecuteAsync("quit", null, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or QmpException)
        {
            // QEMU may close the socket before the reply arrives.
        }
    }

    /// <summary>"running", "paused", "shutdown", … from query-status.</summary>
    public async Task<string?> QueryStatusAsync(CancellationToken cancellationToken = default)
    {
        var result = await ExecuteAsync("query-status", null, cancellationToken).ConfigureAwait(false);
        return result?["status"]?.GetValue<string>();
    }

    /// <summary>Changes the CD-ROM image (drive "cd0") of a running VM; null ejects.</summary>
    public Task ChangeCdromAsync(string? isoPath, CancellationToken cancellationToken = default) =>
        isoPath is null
            ? ExecuteAsync("eject", new JsonObject { ["id"] = "cd0", ["force"] = true }, cancellationToken)
            : ExecuteAsync("blockdev-change-medium", new JsonObject { ["id"] = "cd0", ["filename"] = isoPath }, cancellationToken);

    public void Dispose()
    {
        _reader.Dispose();
        _tcp.Dispose();
        _lock.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task<JsonObject> ReadMessageAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var line = await _reader.ReadLineAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new IOException("QEMU closed the QMP connection.");
            if (line.Trim().Length == 0)
            {
                continue;
            }

            try
            {
                if (JsonNode.Parse(line) is JsonObject obj)
                {
                    return obj;
                }
            }
            catch (JsonException ex)
            {
                throw new QmpException("Malformed QMP message.", ex);
            }
        }
    }
}
