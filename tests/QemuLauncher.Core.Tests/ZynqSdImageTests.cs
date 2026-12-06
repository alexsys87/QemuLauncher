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
        Assert.Equal("-serial null -serial vc", image.SerialArguments);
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
        Assert.Equal("uramdisk.image.gz", image.Ramdisk!.FileName);
        Assert.Equal(UBootImage.TypeRamdisk, UBootImage.Type(image.Ramdisk.Data));

        Assert.Equal("console=ttyPS0,115200 root=/dev/ram rw earlyprintk", image.BootArguments);
        Assert.Equal(BootArgumentsSource.UEnv, image.BootArgumentsFrom);
        Assert.Equal(0, image.ConsoleUart);
        Assert.Equal(string.Empty, image.SerialArguments);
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
        Assert.Equal("ramdisk.cpio.gz", image.Ramdisk!.FileName);
        Assert.Equal(0x1f, image.Ramdisk.Data[0]);
        Assert.True(DeviceTree.IsDeviceTree(image.DeviceTreeFile!.Data));
        Assert.Equal(1, image.ConsoleUart);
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
            Assert.Equal(image.Kernel!.Data, File.ReadAllBytes(files.Kernel));
            Assert.Equal("system.dtb", Path.GetFileName(files.DeviceTree));
            Assert.Null(files.Ramdisk);

            var sd = Path.Combine(folder, "sd.qcow2");
            var config = image.CreateConfig(Zynq, "Board", sd, DiskFormat.Qcow2, files, "10.1.2");
            Assert.Equal("armhf-zynq", config.ArchitectureId);
            Assert.Equal("xilinx-zynq-a9", config.Machine);
            Assert.Equal(512, config.MemoryMb);
            Assert.Equal(2, config.Cores);
            Assert.Equal(1, image.CreateConfig(Zynq, "Board", sd, DiskFormat.Qcow2, files, "8.2.2").Cores);
            Assert.Equal(files.Kernel, config.KernelPath);
            Assert.Equal(image.BootArguments, config.KernelArguments);
            Assert.Equal("-serial null -serial vc", config.ExtraArguments);

            var command = Qemu.QemuCommandBuilder.Build(config, Zynq, null, folder);
            var line = command.ToCommandLine();
            Assert.Contains("-drive if=sd,id=disk0,format=qcow2", line);
            Assert.Contains("-dtb", line);
            Assert.EndsWith("-serial null -serial vc", line);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    [InlineData("10.1.2", 2)]
    [InlineData("9.1.0", 2)]
    [InlineData("9.2.50", 2)]
    [InlineData("9.0.2", 1)]
    [InlineData("8.2.2", 1)]
    [InlineData(null, 1)]
    [InlineData("unknown", 1)]
    public void Zynq_machine_has_two_cores_since_qemu_9_1(string? version, int cores) =>
        Assert.Equal(cores, ZynqSdImage.MaxCores(version));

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
