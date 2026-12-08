using System.Buffers.Binary;
using System.Text;

namespace QemuLauncher.Core.Boards;

/// <summary>Legacy U-Boot image ("uImage", "uramdisk.image.gz", "boot.scr"): a 64-byte header before the data.</summary>
public static class UBootImage
{
    public const uint Magic = 0x27051956;
    public const int HeaderSize = 64;

    public const byte TypeKernel = 2;
    public const byte TypeRamdisk = 3;
    public const byte TypeMulti = 4;
    public const byte TypeScript = 6;
    public const byte TypeFirmware = 5;

    /// <summary>Operating system "U-Boot" (header byte 28), as U-Boot's build marks u-boot.img.</summary>
    public const byte OsUBoot = 17;

    /// <summary>The header of U-Boot proper: a legacy image of type firmware for OS U-Boot.</summary>
    public static bool IsUBootFirmware(ReadOnlySpan<byte> data) =>
        IsUImage(data) && data[30] == TypeFirmware && data[28] == OsUBoot;

    /// <summary>
    /// U-Boot proper as U-Boot's SPL loads it from the card: u-boot.img as a legacy image (type firmware,
    /// OS U-Boot, not compressed) with its load and entry addresses. Null for anything else (a FIT is read by the caller).
    /// </summary>
    public static LoadableImage? Firmware(byte[] data, string? name)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (!IsUBootFirmware(data) || data[31] != 0)
        {
            return null;
        }

        var size = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(12));
        if (size == 0 || size > data.Length - HeaderSize)
        {
            return null;
        }

        return new LoadableImage(
            name,
            data.AsSpan(HeaderSize, (int)size).ToArray(),
            BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(16)),
            BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(20)));
    }

    public static bool IsUImage(ReadOnlySpan<byte> data) =>
        data.Length >= HeaderSize && BinaryPrimitives.ReadUInt32BigEndian(data) == Magic;

    /// <summary>Image type (header byte 30): kernel, ramdisk, script…; null when it is not a U-Boot image.</summary>
    public static byte? Type(ReadOnlySpan<byte> data) => IsUImage(data) ? data[30] : null;

    /// <summary>
    /// The text of a U-Boot script image (mkimage -T script): the data is a list of sizes ending with 0,
    /// then the script. Plain text files (a boot.cmd) are returned as they are.
    /// </summary>
    public static string? ScriptText(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (!IsUImage(data))
        {
            return LooksLikeText(data) ? Encoding.UTF8.GetString(data) : null;
        }

        if (data[30] != TypeScript)
        {
            return null;
        }

        var dataSize = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(12)), (uint)(data.Length - HeaderSize));
        var pos = HeaderSize;
        var end = HeaderSize + dataSize;
        var first = -1;
        while (pos + 4 <= end)
        {
            var size = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos));
            pos += 4;
            if (size == 0)
            {
                break;
            }

            if (first < 0)
            {
                first = size;
            }
        }

        if (first <= 0 || pos >= end)
        {
            return null;
        }

        var text = Encoding.UTF8.GetString(data, pos, Math.Min(first, end - pos));
        return text.TrimEnd('\0');
    }

    private static bool LooksLikeText(byte[] data) =>
        data.Length > 0 && data.Length < 1 << 20 && !data.Take(4096).Any(b => b == 0 || (b < 0x09));
}
