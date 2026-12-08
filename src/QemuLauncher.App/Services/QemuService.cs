using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using QemuLauncher.Core.Machines;
using QemuLauncher.Core.Qemu;

namespace QemuLauncher.App.Services;

/// <summary>
/// The QEMU installation in use, AMD/Xilinx's QEMU (for profiles with <see cref="QemuBuild.Xilinx"/>)
/// and the architecture catalog. Runs short QEMU commands (--version, -machine help, qemu-img create)
/// and captures their output.
/// </summary>
public sealed partial class QemuService : ObservableObject
{
    private readonly SettingsService _settings;
    private readonly QemuDownloader _downloader;
    private readonly SemaphoreSlim _xilinxLock = new(1, 1);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsInstalled), nameof(XilinxQemu), nameof(IsXilinxInstalled))]
    private QemuInstallation? _installation;

    /// <summary>The installation in use is itself AMD/Xilinx's QEMU (its qemu-system-aarch64 has arm-generic-fdt-7series).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(XilinxQemu), nameof(IsXilinxInstalled))]
    private bool _installationIsXilinx;

    [ObservableProperty]
    private string? _version;

    /// <summary>AMD/Xilinx's QEMU, downloaded by the program into <see cref="XilinxFolder"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsXilinxInstalled), nameof(XilinxQemu), nameof(IsInstalled))]
    private QemuInstallation? _xilinxInstallation;

    [ObservableProperty]
    private string? _xilinxVersion;

    public QemuService(SettingsService settings, HttpClient http)
    {
        _settings = settings;
        _downloader = new QemuDownloader(http);
        Catalog = new ArchitectureCatalog(Path.Combine(SettingsService.DataFolder, "architectures.json"));
    }

    /// <summary>Portable builds downloaded by the program live here, one folder per version.</summary>
    public static string ManagedFolder { get; } = Path.Combine(SettingsService.DataFolder, "qemu");

    /// <summary>AMD/Xilinx's QEMU downloaded by the program lives here, one folder per version.</summary>
    public static string XilinxFolder { get; } = Path.Combine(SettingsService.DataFolder, "qemu-xilinx");

    /// <summary>A build of AMD/Xilinx's QEMU is published for this machine (not for 32-bit Windows).</summary>
    public static bool CanDownloadXilinx => QemuDownloader.XilinxHost(DefaultHost) is not null;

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

    /// <summary>
    /// Some QEMU is there: the one in use or AMD/Xilinx's downloaded build (whose qemu-system-aarch64 also
    /// runs the 32-bit ARM profiles), so the "QEMU is not installed" warning is not shown with only the latter.
    /// </summary>
    public bool IsInstalled => Installation is not null || XilinxInstallation is not null;

    /// <summary>
    /// AMD/Xilinx's QEMU: the one the program downloaded, else the installation in use when the user chose
    /// AMD/Xilinx's build as the QEMU folder.
    /// </summary>
    public QemuInstallation? XilinxQemu => XilinxInstallation ?? (InstallationIsXilinx ? Installation : null);

    public bool IsXilinxInstalled => XilinxQemu is not null;

    /// <summary>
    /// The QEMU that runs <paramref name="profile"/>: AMD/Xilinx's for its profiles; for the others the one
    /// in use, or AMD/Xilinx's when only that one has the emulator (its qemu-system-aarch64 also runs the
    /// 32-bit ARM profiles, xilinx-zynq-a9 included).
    /// </summary>
    public QemuInstallation? InstallationFor(ArchitectureProfile? profile)
    {
        if (profile?.Build == QemuBuild.Xilinx)
        {
            return XilinxQemu;
        }

        if (profile is not null && Installation?.Supports(profile) != true && XilinxQemu is { } xilinx && xilinx.Supports(profile))
        {
            return xilinx;
        }

        return Installation;
    }

    /// <summary>Uses the folder from settings, otherwise looks in the usual places; and finds AMD/Xilinx's QEMU.</summary>
    public async Task RefreshAsync()
    {
        var chosen = _settings.Settings.QemuFolder;
        var found = await Task.Run(() => QemuInstallation.TryOpen(chosen) ?? QemuInstallation.Detect(ManagedFolder));
        await SetInstallationAsync(found);
        await SetXilinxInstallationAsync(await Task.Run(FindXilinx));
    }

    /// <summary>
    /// AMD/Xilinx's QEMU: the one already downloaded, else downloads the newest build from the
    /// "qemu-xilinx" release of the portable-build repository and unpacks it into <see cref="XilinxFolder"/>.
    /// <paramref name="extracting"/> is called when the download is done and unpacking starts.
    /// </summary>
    /// <param name="update">Also when it is there: downloads a newer build if the release has one.</param>
    /// <exception cref="QemuDownloadException">No build for this machine, or the download failed.</exception>
    public async Task<QemuInstallation> EnsureXilinxAsync(IProgress<DownloadProgress>? progress = null, Action? extracting = null, bool update = false, CancellationToken cancellationToken = default)
    {
        await _xilinxLock.WaitAsync(cancellationToken);
        try
        {
            if (XilinxQemu is { } installed && !update)
            {
                return installed;
            }

            var parts = _settings.Settings.PortableRepository.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var (owner, repository) = parts.Length == 2 ? (parts[0], parts[1]) : ("alexsys87", "QemuLauncher");
            var package = await _downloader.FindGitHubXilinxAsync(owner, repository, DefaultHost, cancellationToken)
                          ?? throw new QemuDownloadException($"{owner}/{repository}: {QemuDownloader.XilinxTag}");
            if (XilinxInstallation is { } current
                && string.Equals(Path.GetFileName(current.Root.TrimEnd(Path.DirectorySeparatorChar)), package.FolderName, StringComparison.OrdinalIgnoreCase))
            {
                return current;
            }

            var downloads = Path.Combine(Path.GetTempPath(), "QemuLauncher");
            var file = await _downloader.DownloadAsync(package, downloads, progress, cancellationToken);
            extracting?.Invoke();
            var target = Path.Combine(XilinxFolder, package.FolderName);
            await Task.Run(() => QemuDownloader.ExtractPortable(file, target), cancellationToken);
            try
            {
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            var found = QemuInstallation.TryOpen(target)
                        ?? throw new QemuDownloadException(target);
            await SetXilinxInstallationAsync(found);
            return found;
        }
        finally
        {
            _xilinxLock.Release();
        }
    }

    /// <summary>The newest version folder in <see cref="XilinxFolder"/> that holds QEMU.</summary>
    private static QemuInstallation? FindXilinx()
    {
        try
        {
            if (!Directory.Exists(XilinxFolder))
            {
                return null;
            }

            return Directory.EnumerateDirectories(XilinxFolder)
                .Where(d => !d.EndsWith(".new", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(d => System.Version.TryParse(Path.GetFileName(d), out var v) ? v : new System.Version(0, 0))
                .ThenByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                .Select(QemuInstallation.TryOpen)
                .FirstOrDefault(q => q is not null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task SetXilinxInstallationAsync(QemuInstallation? installation)
    {
        if (installation is not null)
        {
            installation.IsXilinx = true;
        }

        XilinxInstallation = installation;
        XilinxVersion = null;
        if (installation?.SystemExecutables.FirstOrDefault(e => !Path.GetFileNameWithoutExtension(e).EndsWith('w')) is { } exe)
        {
            var result = await RunAsync(Path.Combine(installation.BinFolder, exe), ["--version"]);
            XilinxVersion = QemuOutput.ParseVersion(result?.Output);
        }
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
        if (InstallationFor(profile) is not { } qemu || !qemu.Supports(profile))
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

    /// <summary>
    /// Creates a qcow2 overlay over an existing raw image with the qemu-img of <paramref name="installation"/>
    /// (default: the one in use); returns null on success or QEMU's message.
    /// </summary>
    public async Task<string?> CreateOverlayAsync(string overlay, string backing, long sizeBytes, QemuInstallation? installation = null)
    {
        if ((installation ?? Installation)?.ImageTool is not { } tool)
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
        InstallationIsXilinx = false;
        Version = null;
        if (installation?.SystemExecutables.FirstOrDefault(e => !Path.GetFileNameWithoutExtension(e).EndsWith('w')) is { } exe)
        {
            var result = await RunAsync(Path.Combine(installation.BinFolder, exe), ["--version"]);
            Version = QemuOutput.ParseVersion(result?.Output);
        }

        InstallationIsXilinx = installation is not null && await HasXilinxMachineAsync(installation);
        if (installation is not null)
        {
            installation.IsXilinx = InstallationIsXilinx;
        }
    }

    /// <summary>The folder's qemu-system-aarch64 has AMD/Xilinx's arm-generic-fdt-7series machine.</summary>
    private static async Task<bool> HasXilinxMachineAsync(QemuInstallation installation)
    {
        var aarch64 = Path.Combine(installation.BinFolder, "qemu-system-aarch64.exe");
        if (!File.Exists(aarch64))
        {
            return false;
        }

        var result = await RunAsync(aarch64, ["-machine", "help"]);
        return QemuOutput.ParseMachines(result?.Output).Any(m => m.Name == XilinxMachine);
    }

    private const string XilinxMachine = "arm-generic-fdt-7series";
}
