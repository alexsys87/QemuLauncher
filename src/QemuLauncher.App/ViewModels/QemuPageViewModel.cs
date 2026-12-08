using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QemuLauncher.App.Localization;
using QemuLauncher.App.Services;
using QemuLauncher.Core.Machines;
using QemuLauncher.Core.Qemu;

namespace QemuLauncher.App.ViewModels;

/// <summary>Which QEMU is used, downloading a new one, and where VMs are stored.</summary>
public sealed partial class QemuPageViewModel : LocalizedViewModel
{
    private readonly QemuService _qemu;
    private readonly SettingsService _settings;
    private readonly VmManager _manager;
    private readonly DialogService _dialogs;
    private readonly QemuDownloader _downloader;
    private CancellationTokenSource? _cts;
    private bool _loadingArchitectures;

    [ObservableProperty]
    private LocalizedOption<QemuSource> _selectedSource;

    [ObservableProperty]
    private LocalizedOption<QemuHost> _selectedHost;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ArchitectureNote))]
    private QemuArchitectureChoice? _selectedArchitecture;

    [ObservableProperty]
    private string _portableRepository;

    [ObservableProperty]
    private string _installFolder;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FoundText), nameof(ArchitectureNote))]
    [NotifyCanExecuteChangedFor(nameof(InstallCommand))]
    private QemuPackage? _found;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand), nameof(InstallCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    private bool _isProgressIndeterminate;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Status))]
    private LiveText? _statusText;

    /// <summary><see cref="StatusText"/> in the current language (it follows a language switch).</summary>
    public string? Status => StatusText?.ToString();

    [ObservableProperty]
    private bool _statusIsError;

    public QemuPageViewModel(QemuService qemu, SettingsService settings, VmManager manager, DialogService dialogs, HttpClient http)
    {
        _qemu = qemu;
        _settings = settings;
        _manager = manager;
        _dialogs = dialogs;
        _downloader = new QemuDownloader(http);
        Sources =
        [
            new LocalizedOption<QemuSource>(QemuSource.Weilnetz, "Qemu_SourceWeilnetz"),
            new LocalizedOption<QemuSource>(QemuSource.GitHubPortable, "Qemu_SourcePortable"),
        ];
        Hosts =
        [
            new LocalizedOption<QemuHost>(QemuHost.X64, "Qemu_HostX64"),
            new LocalizedOption<QemuHost>(QemuHost.Arm64, "Qemu_HostArm64"),
            new LocalizedOption<QemuHost>(QemuHost.X86, "Qemu_HostX86"),
        ];
        var host = settings.Settings.QemuHost ?? QemuService.DefaultHost;
        _selectedHost = Hosts.First(h => h.Value == host);
        _selectedSource = Sources.First(s => s.Value == settings.Settings.QemuSource);
        _portableRepository = settings.Settings.PortableRepository;
        _installFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "qemu");
        LoadArchitectures(settings.Settings.QemuArchitecture);
        qemu.PropertyChanged += (_, _) => OnPropertyChanged(string.Empty);

        // A profile added, renamed or removed on the Architectures page shows up here at once.
        qemu.Catalog.Changed += (_, _) => LoadArchitectures(SelectedArchitecture?.Profile?.Id);
    }

    public QemuService Qemu => _qemu;

    public IReadOnlyList<LocalizedOption<QemuSource>> Sources { get; }

    public IReadOnlyList<LocalizedOption<QemuHost>> Hosts { get; }

    /// <summary>"All architectures" and one entry per architecture profile, the user's own included.</summary>
    public ObservableCollection<QemuArchitectureChoice> Architectures { get; } = [];

    public bool IsWeilnetz => SelectedSource.Value == QemuSource.Weilnetz;

    public string FolderText => _qemu.Installation?.Root ?? Loc.Get("Qemu_NotFound");

    public string VersionText => _qemu.Installation is null ? "—" : _qemu.Version ?? Loc.Get("Qemu_VersionUnknown");

    public string ArchitecturesText => _qemu.Installation is { } q
        ? string.Join(", ", q.EmulatedArchitectures)
        : "—";

    public string FirmwareText => _qemu.Installation?.DataFolder ?? Loc.Get("Qemu_FirmwareMissing");

    public string XilinxFolderText => _qemu.XilinxQemu?.Root
        ?? (QemuService.CanDownloadXilinx ? Loc.Get("Qemu_XilinxNotInstalled") : Loc.Get("Qemu_XilinxNotForHost"));

    public string XilinxVersionText => _qemu.XilinxQemu is null
        ? "—"
        : (_qemu.XilinxInstallation is null ? _qemu.Version : _qemu.XilinxVersion) ?? Loc.Get("Qemu_VersionUnknown");

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DownloadXilinxCommand))]
    private bool _isXilinxBusy;

    [ObservableProperty]
    private bool _isXilinxProgressIndeterminate;

    [ObservableProperty]
    private double _xilinxProgress;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(XilinxStatus))]
    private LiveText? _xilinxStatusText;

    /// <summary><see cref="XilinxStatusText"/> in the current language (it follows a language switch).</summary>
    public string? XilinxStatus => XilinxStatusText?.ToString();

    [ObservableProperty]
    private bool _xilinxStatusIsError;

    private bool CanDownloadXilinx() => !IsXilinxBusy && QemuService.CanDownloadXilinx;

    /// <summary>Downloads AMD/Xilinx's QEMU, or a newer build of it, from the "qemu-xilinx" release.</summary>
    [RelayCommand(CanExecute = nameof(CanDownloadXilinx))]
    private async Task DownloadXilinxAsync()
    {
        IsXilinxBusy = true;
        IsXilinxProgressIndeterminate = true;
        XilinxStatusIsError = false;
        XilinxStatusText = LiveText.Get("Sd_XilinxLooking");
        try
        {
            var progress = new Progress<DownloadProgress>(p =>
            {
                IsXilinxProgressIndeterminate = p.Fraction is null;
                XilinxProgress = (p.Fraction ?? 0) * 100;
                XilinxStatusText = LiveText.Of(() => Loc.Format("Sd_XilinxDownloading", Formatting.Size(p.BytesReceived), Formatting.Size(p.TotalBytes)));
            });
            var installed = await _qemu.EnsureXilinxAsync(progress, () =>
            {
                IsXilinxProgressIndeterminate = true;
                XilinxStatusText = LiveText.Get("Sd_XilinxExtracting");
            }, update: true);
            XilinxStatusText = LiveText.Format("Qemu_XilinxInstalled", installed.Root);
        }
        catch (Exception ex) when (ex is HttpRequestException or QemuDownloadException or TaskCanceledException or IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            XilinxStatusIsError = true;
            XilinxStatusText = LiveText.Format("Sd_XilinxDownloadFailed", ex.Message);
        }
        finally
        {
            IsXilinxBusy = false;
        }
    }

    [RelayCommand]
    private void OpenXilinxFolder()
    {
        var folder = _qemu.XilinxQemu?.Root ?? QemuService.XilinxFolder;
        if (Directory.Exists(folder))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
        }
    }

    public string FoundText => Found is null
        ? string.Empty
        : Loc.Format(Found.IsInstaller ? "Qemu_FoundInstaller" : "Qemu_FoundPortable", Found.FileName, Found.Version);

    public string VmsFolder => _manager.VmsFolder;

    /// <summary>
    /// What the chosen architecture means for the download: the light zip with only its emulator, or the
    /// full build (every emulator) when no light one is published or the source has only full builds.
    /// </summary>
    public string? ArchitectureNote
    {
        get
        {
            if (SelectedArchitecture is not { Profile: { } profile, Target: { } target })
            {
                return null;
            }

            var exe = "qemu-system-" + target;
            if (Found is { Target: not null })
            {
                return Loc.Format("Qemu_ArchitectureLite", profile.DisplayName, exe);
            }

            return Found is null && !IsWeilnetz
                ? Loc.Format("Qemu_ArchitecturePortableHint", profile.DisplayName, exe)
                : Loc.Format("Qemu_ArchitectureFull", profile.DisplayName, exe);
        }
    }

    partial void OnSelectedSourceChanged(LocalizedOption<QemuSource> value)
    {
        _settings.Settings.QemuSource = value.Value;
        _settings.Save();
        Found = null;
        StatusText = null;
        OnPropertyChanged(nameof(IsWeilnetz));
        OnPropertyChanged(nameof(ArchitectureNote));
    }

    partial void OnSelectedHostChanged(LocalizedOption<QemuHost> value)
    {
        _settings.Settings.QemuHost = value.Value;
        _settings.Save();
        Found = null;
        StatusText = null;
    }

    partial void OnSelectedArchitectureChanged(QemuArchitectureChoice? value)
    {
        if (_loadingArchitectures || value is null)
        {
            return;
        }

        _settings.Settings.QemuArchitecture = value.Profile?.Id;
        _settings.Save();
        Found = null;
        StatusText = null;
    }

    partial void OnPortableRepositoryChanged(string value)
    {
        _settings.Settings.PortableRepository = value.Trim();
        _settings.Save();
        Found = null;
    }

    [RelayCommand]
    private async Task BrowseQemuAsync()
    {
        if (DialogService.PickFolder(Loc.Get("Qemu_PickFolder"), _qemu.Installation?.Root) is { } folder
            && !await _qemu.UseFolderAsync(folder))
        {
            SetStatus(LiveText.Format("Qemu_NotAQemuFolder", folder), error: true);
        }
    }

    [RelayCommand]
    private async Task DetectAsync()
    {
        await _qemu.UseFolderAsync(null);
        SetStatus(_qemu.Installation is not null ? null : LiveText.Get("Qemu_NotFound"), error: _qemu.Installation is null);
    }

    [RelayCommand]
    private void OpenQemuFolder()
    {
        if (_qemu.Installation?.Root is { } root && Directory.Exists(root))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{root}\"") { UseShellExecute = true });
        }
    }

    [RelayCommand]
    private void OpenWebsite() =>
        Process.Start(new ProcessStartInfo(Found?.InfoUrl?.ToString() ?? "https://www.qemu.org/download/#windows") { UseShellExecute = true });

    [RelayCommand]
    private void BrowseInstallFolder()
    {
        if (DialogService.PickFolder(Loc.Get("Qemu_PickInstallFolder"), Path.GetDirectoryName(InstallFolder)) is { } folder)
        {
            InstallFolder = folder;
        }
    }

    private bool CanCheck() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanCheck))]
    private async Task CheckAsync()
    {
        IsBusy = true;
        IsProgressIndeterminate = true;
        SetStatus(LiveText.Get("Qemu_Checking"), error: false);
        try
        {
            Found = SelectedSource.Value == QemuSource.Weilnetz
                ? await _downloader.FindWeilnetzAsync(SelectedHost.Value)
                : await FindPortableAsync();
            SetStatus(Found is null ? LiveText.Get("Qemu_NothingFound") : null, error: Found is null);
        }
        catch (Exception ex) when (ex is HttpRequestException or QemuDownloadException or TaskCanceledException or System.Text.Json.JsonException or ArgumentException)
        {
            SetStatus(LiveText.Format("Qemu_CheckFailed", ex.Message), error: true);
        }
        finally
        {
            IsBusy = false;
            IsProgressIndeterminate = false;
        }
    }

    private bool CanInstall() => !IsBusy && Found is not null;

    [RelayCommand(CanExecute = nameof(CanInstall))]
    private async Task InstallAsync()
    {
        if (Found is not { } package)
        {
            return;
        }

        if (package.IsInstaller && !await _dialogs.ConfirmAsync(Loc.Get("Qemu_InstallTitle"), Loc.Format("Qemu_InstallMessage", InstallFolder), Loc.Get("Qemu_Install")))
        {
            return;
        }

        if (_manager.RunningCount > 0)
        {
            SetStatus(LiveText.Get("Qemu_StopVmsFirst"), error: true);
            return;
        }

        IsBusy = true;
        _cts = new CancellationTokenSource();
        try
        {
            var progress = new Progress<DownloadProgress>(p =>
            {
                IsProgressIndeterminate = p.Fraction is null;
                Progress = (p.Fraction ?? 0) * 100;
                SetStatus(LiveText.Of(() => Loc.Format("Qemu_Downloading", Formatting.Size(p.BytesReceived), Formatting.Size(p.TotalBytes))), error: false);
            });
            var downloads = Path.Combine(Path.GetTempPath(), "QemuLauncher");
            var file = await _downloader.DownloadAsync(package, downloads, progress, _cts.Token);

            IsProgressIndeterminate = true;
            string target;
            if (package.IsInstaller)
            {
                SetStatus(LiveText.Get("Qemu_RunningInstaller"), error: false);
                target = InstallFolder;
                using var installer = Process.Start(QemuDownloader.InstallerStartInfo(file, target));
                if (installer is not null)
                {
                    await installer.WaitForExitAsync(_cts.Token);
                }
            }
            else
            {
                SetStatus(LiveText.Get("Qemu_Extracting"), error: false);
                target = Path.Combine(QemuService.ManagedFolder, package.FolderName);
                await Task.Run(() => QemuDownloader.ExtractPortable(file, target), _cts.Token);
            }

            TryDelete(file);
            if (await _qemu.UseFolderAsync(target))
            {
                if (SelectedArchitecture?.Profile is { } profile && _qemu.Installation is { } installed && !installed.Supports(profile))
                {
                    SetStatus(LiveText.Format("Qemu_ArchitectureMissing", target, profile.ExecutableFileName, profile.DisplayName), error: true);
                }
                else
                {
                    SetStatus(LiveText.Format("Qemu_Installed", target), error: false);
                }
            }
            else
            {
                SetStatus(LiveText.Format("Qemu_InstallIncomplete", target), error: true);
            }
        }
        catch (OperationCanceledException)
        {
            SetStatus(LiveText.Get("Update_Cancelled"), error: false);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // The UAC prompt was declined.
            SetStatus(LiveText.Get("Qemu_InstallerDeclined"), error: true);
        }
        catch (Exception ex) when (ex is HttpRequestException or QemuDownloadException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            SetStatus(LiveText.Format("Qemu_InstallFailed", ex.Message), error: true);
        }
        finally
        {
            IsBusy = false;
            IsProgressIndeterminate = false;
            Progress = 0;
            _cts?.Dispose();
            _cts = null;
        }
    }

    [RelayCommand]
    private void Cancel() => _cts?.Cancel();

    [RelayCommand]
    private void BrowseVmsFolder()
    {
        if (DialogService.PickFolder(Loc.Get("Qemu_PickVmsFolder"), VmsFolder) is { } folder)
        {
            _settings.Settings.VmsFolder = folder;
            _settings.Save();
            _manager.Reload();
            OnPropertyChanged(nameof(VmsFolder));
        }
    }

    private async Task<QemuPackage?> FindPortableAsync()
    {
        var parts = PortableRepository.Trim().Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2)
        {
            throw new ArgumentException(Loc.Get("Qemu_BadRepository"));
        }

        return await _downloader.FindGitHubPortableAsync(parts[0], parts[1], SelectedHost.Value, SelectedArchitecture?.Target);
    }

    /// <summary>Fills <see cref="Architectures"/> from the catalog and selects <paramref name="selectedId"/> (null = all).</summary>
    private void LoadArchitectures(string? selectedId)
    {
        _loadingArchitectures = true;
        try
        {
            Architectures.Clear();
            Architectures.Add(new QemuArchitectureChoice(null));
            // AMD/Xilinx's profiles have their own QEMU (the section above), not this download.
            foreach (var profile in _qemu.Catalog.All.Where(p => p.Build != QemuBuild.Xilinx))
            {
                Architectures.Add(new QemuArchitectureChoice(profile));
            }

            SelectedArchitecture = Architectures.FirstOrDefault(a => a.Profile is { } p && string.Equals(p.Id, selectedId, StringComparison.OrdinalIgnoreCase))
                                   ?? Architectures[0];
        }
        finally
        {
            _loadingArchitectures = false;
        }

        OnPropertyChanged(nameof(ArchitectureNote));
    }

    private void SetStatus(LiveText? text, bool error)
    {
        StatusText = text;
        StatusIsError = error;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>An entry of the "Architecture" list on the QEMU page: a profile, or null for all architectures.</summary>
public sealed class QemuArchitectureChoice : LocalizedViewModel
{
    public QemuArchitectureChoice(ArchitectureProfile? profile)
    {
        Profile = profile;
        Target = profile is null ? null : QemuDownloader.EmulatorTarget(profile.Executable);
    }

    public ArchitectureProfile? Profile { get; }

    /// <summary>The emulator the profile runs ("arm" for qemu-system-arm); null for all architectures.</summary>
    public string? Target { get; }

    public string Text => Profile is null
        ? Loc.Get("Qemu_ArchitectureAll")
        : $"{Profile.DisplayName} — {Profile.ExecutableFileName}";

    public override string ToString() => Text;
}
