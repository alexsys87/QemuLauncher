namespace QemuLauncher.Core.Machines;

/// <summary>Where a disk or CD-ROM is attached.</summary>
public enum StorageBus
{
    /// <summary>virtio-blk-pci (disks only; a CD-ROM on virtio goes to virtio-scsi).</summary>
    Virtio,

    /// <summary>IDE/AHCI: ide-hd, ide-cd (PC machines only).</summary>
    Ide,

    /// <summary>virtio-scsi-pci controller with scsi-hd, scsi-cd.</summary>
    Scsi,

    /// <summary>NVMe controller (disks only).</summary>
    Nvme,

    /// <summary>usb-storage on the xHCI controller.</summary>
    Usb,

    /// <summary>SD card slot of the board (-drive if=sd): Zynq and other boards without PCI.</summary>
    Sd,
}

/// <summary>Which QEMU runs an architecture.</summary>
public enum QemuBuild
{
    /// <summary>The QEMU the program is set up with (upstream QEMU: qemu.weilnetz.de, MSYS2, portable zip).</summary>
    Standard,

    /// <summary>
    /// AMD/Xilinx's fork of QEMU (github.com/Xilinx/qemu), kept in its own folder next to the standard one.
    /// It has "arm-generic-fdt-7series": a Zynq-7000 built from the board's device tree (both Cortex-A9
    /// cores, the Ethernet PHY at its address from the tree, I2C, CAN, some PL IP cores).
    /// </summary>
    Xilinx,
}

/// <summary>
/// Everything QEMU needs to know about one emulated architecture: which qemu-system-*.exe runs it
/// and sensible defaults for a new virtual machine. Built-in profiles are in <see cref="ArchitectureCatalog"/>;
/// users can add their own (riscv64, ppc64, …) or override a built-in one with the same <see cref="Id"/>.
/// </summary>
public sealed class ArchitectureProfile
{
    /// <summary>Stable key stored in VM files, e.g. "x86_64", "aarch64", "arm".</summary>
    public string Id { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    /// <summary>Executable name without folder; ".exe" is optional (e.g. "qemu-system-aarch64").</summary>
    public string Executable { get; set; } = string.Empty;

    public string DefaultMachine { get; set; } = string.Empty;

    /// <summary>Suggestions for the machine combo box (the user may type any other).</summary>
    public List<string> Machines { get; set; } = [];

    /// <summary>Empty: let QEMU pick the machine's default CPU.</summary>
    public string DefaultCpu { get; set; } = string.Empty;

    public List<string> Cpus { get; set; } = [];

    /// <summary>Accelerators in order of preference; "tcg" (software emulation) always works.</summary>
    public List<string> Accelerators { get; set; } = ["tcg"];

    public int DefaultMemoryMb { get; set; } = 2048;

    public int DefaultCores { get; set; } = 2;

    public StorageBus DiskBus { get; set; } = StorageBus.Virtio;

    public StorageBus CdromBus { get; set; } = StorageBus.Scsi;

    /// <summary>Network card model, e.g. "e1000", "virtio-net-pci". Empty: the board's built-in NIC (-nic user).</summary>
    public string NetworkDevice { get; set; } = "virtio-net-pci";

    /// <summary>Video device added with -device; "none" adds nothing.</summary>
    public string VideoDevice { get; set; } = "virtio-gpu-pci";

    /// <summary>USB host controller ("qemu-xhci"); empty when the machine has no PCI for it.</summary>
    public string UsbController { get; set; } = "qemu-xhci";

    /// <summary>
    /// USB input devices always attached (a "virt" board has no PS/2 keyboard). The tablet is a per-VM
    /// option (<see cref="VmConfig.UsbTablet"/>), so it is not listed here.
    /// </summary>
    public List<string> UsbInputDevices { get; set; } = [];

    /// <summary>UEFI code image in QEMU's data folder (share), used when the VM asks for UEFI.</summary>
    public string? UefiCode { get; set; }

    /// <summary>UEFI variable store template copied next to the VM on first start.</summary>
    public string? UefiVars { get; set; }

    /// <summary>The machine cannot boot from a disk without firmware (true for ARM "virt").</summary>
    public bool UefiRequired { get; set; }

    /// <summary>Which QEMU runs it: the standard one or AMD/Xilinx's fork.</summary>
    public QemuBuild Build { get; set; } = QemuBuild.Standard;

    /// <summary>Appended to every VM of this architecture (before the VM's own extra arguments).</summary>
    public string ExtraArguments { get; set; } = string.Empty;

    /// <summary>Set for profiles that come with the program (not serialized as user data).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsBuiltIn { get; set; }

    public string ExecutableFileName =>
        Executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? Executable : Executable + ".exe";

    public ArchitectureProfile Clone()
    {
        var copy = (ArchitectureProfile)MemberwiseClone();
        copy.Machines = [.. Machines];
        copy.Cpus = [.. Cpus];
        copy.Accelerators = [.. Accelerators];
        copy.UsbInputDevices = [.. UsbInputDevices];
        return copy;
    }

    public override string ToString() => DisplayName;
}
