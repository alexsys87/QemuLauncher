using System.Buffers.Binary;
using System.Text;

namespace QemuLauncher.Core.Boards;

/// <summary>A file or folder of a FAT volume.</summary>
public sealed record FatEntry(string Name, bool IsDirectory, uint FirstCluster, long Size);

/// <summary>
/// Read-only FAT12/16/32 reader for a partition inside a disk image (long file names included): enough
/// to take the kernel, device tree and boot script from an SD card's boot partition.
/// </summary>
public sealed class FatVolume
{
    /// <summary>Files larger than this are not read into memory.</summary>
    public const long MaxFileSize = 1L << 30;

    private readonly Stream _disk;
    private readonly int _bytesPerSector;
    private readonly int _clusterSize;
    private readonly int _fatBits;
    private readonly byte[] _fat;
    private readonly long _rootDirOffset;
    private readonly int _rootDirBytes;
    private readonly uint _rootCluster;
    private readonly long _dataOffset;
    private readonly uint _clusterCount;

    private FatVolume(Stream disk, int bytesPerSector, int clusterSize, int fatBits, byte[] fat, long rootDirOffset, int rootDirBytes, uint rootCluster, long dataOffset, uint clusterCount)
    {
        _disk = disk;
        _bytesPerSector = bytesPerSector;
        _clusterSize = clusterSize;
        _fatBits = fatBits;
        _fat = fat;
        _rootDirOffset = rootDirOffset;
        _rootDirBytes = rootDirBytes;
        _rootCluster = rootCluster;
        _dataOffset = dataOffset;
        _clusterCount = clusterCount;
    }

    /// <summary>12, 16 or 32.</summary>
    public int FatBits => _fatBits;

    /// <summary>A sector with a plausible FAT BIOS parameter block.</summary>
    public static bool LooksLikeBootSector(ReadOnlySpan<byte> sector)
    {
        if (sector.Length < 512 || sector[510] != 0x55 || sector[511] != 0xAA || (sector[0] != 0xEB && sector[0] != 0xE9))
        {
            return false;
        }

        int bytesPerSector = BinaryPrimitives.ReadUInt16LittleEndian(sector[11..]);
        int sectorsPerCluster = sector[13];
        int reserved = BinaryPrimitives.ReadUInt16LittleEndian(sector[14..]);
        int fats = sector[16];
        return bytesPerSector is 512 or 1024 or 2048 or 4096
               && sectorsPerCluster > 0 && (sectorsPerCluster & (sectorsPerCluster - 1)) == 0
               && reserved > 0 && fats is 1 or 2;
    }

    /// <summary>Opens the FAT file system at <paramref name="offset"/>; null when there is none.</summary>
    public static FatVolume? TryOpen(Stream disk, long offset)
    {
        ArgumentNullException.ThrowIfNull(disk);
        var boot = new byte[512];
        if (!PartitionTable.ReadAt(disk, offset, boot) || !LooksLikeBootSector(boot))
        {
            return null;
        }

        int bytesPerSector = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(11));
        int sectorsPerCluster = boot[13];
        int reserved = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(14));
        int fats = boot[16];
        int rootEntries = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(17));
        long totalSectors = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(19));
        if (totalSectors == 0)
        {
            totalSectors = BinaryPrimitives.ReadUInt32LittleEndian(boot.AsSpan(32));
        }

        long fatSectors = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(22));
        if (fatSectors == 0)
        {
            fatSectors = BinaryPrimitives.ReadUInt32LittleEndian(boot.AsSpan(36));
        }

        long rootDirSectors = ((rootEntries * 32L) + bytesPerSector - 1) / bytesPerSector;
        long firstDataSector = reserved + (fats * fatSectors) + rootDirSectors;
        if (totalSectors <= firstDataSector || fatSectors == 0)
        {
            return null;
        }

        var clusterCount = (uint)((totalSectors - firstDataSector) / sectorsPerCluster);
        var fatBits = clusterCount < 4085 ? 12 : clusterCount < 65525 ? 16 : 32;
        var fatBytes = fatSectors * bytesPerSector;
        if (fatBytes > 256L << 20)
        {
            return null;
        }

        var fat = new byte[fatBytes];
        if (!PartitionTable.ReadAt(disk, offset + ((long)reserved * bytesPerSector), fat))
        {
            return null;
        }

        var rootDirOffset = offset + ((reserved + (fats * fatSectors)) * bytesPerSector);
        var rootCluster = fatBits == 32 ? BinaryPrimitives.ReadUInt32LittleEndian(boot.AsSpan(44)) : 0;
        return new FatVolume(
            disk,
            bytesPerSector,
            sectorsPerCluster * bytesPerSector,
            fatBits,
            fat,
            rootDirOffset,
            (int)(rootDirSectors * bytesPerSector),
            rootCluster,
            offset + (firstDataSector * bytesPerSector),
            clusterCount);
    }

    /// <summary>Entries of a folder ("/" or "", "boot", "/boot/dtbs"); empty when the folder does not exist.</summary>
    public IReadOnlyList<FatEntry> List(string? path = null)
    {
        var parts = Split(path);
        var entries = ReadDirectory(null);
        foreach (var part in parts)
        {
            var dir = entries.FirstOrDefault(e => e.IsDirectory && string.Equals(e.Name, part, StringComparison.OrdinalIgnoreCase));
            if (dir is null)
            {
                return [];
            }

            entries = ReadDirectory(dir);
        }

        return entries;
    }

    /// <summary>A file or folder by path ("zImage", "/boot/devicetree.dtb"), compared without case.</summary>
    public FatEntry? Find(string path)
    {
        var parts = Split(path);
        if (parts.Length == 0)
        {
            return null;
        }

        var folder = string.Join('/', parts[..^1]);
        return List(folder).FirstOrDefault(e => string.Equals(e.Name, parts[^1], StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The whole file.</summary>
    public byte[] ReadAll(FatEntry file)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (file.IsDirectory)
        {
            throw new InvalidOperationException($"{file.Name} is a folder.");
        }

        if (file.Size > MaxFileSize)
        {
            throw new InvalidDataException($"{file.Name} is too large ({file.Size} bytes).");
        }

        var result = new byte[file.Size];
        var done = 0;
        foreach (var cluster in Chain(file.FirstCluster))
        {
            if (done >= result.Length)
            {
                break;
            }

            var count = (int)Math.Min(_clusterSize, result.Length - done);
            _disk.Position = ClusterOffset(cluster);
            _disk.ReadExactly(result, done, count);
            done += count;
        }

        if (done < result.Length)
        {
            throw new InvalidDataException($"{file.Name}: the cluster chain ends before the end of the file.");
        }

        return result;
    }

    /// <summary>The first bytes of a file (fewer when the file is shorter, at most one cluster).</summary>
    public byte[] ReadStart(FatEntry file, int count)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (file.IsDirectory || file.FirstCluster < 2 || file.FirstCluster >= _clusterCount + 2)
        {
            return [];
        }

        var result = new byte[(int)Math.Min(Math.Min(count, _clusterSize), file.Size)];
        var offset = ClusterOffset(file.FirstCluster);
        if (offset + result.Length > _disk.Length)
        {
            return [];
        }

        _disk.Position = offset;
        _disk.ReadExactly(result);
        return result;
    }

    private static string[] Split(string? path) =>
        (path ?? string.Empty).Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);

    private long ClusterOffset(uint cluster) => _dataOffset + ((long)(cluster - 2) * _clusterSize);

    private IEnumerable<uint> Chain(uint first)
    {
        var cluster = first;
        for (uint guard = 0; cluster >= 2 && cluster < _clusterCount + 2 && guard <= _clusterCount; guard++)
        {
            yield return cluster;
            cluster = Next(cluster);
        }
    }

    private uint Next(uint cluster)
    {
        switch (_fatBits)
        {
            case 12:
            {
                var index = (int)(cluster + (cluster / 2));
                if (index + 1 >= _fat.Length)
                {
                    return 0;
                }

                var value = BinaryPrimitives.ReadUInt16LittleEndian(_fat.AsSpan(index));
                var next = (cluster & 1) != 0 ? (uint)(value >> 4) : (uint)(value & 0xFFF);
                return next >= 0xFF7 ? 0 : next;
            }

            case 16:
            {
                var index = (int)(cluster * 2);
                if (index + 1 >= _fat.Length)
                {
                    return 0;
                }

                uint next = BinaryPrimitives.ReadUInt16LittleEndian(_fat.AsSpan(index));
                return next >= 0xFFF7 ? 0 : next;
            }

            default:
            {
                var index = (long)cluster * 4;
                if (index + 3 >= _fat.Length)
                {
                    return 0;
                }

                var next = BinaryPrimitives.ReadUInt32LittleEndian(_fat.AsSpan((int)index)) & 0x0FFFFFFF;
                return next >= 0x0FFFFFF7 ? 0 : next;
            }
        }
    }

    private List<FatEntry> ReadDirectory(FatEntry? folder)
    {
        byte[] data;
        if (folder is null && _fatBits != 32)
        {
            data = new byte[_rootDirBytes];
            _disk.Position = _rootDirOffset;
            _disk.ReadExactly(data);
        }
        else
        {
            var first = folder?.FirstCluster ?? _rootCluster;
            using var buffer = new MemoryStream();
            var cluster = new byte[_clusterSize];
            foreach (var c in Chain(first))
            {
                _disk.Position = ClusterOffset(c);
                _disk.ReadExactly(cluster);
                buffer.Write(cluster);
                if (buffer.Length > 16 << 20)
                {
                    break;
                }
            }

            data = buffer.ToArray();
        }

        return ParseDirectory(data);
    }

    private static List<FatEntry> ParseDirectory(byte[] data)
    {
        var result = new List<FatEntry>();
        var longName = new SortedDictionary<int, string>();
        byte longChecksum = 0;
        for (var pos = 0; pos + 32 <= data.Length; pos += 32)
        {
            var e = data.AsSpan(pos, 32);
            if (e[0] == 0x00)
            {
                break;
            }

            if (e[0] == 0xE5)
            {
                longName.Clear();
                continue;
            }

            var attributes = e[11];
            if (attributes == 0x0F)
            {
                if ((e[0] & 0x40) != 0)
                {
                    longName.Clear();
                }

                longChecksum = e[13];
                longName[e[0] & 0x1F] = LongNamePart(e);
                continue;
            }

            if ((attributes & 0x08) != 0)
            {
                longName.Clear();
                continue; // volume label
            }

            var shortName = ShortName(e);
            var name = longName.Count > 0 && Checksum(e[..11]) == longChecksum
                ? string.Concat(longName.Values)
                : shortName;
            longName.Clear();
            if (name is "." or "..")
            {
                continue;
            }

            var cluster = ((uint)BinaryPrimitives.ReadUInt16LittleEndian(e[20..]) << 16) | BinaryPrimitives.ReadUInt16LittleEndian(e[26..]);
            result.Add(new FatEntry(name, (attributes & 0x10) != 0, cluster, BinaryPrimitives.ReadUInt32LittleEndian(e[28..])));
        }

        return result;
    }

    private static string LongNamePart(ReadOnlySpan<byte> e)
    {
        var chars = new StringBuilder(13);
        foreach (var (start, count) in new[] { (1, 5), (14, 6), (28, 2) })
        {
            for (var i = 0; i < count; i++)
            {
                var c = (char)BinaryPrimitives.ReadUInt16LittleEndian(e[(start + (2 * i))..]);
                if (c is '\0' or '￿')
                {
                    return chars.ToString();
                }

                chars.Append(c);
            }
        }

        return chars.ToString();
    }

    private static string ShortName(ReadOnlySpan<byte> e)
    {
        var raw = e[..11].ToArray();
        if (raw[0] == 0x05)
        {
            raw[0] = 0xE5;
        }

        var baseName = Encoding.Latin1.GetString(raw, 0, 8).TrimEnd();
        var extension = Encoding.Latin1.GetString(raw, 8, 3).TrimEnd();

        // Windows NT / Linux keep the case of all-lower-case 8.3 names in byte 12.
        if ((e[12] & 0x08) != 0)
        {
            baseName = baseName.ToLowerInvariant();
        }

        if ((e[12] & 0x10) != 0)
        {
            extension = extension.ToLowerInvariant();
        }

        return extension.Length == 0 ? baseName : baseName + "." + extension;
    }

    private static byte Checksum(ReadOnlySpan<byte> shortName)
    {
        byte sum = 0;
        foreach (var b in shortName)
        {
            sum = (byte)(((sum & 1) << 7) + (sum >> 1) + b);
        }

        return sum;
    }
}
