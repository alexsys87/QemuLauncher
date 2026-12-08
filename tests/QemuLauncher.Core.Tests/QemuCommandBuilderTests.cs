using QemuLauncher.Core.Machines;
using QemuLauncher.Core.Qemu;

namespace QemuLauncher.Core.Tests;

public sealed class QemuCommandBuilderTests
{
    private static ArchitectureProfile Arch(string id) => ArchitectureCatalog.BuiltIn.First(p => p.Id == id);

    /// <summary>Arguments as "a | b | c" so pairs such as "-m | 2048M" are easy to look for.</summary>
    private static string Joined(QemuCommand command) => " | " + string.Join(" | ", command.Arguments) + " | ";

    private static void Has(QemuCommand command, string fragment) =>
        Assert.Contains(" | " + fragment + " | ", Joined(command), StringComparison.Ordinal);

    private static void HasNot(QemuCommand command, string fragment) =>
        Assert.False(Joined(command).Contains(fragment, StringComparison.Ordinal), $"Unexpected \"{fragment}\" in {Joined(command)}");

    [Fact]
    public void X86_defaults_use_whpx_then_tcg_bios_and_ahci()
    {
        var vm = VmConfig.CreateFor(Arch("x86_64"), "Win, 11");
        vm.Disks.Add(new VmDisk { Path = @"C:\VMs\win\disk.qcow2" });
        vm.CdromPath = @"C:\iso\win11.iso";
        vm.BootFromCdrom = true;

        var cmd = QemuCommandBuilder.Build(vm, Arch("x86_64"), null, @"C:\VMs\win", qmpPort: 4444);

        Assert.Equal("qemu-system-x86_64.exe", cmd.Executable);
        Has(cmd, "-name | Win,, 11");
        Has(cmd, "-machine | q35");
        Has(cmd, "-accel | whpx,kernel-irqchip=off | -accel | tcg");
        Has(cmd, "-m | 4096M");
        Has(cmd, "-smp | 2");
        HasNot(cmd, "if=pflash");
        HasNot(cmd, "-cpu");
        Has(cmd, @"-drive | if=none,id=disk0,format=qcow2,file=C:\VMs\win\disk.qcow2");
        Has(cmd, "-device | ide-hd,drive=disk0,bootindex=1");
        Has(cmd, "-device | ide-cd,drive=cd0,bootindex=0");
        Has(cmd, "-device | e1000,netdev=net0");
        Has(cmd, "-vga | none | -device | VGA");
        Has(cmd, "-device | qemu-xhci,id=xhci");
        Has(cmd, "-device | usb-tablet,bus=xhci.0");
        Has(cmd, "-qmp | tcp:127.0.0.1:4444,server=on,wait=off");
        Assert.True(cmd.CanStart);
    }

    [Fact]
    public void Aarch64_needs_uefi_with_a_vars_copy_and_usb_keyboard()
    {
        var vm = VmConfig.CreateFor(Arch("aarch64"), "debian");
        vm.Disks.Add(new VmDisk { Path = "/vms/debian/disk.qcow2" });
        vm.CdromPath = "/iso/debian-arm64.iso";

        var cmd = QemuCommandBuilder.Build(vm, Arch("aarch64"), null, "/vms/debian");

        Assert.Equal("qemu-system-aarch64.exe", cmd.Executable);
        Has(cmd, "-machine | virt");
        Has(cmd, "-cpu | max");
        Has(cmd, "-accel | tcg");
        Has(cmd, "-drive | if=pflash,format=raw,unit=0,readonly=on,file=edk2-aarch64-code.fd");
        Has(cmd, "-drive | if=pflash,format=raw,unit=1,file=" + Path.Combine("/vms/debian", "efivars.fd"));
        Assert.Equal("edk2-arm-vars.fd", cmd.UefiVarsTemplate);
        Has(cmd, "-device | virtio-blk-pci,drive=disk0,bootindex=0");
        Has(cmd, "-device | virtio-scsi-pci,id=scsi0");
        Has(cmd, "-device | scsi-cd,drive=cd0,bus=scsi0.0,bootindex=1");
        Has(cmd, "-device | usb-kbd,bus=xhci.0");
        Has(cmd, "-device | virtio-gpu-pci");
    }

    [Fact]
    public void Arm32_kernel_boot_skips_firmware_and_boot_indexes()
    {
        var vm = VmConfig.CreateFor(Arch("arm"), "board");
        vm.KernelPath = "zImage";
        vm.InitrdPath = "initrd.img";
        vm.KernelArguments = " console=ttyAMA0 root=/dev/vda ";
        vm.Disks.Add(new VmDisk { Path = "rootfs.img", Format = DiskFormat.Raw });

        var cmd = QemuCommandBuilder.Build(vm, Arch("arm"), null, "board");

        Assert.Equal("qemu-system-arm.exe", cmd.Executable);
        Has(cmd, "-cpu | cortex-a15");
        HasNot(cmd, "pflash");
        HasNot(cmd, "bootindex");
        Has(cmd, "-kernel | zImage | -initrd | initrd.img | -append | console=ttyAMA0 root=/dev/vda");
        Has(cmd, "-drive | if=none,id=disk0,format=raw,file=rootfs.img");
    }

    [Fact]
    public void Zynq_board_uses_sd_card_and_built_in_nic()
    {
        var vm = VmConfig.CreateFor(Arch("armhf-zynq"), "zynq");
        vm.KernelPath = "uImage";
        vm.DtbPath = "zynq-zc702.dtb";
        vm.Disks.Add(new VmDisk { Path = "sd.img", Format = DiskFormat.Raw });

        var cmd = QemuCommandBuilder.Build(vm, Arch("armhf-zynq"), null, "zynq");

        Assert.Equal("qemu-system-arm.exe", cmd.Executable);
        Has(cmd, "-machine | xilinx-zynq-a9");
        Has(cmd, "-cpu | cortex-a9");
        Has(cmd, "-drive | if=sd,id=disk0,format=raw,file=sd.img");
        Has(cmd, "-nic | user");
        HasNot(cmd, "virtio");
        HasNot(cmd, "xhci");
        HasNot(cmd, "pflash");
    }

    [Fact]
    public void Network_port_forwards_and_no_network()
    {
        var vm = VmConfig.CreateFor(Arch("x86_64"), "srv");
        Assert.True(PortForward.TryParseList("tcp:2222:22, udp:5353:53; 8080:80", out var forwards, out _));
        vm.PortForwards = forwards;
        var cmd = QemuCommandBuilder.Build(vm, Arch("x86_64"), null, "srv");
        Has(cmd, "-netdev | user,id=net0,hostfwd=tcp::2222-:22,hostfwd=udp::5353-:53,hostfwd=tcp::8080-:80");
        Assert.Equal(ProblemKind.NoBootDevice, cmd.Problems.Single().Kind);
        Assert.True(cmd.CanStart);

        vm.Network = NetworkMode.None;
        Has(QemuCommandBuilder.Build(vm, Arch("x86_64"), null, "srv"), "-nic | none");
    }

    [Theory]
    [InlineData("tcp:70000:22")]
    [InlineData("icmp:1:2")]
    [InlineData("22")]
    public void Wrong_port_forwards_are_rejected(string text)
    {
        Assert.False(PortForward.TryParseList(text, out _, out var error));
        Assert.Equal(text, error);
    }

    [Fact]
    public void Explicit_accelerator_cpu_extra_arguments_and_uefi_on_pc()
    {
        var vm = VmConfig.CreateFor(Arch("x86_64"), "x");
        vm.Accelerator = "tcg";
        vm.Cpu = "max";
        vm.Firmware = FirmwareMode.Uefi;
        vm.Display = DisplayMode.Sdl;
        vm.RtcLocalTime = true;
        vm.UsbTablet = false;
        vm.ExtraArguments = "-device \"virtio-rng-pci\" -serial stdio";

        var cmd = QemuCommandBuilder.Build(vm, Arch("x86_64"), null, "x");

        Has(cmd, "-accel | tcg");
        HasNot(cmd, "whpx");
        Has(cmd, "-cpu | max");
        Has(cmd, "-drive | if=pflash,format=raw,unit=0,readonly=on,file=edk2-x86_64-code.fd");
        Has(cmd, "-display | sdl");
        Has(cmd, "-rtc | base=localtime");
        HasNot(cmd, "xhci");
        Assert.True(cmd.Arguments.TakeLast(4).SequenceEqual(["-device", "virtio-rng-pci", "-serial", "stdio"]));
    }

    [Fact]
    public void Unbalanced_quote_in_extra_arguments_blocks_start()
    {
        var vm = VmConfig.CreateFor(Arch("aarch64"), "x");
        vm.ExtraArguments = "-append \"oops";
        var cmd = QemuCommandBuilder.Build(vm, Arch("aarch64"), null, "x");
        Assert.False(cmd.CanStart);
        Assert.Contains(cmd.Problems, p => p.Kind == ProblemKind.BadExtraArguments);
    }

    [Fact]
    public void Installation_supplies_paths_and_reports_missing_files()
    {
        using var temp = new TempDir();
        var root = Path.Combine(temp.Path, "qemu");
        Directory.CreateDirectory(Path.Combine(root, "share"));
        File.WriteAllText(Path.Combine(root, "qemu-system-aarch64.exe"), string.Empty);
        File.WriteAllText(Path.Combine(root, "share", "edk2-aarch64-code.fd"), string.Empty);
        File.WriteAllText(Path.Combine(root, "share", "edk2-arm-vars.fd"), string.Empty);
        var qemu = QemuInstallation.TryOpen(root)!;

        var vm = VmConfig.CreateFor(Arch("aarch64"), "a");
        vm.Disks.Add(new VmDisk { Path = Path.Combine(temp.Path, "missing.qcow2") });
        var cmd = QemuCommandBuilder.Build(vm, Arch("aarch64"), qemu, temp.Path);

        Assert.Equal(Path.Combine(root, "qemu-system-aarch64.exe"), cmd.Executable);
        Has(cmd, "-drive | if=pflash,format=raw,unit=0,readonly=on,file=" + Path.Combine(root, "share", "edk2-aarch64-code.fd"));
        Assert.Equal(Path.Combine(root, "share", "edk2-arm-vars.fd"), cmd.UefiVarsTemplate);
        Assert.Contains(cmd.Problems, p => p.Kind == ProblemKind.FileMissing && p.IsError);
        Assert.False(cmd.CanStart);

        // x86-64 is not in this folder.
        var x86 = QemuCommandBuilder.Build(VmConfig.CreateFor(Arch("x86_64"), "b"), Arch("x86_64"), qemu, temp.Path);
        Assert.Contains(x86.Problems, p => p.Kind == ProblemKind.ExecutableMissing);
    }

    [Fact]
    public void Qemu_system_aarch64_runs_the_32_bit_arm_profiles_when_qemu_system_arm_is_missing()
    {
        // AMD/Xilinx's zip (and a light AArch64 zip) has only qemu-system-aarch64, which has every board of
        // qemu-system-arm, xilinx-zynq-a9 included.
        using var temp = new TempDir();
        var root = Path.Combine(temp.Path, "qemu-xilinx-2026.2");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "qemu-system-aarch64.exe"), string.Empty);
        var qemu = QemuInstallation.TryOpen(root)!;

        foreach (var id in new[] { "arm", ArchitectureCatalog.ZynqId, ArchitectureCatalog.ZynqXilinxId, "aarch64" })
        {
            Assert.True(qemu.Supports(Arch(id)), id);
            Assert.Equal("qemu-system-aarch64.exe", qemu.ExecutableFor(Arch(id)));
        }

        var vm = VmConfig.CreateFor(Arch(ArchitectureCatalog.ZynqId), "zynq");
        vm.KernelPath = "zImage";
        var cmd = QemuCommandBuilder.Build(vm, Arch(ArchitectureCatalog.ZynqId), qemu, temp.Path);
        Assert.Equal(Path.Combine(root, "qemu-system-aarch64.exe"), cmd.Executable);
        Assert.DoesNotContain(cmd.Problems, p => p.Kind == ProblemKind.ExecutableMissing);
        Has(cmd, "-machine | xilinx-zynq-a9");

        // With qemu-system-arm there, it is used; x86-64 has no stand-in.
        File.WriteAllText(Path.Combine(root, "qemu-system-arm.exe"), string.Empty);
        Assert.Equal("qemu-system-arm.exe", QemuInstallation.TryOpen(root)!.ExecutableFor(Arch(ArchitectureCatalog.ZynqId)));
        Assert.Null(qemu.ExecutableFor(Arch("x86_64")));
    }

    [Fact]
    public void U_boot_on_arm_generic_fdt_7series_is_loaded_with_the_board_in_its_post_fsbl_state()
    {
        var profile = Arch(ArchitectureCatalog.ZynqXilinxId);
        var vm = VmConfig.CreateFor(profile, "board");
        vm.Cores = 2;
        vm.KernelPath = "zImage"; // kept, but not used in this mode
        vm.DtbPath = "system.dtb";
        vm.BootFromBootloader = true;
        vm.BootloaderPath = @"C:\vms\a,b\u-boot.bin";
        vm.BootloaderAddress = 0x4000000;
        vm.BootloaderEntry = 0x4000000;
        vm.Disks.Add(new VmDisk { Path = "sdcard.qcow2" });
        var cmd = QemuCommandBuilder.Build(vm, profile, null, Path.GetTempPath());

        Has(cmd, "-machine | arm-generic-fdt-7series,linux=on");
        Has(cmd, "-smp | 2");
        Has(cmd, "-boot | mode=5"); // SD card boot mode for U-Boot
        Has(cmd, "-device | loader,addr=0xf8000008,data=0xdf0d,data-len=4"); // SLCR unlocked first
        Has(cmd, "-device | loader,addr=0xfffffff0,data=0xeafffffde320f003,data-len=8 | -device | loader,addr=0xfffffff0,cpu-num=1");
        Has(cmd, "-dtb | system.dtb");
        Has(cmd, @"-device | loader,file=C:\vms\a,,b\u-boot.bin,addr=0x4000000,force-raw=on | -device | loader,addr=0x4000000,cpu-num=0");
        HasNot(cmd, "-kernel");
        HasNot(cmd, "bootindex");
        Assert.DoesNotContain(cmd.Problems, p => p.Kind == ProblemKind.NoBootDevice);

        // The SLCR unlock comes before the other register writes.
        var devices = cmd.Arguments.Where(a => a.StartsWith("loader,addr=0xf8", StringComparison.Ordinal)).ToList();
        Assert.Equal("loader,addr=0xf8000008,data=0xdf0d,data-len=4", devices[0]);
        Assert.Equal(5, devices.Count);
    }

    [Fact]
    public void U_boot_on_upstream_xilinx_zynq_a9_uses_the_boot_mode_property_and_one_core()
    {
        var profile = Arch(ArchitectureCatalog.ZynqId);
        var vm = VmConfig.CreateFor(profile, "board");
        vm.Cores = 2;
        vm.DtbPath = "system.dtb";
        vm.BootFromBootloader = true;
        vm.BootloaderPath = "u-boot.bin";
        vm.BootloaderAddress = 0x4000000;
        vm.BootloaderEntry = 0x4000100;
        var cmd = QemuCommandBuilder.Build(vm, profile, null, Path.GetTempPath());

        Has(cmd, "-machine | xilinx-zynq-a9,boot-mode=sd");
        HasNot(cmd, "-boot | mode=5"); // upstream QEMU has no such -boot option
        Has(cmd, "-smp | 1");
        Assert.Contains(cmd.Problems, p => p.Kind == ProblemKind.ZynqSingleCore);
        HasNot(cmd, "cpu-num=1");
        HasNot(cmd, "-dtb"); // the board is fixed
        Has(cmd, "-device | loader,addr=0x4000100,cpu-num=0");

        // The same profile on AMD/Xilinx's QEMU (its qemu-system-aarch64 standing in for qemu-system-arm):
        // its SLCR ignores the machine property and takes the pins from -boot mode=.
        using (var temp = new TempDir())
        {
            File.WriteAllText(Path.Combine(temp.Path, "qemu-system-aarch64.exe"), string.Empty);
            var xilinx = QemuInstallation.TryOpen(temp.Path)!;
            xilinx.IsXilinx = true;
            var onFork = QemuCommandBuilder.Build(vm, profile, xilinx, temp.Path);
            Has(onFork, "-machine | xilinx-zynq-a9");
            HasNot(onFork, "boot-mode=sd");
            Has(onFork, "-boot | mode=5");
            Has(onFork, "-smp | 1");
        }

        // Turned off: the kernel is booted as before.
        vm.BootFromBootloader = false;
        vm.KernelPath = "zImage";
        var kernel = QemuCommandBuilder.Build(vm, profile, null, Path.GetTempPath());
        Has(kernel, "-machine | xilinx-zynq-a9");
        Has(kernel, "-kernel | zImage");
        HasNot(kernel, "loader");
    }

    [Fact]
    public void Command_line_round_trips_through_windows_quoting()
    {
        string[] args = ["plain", "with space", "quote\"inside", @"C:\path with\", "", @"a\\b"];
        var line = string.Join(' ', args.Select(CommandLine.Quote));
        Assert.Equal(args, CommandLine.Split(line));
        Assert.Null(CommandLine.Split("\"open"));
        Assert.Empty(CommandLine.Split("   ")!);
    }

    [Fact]
    public void Disk_buses_map_to_devices()
    {
        var vm = VmConfig.CreateFor(Arch("aarch64"), "d");
        vm.Disks.Add(new VmDisk { Path = "a.qcow2", Bus = StorageBus.Nvme });
        vm.Disks.Add(new VmDisk { Path = "b.vhdx", Format = DiskFormat.Vhdx, Bus = StorageBus.Scsi });
        vm.Disks.Add(new VmDisk { Path = "c.img", Format = DiskFormat.Raw, Bus = StorageBus.Usb });
        var cmd = QemuCommandBuilder.Build(vm, Arch("aarch64"), null, "d");
        Has(cmd, "-device | nvme,drive=disk0,serial=disk0,bootindex=0");
        Has(cmd, "-drive | if=none,id=disk1,format=vhdx,file=b.vhdx");
        Has(cmd, "-device | scsi-hd,drive=disk1,bus=scsi0.0,bootindex=1");
        Has(cmd, "-device | usb-storage,drive=disk2,bus=xhci.0,bootindex=2");
    }

    [Fact]
    public void Builtin_console_is_a_tcp_serial_port_on_the_chosen_uart()
    {
        var vm = new VmConfig { Name = "Board", ArchitectureId = "arm", SerialConsole = SerialConsoleMode.Builtin, ConsoleSerialPort = 1 };
        var args = QemuCommandBuilder.Build(vm, Arch("arm"), null, "C:\\VMs\\Board", qmpPort: 4444, consolePort: 4555).Arguments;
        Assert.True(args.TakeLast(4).SequenceEqual(["-serial", "null", "-serial", "tcp:127.0.0.1:4555,server=on,wait=on,nodelay=on"]));

        // Preview without a port.
        vm.ConsoleSerialPort = 0;
        Assert.EndsWith("-serial tcp:127.0.0.1:PORT,server=on,wait=on,nodelay=on", QemuCommandBuilder.Build(vm, Arch("arm"), null, "C:\\VMs\\Board").ToCommandLine());

        // The QEMU window (default): no -serial at all.
        vm.SerialConsole = SerialConsoleMode.QemuWindow;
        Assert.DoesNotContain("-serial", QemuCommandBuilder.Build(vm, Arch("arm"), null, "C:\\VMs\\Board", consolePort: 4555).Arguments);
    }

    [Fact]
    public void Builtin_console_takes_the_vc_port_of_older_extra_arguments()
    {
        // VMs made by earlier versions keep "-serial null -serial vc" in their extra arguments.
        var vm = new VmConfig { Name = "Zynq", ArchitectureId = "arm", SerialConsole = SerialConsoleMode.Builtin, ExtraArguments = "-serial null -serial vc" };
        var cmd = QemuCommandBuilder.Build(vm, Arch("arm"), null, "C:\\VMs\\Zynq", consolePort: 4555);
        Assert.True(cmd.Arguments.TakeLast(4).SequenceEqual(["-serial", "null", "-serial", "tcp:127.0.0.1:4555,server=on,wait=on,nodelay=on"]));
        Assert.Equal(2, cmd.Arguments.Count(a => a == "-serial"));
        Assert.DoesNotContain(cmd.Problems, p => p.Kind == ProblemKind.ConsoleSerialTaken);

        // Serial ports set up otherwise: left alone, with a warning.
        vm.ExtraArguments = "-serial stdio";
        cmd = QemuCommandBuilder.Build(vm, Arch("arm"), null, "C:\\VMs\\Zynq", consolePort: 4555);
        Assert.DoesNotContain(cmd.Arguments, a => a.StartsWith("tcp:", StringComparison.Ordinal));
        Assert.False(Assert.Single(cmd.Problems, p => p.Kind == ProblemKind.ConsoleSerialTaken).IsError);
    }
}
