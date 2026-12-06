using System.Text.Json;

namespace QemuLauncher.Core.Machines;

/// <summary>A VM and the folder that holds its vm.json (and by default its disks and UEFI variables).</summary>
public sealed record StoredVm(VmConfig Config, string Folder);

/// <summary>
/// Virtual machines as folders under one root: &lt;root&gt;\&lt;name&gt;\vm.json. A VM folder can be copied
/// to another computer and opened with <see cref="TryLoad"/>.
/// </summary>
public sealed class VmStore
{
    public const string ConfigFileName = "vm.json";

    public VmStore(string root) => Root = root;

    public string Root { get; }

    public IReadOnlyList<StoredVm> LoadAll()
    {
        var result = new List<StoredVm>();
        if (!Directory.Exists(Root))
        {
            return result;
        }

        foreach (var dir in Directory.EnumerateDirectories(Root))
        {
            if (TryLoad(dir) is { } vm && !result.Any(r => r.Config.Id == vm.Config.Id))
            {
                result.Add(vm);
            }
        }

        return result.OrderBy(v => v.Config.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public static StoredVm? TryLoad(string folder)
    {
        var file = Path.Combine(folder, ConfigFileName);
        try
        {
            if (File.Exists(file) && JsonSerializer.Deserialize<VmConfig>(File.ReadAllText(file), QemuJson.Options) is { } config)
            {
                config.Disks ??= [];
                config.PortForwards ??= [];
                return new StoredVm(config, Path.GetFullPath(folder));
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
        }

        return null;
    }

    /// <summary>A new, not yet existing folder for a VM called <paramref name="name"/>.</summary>
    public string NewFolderFor(string name)
    {
        var baseName = SafeFolderName(name);
        var folder = Path.Combine(Root, baseName);
        for (int i = 2; Directory.Exists(folder) || File.Exists(folder); i++)
        {
            folder = Path.Combine(Root, $"{baseName} ({i})");
        }

        return folder;
    }

    /// <summary>Writes vm.json atomically (temporary file, then rename).</summary>
    public static void Save(StoredVm vm)
    {
        Directory.CreateDirectory(vm.Folder);
        var file = Path.Combine(vm.Folder, ConfigFileName);
        var temp = file + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(vm.Config, QemuJson.Options));
        File.Move(temp, file, overwrite: true);
    }

    /// <summary>
    /// Deletes the VM. With <paramref name="deleteFiles"/> the whole folder goes (disks inside it too);
    /// otherwise only vm.json and the UEFI variables, so disk images survive.
    /// </summary>
    public static void Delete(StoredVm vm, bool deleteFiles)
    {
        if (deleteFiles)
        {
            if (Directory.Exists(vm.Folder))
            {
                Directory.Delete(vm.Folder, recursive: true);
            }

            return;
        }

        foreach (var name in new[] { ConfigFileName, Qemu.QemuCommandBuilder.UefiVarsFileName, "qemu.log" })
        {
            var path = Path.Combine(vm.Folder, name);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    /// <summary>Name safe as a Windows folder name (reserved characters replaced, no trailing dots).</summary>
    public static string SafeFolderName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '/', '\\', '|', '?', '*']).ToHashSet();
        var chars = (name ?? string.Empty).Trim().Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray();
        var safe = new string(chars).TrimEnd('.', ' ');
        if (safe.Length == 0)
        {
            safe = "VM";
        }

        string[] reserved = ["CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "LPT1", "LPT2", "LPT3"];
        return reserved.Contains(safe, StringComparer.OrdinalIgnoreCase) ? safe + "_" : safe[..Math.Min(safe.Length, 80)];
    }
}
