using System.IO.Compression;
using System.Text;
using QemuLauncher.Core.Boards;

namespace QemuLauncher.Core.Tests;

public sealed class ZynqBootImageTests
{
    /// <summary>BOOT.BIN of the "uboot" fixture: made by bootgen from fsbl.elf, system.bit, u-boot.elf and system.dtb.</summary>
    internal static byte[] BootBin()
    {
        using var gzip = new GZipStream(File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "uboot.img.gz")), CompressionMode.Decompress);
        using var disk = new MemoryStream();
        gzip.CopyTo(disk);
        var boot = FatVolume.TryOpen(disk, 2048 * 512)!;
        return boot.ReadAll(boot.Find("BOOT.BIN")!);
    }

    [Fact]
    public void Bootgen_image_has_its_partitions_with_names_destinations_and_addresses()
    {
        var data = BootBin();
        Assert.True(ZynqBootImage.IsBootImage(data));
        var image = ZynqBootImage.Parse(data)!;
        Assert.False(image.IsEncrypted);

        Assert.Equal(["fsbl.elf", "system.bit", "u-boot.elf", "system.dtb"], image.Partitions.Select(p => p.Name));
        Assert.Equal(
            [BootImageDestination.Ps, BootImageDestination.Pl, BootImageDestination.Ps, BootImageDestination.Ps],
            image.Partitions.Select(p => p.Destination));
        Assert.Equal(0x4000000u, image.Partitions[2].LoadAddress);
        Assert.Equal(0x4000000u, image.Partitions[2].ExecAddress);
        Assert.Equal(0x100000u, image.Partitions[3].LoadAddress);
        Assert.Equal(0u, image.Partitions[3].ExecAddress);

        var fsbl = image.Partitions[0];
        Assert.Equal("FSBL", Encoding.ASCII.GetString(data, (int)fsbl.Offset, 4));
    }

    [Fact]
    public void Handoff_is_u_boot_not_the_fsbl_or_the_device_tree()
    {
        var data = BootBin();
        var image = ZynqBootImage.Parse(data)!;
        var uboot = image.ExtractHandoff(data)!;

        Assert.Equal("u-boot.elf", uboot.Name);
        Assert.Equal(0x4000000u, uboot.LoadAddress);
        Assert.Equal(0x4000000u, uboot.EntryAddress);
        Assert.Equal(0xfe, uboot.Data[0]); // "b ." of the fixture's U-Boot
        Assert.Contains("U-Boot 2024.01 (QemuLauncher fixture)", Encoding.ASCII.GetString(uboot.Data), StringComparison.Ordinal);

        // The device tree is a data partition: its contents are a flattened device tree.
        var dtb = image.Partitions.Single(p => p.Name == "system.dtb");
        Assert.Equal(0xd00dfeed, System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan((int)dtb.Offset)));
    }

    [Fact]
    public void Fsbl_loads_the_device_tree_but_not_the_bitstream_itself_or_u_boot_again()
    {
        var data = BootBin();
        var loads = ZynqBootImage.Parse(data)!.ExtractFsblLoads(data);

        // system.bit goes to the PL (not emulated), fsbl.elf is what QEMU replaces, u-boot.elf is the handoff.
        var dtb = Assert.Single(loads);
        Assert.Equal("system.dtb", dtb.Name);
        Assert.Equal(0x100000u, dtb.LoadAddress);
        Assert.Equal(0xd00dfeed, System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(dtb.Data));
    }

    [Fact]
    public void Not_a_boot_image_and_encrypted_images_give_no_handoff()
    {
        Assert.Null(ZynqBootImage.Parse(Enumerable.Range(0, 4096).Select(i => (byte)i).ToArray()));
        Assert.Null(ZynqBootImage.Parse([]));

        // An AES key source in the boot header (0xA5C3C5A3: eFUSE) makes every partition unusable.
        var data = BootBin();
        BitConverter.GetBytes(0xA5C3C5A3u).CopyTo(data, 0x28);
        var image = ZynqBootImage.Parse(data)!;
        Assert.True(image.IsEncrypted);
        Assert.NotEmpty(image.FindHandoff());
        Assert.Null(image.ExtractHandoff(data));
    }

    [Fact]
    public void Without_names_the_first_executable_ps_partition_after_the_fsbl_is_chosen()
    {
        // No image header table (offset 0): names are unknown, the partition table is still at 0x9C.
        var data = BootBin();
        BitConverter.GetBytes(0u).CopyTo(data, 0x98);
        var image = ZynqBootImage.Parse(data)!;
        Assert.All(image.Partitions, p => Assert.Null(p.Name));
        var uboot = image.ExtractHandoff(data)!;
        Assert.Equal(0x4000000u, uboot.EntryAddress);
    }
}
