using System.Globalization;
using System.Text;
using QemuLauncher.Core.Machines;

namespace QemuLauncher.Core.Qemu;

public enum ProblemKind
{
    /// <summary>The architecture's qemu-system-*.exe is not in the QEMU folder. Detail: file name.</summary>
    ExecutableMissing,

    /// <summary>UEFI image not found in QEMU's data folder. Detail: file name.</summary>
    FirmwareMissing,

    /// <summary>The architecture has no UEFI image configured.</summary>
    FirmwareNotConfigured,

    /// <summary>A file of the VM (disk, ISO, kernel…) does not exist. Detail: path.</summary>
    FileMissing,

    /// <summary>Extra arguments have an unbalanced quote. Detail: the text.</summary>
    BadExtraArguments,

    /// <summary>Nothing to boot from: no disk, CD-ROM or kernel (a warning only).</summary>
    NoBootDevice,

    /// <summary>
    /// xilinx-zynq-a9 cannot boot a kernel directly on more than one core (QEMU stops with "Some ROM regions
    /// are overlapping"), and it cannot start the second core for a kernel loaded by U-Boot (its SLCR does not
    /// reset CPUs), so the command uses one core (a warning only). Detail: the configured core count.
    /// </summary>
    ZynqSingleCore,

    /// <summary>
    /// The built-in console is chosen but the extra arguments already define serial ports and none of them is
    /// "vc", so the console has nowhere to go (a warning only).
    /// </summary>
    ConsoleSerialTaken,
}

public sealed record BuildProblem(ProblemKind Kind, string? Detail, bool IsError);

/// <summary>A ready qemu-system command line and what has to exist before it starts.</summary>
public sealed record QemuCommand(
    string Executable,
    IReadOnlyList<string> Arguments,
    IReadOnlyList<BuildProblem> Problems,
    string? UefiVarsTemplate,
    string? UefiVarsPath)
{
    public bool CanStart => !Problems.Any(p => p.IsError);

    /// <summary>The command as one line for cmd.exe/PowerShell (Windows quoting rules).</summary>
    public string ToCommandLine() =>
        string.Join(' ', new[] { Executable }.Concat(Arguments).Select(CommandLine.Quote));
}

/// <summary>Turns a <see cref="VmConfig"/> and its <see cref="ArchitectureProfile"/> into QEMU arguments.</summary>
public static class QemuCommandBuilder
{
    public const string UefiVarsFileName = "efivars.fd";

    /// <summary>
    /// Builds the command. With <paramref name="qemu"/> null (no QEMU yet: preview) files are not checked and
    /// data files are left as bare names. <paramref name="consolePort"/> is the local TCP port of the built-in
    /// console (<see cref="SerialConsoleMode.Builtin"/>); without it the preview shows "PORT".
    /// </summary>
    public static QemuCommand Build(VmConfig vm, ArchitectureProfile profile, QemuInstallation? qemu, string vmFolder, int? qmpPort = null, int? consolePort = null)
    {
        ArgumentNullException.ThrowIfNull(vm);
        ArgumentNullException.ThrowIfNull(profile);

        var args = new List<string>();
        var problems = new List<BuildProblem>();
        bool check = qemu is not null;

        void Add(params string[] items) => args.AddRange(items);
        void Require(string? path)
        {
            if (check && !string.IsNullOrWhiteSpace(path) && !File.Exists(path))
            {
                problems.Add(new BuildProblem(ProblemKind.FileMissing, path, true));
            }
        }

        var executable = qemu?.ExecutablePath(profile) ?? profile.ExecutableFileName;
        if (qemu is not null && !qemu.Supports(profile))
        {
            problems.Add(new BuildProblem(ProblemKind.ExecutableMissing, profile.ExecutableFileName, true));
        }

        Add("-name", Opt(string.IsNullOrWhiteSpace(vm.Name) ? "QEMU" : vm.Name));
        var machine = Fallback(vm.Machine, profile.DefaultMachine);
        var machineName = machine.Split(',')[0].Trim();
        bool bootloader = vm.BootFromBootloader && !string.IsNullOrWhiteSpace(vm.BootloaderPath);
        bool zynq = machineName is ZynqMachine or ZynqGenericFdtMachine;
        // AMD/Xilinx's QEMU sets the boot mode pins with -boot mode=; upstream with the machine property.
        bool xilinxQemu = profile.Build == QemuBuild.Xilinx || qemu?.IsXilinx == true;
        if (bootloader && machineName == ZynqMachine && !xilinxQemu
            && !machine.Contains("boot-mode", StringComparison.OrdinalIgnoreCase))
        {
            // U-Boot reads the boot mode pins to choose where to boot from: SD card, as the image came from.
            machine += ",boot-mode=sd";
        }

        Add("-machine", machine);

        foreach (var accel in Accelerators(vm, profile))
        {
            // WHPX needs the irqchip emulated by QEMU, otherwise many guests hang at boot.
            Add("-accel", accel == "whpx" ? "whpx,kernel-irqchip=off" : accel);
        }

        var cpu = vm.Cpu.Trim();
        if (cpu.Length > 0)
        {
            Add("-cpu", cpu);
        }

        bool kernelBoot = !bootloader && !string.IsNullOrWhiteSpace(vm.KernelPath);
        var cores = Math.Max(1, vm.Cores);
        if (cores > 1 && (kernelBoot || bootloader) && machineName == ZynqMachine)
        {
            // QEMU never sets the secondary-CPU boot address for this board, so its SMP stub lands on the
            // kernel boot stub at address 0 and QEMU refuses to start. After U-Boot, Linux starts the second
            // core by resetting it through the SLCR, which this board's SLCR does not do.
            problems.Add(new BuildProblem(ProblemKind.ZynqSingleCore, cores.ToString(CultureInfo.InvariantCulture), false));
            cores = 1;
        }

        Add("-smp", cores.ToString(CultureInfo.InvariantCulture));
        Add("-m", Math.Max(16, vm.MemoryMb).ToString(CultureInfo.InvariantCulture) + "M");

        // Firmware.
        var firmware = vm.Firmware == FirmwareMode.Default && profile.UefiRequired && !kernelBoot && !bootloader ? FirmwareMode.Uefi : vm.Firmware;
        string? varsTemplate = null;
        string? varsPath = null;
        if (firmware == FirmwareMode.Uefi)
        {
            if (string.IsNullOrWhiteSpace(profile.UefiCode))
            {
                problems.Add(new BuildProblem(ProblemKind.FirmwareNotConfigured, profile.Id, true));
            }
            else
            {
                var code = qemu is null ? profile.UefiCode : qemu.FindDataFile(profile.UefiCode);
                if (code is null)
                {
                    problems.Add(new BuildProblem(ProblemKind.FirmwareMissing, profile.UefiCode, true));
                    code = profile.UefiCode;
                }

                Add("-drive", $"if=pflash,format=raw,unit=0,readonly=on,file={Opt(code)}");
                if (!string.IsNullOrWhiteSpace(profile.UefiVars))
                {
                    varsTemplate = qemu is null ? profile.UefiVars : qemu.FindDataFile(profile.UefiVars);
                    if (varsTemplate is null)
                    {
                        problems.Add(new BuildProblem(ProblemKind.FirmwareMissing, profile.UefiVars, true));
                    }

                    varsPath = Path.Combine(vmFolder, UefiVarsFileName);
                    Add("-drive", $"if=pflash,format=raw,unit=1,file={Opt(varsPath)}");
                }
            }
        }
        else if (firmware == FirmwareMode.Custom && !string.IsNullOrWhiteSpace(vm.FirmwarePath))
        {
            Require(vm.FirmwarePath);
            Add("-bios", vm.FirmwarePath);
        }

        if (kernelBoot)
        {
            Require(vm.KernelPath);
            Add("-kernel", vm.KernelPath!);
            if (!string.IsNullOrWhiteSpace(vm.InitrdPath))
            {
                Require(vm.InitrdPath);
                Add("-initrd", vm.InitrdPath);
            }

            if (!string.IsNullOrWhiteSpace(vm.KernelArguments))
            {
                Add("-append", vm.KernelArguments.Trim());
            }

            if (!string.IsNullOrWhiteSpace(vm.DtbPath))
            {
                Require(vm.DtbPath);
                Add("-dtb", vm.DtbPath);
            }
        }
        else if (bootloader)
        {
            AddBootloader(vm, xilinxQemu, machineName, cores, Add, Require);
        }

        // Controllers needed by the devices below.
        var disks = vm.Disks.Where(d => !string.IsNullOrWhiteSpace(d.Path)).ToList();
        bool hasCdrom = !string.IsNullOrWhiteSpace(vm.CdromPath);
        var cdBus = profile.CdromBus is StorageBus.Virtio or StorageBus.Nvme ? StorageBus.Scsi : profile.CdromBus;
        var diskBuses = disks.Select(d => d.Bus ?? profile.DiskBus).ToList();
        bool hasUsbController = !string.IsNullOrWhiteSpace(profile.UsbController);
        var usbInput = profile.UsbInputDevices.Where(d => !string.IsNullOrWhiteSpace(d)).ToList();
        if (vm.UsbTablet && !usbInput.Contains("usb-tablet", StringComparer.OrdinalIgnoreCase))
        {
            usbInput.Add("usb-tablet");
        }

        bool needUsb = hasUsbController && (usbInput.Count > 0 || diskBuses.Contains(StorageBus.Usb) || (hasCdrom && cdBus == StorageBus.Usb));
        bool needScsi = diskBuses.Contains(StorageBus.Scsi) || (hasCdrom && cdBus == StorageBus.Scsi);
        if (needUsb)
        {
            Add("-device", $"{profile.UsbController.Trim()},id=xhci");
        }

        if (needScsi)
        {
            Add("-device", "virtio-scsi-pci,id=scsi0");
        }

        // Boot order: the CD-ROM first when asked, then the disks in their order.
        int bootIndex = 0;
        string Boot() => kernelBoot || bootloader ? string.Empty : $",bootindex={bootIndex++}";
        string cdromBoot = string.Empty;
        if (hasCdrom && vm.BootFromCdrom)
        {
            cdromBoot = Boot();
        }

        for (int i = 0; i < disks.Count; i++)
        {
            var disk = disks[i];
            Require(disk.Path);
            var id = $"disk{i}";
            if (diskBuses[i] == StorageBus.Sd)
            {
                Add("-drive", $"if=sd,id={id},format={FormatName(disk.Format)},file={Opt(disk.Path)}");
                continue;
            }

            Add("-drive", $"if=none,id={id},format={FormatName(disk.Format)},file={Opt(disk.Path)}");
            Add("-device", DiskDevice(diskBuses[i], id, needUsb) + Boot());
        }

        if (hasCdrom)
        {
            Require(vm.CdromPath);
            if (!vm.BootFromCdrom)
            {
                cdromBoot = Boot();
            }

            if (cdBus == StorageBus.Sd)
            {
                // No optical drive on such boards: the image is attached as a read-only SD card.
                Add("-drive", $"if=sd,id=cd0,format=raw,readonly=on,file={Opt(vm.CdromPath!)}");
            }
            else
            {
                Add("-drive", $"if=none,id=cd0,media=cdrom,readonly=on,file={Opt(vm.CdromPath!)}");
                Add("-device", cdBus switch
                {
                    StorageBus.Ide => "ide-cd,drive=cd0",
                    StorageBus.Usb when needUsb => "usb-storage,drive=cd0,bus=xhci.0,removable=on",
                    _ => "scsi-cd,drive=cd0,bus=scsi0.0",
                } + cdromBoot);
            }
        }

        if (disks.Count == 0 && !hasCdrom && !kernelBoot && !bootloader)
        {
            problems.Add(new BuildProblem(ProblemKind.NoBootDevice, null, false));
        }

        // Network.
        if (vm.Network == NetworkMode.None)
        {
            Add("-nic", "none");
        }
        else
        {
            var netdev = new StringBuilder("user,id=net0");
            foreach (var forward in vm.PortForwards)
            {
                netdev.Append(CultureInfo.InvariantCulture, $",hostfwd={forward.Protocol}::{forward.HostPort}-:{forward.GuestPort}");
            }

            var nic = Fallback(vm.NetworkDevice, profile.NetworkDevice);
            if (nic.Length == 0)
            {
                // The board's own NIC (e.g. Zynq's Cadence GEM).
                Add("-nic", netdev.ToString().Replace(",id=net0", string.Empty, StringComparison.Ordinal));
            }
            else
            {
                Add("-netdev", netdev.ToString());
                Add("-device", $"{nic},netdev=net0");
            }
        }

        // Display and video.
        Add("-display", vm.Display switch
        {
            DisplayMode.Sdl => "sdl",
            DisplayMode.None => "none",
            _ => "gtk",
        });
        var video = Fallback(vm.VideoDevice, profile.VideoDevice);
        Add("-vga", "none");
        if (!string.Equals(video, "none", StringComparison.OrdinalIgnoreCase) && video.Length > 0)
        {
            Add("-device", video);
        }

        if (needUsb)
        {
            foreach (var device in usbInput)
            {
                Add("-device", $"{device},bus=xhci.0");
            }
        }

        if (vm.RtcLocalTime)
        {
            Add("-rtc", "base=localtime");
        }

        if (qmpPort is { } port)
        {
            Add("-qmp", $"tcp:127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)},server=on,wait=off");
        }

        var extras = new List<string>();
        foreach (var extra in new[] { profile.ExtraArguments, vm.ExtraArguments })
        {
            if (CommandLine.Split(extra) is { } parts)
            {
                extras.AddRange(parts);
            }
            else
            {
                problems.Add(new BuildProblem(ProblemKind.BadExtraArguments, extra, true));
            }
        }

        if (vm.SerialConsole == SerialConsoleMode.Builtin)
        {
            AddConsole(vm, consolePort, args, extras, problems);
        }

        args.AddRange(extras);

        return new QemuCommand(executable, args, problems, varsTemplate, varsPath);
    }

    /// <summary>The -serial value of the built-in console: QEMU listens on the port and waits for the program.</summary>
    public static string ConsoleSerialTarget(int? port) =>
        $"tcp:127.0.0.1:{port?.ToString(CultureInfo.InvariantCulture) ?? "PORT"},server=on,wait=on,nodelay=on";

    /// <summary>
    /// Puts the console on serial port N: "-serial null" for the ports before it. When the extra arguments
    /// already have -serial options (older VMs: "-serial null -serial vc"), their "vc" port becomes the console.
    /// </summary>
    private static void AddConsole(VmConfig vm, int? port, List<string> args, List<string> extras, List<BuildProblem> problems)
    {
        var target = ConsoleSerialTarget(port);
        var serials = Enumerable.Range(0, Math.Max(0, extras.Count - 1)).Where(i => extras[i] is "-serial" or "--serial").ToList();
        if (serials.Count > 0)
        {
            var vc = serials.FirstOrDefault(i => extras[i + 1] == "vc" || extras[i + 1].StartsWith("vc:", StringComparison.Ordinal), -1);
            if (vc < 0)
            {
                problems.Add(new BuildProblem(ProblemKind.ConsoleSerialTaken, null, false));
                return;
            }

            extras[vc + 1] = target;
            return;
        }

        for (int i = 0; i < Math.Clamp(vm.ConsoleSerialPort, 0, 3); i++)
        {
            args.AddRange(["-serial", "null"]);
        }

        args.AddRange(["-serial", target]);
    }

    /// <summary>"auto" expands to the profile's list; QEMU tries them in order.</summary>
    public static IReadOnlyList<string> Accelerators(VmConfig vm, ArchitectureProfile profile)
    {
        var accel = vm.Accelerator.Trim().ToLowerInvariant();
        if (accel.Length > 0 && accel != "auto")
        {
            return [accel];
        }

        var list = profile.Accelerators.Select(a => a.Trim().ToLowerInvariant()).Where(a => a.Length > 0).Distinct().ToList();
        return list.Count > 0 ? list : ["tcg"];
    }

    /// <summary>Doubles commas: QEMU's option syntax uses ",," for a literal comma in a value.</summary>
    public static string Opt(string value) => value.Replace(",", ",,", StringComparison.Ordinal);

    /// <summary>QEMU's (and AMD/Xilinx's) Zynq-7000 board with a fixed set of devices.</summary>
    public const string ZynqMachine = "xilinx-zynq-a9";

    /// <summary>AMD/Xilinx's Zynq-7000 built from the device tree (qemu-system-aarch64 of their fork).</summary>
    public const string ZynqGenericFdtMachine = "arm-generic-fdt-7series";

    /// <summary>Where the Zynq BootROM parks the second core; QEMU's own SMP stub for this board is there too.</summary>
    public const uint ZynqSecondaryParkAddress = 0xFFFFFFF0;

    /// <summary>
    /// SLCR writes the FSBL would have made before starting U-Boot (as AMD/Xilinx's PetaLinux does for QEMU):
    /// unlock the SLCR, GEM0 clock, peripheral clocks, IO PLL at 1000 MHz, all OCM at the top of memory.
    /// </summary>
    internal static readonly (uint Address, uint Value)[] ZynqFsblRegisterWrites =
    [
        (0xF8000008, 0xDF0D),
        (0xF8000140, 0x00500801),
        (0xF800012C, 0x01ED044D),
        (0xF8000108, 0x0001E008),
        (0xF8000910, 0x0000000F),
    ];

    /// <summary>
    /// The bootloader (U-Boot) loaded with QEMU's generic loader, no -kernel: its image at its load address
    /// and the first CPU started at its entry. On a Zynq-7000 the board is first brought to the state the
    /// BootROM and FSBL leave it in: SD boot mode, the FSBL's SLCR writes and the second core waiting in a
    /// WFI loop, from which Linux takes it by resetting it through the SLCR.
    /// </summary>
    private static void AddBootloader(VmConfig vm, bool xilinxQemu, string machineName, int cores, Action<string[]> add, Action<string?> require)
    {
        if (machineName is ZynqMachine or ZynqGenericFdtMachine)
        {
            if (xilinxQemu)
            {
                // AMD/Xilinx's SLCR takes the boot mode pins from -boot mode= (5: SD card), on both machines.
                add(["-boot", "mode=5"]);
            }

            foreach (var (address, value) in ZynqFsblRegisterWrites)
            {
                add(["-device", $"loader,addr={Hex(address)},data={Hex(value)},data-len=4"]);
            }

            if (cores > 1)
            {
                // wfi; b <wfi> (little-endian words 0xe320f003, 0xeafffffd)
                add(["-device", $"loader,addr={Hex(ZynqSecondaryParkAddress)},data=0xeafffffde320f003,data-len=8"]);
                for (var cpu = 1; cpu < cores; cpu++)
                {
                    add(["-device", $"loader,addr={Hex(ZynqSecondaryParkAddress)},cpu-num={cpu.ToString(CultureInfo.InvariantCulture)}"]);
                }
            }

            // arm-generic-fdt-7series creates the board from the device tree; xilinx-zynq-a9 needs none.
            if (machineName == ZynqGenericFdtMachine && !string.IsNullOrWhiteSpace(vm.DtbPath))
            {
                require(vm.DtbPath);
                add(["-dtb", vm.DtbPath]);
            }
        }

        // What the FSBL would have loaded besides U-Boot (system.dtb...), then U-Boot itself.
        foreach (var file in vm.BootloaderFiles.Where(f => !string.IsNullOrWhiteSpace(f.Path)))
        {
            require(file.Path);
            add(["-device", $"loader,file={Opt(file.Path)},addr={Hex(file.Address)},force-raw=on"]);
        }

        require(vm.BootloaderPath);
        add(["-device", $"loader,file={Opt(vm.BootloaderPath!)},addr={Hex(vm.BootloaderAddress)},force-raw=on"]);
        add(["-device", $"loader,addr={Hex(vm.BootloaderEntry)},cpu-num=0"]);
    }

    private static string Hex(uint value) => "0x" + value.ToString("x", CultureInfo.InvariantCulture);

    public static string FormatName(DiskFormat format) => format.ToString().ToLowerInvariant();

    private static string DiskDevice(StorageBus bus, string id, bool usb) => bus switch
    {
        StorageBus.Ide => $"ide-hd,drive={id}",
        StorageBus.Scsi => $"scsi-hd,drive={id},bus=scsi0.0",
        StorageBus.Nvme => $"nvme,drive={id},serial={id}",
        StorageBus.Usb when usb => $"usb-storage,drive={id},bus=xhci.0",
        _ => $"virtio-blk-pci,drive={id}",
    };

    private static string Fallback(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback.Trim() : value.Trim();
}
