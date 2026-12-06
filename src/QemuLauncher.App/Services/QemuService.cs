using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using QemuLauncher.Core.Machines;
using QemuLauncher.Core.Qemu;

namespace QemuLauncher.App.Services;

/// <summary>
/// The QEMU installation in use and the architecture catalog. Runs short QEMU commands
/// (--version, -machine help, qemu-img create) and captures their output.
/// </summary>
public sealed partial class QemuService : ObservableObject
{
    private readonly SettingsService _settings;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsInstalled))]
    private QemuInstallation? _installation;

    [ObservableProperty]
    private string? _version;

    public QemuService(SettingsService settings)
    {
        _settings = settings;
        Catalog = new ArchitectureCatalog(Path.Combine(SettingsService.DataFolder, "architectures.json"));
    }

    /// <summary>Portable builds downloaded by the program live here, one folder per version.</summary>
    public static string ManagedFolder { get; } = Path.Combine(SettingsService.DataFolder, "qemu");

    /// <summary>The machine running this program is Windows on ARM.</summary>
    public static bool IsArm64Host => RuntimeInformation.OSArchitecture == Architecture.Arm64;

    /// <summary>The QEMU build that fits this machine (used until the user picks another one).</summary>
    public static QemuHost DefaultHost => RuntimeInformation.OSArchitecture switch
    {
        Architecture.Arm64 => QemuHost.Arm64,
        Architecture.X86 => QemuHost.X86,
        _ => QemuHost.X64,
    };

    public ArchitectureCatalog Catalog { get; }

    public bool IsInstalled => Installation is not null;

    /// <summary>Uses the folder from settings, otherwise looks in the usual places.</summary>
    public async Task RefreshAsync()
    {
        var chosen = _settings.Settings.QemuFolder;
        var found = await Task.Run(() => QemuInstallation.TryOpen(chosen) ?? QemuInstallation.Detect(ManagedFolder));
        await SetInstallationAsync(found);
    }

    /// <summary>Remembers <paramref name="folder"/> if it holds QEMU; returns false otherwise.</summary>
    public async Task<bool> UseFolderAsync(string? folder)
    {
        var found = await Task.Run(() => QemuInstallation.TryOpen(folder));
        if (found is null && folder is not null)
        {
            return false;
        }

        _settings.Settings.QemuFolder = found?.Root;
        _settings.Save();
        await SetInstallationAsync(found ?? await Task.Run(() => QemuInstallation.Detect(ManagedFolder)));
        return true;
    }

    /// <summary>Runs a QEMU tool and returns what it printed (stdout and stderr), or null if it did not start.</summary>
    public static async Task<(int ExitCode, string Output)?> RunAsync(string executable, IEnumerable<string> arguments, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(executable) ?? string.Empty,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(info);
            if (process is null)
            {
                return null;
            }

            var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(20));
            try
            {
                await process.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                throw;
            }

            return (process.ExitCode, (await stdout) + (await stderr));
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>"-machine help" / "-cpu help" of an architecture, parsed; empty when QEMU is missing.</summary>
    public async Task<(IReadOnlyList<QemuChoice> Machines, IReadOnlyList<QemuChoice> Cpus)> QueryChoicesAsync(ArchitectureProfile profile)
    {
        if (Installation is not { } qemu || !qemu.Supports(profile))
        {
            return (Array.Empty<QemuChoice>(), Array.Empty<QemuChoice>());
        }

        var exe = qemu.ExecutablePath(profile);
        var machines = await RunAsync(exe, ["-machine", "help"]);
        var cpus = await RunAsync(exe, ["-cpu", "help"]);
        return (QemuOutput.ParseMachines(machines?.Output), QemuOutput.ParseCpus(cpus?.Output));
    }

    /// <summary>Creates an empty disk image with qemu-img; returns null on success or QEMU's message.</summary>
    public async Task<string?> CreateDiskAsync(string path, DiskFormat format, int sizeGb)
    {
        if (Installation?.ImageTool is not { } tool)
        {
            return "qemu-img.exe";
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var result = await RunAsync(tool, QemuOutput.ImageCreateArguments(path, format, sizeGb), TimeSpan.FromMinutes(2));
        return result is { ExitCode: 0 } ? null : result?.Output.Trim() ?? tool;
    }

    /// <summary>Creates a qcow2 overlay over an existing raw image; returns null on success or QEMU's message.</summary>
    public async Task<string?> CreateOverlayAsync(string overlay, string backing, long sizeBytes)
    {
        if (Installation?.ImageTool is not { } tool)
        {
            return "qemu-img.exe";
        }

        Directory.CreateDirectory(Path.GetDirectoryName(overlay)!);
        var result = await RunAsync(tool, QemuOutput.OverlayCreateArguments(overlay, backing, "raw", sizeBytes), TimeSpan.FromMinutes(2));
        return result is { ExitCode: 0 } ? null : result?.Output.Trim() ?? tool;
    }

    private async Task SetInstallationAsync(QemuInstallation? installation)
    {
        Installation = installation;
        Version = null;
        if (installation?.SystemExecutables.FirstOrDefault(e => !Path.GetFileNameWithoutExtension(e).EndsWith('w')) is { } exe)
        {
            var result = await RunAsync(Path.Combine(installation.BinFolder, exe), ["--version"]);
            Version = QemuOutput.ParseVersion(result?.Output);
        }
    }
}
