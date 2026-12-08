using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QemuLauncher.App.Localization;
using QemuLauncher.App.Services;
using QemuLauncher.Core.Machines;

namespace QemuLauncher.App.ViewModels;

/// <summary>A profile in the list with whether the installed QEMU can run it.</summary>
public sealed class ProfileRow : LocalizedViewModel
{
    public ProfileRow(ArchitectureProfile profile, bool available)
    {
        Profile = profile;
        IsAvailable = available;
    }

    public ArchitectureProfile Profile { get; }

    public bool IsAvailable { get; }

    public string Title => Profile.DisplayName;

    public string Subtitle => Profile.IsBuiltIn
        ? Loc.Format("Arch_BuiltInSubtitle", Profile.ExecutableFileName)
        : ArchitectureCatalog.IsOverride(Profile) ? Loc.Format("Arch_OverrideSubtitle", Profile.ExecutableFileName) : Loc.Format("Arch_CustomSubtitle", Profile.ExecutableFileName);
}

/// <summary>Architectures: built-in x86-64/AArch64/ARM plus the user's own; every field editable.</summary>
public sealed partial class ArchitecturesPageViewModel : LocalizedViewModel
{
    private readonly QemuService _qemu;
    private readonly DialogService _dialogs;
    private bool _isNew;

    [ObservableProperty]
    private ProfileRow? _selected;

    [ObservableProperty]
    private ArchitectureProfile? _template;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditId))]
    private string _id = string.Empty;

    [ObservableProperty]
    private string _displayName = string.Empty;

    [ObservableProperty]
    private string _executable = string.Empty;

    [ObservableProperty]
    private string _defaultMachine = string.Empty;

    [ObservableProperty]
    private string _machines = string.Empty;

    [ObservableProperty]
    private string _defaultCpu = string.Empty;

    [ObservableProperty]
    private string _cpus = string.Empty;

    [ObservableProperty]
    private string _accelerators = string.Empty;

    [ObservableProperty]
    private double _defaultMemoryMb;

    [ObservableProperty]
    private double _defaultCores;

    [ObservableProperty]
    private BusOption _diskBus = BusOption.Fixed[0];

    [ObservableProperty]
    private BusOption _cdromBus = BusOption.Fixed[2];

    [ObservableProperty]
    private string _networkDevice = string.Empty;

    [ObservableProperty]
    private string _videoDevice = string.Empty;

    [ObservableProperty]
    private string _usbController = string.Empty;

    [ObservableProperty]
    private string _usbInputDevices = string.Empty;

    [ObservableProperty]
    private string _uefiCode = string.Empty;

    [ObservableProperty]
    private string _uefiVars = string.Empty;

    [ObservableProperty]
    private bool _uefiRequired;

    /// <summary>Run by AMD/Xilinx's QEMU (downloaded by the program) instead of the QEMU in use.</summary>
    [ObservableProperty]
    private bool _usesXilinxBuild;

    [ObservableProperty]
    private string _extraArguments = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Message))]
    private LiveText? _messageText;

    /// <summary><see cref="MessageText"/> in the current language (it follows a language switch).</summary>
    public string? Message => MessageText?.ToString();

    [ObservableProperty]
    private bool _isError;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _canRemove;

    [ObservableProperty]
    private bool _canReset;

    public ArchitecturesPageViewModel(QemuService qemu, DialogService dialogs)
    {
        _qemu = qemu;
        _dialogs = dialogs;
        Templates = ArchitectureCatalog.BuiltIn.Concat(ArchitectureCatalog.Templates).ToList();
        _template = ArchitectureCatalog.Templates[0];
        qemu.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(QemuService.Installation) or nameof(QemuService.XilinxQemu))
            {
                Reload(Selected?.Profile.Id);
            }
        };
        Reload(null);
    }

    public ObservableCollection<ProfileRow> Profiles { get; } = [];

    /// <summary>Starting points for "Add": built-in profiles and presets (RISC-V, PowerPC, LoongArch).</summary>
    public IReadOnlyList<ArchitectureProfile> Templates { get; }

    public IReadOnlyList<BusOption> Buses => BusOption.Fixed;

    /// <summary>qemu-system-*.exe found in the QEMU folder, for the executable combo box.</summary>
    public IReadOnlyList<string> InstalledExecutables =>
        _qemu.Installation?.SystemExecutables.Select(e => System.IO.Path.GetFileNameWithoutExtension(e)).ToList() ?? [];

    public bool CanEditId => _isNew;

    partial void OnSelectedChanged(ProfileRow? value)
    {
        if (value is not null)
        {
            Edit(value.Profile, isNew: false);
        }
    }

    [RelayCommand]
    private void Add()
    {
        var source = (Template ?? ArchitectureCatalog.Templates[0]).Clone();
        var id = source.Id;
        for (int i = 2; _qemu.Catalog.Find(id) is not null; i++)
        {
            id = $"{source.Id}-{i}";
        }

        source.Id = id;
        source.IsBuiltIn = false;
        if (id != Template?.Id)
        {
            source.DisplayName += $" ({id})";
        }

        Selected = null;
        Edit(source, isNew: true);
        Show(LiveText.Get("Arch_NewHint"), error: false);
    }

    [RelayCommand]
    private void Save()
    {
        var profile = ToProfile();
        if (!ArchitectureCatalog.IsValidId(profile.Id))
        {
            Show(LiveText.Get("Arch_BadId"), error: true);
            return;
        }

        if (string.IsNullOrWhiteSpace(profile.Executable))
        {
            Show(LiveText.Get("Arch_NoExecutable"), error: true);
            return;
        }

        if (_isNew && _qemu.Catalog.Find(profile.Id) is not null)
        {
            Show(LiveText.Format("Arch_IdExists", profile.Id), error: true);
            return;
        }

        try
        {
            _qemu.Catalog.Save(profile);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            Show(LiveText.Plain(ex.Message)!, error: true);
            return;
        }

        Reload(profile.Id);
        Show(LiveText.Get("Arch_Saved"), error: false);
    }

    /// <summary>Deletes the selected architecture, the user's own or a built-in one (not the last one).</summary>
    [RelayCommand]
    private async Task RemoveAsync()
    {
        if (Selected?.Profile is not { } profile || Profiles.Count <= 1)
        {
            return;
        }

        var builtIn = ArchitectureCatalog.BuiltIn.FirstOrDefault(b => string.Equals(b.Id, profile.Id, StringComparison.OrdinalIgnoreCase));
        var message = builtIn is null
            ? Loc.Format("Arch_DeleteMessage", profile.DisplayName)
            : Loc.Format("Arch_DeleteBuiltInMessage", profile.DisplayName, builtIn.DisplayName);
        if (await _dialogs.ConfirmAsync(Loc.Get("Arch_DeleteTitle"), message, Loc.Get("Arch_Delete"), destructive: true))
        {
            _qemu.Catalog.Remove(profile.Id);
            Reload(null);
            Show(LiveText.Format("Arch_Deleted", profile.DisplayName), error: false);
        }
    }

    /// <summary>Drops the user's changes to a built-in architecture.</summary>
    [RelayCommand]
    private async Task ResetAsync()
    {
        if (Selected?.Profile is not { } profile || !ArchitectureCatalog.IsOverride(profile))
        {
            return;
        }

        if (await _dialogs.ConfirmAsync(Loc.Get("Arch_ResetTitle"), Loc.Format("Arch_ResetMessage", profile.DisplayName), Loc.Get("Arch_Reset"), destructive: true))
        {
            _qemu.Catalog.Reset(profile.Id);
            Reload(profile.Id);
            MessageText = null;
        }
    }

    /// <summary>Fills machines and CPUs from what the installed QEMU supports.</summary>
    [RelayCommand]
    private async Task QueryQemuAsync()
    {
        IsBusy = true;
        try
        {
            var (machines, cpus) = await _qemu.QueryChoicesAsync(ToProfile());
            if (machines.Count == 0 && cpus.Count == 0)
            {
                Show(LiveText.Format("Editor_QueryFailed", ToProfile().ExecutableFileName), error: true);
                return;
            }

            Machines = string.Join(", ", machines.Select(m => m.Name));
            Cpus = string.Join(", ", cpus.Select(c => c.Name));
            Show(LiveText.Format("Arch_QueryDone", machines.Count, cpus.Count), error: false);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void Reload(string? selectId)
    {
        Profiles.Clear();
        foreach (var profile in _qemu.Catalog.All)
        {
            Profiles.Add(new ProfileRow(profile, _qemu.InstallationFor(profile)?.Supports(profile) == true));
        }

        OnPropertyChanged(nameof(InstalledExecutables));
        Selected = Profiles.FirstOrDefault(p => string.Equals(p.Profile.Id, selectId, StringComparison.OrdinalIgnoreCase)) ?? Profiles.FirstOrDefault();
    }

    private void Edit(ArchitectureProfile p, bool isNew)
    {
        _isNew = isNew;
        Id = p.Id;
        DisplayName = p.DisplayName;
        Executable = p.Executable;
        DefaultMachine = p.DefaultMachine;
        Machines = string.Join(", ", p.Machines);
        DefaultCpu = p.DefaultCpu;
        Cpus = string.Join(", ", p.Cpus);
        Accelerators = string.Join(", ", p.Accelerators);
        DefaultMemoryMb = p.DefaultMemoryMb;
        DefaultCores = p.DefaultCores;
        DiskBus = BusOption.Fixed.First(b => b.Value == p.DiskBus);
        CdromBus = BusOption.Fixed.First(b => b.Value == p.CdromBus);
        NetworkDevice = p.NetworkDevice;
        VideoDevice = p.VideoDevice;
        UsbController = p.UsbController;
        UsbInputDevices = string.Join(", ", p.UsbInputDevices);
        UefiCode = p.UefiCode ?? string.Empty;
        UefiVars = p.UefiVars ?? string.Empty;
        UefiRequired = p.UefiRequired;
        UsesXilinxBuild = p.Build == QemuBuild.Xilinx;
        ExtraArguments = p.ExtraArguments;
        CanRemove = !isNew && Profiles.Count > 1;
        CanReset = !isNew && ArchitectureCatalog.IsOverride(p);
        MessageText = null;
        OnPropertyChanged(nameof(CanEditId));
    }

    private ArchitectureProfile ToProfile() => new()
    {
        Id = Id.Trim(),
        DisplayName = string.IsNullOrWhiteSpace(DisplayName) ? Id.Trim() : DisplayName.Trim(),
        Executable = Executable.Trim(),
        DefaultMachine = DefaultMachine.Trim(),
        Machines = List(Machines),
        DefaultCpu = DefaultCpu.Trim(),
        Cpus = List(Cpus),
        Accelerators = List(Accelerators) is { Count: > 0 } accels ? accels : ["tcg"],
        DefaultMemoryMb = (int)Math.Clamp(Math.Round(double.IsNaN(DefaultMemoryMb) ? 1024 : DefaultMemoryMb), 16, 1024 * 1024),
        DefaultCores = (int)Math.Clamp(Math.Round(double.IsNaN(DefaultCores) ? 1 : DefaultCores), 1, 512),
        DiskBus = DiskBus.Value ?? StorageBus.Virtio,
        CdromBus = CdromBus.Value ?? StorageBus.Scsi,
        NetworkDevice = NetworkDevice.Trim(),
        VideoDevice = VideoDevice.Trim(),
        UsbController = UsbController.Trim(),
        UsbInputDevices = List(UsbInputDevices),
        UefiCode = string.IsNullOrWhiteSpace(UefiCode) ? null : UefiCode.Trim(),
        UefiVars = string.IsNullOrWhiteSpace(UefiVars) ? null : UefiVars.Trim(),
        UefiRequired = UefiRequired,
        Build = UsesXilinxBuild ? QemuBuild.Xilinx : QemuBuild.Standard,
        ExtraArguments = ExtraArguments.Trim(),
    };

    private void Show(LiveText text, bool error)
    {
        MessageText = text;
        IsError = error;
    }

    private static List<string> List(string text) =>
        text.Split([',', ';', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();
}
