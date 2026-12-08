using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QemuLauncher.App.Localization;
using QemuLauncher.App.Services;
using QemuLauncher.App.Views.Pages;
using QemuLauncher.Core.Machines;
using QemuLauncher.Core.Qemu;

namespace QemuLauncher.App.ViewModels;

/// <summary>A bus choice; null value = the architecture's default.</summary>
public sealed record BusOption(StorageBus? Value, string Text)
{
    public static IReadOnlyList<BusOption> All { get; } =
    [
        new(null, "—"),
        new(StorageBus.Virtio, "VirtIO"),
        new(StorageBus.Ide, "IDE / SATA"),
        new(StorageBus.Scsi, "SCSI"),
        new(StorageBus.Nvme, "NVMe"),
        new(StorageBus.Usb, "USB"),
        new(StorageBus.Sd, "SD"),
    ];

    public static IReadOnlyList<BusOption> Fixed { get; } = All.Skip(1).ToList();

    public override string ToString() => Text;
}

public sealed partial class DiskRowViewModel : ObservableObject
{
    [ObservableProperty]
    private string _path = string.Empty;

    [ObservableProperty]
    private DiskFormat _format = DiskFormat.Qcow2;

    [ObservableProperty]
    private BusOption _bus = BusOption.All[0];

    private static readonly IReadOnlyList<DiskFormat> AllFormats = Enum.GetValues<DiskFormat>();

    // Instance properties: WPF bindings do not find static ones through a path.
    public IReadOnlyList<DiskFormat> Formats => AllFormats;

    public IReadOnlyList<BusOption> Buses => BusOption.All;

    public string FileName => System.IO.Path.GetFileName(Path);

    partial void OnPathChanged(string value) => OnPropertyChanged(nameof(FileName));
}

/// <summary>Creates or edits one VM. The command line preview follows every change.</summary>
public sealed partial class VmEditorPageViewModel : LocalizedViewModel
{
    private static readonly HashSet<string> PreviewProperties = [nameof(CommandPreview), nameof(ProblemsText), nameof(Error), nameof(ErrorText), nameof(IsBusy), nameof(Title)];

    private readonly VmManager _manager;
    private readonly QemuService _qemu;
    private readonly Navigator _navigator;
    private StoredVm? _original;
    private string? _folder;
    private bool _loading;

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private ArchitectureProfile? _selectedArchitecture;

    [ObservableProperty]
    private string _machine = string.Empty;

    [ObservableProperty]
    private string _cpu = string.Empty;

    [ObservableProperty]
    private string _accelerator = "auto";

    [ObservableProperty]
    private double _memoryMb = 2048;

    [ObservableProperty]
    private double _cores = 2;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustomFirmware))]
    private LocalizedOption<FirmwareMode> _selectedFirmware;

    [ObservableProperty]
    private string _firmwarePath = string.Empty;

    [ObservableProperty]
    private string _cdromPath = string.Empty;

    [ObservableProperty]
    private bool _bootFromCdrom;

    [ObservableProperty]
    private string _kernelPath = string.Empty;

    [ObservableProperty]
    private string _initrdPath = string.Empty;

    [ObservableProperty]
    private string _kernelArguments = string.Empty;

    [ObservableProperty]
    private string _dtbPath = string.Empty;

    /// <summary>Start the bootloader image (U-Boot) instead of the kernel, see <see cref="VmConfig.BootFromBootloader"/>.</summary>
    [ObservableProperty]
    private bool _bootFromBootloader;

    [ObservableProperty]
    private string _bootloaderPath = string.Empty;

    /// <summary>Load address, hexadecimal (0x4000000).</summary>
    [ObservableProperty]
    private string _bootloaderAddress = string.Empty;

    /// <summary>Entry address, hexadecimal; empty = the load address.</summary>
    [ObservableProperty]
    private string _bootloaderEntry = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNetwork))]
    private LocalizedOption<NetworkMode> _selectedNetwork;

    [ObservableProperty]
    private string _networkDevice = string.Empty;

    [ObservableProperty]
    private string _portForwards = string.Empty;

    [ObservableProperty]
    private LocalizedOption<DisplayMode> _selectedDisplay;

    [ObservableProperty]
    private string _videoDevice = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBuiltinConsole))]
    private LocalizedOption<SerialConsoleMode> _selectedConsole;

    [ObservableProperty]
    private int _consoleSerialPort;

    /// <summary>Telnet port of the console as typed; empty = no Telnet.</summary>
    [ObservableProperty]
    private string _consoleTelnetPort = string.Empty;

    [ObservableProperty]
    private bool _openConsoleWindow = true;

    [ObservableProperty]
    private bool _usbTablet = true;

    [ObservableProperty]
    private bool _rtcLocalTime;

    [ObservableProperty]
    private string _extraArguments = string.Empty;

    [ObservableProperty]
    private string _notes = string.Empty;

    [ObservableProperty]
    private double _newDiskSizeGb = 32;

    [ObservableProperty]
    private DiskFormat _newDiskFormat = DiskFormat.Qcow2;

    [ObservableProperty]
    private string _commandPreview = string.Empty;

    [ObservableProperty]
    private string? _problemsText;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Error))]
    private LiveText? _errorText;

    /// <summary><see cref="ErrorText"/> in the current language (it follows a language switch).</summary>
    public string? Error => ErrorText?.ToString();

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isRunning;

    [ObservableProperty]
    private IReadOnlyList<string> _machineOptions = [];

    [ObservableProperty]
    private IReadOnlyList<string> _cpuOptions = [];

    [ObservableProperty]
    private IReadOnlyList<string> _acceleratorOptions = ["auto"];

    [ObservableProperty]
    private IReadOnlyList<ArchitectureProfile> _architectures = [];

    public VmEditorPageViewModel(VmManager manager, QemuService qemu, Navigator navigator)
    {
        _manager = manager;
        _qemu = qemu;
        _navigator = navigator;
        FirmwareOptions = Enum.GetValues<FirmwareMode>().Select(f => new LocalizedOption<FirmwareMode>(f, "Firmware_" + f)).ToList();
        NetworkOptions = Enum.GetValues<NetworkMode>().Select(n => new LocalizedOption<NetworkMode>(n, "Network_" + n)).ToList();
        DisplayOptions = Enum.GetValues<DisplayMode>().Select(d => new LocalizedOption<DisplayMode>(d, "Display_" + d)).ToList();
        ConsoleOptions = Enum.GetValues<SerialConsoleMode>().Select(m => new LocalizedOption<SerialConsoleMode>(m, "SerialConsole_" + m)).ToList();
        _selectedConsole = ConsoleOptions[0];
        _selectedFirmware = FirmwareOptions[0];
        _selectedNetwork = NetworkOptions[0];
        _selectedDisplay = DisplayOptions[0];
        Disks.CollectionChanged += (_, e) =>
        {
            foreach (DiskRowViewModel row in e.NewItems ?? Array.Empty<DiskRowViewModel>())
            {
                row.PropertyChanged += (_, _) => UpdatePreview();
            }

            UpdatePreview();
        };
        PropertyChanged += OnAnyPropertyChanged;
        _qemu.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(QemuService.Installation) or nameof(QemuService.XilinxQemu))
            {
                UpdatePreview();
            }
        };
        LoadBlank();
    }

    public IReadOnlyList<LocalizedOption<FirmwareMode>> FirmwareOptions { get; }

    public IReadOnlyList<LocalizedOption<NetworkMode>> NetworkOptions { get; }

    public IReadOnlyList<LocalizedOption<DisplayMode>> DisplayOptions { get; }

    public IReadOnlyList<LocalizedOption<SerialConsoleMode>> ConsoleOptions { get; }

    /// <summary>Serial ports 0…3 (QEMU's serial0…serial3; on Zynq serial0 = UART0, serial1 = UART1).</summary>
    public IReadOnlyList<int> ConsolePorts { get; } = [0, 1, 2, 3];

    public bool IsBuiltinConsole => SelectedConsole.Value == SerialConsoleMode.Builtin;

    public IReadOnlyList<DiskFormat> DiskFormats { get; } = Enum.GetValues<DiskFormat>();

    public IReadOnlyList<string> NetworkDeviceOptions { get; } = ["e1000", "e1000e", "virtio-net-pci", "rtl8139", "vmxnet3", "usb-net"];

    public IReadOnlyList<string> VideoDeviceOptions { get; } = ["VGA", "virtio-vga", "virtio-gpu-pci", "ramfb", "qxl-vga", "bochs-display", "cirrus-vga", "none"];

    public ObservableCollection<DiskRowViewModel> Disks { get; } = [];

    public bool IsNew => _original is null;

    public string Title => IsNew ? Loc.Get("Editor_NewTitle") : Loc.Format("Editor_EditTitle", _original!.Config.Name);

    public bool IsCustomFirmware => SelectedFirmware.Value == FirmwareMode.Custom;

    public bool HasNetwork => SelectedNetwork.Value != NetworkMode.None;

    /// <summary>Empty form for a new VM (x86-64 by default).</summary>
    public void LoadBlank()
    {
        var profile = _qemu.Catalog.All[0];
        var config = VmConfig.CreateFor(profile, NextName());
        Load(null, config, running: false);
    }

    public void Load(StoredVm vm, bool running) => Load(vm, vm.Config.Clone(), running);

    private void Load(StoredVm? original, VmConfig c, bool running)
    {
        _loading = true;
        try
        {
            _original = original;
            _folder = original?.Folder;
            Architectures = _qemu.Catalog.All;
            var profile = _qemu.Catalog.Find(c.ArchitectureId);
            if (profile is null)
            {
                // A VM made for an architecture that was removed: show it as a placeholder profile.
                profile = new ArchitectureProfile { Id = c.ArchitectureId, DisplayName = c.ArchitectureId, Executable = "qemu-system-" + c.ArchitectureId };
                Architectures = [.. Architectures, profile];
            }

            SelectedArchitecture = profile;
            ApplyOptions(profile);
            Name = c.Name;
            Machine = string.IsNullOrWhiteSpace(c.Machine) ? profile.DefaultMachine : c.Machine;
            Cpu = c.Cpu;
            Accelerator = string.IsNullOrWhiteSpace(c.Accelerator) ? "auto" : c.Accelerator;
            MemoryMb = c.MemoryMb;
            Cores = c.Cores;
            SelectedFirmware = FirmwareOptions.First(f => f.Value == c.Firmware);
            FirmwarePath = c.FirmwarePath ?? string.Empty;
            Disks.Clear();
            foreach (var disk in c.Disks)
            {
                Disks.Add(new DiskRowViewModel { Path = disk.Path, Format = disk.Format, Bus = BusOption.All.First(b => b.Value == disk.Bus) });
            }

            CdromPath = c.CdromPath ?? string.Empty;
            BootFromCdrom = c.BootFromCdrom;
            KernelPath = c.KernelPath ?? string.Empty;
            InitrdPath = c.InitrdPath ?? string.Empty;
            KernelArguments = c.KernelArguments ?? string.Empty;
            DtbPath = c.DtbPath ?? string.Empty;
            BootFromBootloader = c.BootFromBootloader;
            BootloaderPath = c.BootloaderPath ?? string.Empty;
            BootloaderAddress = c.BootloaderPath is null && c.BootloaderAddress == 0 ? string.Empty : HexAddress(c.BootloaderAddress);
            BootloaderEntry = c.BootloaderEntry == c.BootloaderAddress ? string.Empty : HexAddress(c.BootloaderEntry);
            SelectedNetwork = NetworkOptions.First(n => n.Value == c.Network);
            NetworkDevice = c.NetworkDevice ?? profile.NetworkDevice;
            PortForwards = string.Join(", ", c.PortForwards);
            SelectedDisplay = DisplayOptions.First(d => d.Value == c.Display);
            SelectedConsole = ConsoleOptions.First(m => m.Value == c.SerialConsole);
            ConsoleSerialPort = Math.Clamp(c.ConsoleSerialPort, 0, 3);
            ConsoleTelnetPort = c.ConsoleTelnetPort > 0 ? c.ConsoleTelnetPort.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty;
            OpenConsoleWindow = c.OpenConsoleWindow;
            VideoDevice = c.VideoDevice ?? profile.VideoDevice;
            UsbTablet = c.UsbTablet;
            RtcLocalTime = c.RtcLocalTime;
            ExtraArguments = c.ExtraArguments;
            Notes = c.Notes;
            ErrorText = null;
            IsRunning = running;
            _baseConfig = c;
        }
        finally
        {
            _loading = false;
        }

        OnPropertyChanged(nameof(IsNew));
        OnPropertyChanged(nameof(Title));
        UpdatePreview();
    }

    private VmConfig _baseConfig = new();

    /// <summary>The form as a configuration (fields that equal the architecture's default are stored as null).</summary>
    private VmConfig ToConfig(out LiveText? error)
    {
        error = null;
        var profile = SelectedArchitecture!;
        var c = _baseConfig.Clone();
        c.Name = Name.Trim();
        c.ArchitectureId = profile.Id;
        c.Machine = Machine.Trim();
        c.Cpu = Cpu.Trim();
        c.Accelerator = string.IsNullOrWhiteSpace(Accelerator) ? "auto" : Accelerator.Trim();
        c.MemoryMb = (int)Math.Clamp(Math.Round(double.IsNaN(MemoryMb) ? 0 : MemoryMb), 16, 1024 * 1024);
        c.Cores = (int)Math.Clamp(Math.Round(double.IsNaN(Cores) ? 1 : Cores), 1, 512);
        c.Firmware = SelectedFirmware.Value;
        c.FirmwarePath = NullIfEmpty(FirmwarePath);
        c.Disks = Disks.Where(d => !string.IsNullOrWhiteSpace(d.Path))
            .Select(d => new VmDisk { Path = d.Path.Trim(), Format = d.Format, Bus = d.Bus.Value })
            .ToList();
        c.CdromPath = NullIfEmpty(CdromPath);
        c.BootFromCdrom = BootFromCdrom;
        c.KernelPath = NullIfEmpty(KernelPath);
        c.InitrdPath = NullIfEmpty(InitrdPath);
        c.KernelArguments = NullIfEmpty(KernelArguments);
        c.DtbPath = NullIfEmpty(DtbPath);
        c.BootloaderPath = NullIfEmpty(BootloaderPath);
        c.BootFromBootloader = BootFromBootloader && c.BootloaderPath is not null;
        if (TryParseAddress(BootloaderAddress, 0, out var load))
        {
            c.BootloaderAddress = load;
        }
        else
        {
            error = LiveText.Format("Editor_BadAddress", BootloaderAddress.Trim());
        }

        if (TryParseAddress(BootloaderEntry, c.BootloaderAddress, out var entry))
        {
            c.BootloaderEntry = entry;
        }
        else
        {
            error = LiveText.Format("Editor_BadAddress", BootloaderEntry.Trim());
        }

        c.Network = SelectedNetwork.Value;
        c.NetworkDevice = SameAs(NetworkDevice, profile.NetworkDevice);
        if (PortForward.TryParseList(PortForwards, out var forwards, out var bad))
        {
            c.PortForwards = forwards;
        }
        else
        {
            error = LiveText.Format("Editor_BadPortForward", bad);
        }

        c.Display = SelectedDisplay.Value;
        c.SerialConsole = SelectedConsole.Value;
        c.ConsoleSerialPort = ConsoleSerialPort;
        c.OpenConsoleWindow = OpenConsoleWindow;
        if (string.IsNullOrWhiteSpace(ConsoleTelnetPort))
        {
            c.ConsoleTelnetPort = 0;
        }
        else if (int.TryParse(ConsoleTelnetPort.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int telnet) && telnet is > 0 and <= 65535)
        {
            c.ConsoleTelnetPort = telnet;
        }
        else
        {
            error = LiveText.Format("Editor_BadTelnetPort", ConsoleTelnetPort.Trim());
        }
        c.VideoDevice = SameAs(VideoDevice, profile.VideoDevice);
        c.UsbTablet = UsbTablet;
        c.RtcLocalTime = RtcLocalTime;
        c.ExtraArguments = ExtraArguments.Trim();
        c.Notes = Notes;
        if (c.Name.Length == 0)
        {
            error = LiveText.Get("Editor_NameRequired");
        }

        return c;
    }

    private static string HexAddress(uint value) => "0x" + value.ToString("x", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A hexadecimal address, with or without 0x; empty gives <paramref name="empty"/>.</summary>
    internal static bool TryParseAddress(string text, uint empty, out uint value)
    {
        var s = text.Trim();
        if (s.Length == 0)
        {
            value = empty;
            return true;
        }

        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            s = s[2..];
        }

        return uint.TryParse(s, System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    private string PlannedFolder => _folder ?? Path.Combine(_manager.VmsFolder, VmStore.SafeFolderName(Name));

    private void OnAnyPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_loading && e.PropertyName is { Length: > 0 } name && !PreviewProperties.Contains(name))
        {
            UpdatePreview();
        }
    }

    partial void OnSelectedArchitectureChanged(ArchitectureProfile? value)
    {
        if (_loading || value is null)
        {
            return;
        }

        // A different architecture: start from its defaults.
        ApplyOptions(value);
        Machine = value.DefaultMachine;
        Cpu = value.DefaultCpu;
        Accelerator = "auto";
        MemoryMb = value.DefaultMemoryMb;
        Cores = value.DefaultCores;
        NetworkDevice = value.NetworkDevice;
        VideoDevice = value.VideoDevice;
    }

    private void ApplyOptions(ArchitectureProfile profile)
    {
        MachineOptions = profile.Machines;
        CpuOptions = profile.Cpus;
        AcceleratorOptions = profile.Accelerators.Prepend("auto").Append("tcg").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The problems list is text made from localized strings: make it again in the new language.</summary>
    protected override void OnCultureChanged()
    {
        UpdatePreview();
        base.OnCultureChanged();
    }

    private void UpdatePreview()
    {
        if (_loading || SelectedArchitecture is null)
        {
            return;
        }

        var config = ToConfig(out var error);
        var command = QemuCommandBuilder.Build(config, SelectedArchitecture, _qemu.InstallationFor(SelectedArchitecture), PlannedFolder);
        CommandPreview = command.ToCommandLine();
        var problems = command.Problems.Select(VmManager.Describe).ToList();
        if (error is not null)
        {
            problems.Insert(0, error.ToString());
        }

        ProblemsText = problems.Count == 0 ? null : string.Join(Environment.NewLine, problems);
    }

    [RelayCommand]
    private void Save()
    {
        if (SelectedArchitecture is null)
        {
            return;
        }

        var config = ToConfig(out var error);
        if (error is not null)
        {
            ErrorText = error;
            return;
        }

        try
        {
            var folder = _folder ?? _manager.NewFolderFor(config.Name);
            _manager.Save(new StoredVm(config, folder));
            ErrorText = null;
            _navigator.Show(typeof(HomePage));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ErrorText = LiveText.Plain(ex.Message);
        }
    }

    [RelayCommand]
    private void Cancel() => _navigator.Show(typeof(HomePage));

    [RelayCommand]
    private void AddDisk()
    {
        if (DialogService.OpenFile("Filter_Disks", PlannedFolder) is { } path)
        {
            Disks.Add(new DiskRowViewModel { Path = path, Format = GuessFormat(path) });
        }
    }

    [RelayCommand]
    private async Task CreateDiskAsync()
    {
        _folder ??= _manager.NewFolderFor(string.IsNullOrWhiteSpace(Name) ? "VM" : Name);
        var extension = NewDiskFormat == DiskFormat.Raw ? "img" : NewDiskFormat.ToString().ToLowerInvariant();
        var name = Disks.Count == 0 ? $"disk.{extension}" : $"disk{Disks.Count + 1}.{extension}";
        if (DialogService.SaveFile("Filter_Disks", name, _folder) is not { } path)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var size = (int)Math.Clamp(Math.Round(double.IsNaN(NewDiskSizeGb) ? 1 : NewDiskSizeGb), 1, 65536);
            var failure = await _qemu.CreateDiskAsync(path, NewDiskFormat, size);
            if (failure is null)
            {
                Disks.Add(new DiskRowViewModel { Path = path, Format = NewDiskFormat });
                ErrorText = null;
            }
            else
            {
                ErrorText = LiveText.Format("Editor_DiskCreateFailed", failure);
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void RemoveDisk(DiskRowViewModel? row)
    {
        if (row is not null)
        {
            Disks.Remove(row);
        }
    }

    [RelayCommand]
    private void BrowseCdrom()
    {
        if (DialogService.OpenFile("Filter_Iso") is { } path)
        {
            CdromPath = path;
            BootFromCdrom = true;
        }
    }

    [RelayCommand]
    private void ClearCdrom()
    {
        CdromPath = string.Empty;
        BootFromCdrom = false;
    }

    [RelayCommand]
    private void BrowseKernel() => KernelPath = DialogService.OpenFile("Filter_All") ?? KernelPath;

    [RelayCommand]
    private void BrowseInitrd() => InitrdPath = DialogService.OpenFile("Filter_All") ?? InitrdPath;

    [RelayCommand]
    private void BrowseBootloader() => BootloaderPath = DialogService.OpenFile("Filter_All") ?? BootloaderPath;

    [RelayCommand]
    private void BrowseDtb() => DtbPath = DialogService.OpenFile("Filter_Dtb") ?? DtbPath;

    [RelayCommand]
    private void BrowseFirmware() => FirmwarePath = DialogService.OpenFile("Filter_Firmware", _qemu.Installation?.DataFolder) ?? FirmwarePath;

    [RelayCommand]
    private void CopyCommand()
    {
        if (CommandPreview.Length > 0)
        {
            Clipboard.SetText(CommandPreview);
        }
    }

    /// <summary>Fills the machine and CPU lists from the installed QEMU ("-machine help", "-cpu help").</summary>
    [RelayCommand]
    private async Task QueryQemuAsync()
    {
        if (SelectedArchitecture is not { } profile)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var (machines, cpus) = await _qemu.QueryChoicesAsync(profile);
            if (machines.Count == 0 && cpus.Count == 0)
            {
                ErrorText = LiveText.Format("Editor_QueryFailed", profile.ExecutableFileName);
                return;
            }

            var machine = Machine;
            var cpu = Cpu;
            MachineOptions = profile.Machines.Concat(machines.Select(m => m.Name)).Distinct().ToList();
            CpuOptions = profile.Cpus.Concat(cpus.Select(c => c.Name)).Distinct().ToList();
            Machine = machine;
            Cpu = cpu;
            ErrorText = null;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private string NextName()
    {
        var existing = _manager.Machines.Select(m => m.Name).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        for (int i = 1; ; i++)
        {
            var name = Loc.Format("Editor_DefaultName", i.ToString(CultureInfo.CurrentCulture));
            if (!existing.Contains(name))
            {
                return name;
            }
        }
    }

    private static DiskFormat GuessFormat(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".qcow2" or ".qcow" => DiskFormat.Qcow2,
        ".vhdx" => DiskFormat.Vhdx,
        ".vmdk" => DiskFormat.Vmdk,
        ".vdi" => DiskFormat.Vdi,
        _ => DiskFormat.Raw,
    };

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? SameAs(string? value, string profileDefault) =>
        string.IsNullOrWhiteSpace(value) || string.Equals(value.Trim(), profileDefault, StringComparison.OrdinalIgnoreCase) ? null : value.Trim();
}
