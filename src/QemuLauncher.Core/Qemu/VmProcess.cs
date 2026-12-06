using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace QemuLauncher.Core.Qemu;

/// <summary>
/// A running qemu-system process: its console output goes to a log file (and the last lines are kept),
/// control goes through QMP on a local TCP port.
/// </summary>
public sealed class VmProcess : IDisposable
{
    private const int KeptLines = 60;

    private readonly Process _process;
    private readonly StreamWriter? _log;
    private readonly LinkedList<string> _recent = new();
    private readonly object _sync = new();
    private QmpClient? _qmp;
    private TelnetConsoleServer? _telnet;

    private VmProcess(Process process, int qmpPort, StreamWriter? log)
    {
        _process = process;
        _log = log;
        QmpPort = qmpPort;
        StartTime = DateTimeOffset.Now;
    }

    /// <summary>The guest's serial console when the VM uses the built-in console, else null.</summary>
    public SerialConsole? Console { get; private set; }

    /// <summary>The console shared over Telnet (see <see cref="OpenTelnet"/>), else null.</summary>
    public TelnetConsoleServer? Telnet
    {
        get
        {
            lock (_sync)
            {
                return _telnet;
            }
        }
    }

    /// <summary>Raised on a thread-pool thread after QEMU has exited and its output is read.</summary>
    public event EventHandler? Exited;

    public int QmpPort { get; }

    public int ProcessId => _process.Id;

    public DateTimeOffset StartTime { get; }

    public bool HasExited => _process.HasExited;

    public int? ExitCode => _process.HasExited ? _process.ExitCode : null;

    /// <summary>The last lines QEMU printed (errors such as "could not open disk image" end up here).</summary>
    public string RecentOutput
    {
        get
        {
            lock (_sync)
            {
                return string.Join(Environment.NewLine, _recent);
            }
        }
    }

    /// <summary>A TCP port that is free right now on 127.0.0.1.</summary>
    public static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>
    /// Copies the UEFI variable template on first start, then starts QEMU. <paramref name="command"/> must
    /// have been built with <paramref name="qmpPort"/> (and <paramref name="consolePort"/> for the built-in
    /// console: QEMU waits until the program connects to it, which happens right after the start; the
    /// console output is also written to <paramref name="consoleLogPath"/>).
    /// </summary>
    public static VmProcess Start(QemuCommand command, int qmpPort, string? logPath, int? consolePort = null, string? consoleLogPath = null)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.UefiVarsPath is { } vars && !File.Exists(vars) && command.UefiVarsTemplate is { } template && File.Exists(template))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(vars)!);
            File.Copy(template, vars);
        }

        var info = new ProcessStartInfo(command.Executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(command.Executable) is { Length: > 0 } dir ? dir : Environment.CurrentDirectory,
        };
        foreach (var argument in command.Arguments)
        {
            info.ArgumentList.Add(argument);
        }

        StreamWriter? log = null;
        if (logPath is not null)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
                log = new StreamWriter(logPath, append: false) { AutoFlush = true };
                log.WriteLine($"# {DateTimeOffset.Now:O}");
                log.WriteLine($"# {command.ToCommandLine()}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log = null;
            }
        }

        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        var vm = new VmProcess(process, qmpPort, log);
        process.OutputDataReceived += (_, e) => vm.Append(e.Data);
        process.ErrorDataReceived += (_, e) => vm.Append(e.Data);
        process.Exited += (_, _) => vm.OnExited();
        try
        {
            process.Start();
        }
        catch
        {
            log?.Dispose();
            process.Dispose();
            throw;
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        if (consolePort is { } port)
        {
            vm.Console = new SerialConsole(port, consoleLogPath);
            _ = vm.Console.RunAsync(() => !vm.HasExitedSafe);
        }

        return vm;
    }

    /// <summary>
    /// Shares the serial console over Telnet on 127.0.0.1 (for SmarTTY and other terminals), on
    /// <paramref name="port"/> or, with 0, any free port. Returns the server already running if there is
    /// one. Null when the VM has no built-in console.
    /// </summary>
    /// <exception cref="SocketException">The port is taken.</exception>
    public TelnetConsoleServer? OpenTelnet(int port = 0)
    {
        if (Console is not { } console || HasExitedSafe)
        {
            return null;
        }

        lock (_sync)
        {
            return _telnet ??= new TelnetConsoleServer(console, port);
        }
    }

    /// <summary>Asks the guest to shut down (ACPI power button).</summary>
    public async Task PowerdownAsync(CancellationToken cancellationToken = default) =>
        await (await QmpAsync(cancellationToken).ConfigureAwait(false)).SystemPowerdownAsync(cancellationToken).ConfigureAwait(false);

    public async Task ResetAsync(CancellationToken cancellationToken = default) =>
        await (await QmpAsync(cancellationToken).ConfigureAwait(false)).SystemResetAsync(cancellationToken).ConfigureAwait(false);

    public async Task PauseAsync(CancellationToken cancellationToken = default) =>
        await (await QmpAsync(cancellationToken).ConfigureAwait(false)).PauseAsync(cancellationToken).ConfigureAwait(false);

    public async Task ResumeAsync(CancellationToken cancellationToken = default) =>
        await (await QmpAsync(cancellationToken).ConfigureAwait(false)).ResumeAsync(cancellationToken).ConfigureAwait(false);

    public async Task ChangeCdromAsync(string? iso, CancellationToken cancellationToken = default) =>
        await (await QmpAsync(cancellationToken).ConfigureAwait(false)).ChangeCdromAsync(iso, cancellationToken).ConfigureAwait(false);

    /// <summary>Ends QEMU: "quit" over QMP, then the process is killed if it is still there after 3 s.</summary>
    public async Task StopAsync()
    {
        if (_process.HasExited)
        {
            return;
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await (await QmpAsync(cts.Token).ConfigureAwait(false)).QuitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or QmpException or SocketException or OperationCanceledException)
        {
        }

        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            await _process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                _process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    private bool HasExitedSafe
    {
        get
        {
            try
            {
                return _process.HasExited;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }
    }

    public void Dispose()
    {
        Telnet?.Dispose();
        Console?.Dispose();
        _qmp?.Dispose();
        _process.Dispose();
        lock (_sync)
        {
            _log?.Dispose();
        }
    }

    private async Task<QmpClient> QmpAsync(CancellationToken cancellationToken)
    {
        if (_qmp is null)
        {
            _qmp = await QmpClient.ConnectWithRetryAsync(QmpPort, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        }

        return _qmp;
    }

    private void Append(string? line)
    {
        if (line is null)
        {
            return;
        }

        lock (_sync)
        {
            _recent.AddLast(line);
            while (_recent.Count > KeptLines)
            {
                _recent.RemoveFirst();
            }

            try
            {
                _log?.WriteLine(line);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
            }
        }
    }

    private void OnExited()
    {
        try
        {
            // Lets the asynchronous readers deliver the last lines before listeners look at the output.
            _process.WaitForExit();
        }
        catch (InvalidOperationException)
        {
        }

        lock (_sync)
        {
            try
            {
                _log?.WriteLine($"# exit code {_process.ExitCode}");
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
            }
        }

        // Terminals see the connection close, as with a real serial-over-network server going away.
        Telnet?.Dispose();
        Exited?.Invoke(this, EventArgs.Empty);
    }
}
