using System.IO.Compression;
using QemuLauncher.Core.Boards;
using QemuLauncher.Core.Machines;

namespace QemuLauncher.Core.Tests;

/// <summary>SD card images made by Fixtures/make-sd-images.sh with mkfs.fat, mtools, mkimage and dtc.</summary>
public sealed class ZynqSdImageTests
{
    private static MemoryStream Fixture(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", name + ".img.gz");
        using var gzip = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
        var image = new MemoryStream();
        gzip.CopyTo(image);
        image.Position = 0;
        return image;
    }

    private static ArchitectureProfile Zynq => ArchitectureCatalog.BuiltIn.First(p => p.Id == "armhf-zynq");

    [Fact]
    public void PetaLinux_card_boots_the_fit_image_with_the_console_on_uart1()
    {
        using var disk = Fixture("petalinux");
        var image = ZynqSdImage.Analyze(disk, "petalinux.img");

        Assert.Null(image.Error);
        Assert.Equal([PartitionKind.Fat, PartitionKind.Linux], image.Partitions.Select(p => p.Kind));
        Assert.Equal(2048L * 512, image.Partitions[0].Offset);

        Assert.Equal("zImage", image.Kernel!.FileName);
        Assert.Equal("image.ub: kernel@1", image.Kernel.Source);
        Assert.Equal("image.ub: fdt@system-top.dtb", image.DeviceTreeFile!.Source);
        Assert.True(DeviceTree.IsDeviceTree(image.DeviceTreeFile.Data));

        // The configuration has no ramdisk: the root file system is the second partition.
        Assert.Null(image.Ramdisk);
        Assert.Equal("console=ttyPS0,115200 earlycon root=/dev/mmcblk0p2 rw rootwait", image.BootArguments);
        Assert.Equal(BootArgumentsSource.DeviceTree, image.BootArgumentsFrom);
        Assert.Equal(1, image.ConsoleUart);
        Assert.Equal(1, image.ConsoleSerialPort);
        Assert.Equal(512, image.MemoryMb);

        Assert.Equal(128L << 20, image.SdCardSize);
        Assert.Contains(SdImageNote.CardEnlarged, image.Notes);
        Assert.Contains(SdImageNote.BootBinIgnored, image.Notes);
        Assert.Contains(SdImageNote.ProgrammableLogic, image.Notes);
        Assert.DoesNotContain(SdImageNote.ConsoleUnknown, image.Notes);
    }

    [Fact]
    public void Classic_card_uses_uimage_dtb_ramdisk_and_uenv()
    {
        using var disk = Fixture("classic");
        var image = ZynqSdImage.Analyze(disk, "classic.img");

        Assert.Null(image.Error);
        Assert.Equal("uImage", image.Kernel!.FileName);
        Assert.Equal(UBootImage.TypeKernel, UBootImage.Type(image.Kernel.Data));
        Assert.Equal("devicetree.dtb", image.DeviceTreeFile!.Source);

        // Long file name; no Linux partition, so the ramdisk is the root file system.
        // QEMU loads -initrd as is, so the U-Boot header of uramdisk.image.gz is cut off.
        Assert.Equal("ramdisk.img", image.Ramdisk!.FileName);
        Assert.Equal("uramdisk.image.gz", image.Ramdisk.Source);
        Assert.Equal(0x1f, image.Ramdisk.Data[0]);
        Assert.False(UBootImage.IsUImage(image.Ramdisk.Data));

        Assert.Equal("console=ttyPS0,115200 root=/dev/ram rw earlyprintk", image.BootArguments);
        Assert.Equal(BootArgumentsSource.UEnv, image.BootArgumentsFrom);
        Assert.Equal(0, image.ConsoleUart);
        Assert.Equal(0, image.ConsoleSerialPort);
        Assert.Equal(1024, image.MemoryMb);

        Assert.Equal(16L << 20, image.SdCardSize);
        Assert.DoesNotContain(SdImageNote.CardEnlarged, image.Notes);
        Assert.DoesNotContain(SdImageNote.ProgrammableLogic, image.Notes);
    }

    [Fact]
    public void Fat12_without_partition_table_and_fit_with_external_gzip_kernel()
    {
        using var disk = Fixture("superfloppy");
        var partitions = PartitionTable.Read(disk);
        Assert.Equal(PartitionKind.Fat, Assert.Single(partitions).Kind);
        Assert.Equal(12, FatVolume.TryOpen(disk, 0)!.FatBits);

        var image = ZynqSdImage.Analyze(disk, "superfloppy.img");
        Assert.Null(image.Error);

        // The gzip'ed kernel is unpacked: QEMU wants the zImage itself.
        Assert.Equal("zImage", image.Kernel!.FileName);
        Assert.Equal("ramdisk.img", image.Ramdisk!.FileName);
        Assert.Equal(0x1f, image.Ramdisk.Data[0]);
        Assert.True(DeviceTree.IsDeviceTree(image.DeviceTreeFile!.Data));
        Assert.Equal(1, image.ConsoleUart);
    }

    [Fact]
    public void Fit_itb_boots_the_configuration_the_boot_script_names()
    {
        using var disk = Fixture("fit-itb");
        var image = ZynqSdImage.Analyze(disk, "fit-itb.img");

        Assert.Null(image.Error);
        Assert.Equal("zImage", image.Kernel!.FileName);
        Assert.Equal("fit.itb: kernel-1", image.Kernel.Source);

        // boot.scr: "bootm ${loadaddr}#${fit_config}" with fit_config=conf-2, not the default conf-1.
        Assert.Equal("fit.itb: fdt-uart1", image.DeviceTreeFile!.Source);
        Assert.Equal(1, image.ConsoleUart);
        Assert.Equal(512, image.MemoryMb);
        Assert.Null(image.Ramdisk);
        Assert.Equal("console=ttyPS0,115200 earlycon root=/dev/mmcblk0p2 rw rootwait", image.BootArguments);
        Assert.Contains(SdImageNote.BootBinIgnored, image.Notes);
    }

    [Fact]
    public void Fit_image_without_a_boot_script_boots_the_default_configuration()
    {
        using var disk = Fixture("fit-itb");
        var bytes = disk.ToArray();
        var at = FindName(bytes, "BOOT    SCR"u8.ToArray());
        "OLDBOOT SCR"u8.CopyTo(bytes.AsSpan(at));
        using var edited = new MemoryStream(bytes);
        var image = ZynqSdImage.Analyze(edited, "x.img");

        Assert.Null(image.Error);
        Assert.Equal("fit.itb: fdt-uart0", image.DeviceTreeFile!.Source);
        Assert.Equal(0, image.ConsoleUart);
    }

    [Fact]
    public void Fit_image_is_found_by_its_content_whatever_its_name()
    {
        using var disk = Fixture("fit-itb");
        var bytes = disk.ToArray();
        var at = FindName(bytes, "FIT     ITB"u8.ToArray());
        "LINUX   BIN"u8.CopyTo(bytes.AsSpan(at));
        using var edited = new MemoryStream(bytes);
        var image = ZynqSdImage.Analyze(edited, "x.img");

        Assert.Null(image.Error);
        Assert.Equal("linux.bin: kernel-1", image.Kernel!.Source);
        Assert.Equal("linux.bin: fdt-uart1", image.DeviceTreeFile!.Source);
    }

    [Fact]
    public void Fat_volumes_list_and_read_files()
    {
        using var disk = Fixture("petalinux");
        var boot = FatVolume.TryOpen(disk, PartitionTable.Read(disk)[0].Offset)!;
        Assert.Equal(32, boot.FatBits);
        Assert.Equal(["BOOT.BIN", "boot.scr", "image.ub"], boot.List().Select(e => e.Name).Order(StringComparer.Ordinal));

        var script = UBootImage.ScriptText(boot.ReadAll(boot.Find("/BOOT.SCR")!));
        Assert.Contains("fatload mmc 0 0x10000000 image.ub", script);
        Assert.Equal(Enumerable.Range(0, 4096).Select(i => (byte)i), boot.ReadAll(boot.Find("boot.bin")!));
        Assert.Null(boot.Find("missing.txt"));
        Assert.Empty(boot.List("no/such/folder"));
    }

    [Fact]
    public void Writes_boot_files_and_creates_the_vm()
    {
        using var disk = Fixture("petalinux");
        var image = ZynqSdImage.Analyze(disk, "petalinux.img");
        var folder = Path.Combine(Path.GetTempPath(), "qemulauncher-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var files = image.WriteBootFiles(folder);
            Assert.Equal(image.Kernel!.Data, File.ReadAllBytes(files.Kernel!));
            Assert.Equal("system.dtb", Path.GetFileName(files.DeviceTree));
            Assert.Null(files.Ramdisk);

            var sd = Path.Combine(folder, "sd.qcow2");
            var config = image.CreateConfig(Zynq, "Board", sd, DiskFormat.Qcow2, files);
            Assert.Equal("armhf-zynq", config.ArchitectureId);
            Assert.Equal("xilinx-zynq-a9", config.Machine);
            Assert.Equal(512, config.MemoryMb);
            Assert.Equal(1, config.Cores);
            Assert.Equal(files.Kernel, config.KernelPath);
            Assert.Equal(image.BootArguments, config.KernelArguments);
            // No QEMU window: the console (UART1) is the program's console on a local TCP port.
            Assert.Equal(string.Empty, config.ExtraArguments);
            Assert.Equal(DisplayMode.None, config.Display);
            Assert.Equal(SerialConsoleMode.Builtin, config.SerialConsole);
            Assert.Equal(1, config.ConsoleSerialPort);

            var command = Qemu.QemuCommandBuilder.Build(config, Zynq, null, folder, consolePort: 4555);
            var line = command.ToCommandLine();
            Assert.Contains("-drive if=sd,id=disk0,format=qcow2", line);
            Assert.Contains("-dtb", line);
            Assert.Contains("-display none", line);
            Assert.EndsWith("-serial null -serial tcp:127.0.0.1:4555,server=on,wait=on,nodelay=on", line);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Alpine_s9_card_gets_a_phy_at_qemu_address_and_script_bootargs()
    {
        using var disk = Fixture("s9");
        var image = ZynqSdImage.Analyze(disk, "alpine-zynq-s9-persistent.img");

        Assert.Null(image.Error);
        Assert.Equal([PartitionKind.Fat, PartitionKind.Linux, PartitionKind.Linux], image.Partitions.Select(p => p.Kind));
        Assert.Equal(4L << 20, image.Partitions[0].Offset);
        Assert.Equal("zImage", image.Kernel!.FileName);
        Assert.Equal("devicetree.dtb", image.DeviceTreeFile!.Source);

        // uInitrd: U-Boot header removed.
        Assert.Equal("uInitrd", image.Ramdisk!.Source);
        Assert.Equal(0x1f, image.Ramdisk.Data[0]);

        // boot.scr wins over chosen/bootargs; the unset ${bootargs_extra} expands to nothing.
        Assert.Equal("console=ttyPS0,115200 earlycon", image.BootArguments);
        Assert.Equal(BootArgumentsSource.BootScript, image.BootArgumentsFrom);
        Assert.Equal(1, image.ConsoleUart);

        // QEMU's GEM has its PHY at MDIO address 7: the copy of the device tree is changed, the card is not.
        Assert.Contains(SdImageNote.PhyAddressMoved, image.Notes);
        var root = DeviceTree.Parse(image.DeviceTreeFile.Data);
        var phy = DeviceTree.Find(root, "/axi/ethernet@e000b000/ethernet-phy@1")!;
        Assert.Equal(ZynqSdImage.QemuGemPhyAddress, phy.GetUInt32("reg"));
        var boot = FatVolume.TryOpen(disk, image.Partitions[0].Offset)!;
        var original = DeviceTree.Find(DeviceTree.Parse(boot.ReadAll(boot.Find("devicetree.dtb")!)), "/axi/ethernet@e000b000/ethernet-phy@1")!;
        Assert.Equal(1u, original.GetUInt32("reg"));

        // AMD/Xilinx's arm-generic-fdt-7series reads the PHY address from the device tree: the card's own one.
        Assert.Equal(boot.ReadAll(boot.Find("devicetree.dtb")!), image.OriginalDeviceTree!.Data);
        var folder = Path.Combine(Path.GetTempPath(), "zynq-phy-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.Equal(image.OriginalDeviceTree.Data, File.ReadAllBytes(image.WriteBootFiles(folder, movePhy: false).DeviceTree));
            Assert.Equal(image.DeviceTreeFile.Data, File.ReadAllBytes(image.WriteBootFiles(folder).DeviceTree));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Cores_are_one_on_xilinx_zynq_a9_and_the_device_tree_cpus_on_xilinx_qemu()
    {
        using var disk = Fixture("s9");
        var image = ZynqSdImage.Analyze(disk, "alpine-zynq-s9-persistent.img");

        // The fixture's device tree has no /cpus: the profile's two cores (zynq-7000.dtsi has cpu@0 and cpu@1).
        Assert.Null(image.CpuCount);
        var tree = new DtNode(string.Empty);
        var cpus = new DtNode("cpus");
        tree.Children.Add(cpus);
        Assert.Null(ZynqSdImage.CountCpus(tree));
        cpus.Children.Add(new DtNode("cpu@0"));
        cpus.Children.Add(new DtNode("idle-states"));
        Assert.Equal(1, ZynqSdImage.CountCpus(tree));
        cpus.Children.Add(new DtNode("cpu@1"));
        Assert.Equal(2, ZynqSdImage.CountCpus(tree));

        var files = new SdBootFiles("zImage", "system.dtb", null, null);
        Assert.Equal(1, image.CreateConfig(Zynq, "Board", "sd.qcow2", DiskFormat.Qcow2, files).Cores);
        var xilinx = ArchitectureCatalog.BuiltIn.First(p => p.Id == ArchitectureCatalog.ZynqXilinxId);
        var config = image.CreateConfig(xilinx, "Board", "sd.qcow2", DiskFormat.Qcow2, files);
        Assert.Equal(2, config.Cores);
        Assert.Equal(xilinx.Id, config.ArchitectureId);

        // arm-generic-fdt-7series: the board comes from -dtb, no -cpu; -smp 2 is fine, the SD card is if=sd.
        var command = Qemu.QemuCommandBuilder.Build(config, xilinx, null, Path.GetTempPath()).ToCommandLine();
        Assert.Contains("-machine arm-generic-fdt-7series,linux=on", command);
        Assert.Contains("-smp 2", command);
        Assert.DoesNotContain("-cpu", command);
        Assert.Contains("if=sd", command);
        Assert.Contains("-dtb", command);
    }

    [Fact]
    public void Zynq_kernel_boot_runs_on_one_core()
    {
        // QEMU's xilinx-zynq-a9 with -kernel and -smp 2 fails: "Some ROM regions are overlapping" (bootloader/smpboot).
        Assert.Equal(1, Zynq.DefaultCores);
        var vm = new VmConfig { Name = "Old", ArchitectureId = Zynq.Id, Machine = "xilinx-zynq-a9", Cores = 2, KernelPath = "zImage" };
        var command = Qemu.QemuCommandBuilder.Build(vm, Zynq, null, Path.GetTempPath());
        Assert.Contains("-smp 1", command.ToCommandLine());
        var problem = Assert.Single(command.Problems, p => p.Kind == Qemu.ProblemKind.ZynqSingleCore);
        Assert.False(problem.IsError);
        Assert.Equal("2", problem.Detail);

        // Without -kernel (e.g. a BootROM image in extra arguments) the cores are left alone.
        vm.KernelPath = null;
        Assert.Contains("-smp 2", Qemu.QemuCommandBuilder.Build(vm, Zynq, null, Path.GetTempPath()).ToCommandLine());
    }

    [Theory]
    [InlineData("raspberrypi", "Raspberry Pi")]
    [InlineData("beaglebone", "TI AM335x BeagleBone Black")]
    public void Card_of_another_board_is_refused(string fixture, string board)
    {
        // The button is only for Zynq-7000: another board's card must not become a Zynq VM.
        using var disk = Fixture(fixture);
        var image = ZynqSdImage.Analyze(disk, fixture + ".img");
        Assert.Equal(SdImageError.OtherBoard, image.Error);
        Assert.Equal(board, image.ErrorDetail);
    }

    [Fact]
    public void Not_a_disk_image_is_reported()
    {
        using var zeros = new MemoryStream(new byte[1 << 20]);
        Assert.Equal(SdImageError.NoPartitions, ZynqSdImage.Analyze(zeros, "zeros.img").Error);
    }

    [Fact]
    public void Card_without_a_kernel_is_reported()
    {
        // The FAT12 volume of the superfloppy fixture with its only file (image.ub) deleted.
        using var disk = Fixture("superfloppy");
        var boot = FatVolume.TryOpen(disk, 0)!;
        Assert.Single(boot.List());
        var bytes = disk.ToArray();
        var at = FindName(bytes, "IMAGE   UB "u8.ToArray());
        bytes[at] = 0xE5;
        using var edited = new MemoryStream(bytes);
        Assert.Equal(SdImageError.NoKernel, ZynqSdImage.Analyze(edited, "x.img").Error);
    }

    [Theory]
    [InlineData("petalinux", "console=ttyPS0,115200", 1)]
    [InlineData("petalinux", "console=tty0", 1)]                  // no ttyPS: /chosen/stdout-path (serial0)
    [InlineData("petalinux", "console=ttyPS1 console=ttyPS0", 1)] // the last console= wins
    [InlineData("petalinux", "console=ttyPS1", 1)]                // no serial1 alias: stdout-path
    [InlineData("classic", "console=ttyPS0,115200", 0)]
    public void Console_uart_comes_from_the_aliases_and_stdout_path(string fixture, string arguments, int uart)
    {
        using var disk = Fixture(fixture);
        var tree = DeviceTree.Parse(ZynqSdImage.Analyze(disk, "x.img").DeviceTreeFile!.Data);
        Assert.Equal(uart, ZynqSdImage.FindConsoleUart(tree, arguments));
    }

    [Fact]
    public void Device_tree_paths_and_aliases_resolve()
    {
        using var disk = Fixture("petalinux");
        var tree = DeviceTree.Parse(ZynqSdImage.Analyze(disk, "p.img").DeviceTreeFile!.Data);
        Assert.Equal("serial@e0001000", DeviceTree.Resolve(tree, "serial0:115200n8")!.Name);
        Assert.Equal("serial@e0000000", DeviceTree.Resolve(tree, "/amba/serial@e0000000")!.Name);
        Assert.Equal("e0001000", DeviceTree.Find(tree, "/amba/serial@e0001000")!.UnitAddress);
        Assert.NotNull(DeviceTree.Find(tree, "/memory"));
        Assert.Null(DeviceTree.Resolve(tree, "serial1"));
        Assert.Throws<InvalidDataException>(() => DeviceTree.Parse(new byte[64]));
    }

    [Fact]
    public void Card_without_a_kernel_boots_through_u_boot_from_boot_bin()
    {
        using var disk = Fixture("uboot");
        var image = ZynqSdImage.Analyze(disk, "uboot.img");

        // Only BOOT.BIN and boot.scr on the FAT: the kernel is on the root file system, U-Boot loads it.
        Assert.Null(image.Error);
        Assert.Null(image.Kernel);
        Assert.False(image.CanBootKernel);
        Assert.Equal("u-boot.elf", image.UBoot!.Name);
        Assert.Equal(0x4000000u, image.UBoot.LoadAddress);
        Assert.Equal(0x4000000u, image.UBoot.EntryAddress);
        Assert.Equal("BOOT.BIN: system.dtb", image.DeviceTreeFile!.Source);
        // The FSBL also loads system.dtb at 0x100000, where U-Boot looks for its device tree first.
        var dtb = Assert.Single(image.UBootFiles);
        Assert.Equal(0x100000u, dtb.LoadAddress);
        Assert.Equal(image.DeviceTreeFile.Data, dtb.Data.AsSpan(0, image.DeviceTreeFile.Data.Length).ToArray());
        Assert.True(DeviceTree.IsDeviceTree(image.DeviceTreeFile.Data));
        Assert.Equal(1, image.ConsoleUart);
        Assert.DoesNotContain(SdImageNote.BootBinEncrypted, image.Notes);

        var folder = Path.Combine(Path.GetTempPath(), "qemulauncher-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var files = image.WriteBootFiles(folder);
            Assert.Null(files.Kernel);
            Assert.Equal(ZynqSdImage.UBootFileName, Path.GetFileName(files.UBoot));
            Assert.Equal(image.UBoot.Data, File.ReadAllBytes(files.UBoot!));

            var config = image.CreateConfig(Zynq, "Board", Path.Combine(folder, "sd.qcow2"), DiskFormat.Qcow2, files);
            Assert.True(config.BootFromBootloader);
            Assert.Equal(files.UBoot, config.BootloaderPath);
            Assert.Equal(0x4000000u, config.BootloaderAddress);
            Assert.Equal(0x4000000u, config.BootloaderEntry);
            var loaded = Assert.Single(config.BootloaderFiles);
            Assert.Equal(0x100000u, loaded.Address);
            Assert.Equal(dtb.Data, File.ReadAllBytes(loaded.Path));

            var line = Qemu.QemuCommandBuilder.Build(config, Zynq, null, folder, consolePort: 4555).ToCommandLine();
            Assert.Contains("xilinx-zynq-a9,boot-mode=sd", line);
            Assert.Contains(",addr=0x4000000,force-raw=on", line);
            Assert.True(line.IndexOf(",addr=0x100000,force-raw=on", StringComparison.Ordinal) < line.IndexOf(",addr=0x4000000,force-raw=on", StringComparison.Ordinal));
            Assert.DoesNotContain("-kernel", line);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Card_with_a_kernel_and_u_boot_starts_the_kernel_unless_asked()
    {
        using var disk = Fixture("uboot");
        var image = ZynqSdImage.Analyze(disk, "uboot.img");
        var files = new SdBootFiles("zImage", "system.dtb", null, "u-boot.bin");

        var direct = image.CreateConfig(Zynq, "Board", "sd.qcow2", DiskFormat.Qcow2, files);
        Assert.False(direct.BootFromBootloader);
        Assert.Equal("u-boot.bin", direct.BootloaderPath);
        Assert.Equal("zImage", direct.KernelPath);

        Assert.True(image.CreateConfig(Zynq, "Board", "sd.qcow2", DiskFormat.Qcow2, files, throughUBoot: true).BootFromBootloader);
    }

    [Fact]
    public void Card_with_u_boot_spl_starts_u_boot_img_in_place_of_the_spl()
    {
        using var disk = Fixture("spl");
        var image = ZynqSdImage.Analyze(disk, "spl.img");

        // BOOT.BIN is U-Boot's SPL (mkimage -T zynqimage): no U-Boot in it, u-boot.img is next to it.
        Assert.Null(image.Error);
        Assert.True(image.CanBootKernel);
        Assert.True(image.UBootAfterSpl);
        Assert.Equal("u-boot.img", image.UBoot!.Name);
        Assert.Equal(0x4000000u, image.UBoot.LoadAddress);
        Assert.Equal(0x4000000u, image.UBoot.EntryAddress);
        Assert.Empty(image.UBootFiles);
        // The legacy header is gone: the data starts with U-Boot's first instruction, its device tree follows.
        Assert.Equal(new byte[] { 0xfe, 0xff, 0xff, 0xea }, image.UBoot.Data.AsSpan(0, 4).ToArray());
        Assert.True(FindTree(image.UBoot.Data) > 0);
        Assert.Equal("fit.itb: fdt", image.DeviceTreeFile!.Source);

        var folder = Path.Combine(Path.GetTempPath(), "qemulauncher-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var files = image.WriteBootFiles(folder);
            Assert.Equal(image.UBoot.Data, File.ReadAllBytes(files.UBoot!));
            var config = image.CreateConfig(Zynq, "S9", Path.Combine(folder, "sd.qcow2"), DiskFormat.Qcow2, files, throughUBoot: true);
            Assert.True(config.BootFromBootloader);
            Assert.Equal(0x4000000u, config.BootloaderAddress);
            Assert.Empty(config.BootloaderFiles);
            var line = Qemu.QemuCommandBuilder.Build(config, Zynq, null, folder, consolePort: 4555).ToCommandLine();
            Assert.Contains(",addr=0x4000000,force-raw=on", line);
            Assert.DoesNotContain("-kernel", line);

            Assert.False(image.CreateConfig(Zynq, "S9", "sd.qcow2", DiskFormat.Qcow2, files).BootFromBootloader);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void U_boot_fit_next_to_the_spl_is_found_by_its_header_and_gets_its_device_tree_appended()
    {
        using var disk = Fixture("spl-fit");
        var image = ZynqSdImage.Analyze(disk, "spl-fit.img");

        // U-Boot proper as a FIT with external data (mkimage -f auto -E): firmware + its fdt, put together
        // as the SPL does, the device tree at U-Boot's end (8-byte aligned), where U-Boot looks for it.
        Assert.Null(image.Error);
        Assert.False(image.CanBootKernel);
        Assert.True(image.UBootAfterSpl);
        // Its file has a name of its own: it is found by its header (a FIT with a U-Boot firmware image).
        Assert.Equal("uboot-s9.bin", image.UBoot!.Name);
        Assert.Equal(0x4000000u, image.UBoot.LoadAddress);
        Assert.Equal(0x4000000u, image.UBoot.EntryAddress);
        var tree = FindTree(image.UBoot.Data);
        Assert.Equal(0, tree % 8);
        Assert.Equal((image.OriginalDeviceTree ?? image.DeviceTreeFile)!.Data, image.UBoot.Data.AsSpan(tree).ToArray());
    }

    [Fact]
    public void Only_u_boot_firmware_images_are_taken_as_u_boot_proper()
    {
        Assert.Null(UBootImage.Firmware(new byte[200], "u-boot.img"));
        // A firmware image for another OS (mkimage -O linux -T firmware) is not U-Boot.
        var other = new byte[128];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(other, UBootImage.Magic);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(other.AsSpan(12), 64);
        other[28] = 5;
        other[30] = UBootImage.TypeFirmware;
        Assert.False(UBootImage.IsUBootFirmware(other));
        Assert.Null(UBootImage.Firmware(other, "fw.img"));
        other[28] = UBootImage.OsUBoot;
        Assert.Equal(64, UBootImage.Firmware(other, "fw.img")!.Data.Length);
        using var disk = Fixture("classic");
        var uImage = ZynqSdImage.Analyze(disk, "c.img").Kernel!.Data;
        Assert.Null(UBootImage.Firmware(uImage, "uImage"));
        Assert.Null(ZynqSdImage.UBootProper(uImage, "uImage"));
    }

    /// <summary>Offset of the first flattened device tree (d00dfeed) at an 8-byte boundary.</summary>
    private static int FindTree(byte[] data)
    {
        for (var i = 8; i + 4 <= data.Length; i += 8)
        {
            if (data[i] == 0xd0 && data[i + 1] == 0x0d && data[i + 2] == 0xfe && data[i + 3] == 0xed)
            {
                return i;
            }
        }

        return -1;
    }

    private static int FindName(byte[] data, byte[] name)
    {
        for (var i = 0; i + name.Length <= data.Length; i += 32)
        {
            if (data.AsSpan(i, name.Length).SequenceEqual(name))
            {
                return i;
            }
        }

        throw new InvalidOperationException("Name not found.");
    }
}
