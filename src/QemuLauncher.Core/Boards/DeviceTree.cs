using System.Buffers.Binary;
using System.Text;

namespace QemuLauncher.Core.Boards;

/// <summary>A node of a flattened device tree.</summary>
public sealed class DtNode
{
    public DtNode(string name) => Name = name;

    /// <summary>Full name with the unit address: "serial@e0001000"; "" for the root.</summary>
    public string Name { get; }

    public Dictionary<string, byte[]> Properties { get; } = new(StringComparer.Ordinal);

    /// <summary>Where each property's value starts in the blob, so a value can be patched in place.</summary>
    public Dictionary<string, int> PropertyOffsets { get; } = new(StringComparer.Ordinal);

    public List<DtNode> Children { get; } = [];

    /// <summary>The unit address after '@' ("e0001000"), or null.</summary>
    public string? UnitAddress => Name.IndexOf('@', StringComparison.Ordinal) is var at and >= 0 ? Name[(at + 1)..] : null;

    /// <summary>A child by full name ("kernel@1") or, when no '@' is given, by name without the unit address.</summary>
    public DtNode? Child(string name) =>
        Children.FirstOrDefault(c => c.Name == name)
        ?? (name.Contains('@', StringComparison.Ordinal) ? null : Children.FirstOrDefault(c => c.Name.Split('@')[0] == name));

    public byte[]? Get(string property) => Properties.TryGetValue(property, out var value) ? value : null;

    /// <summary>The first string of a string property, or null.</summary>
    public string? GetString(string property) => Get(property) is { } value && DeviceTree.Strings(value) is [var first, ..] ? first : null;

    public uint? GetUInt32(string property) => Get(property) is { Length: >= 4 } value ? BinaryPrimitives.ReadUInt32BigEndian(value) : null;
}

/// <summary>
/// Parser of flattened device trees (.dtb). FIT images (image.ub) use the same format, with the kernel,
/// device tree and ramdisk stored as properties under /images.
/// </summary>
public static class DeviceTree
{
    public const uint Magic = 0xD00DFEED;

    private const uint BeginNode = 1;
    private const uint EndNode = 2;
    private const uint Prop = 3;
    private const uint Nop = 4;
    private const uint End = 9;

    public static bool IsDeviceTree(ReadOnlySpan<byte> data) =>
        data.Length >= 40 && BinaryPrimitives.ReadUInt32BigEndian(data) == Magic;

    /// <summary>The "totalsize" field: where the tree ends (external FIT data follows it).</summary>
    public static int TotalSize(ReadOnlySpan<byte> data) => (int)BinaryPrimitives.ReadUInt32BigEndian(data[4..]);

    /// <summary>Parses a .dtb or FIT image; throws <see cref="InvalidDataException"/> when it is not one.</summary>
    public static DtNode Parse(byte[] blob)
    {
        ArgumentNullException.ThrowIfNull(blob);
        if (!IsDeviceTree(blob))
        {
            throw new InvalidDataException("Not a flattened device tree.");
        }

        var structOffset = (int)BinaryPrimitives.ReadUInt32BigEndian(blob.AsSpan(8));
        var stringsOffset = (int)BinaryPrimitives.ReadUInt32BigEndian(blob.AsSpan(12));
        if (structOffset <= 0 || structOffset >= blob.Length || stringsOffset <= 0 || stringsOffset >= blob.Length)
        {
            throw new InvalidDataException("Damaged device tree header.");
        }

        var stack = new Stack<DtNode>();
        DtNode? root = null;
        var pos = structOffset;
        try
        {
            while (true)
            {
                var token = BinaryPrimitives.ReadUInt32BigEndian(blob.AsSpan(pos));
                pos += 4;
                switch (token)
                {
                    case BeginNode:
                    {
                        var end = Array.IndexOf(blob, (byte)0, pos);
                        if (end < 0)
                        {
                            throw new InvalidDataException("Damaged device tree: unterminated node name.");
                        }

                        var node = new DtNode(Encoding.UTF8.GetString(blob, pos, end - pos));
                        pos = Align(end + 1);
                        if (stack.Count == 0)
                        {
                            root ??= node;
                        }
                        else
                        {
                            stack.Peek().Children.Add(node);
                        }

                        stack.Push(node);
                        break;
                    }

                    case EndNode:
                        if (stack.Count == 0)
                        {
                            throw new InvalidDataException("Damaged device tree: unbalanced nodes.");
                        }

                        stack.Pop();
                        break;

                    case Prop:
                    {
                        var length = (int)BinaryPrimitives.ReadUInt32BigEndian(blob.AsSpan(pos));
                        var nameOffset = (int)BinaryPrimitives.ReadUInt32BigEndian(blob.AsSpan(pos + 4));
                        pos += 8;
                        if (stack.Count == 0 || length < 0 || pos + length > blob.Length)
                        {
                            throw new InvalidDataException("Damaged device tree: bad property.");
                        }

                        var nameStart = stringsOffset + nameOffset;
                        var nameEnd = Array.IndexOf(blob, (byte)0, nameStart);
                        if (nameEnd < 0)
                        {
                            throw new InvalidDataException("Damaged device tree: bad property name.");
                        }

                        var propertyName = Encoding.UTF8.GetString(blob, nameStart, nameEnd - nameStart);
                        stack.Peek().Properties[propertyName] = blob.AsSpan(pos, length).ToArray();
                        stack.Peek().PropertyOffsets[propertyName] = pos;
                        pos = Align(pos + length);
                        break;
                    }

                    case Nop:
                        break;

                    case End:
                        return root ?? throw new InvalidDataException("Empty device tree.");

                    default:
                        throw new InvalidDataException($"Damaged device tree: token {token}.");
                }
            }
        }
        catch (ArgumentOutOfRangeException ex)
        {
            throw new InvalidDataException("Damaged device tree: it ends too early.", ex);
        }
    }

    /// <summary>A node by absolute path ("/chosen", "/amba/serial@e0001000"); unit addresses may be omitted.</summary>
    public static DtNode? Find(DtNode root, string path)
    {
        ArgumentNullException.ThrowIfNull(root);
        var node = root;
        foreach (var part in (path ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            node = node.Child(part);
            if (node is null)
            {
                return null;
            }
        }

        return node;
    }

    /// <summary>
    /// Follows an alias ("serial0") or returns the node of an absolute path; handles "serial0:115200n8"
    /// as written in /chosen/stdout-path.
    /// </summary>
    public static DtNode? Resolve(DtNode root, string? pathOrAlias)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (string.IsNullOrWhiteSpace(pathOrAlias))
        {
            return null;
        }

        var path = pathOrAlias.Split(':')[0].Trim();
        if (!path.StartsWith('/'))
        {
            path = Find(root, "/aliases")?.GetString(path) ?? string.Empty;
        }

        return path.StartsWith('/') ? Find(root, path) : null;
    }

    /// <summary>All nodes, depth first.</summary>
    public static IEnumerable<DtNode> All(DtNode root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var stack = new Stack<DtNode>([root]);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            yield return node;
            for (var i = node.Children.Count - 1; i >= 0; i--)
            {
                stack.Push(node.Children[i]);
            }
        }
    }

    /// <summary>The node whose "phandle" (or old "linux,phandle") is <paramref name="phandle"/>.</summary>
    public static DtNode? ByPhandle(DtNode root, uint phandle) =>
        All(root).FirstOrDefault(n => (n.GetUInt32("phandle") ?? n.GetUInt32("linux,phandle")) == phandle);

    /// <summary>The strings of a string-list property (NUL-separated).</summary>
    public static IReadOnlyList<string> Strings(byte[] value) =>
        Encoding.UTF8.GetString(value ?? []).Split('\0', StringSplitOptions.RemoveEmptyEntries);

    private static int Align(int value) => (value + 3) & ~3;
}
