using System.Text.Json;
using System.Text.Json.Serialization;

namespace QemuLauncher.Core.Machines;

public enum FirmwareMode
{
    /// <summary>The machine's own firmware (SeaBIOS on PC); UEFI where the profile requires it.</summary>
    Default,

    /// <summary>UEFI (EDK2) from QEMU's data folder with a per-VM variable store.</summary>
    Uefi,

    /// <summary>A firmware file chosen by the user, passed with -bios.</summary>
    Custom,
}

public enum NetworkMode
{
    /// <summary>User-mode network (SLIRP): internet access through the host, port forwarding.</summary>
    User,

    None,
}

public enum DisplayMode
{
    Gtk,
    Sdl,

    /// <summary>No window (headless; use port forwarding or a serial console).</summary>
    None,
}

/// <summary>Where the guest's serial console goes.</summary>
public enum SerialConsoleMode
{
    /// <summary>QEMU's own handling: the first serial port in the QEMU window (or -serial in extra arguments).</summary>
    QemuWindow,

    /// <summary>
    /// The program's console window: QEMU serves the serial port on a local TCP port and waits until the
    /// program has connected, so no boot message is lost.
    /// </summary>
    Builtin,
}

public enum DiskFormat
{
    Qcow2,
    Raw,
    Vhdx,
    Vmdk,
    Vdi,
}

public sealed class VmDisk
{
    public string Path { get; set; } = string.Empty;

    public DiskFormat Format { get; set; } = DiskFormat.Qcow2;

    /// <summary>null: the architecture's default bus.</summary>
    public StorageBus? Bus { get; set; }

    public VmDisk Clone() => (VmDisk)MemberwiseClone();
}

/// <summary>A file QEMU copies into the guest's memory at <see cref="Address"/> (-device loader).</summary>
public sealed class VmMemoryFile
{
    public string Path { get; set; } = string.Empty;

    public uint Address { get; set; }
}

public sealed class PortForward
{
    public string Protocol { get; set; } = "tcp";

    public int HostPort { get; set; }

    public int GuestPort { get; set; }

    public override string ToString() => $"{Protocol}:{HostPort}:{GuestPort}";

    /// <summary>
    /// Parses a list such as "tcp:2222:22, udp:5353:53; 8080:80" (protocol optional, tcp by default).
    /// Returns false with the first wrong item in <paramref name="error"/>.
    /// </summary>
    public static bool TryParseList(string? text, out List<PortForward> result, out string? error)
    {
        result = [];
        error = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        foreach (var raw in text.Split([',', ';', '\n', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = raw.Split(':');
            var protocol = "tcp";
            if (parts.Length == 3)
            {
                protocol = parts[0].ToLowerInvariant();
                parts = parts[1..];
            }

            if (parts.Length != 2
                || protocol is not ("tcp" or "udp")
                || !int.TryParse(parts[0], out var host) || host is < 1 or > 65535
                || !int.TryParse(parts[1], out var guest) || guest is < 1 or > 65535)
            {
                error = raw;
                result = [];
                return false;
            }

            result.Add(new PortForward { Protocol = protocol, HostPort = host, GuestPort = guest });
        }

        return true;
    }
}

/// <summary>One virtual machine as stored in &lt;VM folder&gt;\vm.json.</summary>
public sealed class VmConfig
{
    public const int CurrentFormat = 1;

    public int Format { get; set; } = CurrentFormat;

    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = string.Empty;

    public string ArchitectureId { get; set; } = "x86_64";

    public string Machine { get; set; } = string.Empty;

    /// <summary>Empty: QEMU's default CPU for the machine.</summary>
    public string Cpu { get; set; } = string.Empty;

    /// <summary>"auto" (the profile's preference list), or one accelerator such as "tcg" or "whpx".</summary>
    public string Accelerator { get; set; } = "auto";

    public int MemoryMb { get; set; } = 2048;

    public int Cores { get; set; } = 2;

    public FirmwareMode Firmware { get; set; } = FirmwareMode.Default;

    public string? FirmwarePath { get; set; }

    public List<VmDisk> Disks { get; set; } = [];

    public string? CdromPath { get; set; }

    public bool BootFromCdrom { get; set; }

    /// <summary>Direct kernel boot (common for ARM boards): -kernel, -initrd, -append, -dtb.</summary>
    public string? KernelPath { get; set; }

    public string? InitrdPath { get; set; }

    public string? KernelArguments { get; set; }

    public string? DtbPath { get; set; }

    /// <summary>
    /// Boot through a bootloader put straight into memory instead of -kernel: U-Boot from BOOT.BIN on a
    /// Zynq-7000, which then loads the kernel itself as on the board. <see cref="DtbPath"/> stays the
    /// hardware description of arm-generic-fdt-7series; the kernel fields are kept but not used.
    /// </summary>
    public bool BootFromBootloader { get; set; }

    /// <summary>Raw image of the bootloader (u-boot.bin), loaded at <see cref="BootloaderAddress"/>.</summary>
    public string? BootloaderPath { get; set; }

    public uint BootloaderAddress { get; set; }

    /// <summary>Where the first CPU starts (U-Boot's text base).</summary>
    public uint BootloaderEntry { get; set; }

    /// <summary>
    /// More files put into memory before the bootloader starts, as the FSBL does with the other partitions
    /// of BOOT.BIN (system.dtb at 0x100000, where U-Boot looks for its device tree first).
    /// </summary>
    public List<VmMemoryFile> BootloaderFiles { get; set; } = [];

    public NetworkMode Network { get; set; } = NetworkMode.User;

    /// <summary>null: the architecture's default network card.</summary>
    public string? NetworkDevice { get; set; }

    public List<PortForward> PortForwards { get; set; } = [];

    public DisplayMode Display { get; set; } = DisplayMode.Gtk;

    public SerialConsoleMode SerialConsole { get; set; } = SerialConsoleMode.QemuWindow;

    /// <summary>Which serial port (UART) is the console: 0 = the first -serial, 1 = the second (Zynq UART1)…</summary>
    public int ConsoleSerialPort { get; set; }

    /// <summary>
    /// Built-in console: also share it over Telnet on 127.0.0.1 at this port (for SmarTTY, PuTTY or
    /// telnet); 0 = no Telnet.
    /// </summary>
    public int ConsoleTelnetPort { get; set; }

    /// <summary>Built-in console: open the console window when the VM starts (off when a terminal is used).</summary>
    public bool OpenConsoleWindow { get; set; } = true;

    /// <summary>null: the architecture's default video device.</summary>
    public string? VideoDevice { get; set; }

    /// <summary>Absolute pointer (usb-tablet) for a mouse that follows the host cursor.</summary>
    public bool UsbTablet { get; set; } = true;

    /// <summary>Guest clock in local time (Windows guests expect it).</summary>
    public bool RtcLocalTime { get; set; }

    /// <summary>Free-form arguments appended at the end, split like a command line.</summary>
    public string ExtraArguments { get; set; } = string.Empty;

    public string Notes { get; set; } = string.Empty;

    public DateTimeOffset Created { get; set; } = DateTimeOffset.Now;

    public DateTimeOffset? LastStarted { get; set; }

    /// <summary>A VM with the defaults of <paramref name="profile"/>.</summary>
    public static VmConfig CreateFor(ArchitectureProfile profile, string name) => new()
    {
        Name = name,
        ArchitectureId = profile.Id,
        Machine = profile.DefaultMachine,
        Cpu = profile.DefaultCpu,
        MemoryMb = profile.DefaultMemoryMb,
        Cores = profile.DefaultCores,
    };

    public VmConfig Clone()
    {
        var json = JsonSerializer.Serialize(this, QemuJson.Options);
        return JsonSerializer.Deserialize<VmConfig>(json, QemuJson.Options)!;
    }
}

/// <summary>JSON settings shared by every file the program writes (enums as strings, indented).</summary>
public static class QemuJson
{
    public static JsonSerializerOptions Options { get; } = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}
