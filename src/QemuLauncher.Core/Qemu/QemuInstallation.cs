using QemuLauncher.Core.Machines;

namespace QemuLauncher.Core.Qemu;

/// <summary>
/// A QEMU folder on disk. Accepts both layouts: the Windows installer from qemu.weilnetz.de
/// (exe files in the root, data in "share") and MSYS2/portable builds ("bin" + "share\qemu").
/// </summary>
public sealed class QemuInstallation
{
    private static readonly string[] DataFolderCandidates = ["share", Path.Combine("..", "share", "qemu"), Path.Combine("share", "qemu"), "pc-bios"];

    private QemuInstallation(string root, string binFolder, string? dataFolder, IReadOnlyList<string> systemExecutables)
    {
        Root = root;
        BinFolder = binFolder;
        DataFolder = dataFolder;
        SystemExecutables = systemExecutables;
    }

    /// <summary>The folder the user chose.</summary>
    public string Root { get; }

    /// <summary>The folder with qemu-system-*.exe (the root or its "bin").</summary>
    public string BinFolder { get; }

    /// <summary>Firmware and ROM images (edk2-*.fd, bios-256k.bin), or null when not found.</summary>
    public string? DataFolder { get; }

    /// <summary>File names such as "qemu-system-x86_64.exe", sorted.</summary>
    public IReadOnlyList<string> SystemExecutables { get; }

    /// <summary>
    /// AMD/Xilinx's fork of QEMU (set by the program once it knows, from its machine list). Its Zynq-7000
    /// SLCR takes the boot mode pins from "-boot mode=N", which upstream QEMU rejects, and ignores the
    /// machine's boot-mode property that upstream uses.
    /// </summary>
    public bool IsXilinx { get; set; }

    /// <summary>Architecture suffixes of <see cref="SystemExecutables"/>: "x86_64", "aarch64", "arm", …</summary>
    public IEnumerable<string> EmulatedArchitectures =>
        SystemExecutables.Select(e => Path.GetFileNameWithoutExtension(e)["qemu-system-".Length..])
            .Where(a => !a.EndsWith('w')); // qemu-system-x86_64w.exe: the same emulator without a console window

    public string? ImageTool => File.Exists(Path.Combine(BinFolder, "qemu-img.exe")) ? Path.Combine(BinFolder, "qemu-img.exe") : null;

    /// <summary>Opens <paramref name="folder"/> (or its "bin"); null when it has no qemu-system-*.exe.</summary>
    public static QemuInstallation? TryOpen(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            return null;
        }

        var root = Path.GetFullPath(folder);
        foreach (var bin in new[] { root, Path.Combine(root, "bin") })
        {
            if (!Directory.Exists(bin))
            {
                continue;
            }

            var executables = Directory.EnumerateFiles(bin, "qemu-system-*.exe")
                .Select(Path.GetFileName)
                .OfType<string>()
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (executables.Count > 0)
            {
                return new QemuInstallation(root, bin, FindDataFolder(bin), executables);
            }
        }

        return null;
    }

    /// <summary>Usual places to look for QEMU on Windows, most likely first.</summary>
    public static IEnumerable<string> DefaultLocations(string managedFolder)
    {
        foreach (var variable in new[] { "ProgramFiles", "ProgramW6432" })
        {
            if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } programFiles)
            {
                yield return Path.Combine(programFiles, "qemu");
            }
        }

        if (Directory.Exists(managedFolder))
        {
            foreach (var dir in Directory.EnumerateDirectories(managedFolder).OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
            {
                yield return dir;
            }
        }

        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            yield return dir.Trim('"');
        }

        yield return @"C:\msys64\ucrt64\bin";
        yield return @"C:\msys64\mingw64\bin";
        yield return @"C:\msys64\clangarm64\bin";
    }

    /// <summary>The first location from <see cref="DefaultLocations"/> that holds QEMU.</summary>
    public static QemuInstallation? Detect(string managedFolder)
    {
        foreach (var location in DefaultLocations(managedFolder).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (TryOpen(location) is { } found)
                {
                    return found;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
            }
        }

        return null;
    }

    /// <summary>
    /// The emulator of this folder that runs <paramref name="profile"/>, or null. qemu-system-aarch64 has every
    /// 32-bit ARM board and CPU of qemu-system-arm (xilinx-zynq-a9, virt with cortex-a15…), so it stands in
    /// for qemu-system-arm when that is missing: AMD/Xilinx's build and light AArch64 zips have only it.
    /// </summary>
    public string? ExecutableFor(ArchitectureProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (Has(profile.ExecutableFileName))
        {
            return profile.ExecutableFileName;
        }

        return string.Equals(profile.ExecutableFileName, ArmExecutable, StringComparison.OrdinalIgnoreCase) && Has(Aarch64Executable)
            ? Aarch64Executable
            : null;
    }

    public bool Supports(ArchitectureProfile profile) => ExecutableFor(profile) is not null;

    public string ExecutablePath(ArchitectureProfile profile) => Path.Combine(BinFolder, ExecutableFor(profile) ?? profile.ExecutableFileName);

    private const string ArmExecutable = "qemu-system-arm.exe";

    private const string Aarch64Executable = "qemu-system-aarch64.exe";

    private bool Has(string fileName) => SystemExecutables.Contains(fileName, StringComparer.OrdinalIgnoreCase);

    /// <summary>Full path of a data file such as "edk2-aarch64-code.fd", or null when it is missing.</summary>
    public string? FindDataFile(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        if (Path.IsPathRooted(name))
        {
            return File.Exists(name) ? name : null;
        }

        if (DataFolder is not null && File.Exists(Path.Combine(DataFolder, name)))
        {
            return Path.Combine(DataFolder, name);
        }

        // Some builds ship firmware compressed (edk2-*.fd.bz2) or next to the exe.
        return File.Exists(Path.Combine(BinFolder, name)) ? Path.Combine(BinFolder, name) : null;
    }

    private static string? FindDataFolder(string bin)
    {
        foreach (var candidate in DataFolderCandidates)
        {
            var dir = Path.GetFullPath(Path.Combine(bin, candidate));
            if (Directory.Exists(dir)
                && (Directory.EnumerateFiles(dir, "edk2-*.fd").Any() || File.Exists(Path.Combine(dir, "bios-256k.bin"))))
            {
                return dir;
            }
        }

        return null;
    }
}
