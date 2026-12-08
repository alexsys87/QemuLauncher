using System.Buffers.Binary;
using System.Text;

namespace QemuLauncher.Core.Boards;

/// <summary>Where the Zynq-7000 FSBL sends a partition of BOOT.BIN (partition attributes, bits 4..7).</summary>
public enum BootImageDestination
{
    None = 0,

    /// <summary>The processing system: memory of the ARM cores (FSBL, U-Boot, data such as system.dtb).</summary>
    Ps = 1,

    /// <summary>The programmable logic: the bitstream.</summary>
    Pl = 2,

    Internal = 3,
}

/// <summary>A partition of BOOT.BIN, as the partition header table describes it.</summary>
/// <param name="Name">Name of its image ("u-boot.elf"), or null when the file has no image header table.</param>
/// <param name="Offset">Byte offset of the data in BOOT.BIN.</param>
/// <param name="Length">Length of the data in bytes.</param>
/// <param name="ImageHeaderOffset">Groups the sections of one image (an ELF with several segments).</param>
public sealed record BootImagePartition(
    string? Name,
    uint LoadAddress,
    uint ExecAddress,
    BootImageDestination Destination,
    long Offset,
    long Length,
    uint ImageHeaderOffset,
    bool IsEncrypted);

/// <summary>
/// Reader of the Zynq-7000 boot image (BOOT.BIN, UG585 "Boot Header", made by bootgen): the boot header,
/// the image header table (image names) and the partition header table. The BootROM loads the first
/// partition, the FSBL, into on-chip memory; the FSBL loads the bitstream into the PL and the other
/// partitions into DDR, then starts the one it hands off to, normally U-Boot.
/// </summary>
public sealed class ZynqBootImage
{
    private const uint WidthDetection = 0xAA995566;
    private const uint ImageIdentification = 0x584C4E58; // "XNLX"
    private const int PartitionHeaderSize = 0x40;
    private const int MaxPartitions = 32;

    /// <summary>Gaps between the sections of one image are filled with zeros up to this size.</summary>
    private const long MaxMergedSize = 64L << 20;

    private ZynqBootImage(IReadOnlyList<BootImagePartition> partitions, bool isEncrypted, bool isZynqMp)
    {
        Partitions = partitions;
        IsEncrypted = isEncrypted;
        IsZynqMp = isZynqMp;
    }

    /// <summary>
    /// A Zynq UltraScale+ boot image (same header words): its FSBL is loaded into the OCM at 0xFFFC0000,
    /// a Zynq-7000 one at 0.
    /// </summary>
    public bool IsZynqMp { get; }

    /// <summary>The partitions in the order of the partition header table; the FSBL is the first.</summary>
    public IReadOnlyList<BootImagePartition> Partitions { get; }

    /// <summary>The boot header names an AES key source: the partitions cannot be used without the key.</summary>
    public bool IsEncrypted { get; }

    /// <summary>The boot header's width detection word and "XNLX" identification are there.</summary>
    public static bool IsBootImage(ReadOnlySpan<byte> data) =>
        data.Length >= 0xA0
        && BinaryPrimitives.ReadUInt32LittleEndian(data[0x20..]) == WidthDetection
        && BinaryPrimitives.ReadUInt32LittleEndian(data[0x24..]) == ImageIdentification;

    /// <summary>Reads the tables of <paramref name="data"/>; null when it is not a Zynq-7000 boot image.</summary>
    public static ZynqBootImage? Parse(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (!IsBootImage(data))
        {
            return null;
        }

        var keySource = ReadUInt32(data, 0x28);
        var imageHeaderTable = ReadUInt32(data, 0x98);
        var partitionTable = ReadUInt32(data, 0x9C);

        // Image names, keyed by the partition header each image starts at (word offset).
        var names = new Dictionary<uint, string>();
        if (imageHeaderTable != 0 && imageHeaderTable + 0x14 <= data.Length)
        {
            if (partitionTable == 0)
            {
                partitionTable = ReadUInt32(data, (int)imageHeaderTable + 0x08) * 4;
            }

            var next = ReadUInt32(data, (int)imageHeaderTable + 0x0C);
            for (var i = 0; next != 0 && i < MaxPartitions && next * 4L + 0x10 <= data.Length; i++)
            {
                var at = (int)(next * 4);
                names.TryAdd(ReadUInt32(data, at + 4), ReadName(data, at + 0x10));
                next = ReadUInt32(data, at);
            }
        }

        if (partitionTable == 0)
        {
            partitionTable = 0xC80; // bootgen's place for it in images without a header table
        }

        var partitions = new List<BootImagePartition>();
        string? currentName = null;
        uint previousImageHeader = 0;
        for (var i = 0; i < MaxPartitions; i++)
        {
            long at = partitionTable + (long)i * PartitionHeaderSize;
            if (at + PartitionHeaderSize > data.Length)
            {
                break;
            }

            var header = data.AsSpan((int)at, PartitionHeaderSize);
            var encryptedWords = BinaryPrimitives.ReadUInt32LittleEndian(header);
            var plainWords = BinaryPrimitives.ReadUInt32LittleEndian(header[0x04..]);
            var totalWords = BinaryPrimitives.ReadUInt32LittleEndian(header[0x08..]);
            var dataWords = BinaryPrimitives.ReadUInt32LittleEndian(header[0x14..]);

            // The table ends with a header of zeros (its checksum is 0xFFFFFFFF).
            if (totalWords == 0 && dataWords == 0)
            {
                break;
            }

            var attributes = BinaryPrimitives.ReadUInt32LittleEndian(header[0x18..]);
            var imageHeader = BinaryPrimitives.ReadUInt32LittleEndian(header[0x24..]);
            var headerWord = (uint)(at / 4);
            if (names.TryGetValue(headerWord, out var name))
            {
                currentName = name;
            }
            else if (imageHeader == 0 || imageHeader != previousImageHeader)
            {
                currentName = null;
            }

            previousImageHeader = imageHeader;

            partitions.Add(new BootImagePartition(
                currentName,
                BinaryPrimitives.ReadUInt32LittleEndian(header[0x0C..]),
                BinaryPrimitives.ReadUInt32LittleEndian(header[0x10..]),
                (BootImageDestination)((attributes >> 4) & 0xF),
                dataWords * 4L,
                plainWords * 4L,
                imageHeader,
                keySource != 0 || encryptedWords != plainWords));
        }

        return new ZynqBootImage(partitions, keySource != 0, ReadUInt32(data, 0x38) >= 0xFFFC0000);
    }

    /// <summary>
    /// The image the FSBL hands off to, normally U-Boot: a partition for the processing system with an
    /// execution address, other than the FSBL. One named "u-boot…" wins; data such as system.dtb (no
    /// execution address) never counts. All sections of that image are returned, in table order.
    /// </summary>
    public IReadOnlyList<BootImagePartition> FindHandoff()
    {
        var candidates = Partitions
            .Skip(1) // the FSBL
            .Where(p => p.Destination == BootImageDestination.Ps && p.ExecAddress != 0)
            .ToList();
        var chosen = candidates.FirstOrDefault(p => p.Name is { } n && IsUBootName(n)) ?? candidates.FirstOrDefault();
        if (chosen is null)
        {
            return [];
        }

        return chosen.ImageHeaderOffset == 0
            ? [chosen]
            : Partitions.Where(p => p.ImageHeaderOffset == chosen.ImageHeaderOffset && p.Destination == BootImageDestination.Ps).ToList();
    }

    /// <summary>
    /// The handoff image (<see cref="FindHandoff"/>) as one block of memory: its sections at their load
    /// addresses, gaps filled with zeros. Null when there is none, it is encrypted or out of the file.
    /// </summary>
    public LoadableImage? ExtractHandoff(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var sections = FindHandoff();
        if (sections.Count == 0 || sections.Any(s => s.IsEncrypted || s.Offset + s.Length > data.Length || s.Length <= 0))
        {
            return null;
        }

        var start = sections.Min(s => (long)s.LoadAddress);
        var end = sections.Max(s => s.LoadAddress + s.Length);
        if (end - start > MaxMergedSize)
        {
            // Sections far apart: only the one that is started.
            sections = [sections[0]];
            start = sections[0].LoadAddress;
            end = start + sections[0].Length;
        }

        var image = new byte[end - start];
        foreach (var section in sections)
        {
            Array.Copy(data, section.Offset, image, section.LoadAddress - start, section.Length);
        }

        return new LoadableImage(sections[0].Name, image, (uint)start, sections[0].ExecAddress);
    }

    /// <summary>
    /// The other partitions the FSBL copies into memory before it hands off: those for the processing
    /// system that are not the FSBL nor part of the handoff image, such as system.dtb at 0x100000, where
    /// U-Boot of PetaLinux 2020+ looks for its device tree first. Encrypted ones are left out.
    /// </summary>
    public IReadOnlyList<LoadableImage> ExtractFsblLoads(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var handoff = FindHandoff();
        return Partitions
            .Skip(1)
            .Where(p => p.Destination == BootImageDestination.Ps && !handoff.Contains(p) && !p.IsEncrypted
                        && p.Length > 0 && p.Length <= MaxMergedSize && p.Offset + p.Length <= data.Length)
            .Select(p => new LoadableImage(p.Name, data.AsSpan((int)p.Offset, (int)p.Length).ToArray(), p.LoadAddress, p.ExecAddress))
            .ToList();
    }

    /// <summary>A device tree loaded by the FSBL (PetaLinux 2020+: system.dtb at 0x100000), or null.</summary>
    public LoadableImage? FindDeviceTree(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        foreach (var p in Partitions.Skip(1))
        {
            if (p.Destination == BootImageDestination.Ps && p.ExecAddress == 0 && !p.IsEncrypted && p.Length >= 0x28
                && p.Offset + p.Length <= data.Length && BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan((int)p.Offset)) == 0xD00DFEED)
            {
                var size = Math.Min(p.Length, BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan((int)p.Offset + 4)));
                return new LoadableImage(p.Name, data.AsSpan((int)p.Offset, (int)size).ToArray(), p.LoadAddress, 0);
            }
        }

        return null;
    }

    private static bool IsUBootName(string name) =>
        name.Contains("u-boot", StringComparison.OrdinalIgnoreCase) || name.Contains("uboot", StringComparison.OrdinalIgnoreCase);

    private static uint ReadUInt32(byte[] data, int offset) =>
        offset >= 0 && offset + 4 <= data.Length ? BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset)) : 0;

    /// <summary>bootgen stores the name four characters per word, each word big-endian, ending with a zero.</summary>
    private static string ReadName(byte[] data, int offset)
    {
        var name = new StringBuilder();
        for (var at = offset; at + 4 <= data.Length && name.Length < 256; at += 4)
        {
            for (var i = 3; i >= 0; i--)
            {
                var c = data[at + i];
                if (c == 0)
                {
                    return name.ToString();
                }

                name.Append((char)c);
            }
        }

        return name.ToString();
    }
}

/// <summary>A raw image to put into guest memory at <see cref="LoadAddress"/> and start at <see cref="EntryAddress"/>.</summary>
public sealed record LoadableImage(string? Name, byte[] Data, uint LoadAddress, uint EntryAddress);
