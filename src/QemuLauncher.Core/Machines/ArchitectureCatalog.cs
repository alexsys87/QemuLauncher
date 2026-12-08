using System.Text.Json;
using System.Text.RegularExpressions;

namespace QemuLauncher.Core.Machines;

/// <summary>
/// Built-in architecture profiles plus the user's own ones (architectures.json). A user profile with
/// the Id of a built-in one replaces it (<see cref="Reset"/> brings the built-in back); a deleted built-in
/// profile is remembered as hidden until a profile with its Id is saved again.
/// </summary>
public sealed partial class ArchitectureCatalog
{
    private readonly string? _file;
    private readonly List<ArchitectureProfile> _custom;
    private readonly HashSet<string> _hidden = new(StringComparer.OrdinalIgnoreCase);

    public ArchitectureCatalog(string? customFile)
    {
        _file = customFile;
        _custom = Load(customFile, _hidden);
    }

    /// <summary>Raised after <see cref="Save"/>, <see cref="Remove"/> or <see cref="Reset"/>.</summary>
    public event EventHandler? Changed;

    /// <summary>
    /// The architectures enabled out of the box: x86-64, AArch64, 32-bit ARM (virt) and the 32-bit ARM Zynq-7000,
    /// on upstream QEMU and on AMD/Xilinx's QEMU.
    /// </summary>
    public static IReadOnlyList<ArchitectureProfile> BuiltIn { get; } =
    [
        new()
        {
            Id = "x86_64",
            DisplayName = "x86-64 (PC)",
            Executable = "qemu-system-x86_64",
            DefaultMachine = "q35",
            Machines = ["q35", "pc"],
            DefaultCpu = string.Empty,
            Cpus = ["max", "qemu64", "Haswell", "Skylake-Client", "EPYC"],
            // WHPX = Windows Hypervisor Platform (Windows feature); QEMU falls back to TCG when it is off.
            Accelerators = ["whpx", "tcg"],
            DefaultMemoryMb = 4096,
            DefaultCores = 2,
            DiskBus = StorageBus.Ide,
            CdromBus = StorageBus.Ide,
            NetworkDevice = "e1000",
            VideoDevice = "VGA",
            UsbController = "qemu-xhci",
            UsbInputDevices = [],
            UefiCode = "edk2-x86_64-code.fd",
            UefiVars = "edk2-i386-vars.fd",
            UefiRequired = false,
            IsBuiltIn = true,
        },
        new()
        {
            Id = "aarch64",
            DisplayName = "ARM 64-bit (AArch64)",
            Executable = "qemu-system-aarch64",
            DefaultMachine = "virt",
            Machines = ["virt", "sbsa-ref", "raspi3b", "raspi4b"],
            DefaultCpu = "max",
            Cpus = ["max", "cortex-a72", "cortex-a57", "cortex-a53", "cortex-a76", "neoverse-n1"],
            Accelerators = ["tcg"],
            DefaultMemoryMb = 2048,
            DefaultCores = 2,
            DiskBus = StorageBus.Virtio,
            CdromBus = StorageBus.Scsi,
            NetworkDevice = "virtio-net-pci",
            VideoDevice = "virtio-gpu-pci",
            UsbController = "qemu-xhci",
            UsbInputDevices = ["usb-kbd"],
            UefiCode = "edk2-aarch64-code.fd",
            UefiVars = "edk2-arm-vars.fd",
            UefiRequired = true,
            IsBuiltIn = true,
        },
        new()
        {
            Id = "arm",
            DisplayName = "ARM 32-bit (ARMv7)",
            Executable = "qemu-system-arm",
            DefaultMachine = "virt",
            Machines = ["virt", "vexpress-a15", "vexpress-a9", "raspi2b", "versatilepb"],
            DefaultCpu = "cortex-a15",
            Cpus = ["cortex-a15", "cortex-a7", "cortex-a9", "max"],
            Accelerators = ["tcg"],
            DefaultMemoryMb = 1024,
            DefaultCores = 2,
            DiskBus = StorageBus.Virtio,
            CdromBus = StorageBus.Scsi,
            NetworkDevice = "virtio-net-pci",
            VideoDevice = "virtio-gpu-pci",
            UsbController = "qemu-xhci",
            UsbInputDevices = ["usb-kbd"],
            UefiCode = "edk2-arm-code.fd",
            UefiVars = "edk2-arm-vars.fd",
            UefiRequired = true,
            IsBuiltIn = true,
        },
        new()
        {
            // Xilinx Zynq-7000 (Zynq 7010/7020: dual Cortex-A9, hard-float ABI = "armhf"). The board has no PCI:
            // the SD card is the disk, the built-in Cadence GEM is the NIC, the console is the UART.
            Id = ZynqId,
            DisplayName = "ARM 32-bit armhf (Zynq-7010)",
            Executable = "qemu-system-arm",
            DefaultMachine = "xilinx-zynq-a9",
            Machines = ["xilinx-zynq-a9"],
            DefaultCpu = "cortex-a9",
            Cpus = ["cortex-a9"],
            Accelerators = ["tcg"],
            DefaultMemoryMb = 512,
            // One core: with -kernel and -smp 2 QEMU's xilinx-zynq-a9 puts its secondary-CPU stub over the
            // boot stub at address 0 and refuses to start ("Some ROM regions are overlapping").
            DefaultCores = 1,
            DiskBus = StorageBus.Sd,
            CdromBus = StorageBus.Sd,
            NetworkDevice = string.Empty,
            VideoDevice = "none",
            UsbController = string.Empty,
            UsbInputDevices = [],
            UefiRequired = false,
            IsBuiltIn = true,
        },
        new()
        {
            // The same Zynq-7000 board on AMD/Xilinx's QEMU: arm-generic-fdt-7series creates the devices from
            // the board's own device tree (-dtb), so the CPU count, the Ethernet PHY address, I2C and the PL IP
            // cores QEMU models come from it. Only qemu-system-aarch64 has this machine; it runs the 32-bit
            // Cortex-A9 all the same. No -cpu: the CPUs are those of the tree. "linux=on" as PetaLinux sets it.
            Id = ZynqXilinxId,
            DisplayName = "ARM 32-bit armhf (Zynq-7010, AMD/Xilinx QEMU)",
            Executable = "qemu-system-aarch64",
            Build = QemuBuild.Xilinx,
            DefaultMachine = "arm-generic-fdt-7series,linux=on",
            Machines = ["arm-generic-fdt-7series,linux=on", "xilinx-zynq-a9"],
            DefaultCpu = string.Empty,
            Cpus = [],
            Accelerators = ["tcg"],
            DefaultMemoryMb = 512,
            // Both cores: the secondary-CPU stub is in OCM (0xfffffff0), not over the boot stub at 0.
            DefaultCores = 2,
            DiskBus = StorageBus.Sd,
            CdromBus = StorageBus.Sd,
            NetworkDevice = string.Empty,
            VideoDevice = "none",
            UsbController = string.Empty,
            UsbInputDevices = [],
            UefiRequired = false,
            IsBuiltIn = true,
        },
    ];

    /// <summary>Id of the built-in Zynq-7000 profile for upstream QEMU (xilinx-zynq-a9 in qemu-system-arm).</summary>
    public const string ZynqId = "armhf-zynq";

    /// <summary>Id of the built-in Zynq-7000 profile for AMD/Xilinx's QEMU (arm-generic-fdt-7series).</summary>
    public const string ZynqXilinxId = "armhf-zynq-xilinx";

    /// <summary>Starting points offered when the user adds another architecture.</summary>
    public static IReadOnlyList<ArchitectureProfile> Templates { get; } =
    [
        new()
        {
            Id = "riscv64",
            DisplayName = "RISC-V 64-bit",
            Executable = "qemu-system-riscv64",
            DefaultMachine = "virt",
            Machines = ["virt", "sifive_u"],
            Cpus = ["rv64", "max"],
            Accelerators = ["tcg"],
            DefaultMemoryMb = 2048,
            DiskBus = StorageBus.Virtio,
            CdromBus = StorageBus.Scsi,
            NetworkDevice = "virtio-net-pci",
            VideoDevice = "virtio-gpu-pci",
            UsbInputDevices = ["usb-kbd"],
            UefiCode = "edk2-riscv-code.fd",
            UefiVars = "edk2-riscv-vars.fd",
            UefiRequired = true,
        },
        new()
        {
            Id = "ppc64",
            DisplayName = "PowerPC 64-bit",
            Executable = "qemu-system-ppc64",
            DefaultMachine = "pseries",
            Machines = ["pseries", "powernv"],
            Cpus = ["power9", "power10", "power8"],
            Accelerators = ["tcg"],
            DefaultMemoryMb = 2048,
            DiskBus = StorageBus.Scsi,
            CdromBus = StorageBus.Scsi,
            NetworkDevice = "virtio-net-pci",
            VideoDevice = "VGA",
            UsbInputDevices = ["usb-kbd"],
        },
        new()
        {
            Id = "loongarch64",
            DisplayName = "LoongArch 64-bit",
            Executable = "qemu-system-loongarch64",
            DefaultMachine = "virt",
            Machines = ["virt"],
            DefaultCpu = "la464",
            Cpus = ["la464", "max"],
            Accelerators = ["tcg"],
            DefaultMemoryMb = 2048,
            DiskBus = StorageBus.Virtio,
            CdromBus = StorageBus.Scsi,
            NetworkDevice = "virtio-net-pci",
            VideoDevice = "virtio-gpu-pci",
            UsbInputDevices = ["usb-kbd"],
        },
    ];

    /// <summary>All profiles: built-in ones (or their user overrides) first, then the user's own.</summary>
    public IReadOnlyList<ArchitectureProfile> All
    {
        get
        {
            var result = new List<ArchitectureProfile>();
            foreach (var builtIn in BuiltIn)
            {
                if (_custom.FirstOrDefault(c => SameId(c.Id, builtIn.Id)) is { } custom)
                {
                    result.Add(custom);
                }
                else if (!_hidden.Contains(builtIn.Id))
                {
                    result.Add(builtIn);
                }
            }

            result.AddRange(_custom.Where(c => !BuiltIn.Any(b => SameId(b.Id, c.Id))));
            return result;
        }
    }

    public ArchitectureProfile? Find(string? id) => id is null ? null : All.FirstOrDefault(p => SameId(p.Id, id));

    /// <summary>A user profile replaces a built-in one of the same Id.</summary>
    public static bool IsOverride(ArchitectureProfile profile) =>
        !profile.IsBuiltIn && BuiltIn.Any(b => SameId(b.Id, profile.Id));

    /// <summary>Id rules: starts with a letter; letters, digits, '_', '-' (it becomes part of file paths).</summary>
    public static bool IsValidId(string? id) => id is not null && IdPattern().IsMatch(id);

    /// <summary>Adds or replaces the user's profile with this Id.</summary>
    public void Save(ArchitectureProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (!IsValidId(profile.Id))
        {
            throw new ArgumentException($"\"{profile.Id}\" is not a valid architecture id.", nameof(profile));
        }

        var copy = profile.Clone();
        copy.IsBuiltIn = false;
        _custom.RemoveAll(c => SameId(c.Id, copy.Id));
        _hidden.Remove(copy.Id);
        if (BuiltIn.FirstOrDefault(b => SameId(b.Id, copy.Id)) is not { } builtIn || !SameSettings(builtIn, copy))
        {
            // A deleted built-in architecture added back unchanged is the built-in one again, not an override.
            _custom.Add(copy);
        }

        Persist();
    }

    /// <summary>
    /// Deletes the architecture: the user's profile, and for a built-in one also the built-in profile
    /// (remembered as hidden). Returns false if there is no such architecture.
    /// </summary>
    public bool Remove(string id)
    {
        bool removed = _custom.RemoveAll(c => SameId(c.Id, id)) > 0;
        if (BuiltIn.Any(b => SameId(b.Id, id)) && _hidden.Add(BuiltIn.First(b => SameId(b.Id, id)).Id))
        {
            removed = true;
        }

        if (removed)
        {
            Persist();
        }

        return removed;
    }

    /// <summary>Drops the user's changes to a built-in architecture: the built-in profile comes back.</summary>
    public bool Reset(string id)
    {
        if (!BuiltIn.Any(b => SameId(b.Id, id)) || _custom.RemoveAll(c => SameId(c.Id, id)) == 0)
        {
            return false;
        }

        Persist();
        return true;
    }

    /// <summary>Built-in architectures the user deleted (they can be added again from their template).</summary>
    public IReadOnlyCollection<string> HiddenBuiltIn => _hidden;

    private void Persist()
    {
        if (_file is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_file))!);
            var temp = _file + ".tmp";
            // A plain list as before when no built-in architecture is deleted, so older versions still read it.
            var json = _hidden.Count == 0
                ? JsonSerializer.Serialize(_custom, QemuJson.Options)
                : JsonSerializer.Serialize(new CatalogFile { Profiles = _custom, HiddenBuiltIn = [.. _hidden.Order(StringComparer.OrdinalIgnoreCase)] }, QemuJson.Options);
            File.WriteAllText(temp, json);
            File.Move(temp, _file, overwrite: true);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static List<ArchitectureProfile> Load(string? file, HashSet<string> hidden)
    {
        if (file is null || !File.Exists(file))
        {
            return [];
        }

        try
        {
            var text = File.ReadAllText(file);
            List<ArchitectureProfile> list;
            if (text.TrimStart().StartsWith('['))
            {
                list = JsonSerializer.Deserialize<List<ArchitectureProfile>>(text, QemuJson.Options) ?? [];
            }
            else
            {
                var content = JsonSerializer.Deserialize<CatalogFile>(text, QemuJson.Options);
                list = content?.Profiles ?? [];
                hidden.UnionWith((content?.HiddenBuiltIn ?? []).Where(id => BuiltIn.Any(b => SameId(b.Id, id))));
            }

            return list.Where(p => IsValidId(p.Id) && !string.IsNullOrWhiteSpace(p.Executable)).ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>architectures.json when built-in architectures were deleted.</summary>
    private sealed class CatalogFile
    {
        public List<ArchitectureProfile> Profiles { get; set; } = [];

        public List<string> HiddenBuiltIn { get; set; } = [];
    }

    private static bool SameSettings(ArchitectureProfile a, ArchitectureProfile b) =>
        JsonSerializer.Serialize(a, QemuJson.Options) == JsonSerializer.Serialize(b, QemuJson.Options);

    private static bool SameId(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_-]{0,39}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();
}
