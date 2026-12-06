using System.Buffers.Binary;

namespace QemuLauncher.Core.Boards;

/// <summary>A partition of a disk image: byte offset and length inside the image file.</summary>
/// <param name="Number">1-based, as Linux numbers them (mmcblk0p1, mmcblk0p2…).</param>
public sealed record DiskPartition(int Number, PartitionKind Kind, long Offset, long Length);

public enum PartitionKind
{
    Other,

    /// <summary>FAT12/16/32 (MBR types 01, 04, 06, 0B, 0C, 0E; GPT "Microsoft basic data").</summary>
    Fat,

    /// <summary>A Linux file system (MBR type 83, GPT "Linux filesystem").</summary>
    Linux,
}

/// <summary>Reads the partition table of a disk image: MBR, GPT, or a FAT file system without one.</summary>
public static class PartitionTable
{
    private const int Sector = 512;
    private static readonly Guid GptBasicData = new("EBD0A0A2-B9E5-4433-87C0-68B6B72699C7");
    private static readonly Guid GptLinuxFilesystem = new("0FC63DAF-8483-4772-8E79-3D69D8477DE4");
    private static readonly Guid GptEfiSystem = new("C12A7328-F81F-11D2-BA4B-00A0C93EC93B");

    /// <summary>Partitions in table order; empty when the image has neither a table nor a bare FAT file system.</summary>
    public static IReadOnlyList<DiskPartition> Read(Stream disk)
    {
        ArgumentNullException.ThrowIfNull(disk);
        var length = disk.Length;
        var mbr = new byte[Sector];
        if (length < Sector || !ReadAt(disk, 0, mbr))
        {
            return [];
        }

        var result = new List<DiskPartition>();
        if (mbr[510] == 0x55 && mbr[511] == 0xAA)
        {
            for (var i = 0; i < 4; i++)
            {
                var entry = mbr.AsSpan(446 + (16 * i), 16);
                var type = entry[4];
                long start = BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]);
                long count = BinaryPrimitives.ReadUInt32LittleEndian(entry[12..]);
                if (type == 0xEE)
                {
                    return ReadGpt(disk, length);
                }

                // A partition must start inside the image (the last one may be cut short in a trimmed image).
                if (type != 0 && count > 0 && start > 0 && start * Sector < length)
                {
                    result.Add(new DiskPartition(i + 1, MbrKind(type), start * Sector, Math.Min(count * Sector, length - (start * Sector))));
                }
            }
        }

        if (result.Count == 0 && FatVolume.LooksLikeBootSector(mbr))
        {
            // "Superfloppy": a FAT file system written to the whole card.
            result.Add(new DiskPartition(1, PartitionKind.Fat, 0, length));
        }

        return result;
    }

    private static List<DiskPartition> ReadGpt(Stream disk, long length)
    {
        var result = new List<DiskPartition>();
        var header = new byte[Sector];
        if (!ReadAt(disk, Sector, header) || !header.AsSpan(0, 8).SequenceEqual("EFI PART"u8))
        {
            return result;
        }

        var entriesLba = (long)BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(72));
        var count = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(80));
        var size = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(84));
        if (size < 128 || size > 4096 || count > 1024)
        {
            return result;
        }

        var table = new byte[count * size];
        if (!ReadAt(disk, entriesLba * Sector, table))
        {
            return result;
        }

        for (var i = 0; i < count; i++)
        {
            var entry = table.AsSpan((int)(i * size), (int)size);
            var type = new Guid(entry[..16]);
            if (type == Guid.Empty)
            {
                continue;
            }

            var first = (long)BinaryPrimitives.ReadUInt64LittleEndian(entry[32..]);
            var last = (long)BinaryPrimitives.ReadUInt64LittleEndian(entry[40..]);
            if (first <= 0 || last < first || first * Sector >= length)
            {
                continue;
            }

            var kind = type == GptBasicData || type == GptEfiSystem ? PartitionKind.Fat
                : type == GptLinuxFilesystem ? PartitionKind.Linux
                : PartitionKind.Other;
            result.Add(new DiskPartition(i + 1, kind, first * Sector, Math.Min((last - first + 1) * Sector, length - (first * Sector))));
        }

        return result;
    }

    private static PartitionKind MbrKind(byte type) => type switch
    {
        0x01 or 0x04 or 0x06 or 0x0B or 0x0C or 0x0E => PartitionKind.Fat,
        0x83 => PartitionKind.Linux,
        _ => PartitionKind.Other,
    };

    internal static bool ReadAt(Stream stream, long offset, byte[] buffer)
    {
        if (offset < 0 || offset + buffer.Length > stream.Length)
        {
            return false;
        }

        stream.Position = offset;
        stream.ReadExactly(buffer);
        return true;
    }
}
