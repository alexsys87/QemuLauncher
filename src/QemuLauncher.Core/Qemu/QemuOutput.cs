using System.Text.RegularExpressions;
using QemuLauncher.Core.Machines;

namespace QemuLauncher.Core.Qemu;

public sealed record QemuChoice(string Name, string Description);

/// <summary>Parses what qemu-system prints for --version, -machine help and -cpu help.</summary>
public static partial class QemuOutput
{
    private static readonly string[] CpuListPrefixes = ["x86", "PowerPC", "s390x", "Sparc"];

    /// <summary>"QEMU emulator version 9.2.0 (v9.2.0-…)" → "9.2.0".</summary>
    public static string? ParseVersion(string? output)
    {
        var match = output is null ? Match.Empty : VersionLine().Match(output);
        return match.Success ? match.Groups["v"].Value : null;
    }

    /// <summary>Machines from "-machine help" in the order QEMU prints them (without "none").</summary>
    public static IReadOnlyList<QemuChoice> ParseMachines(string? output)
    {
        var result = new List<QemuChoice>();
        foreach (var line in Lines(output))
        {
            if (line.EndsWith(':') || char.IsWhiteSpace(line[0]))
            {
                continue;
            }

            var parts = line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (Name().IsMatch(parts[0]) && parts[0] != "none" && !result.Any(r => r.Name == parts[0]))
            {
                result.Add(new QemuChoice(parts[0], parts.Length > 1 ? parts[1] : string.Empty));
            }
        }

        return result;
    }

    /// <summary>CPU models from "-cpu help" (formats differ between architectures).</summary>
    public static IReadOnlyList<QemuChoice> ParseCpus(string? output)
    {
        var result = new List<QemuChoice>();
        foreach (var raw in Lines(output))
        {
            var line = raw.Trim();
            if (line.StartsWith("Recognized", StringComparison.OrdinalIgnoreCase))
            {
                break; // x86 lists CPUID flags after the models
            }

            if (line.EndsWith(':'))
            {
                continue;
            }

            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int nameIndex = parts.Length > 1 && CpuListPrefixes.Contains(parts[0], StringComparer.OrdinalIgnoreCase) ? 1 : 0;
            var name = parts[nameIndex];
            if (Name().IsMatch(name) && !result.Any(r => r.Name == name))
            {
                result.Add(new QemuChoice(name, string.Join(' ', parts.Skip(nameIndex + 1))));
            }
        }

        return result;
    }

    /// <summary>Arguments of "qemu-img create" for a new empty disk.</summary>
    public static IReadOnlyList<string> ImageCreateArguments(string path, DiskFormat format, int sizeGb) =>
        ["create", "-f", QemuCommandBuilder.FormatName(format), path, $"{Math.Max(1, sizeGb)}G"];

    /// <summary>
    /// Arguments of "qemu-img create" for a qcow2 overlay over <paramref name="backing"/>: the VM writes to the
    /// overlay and the original image stays as it is. The overlay may be larger than the backing image
    /// (reads past its end return zeros), which gives an SD card a power-of-two size.
    /// </summary>
    public static IReadOnlyList<string> OverlayCreateArguments(string overlay, string backing, string backingFormat, long sizeBytes) =>
        ["create", "-f", "qcow2", "-F", backingFormat, "-b", Path.GetFullPath(backing), overlay, sizeBytes.ToString(System.Globalization.CultureInfo.InvariantCulture)];

    private static IEnumerable<string> Lines(string? output) =>
        (output ?? string.Empty).Replace("\r", string.Empty, StringComparison.Ordinal)
            .Split('\n')
            .Where(l => l.Trim().Length > 0);

    [GeneratedRegex(@"version\s+(?<v>\d+\.\d+(\.\d+)?(-rc\d+)?)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex VersionLine();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._+-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex Name();
}
