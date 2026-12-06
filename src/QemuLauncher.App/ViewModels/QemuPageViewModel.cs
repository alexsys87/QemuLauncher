using System.Diagnostics;
using System.IO;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QemuLauncher.App.Localization;
using QemuLauncher.App.Services;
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

    [ObservableProperty]
    private LocalizedOption<QemuSource> _selectedSource;

    [ObservableProperty]
    private LocalizedOption<QemuHost> _selectedHost;

    [ObservableProperty]
    private LocalizedOption<QemuFlavor> _selectedFlavor;

    [ObservableProperty]
    private string _portableRepository;

    [ObservableProperty]
    private string _installFolder;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FoundText))]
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
    private string? _status;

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
        Flavors =
        [
            new LocalizedOption<QemuFlavor>(QemuFlavor.Full, "Qemu_FlavorFull"),
            new LocalizedOption<QemuFlavor>(QemuFlavor.Arm32, "Qemu_FlavorArm32"),
        ];
        _selectedFlavor = Flavors.First(f => f.Value == settings.Settings.QemuFlavor);
        var host = settings.Settings.QemuHost ?? QemuService.DefaultHost;
        _selectedHost = Hosts.First(h => h.Value == host);
        _selectedSource = Sources.First(s => s.Value == settings.Settings.QemuSource);
        _portableRepository = settings.Settings.PortableRepository;
        _installFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "qemu");
        qemu.PropertyChanged += (_, _) => OnPropertyChanged(string.Empty);
    }

    public QemuService Qemu => _qemu;

    public IReadOnlyList<LocalizedOption<QemuSource>> Sources { get; }

    public IReadOnlyList<LocalizedOption<QemuHost>> Hosts { get; }

    public IReadOnlyList<LocalizedOption<QemuFlavor>> Flavors { get; }

    public bool IsWeilnetz => SelectedSource.Value == QemuSource.Weilnetz;

    public string FolderText => _qemu.Installation?.Root ?? Loc.Get("Qemu_NotFound");

    public string VersionText => _qemu.Installation is null ? "—" : _qemu.Version ?? Loc.Get("Qemu_VersionUnknown");

    public string ArchitecturesText => _qemu.Installation is { } q
        ? string.Join(", ", q.EmulatedArchitectures)
        : "—";

    public string FirmwareText => _qemu.Installation?.DataFolder ?? Loc.Get("Qemu_FirmwareMissing");

    public string FoundText => Found is null
        ? string.Empty
        : Loc.Format(Found.IsInstaller ? "Qemu_FoundInstaller" : "Qemu_FoundPortable", Found.FileName, Found.Version);

    public string VmsFolder => _manager.VmsFolder;

    partial void OnSelectedSourceChanged(LocalizedOption<QemuSource> value)
    {
        _settings.Settings.QemuSource = value.Value;
        _settings.Save();
        Found = null;
        Status = null;
        OnPropertyChanged(nameof(IsWeilnetz));
    }

    partial void OnSelectedHostChanged(LocalizedOption<QemuHost> value)
    {
        _settings.Settings.QemuHost = value.Value;
        _settings.Save();
        Found = null;
        Status = null;
    }

    partial void OnSelectedFlavorChanged(LocalizedOption<QemuFlavor> value)
    {
        _settings.Settings.QemuFlavor = value.Value;
        _settings.Save();
        Found = null;
        Status = null;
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
            SetStatus(Loc.Format("Qemu_NotAQemuFolder", folder), error: true);
        }
    }

    [RelayCommand]
    private async Task DetectAsync()
    {
        await _qemu.UseFolderAsync(null);
        SetStatus(_qemu.IsInstalled ? null : Loc.Get("Qemu_NotFound"), error: !_qemu.IsInstalled);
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
        SetStatus(Loc.Get("Qemu_Checking"), error: false);
        try
        {
            Found = SelectedSource.Value == QemuSource.Weilnetz
                ? await _downloader.FindWeilnetzAsync(SelectedHost.Value)
                : await FindPortableAsync();
            SetStatus(Found is null ? Loc.Get("Qemu_NothingFound") : null, error: Found is null);
        }
        catch (Exception ex) when (ex is HttpRequestException or QemuDownloadException or TaskCanceledException or System.Text.Json.JsonException or ArgumentException)
        {
            SetStatus(Loc.Format("Qemu_CheckFailed", ex.Message), error: true);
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
            SetStatus(Loc.Get("Qemu_StopVmsFirst"), error: true);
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
                SetStatus(Loc.Format("Qemu_Downloading", Formatting.Size(p.BytesReceived), Formatting.Size(p.TotalBytes)), error: false);
            });
            var downloads = Path.Combine(Path.GetTempPath(), "QemuLauncher");
            var file = await _downloader.DownloadAsync(package, downloads, progress, _cts.Token);

            IsProgressIndeterminate = true;
            string target;
            if (package.IsInstaller)
            {
                SetStatus(Loc.Get("Qemu_RunningInstaller"), error: false);
                target = InstallFolder;
                using var installer = Process.Start(QemuDownloader.InstallerStartInfo(file, target));
                if (installer is not null)
                {
                    await installer.WaitForExitAsync(_cts.Token);
                }
            }
            else
            {
                SetStatus(Loc.Get("Qemu_Extracting"), error: false);
                target = Path.Combine(QemuService.ManagedFolder, package.FolderName);
                await Task.Run(() => QemuDownloader.ExtractPortable(file, target), _cts.Token);
            }

            TryDelete(file);
            if (await _qemu.UseFolderAsync(target))
            {
                SetStatus(Loc.Format("Qemu_Installed", target), error: false);
            }
            else
            {
                SetStatus(Loc.Format("Qemu_InstallIncomplete", target), error: true);
            }
        }
        catch (OperationCanceledException)
        {
            SetStatus(Loc.Get("Update_Cancelled"), error: false);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // The UAC prompt was declined.
            SetStatus(Loc.Get("Qemu_InstallerDeclined"), error: true);
        }
        catch (Exception ex) when (ex is HttpRequestException or QemuDownloadException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            SetStatus(Loc.Format("Qemu_InstallFailed", ex.Message), error: true);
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

        return await _downloader.FindGitHubPortableAsync(parts[0], parts[1], SelectedHost.Value, SelectedFlavor.Value);
    }

    private void SetStatus(string? text, bool error)
    {
        Status = text;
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
