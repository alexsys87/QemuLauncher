using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using QemuLauncher.App.Localization;
using QemuLauncher.App.ViewModels;
using QemuLauncher.Core.Machines;
using QemuLauncher.Core.Qemu;

namespace QemuLauncher.App.Services;

/// <summary>The list of virtual machines, their files and their running QEMU processes.</summary>
public sealed class VmManager : IDisposable
{
    private readonly SettingsService _settings;
    private readonly QemuService _qemu;
    private readonly ConsoleWindowService _consoles;

    public VmManager(SettingsService settings, QemuService qemu, ConsoleWindowService consoles)
    {
        _settings = settings;
        _qemu = qemu;
        _consoles = consoles;
    }

    public ObservableCollection<VmItemViewModel> Machines { get; } = [];

    public static string DefaultVmsFolder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "QEMU VMs");

    public string VmsFolder => string.IsNullOrWhiteSpace(_settings.Settings.VmsFolder) ? DefaultVmsFolder : _settings.Settings.VmsFolder;

    public VmStore Store => new(VmsFolder);

    public int RunningCount => Machines.Count(m => m.IsRunning);

    public QemuService Qemu => _qemu;

    /// <summary>Reads all vm.json files again; running machines keep their state.</summary>
    public void Reload()
    {
        var loaded = new List<StoredVm>();
        try
        {
            loaded.AddRange(Store.LoadAll());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        foreach (var folder in _settings.Settings.ExtraVmFolders)
        {
            if (VmStore.TryLoad(folder) is { } vm && !loaded.Any(l => l.Config.Id == vm.Config.Id))
            {
                loaded.Add(vm);
            }
        }

        foreach (var item in Machines.Where(m => !m.IsRunning && !loaded.Any(l => l.Config.Id == m.Id)).ToList())
        {
            Machines.Remove(item);
        }

        foreach (var vm in loaded.OrderBy(v => v.Config.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            if (Machines.FirstOrDefault(m => m.Id == vm.Config.Id) is { } existing)
            {
                if (!existing.IsRunning)
                {
                    existing.Update(vm);
                }
            }
            else
            {
                Machines.Add(new VmItemViewModel(vm, this));
            }
        }
    }

    /// <summary>A folder for a new VM (not created yet).</summary>
    public string NewFolderFor(string name) => Store.NewFolderFor(name);

    /// <summary>Writes vm.json and updates the list.</summary>
    public void Save(StoredVm vm)
    {
        VmStore.Save(vm);
        if (!IsInside(vm.Folder, VmsFolder) && !_settings.Settings.ExtraVmFolders.Contains(vm.Folder, StringComparer.OrdinalIgnoreCase))
        {
            _settings.Settings.ExtraVmFolders.Add(vm.Folder);
            _settings.Save();
        }

        if (Machines.FirstOrDefault(m => m.Id == vm.Config.Id) is { } existing)
        {
            existing.Update(vm);
        }
        else
        {
            Machines.Add(new VmItemViewModel(vm, this));
        }
    }

    /// <summary>Adds a VM folder from elsewhere (vm.json inside); false when it is not a VM folder.</summary>
    public bool AddExisting(string folder)
    {
        if (VmStore.TryLoad(folder) is not { } vm)
        {
            return false;
        }

        if (Machines.Any(m => m.Id == vm.Config.Id))
        {
            return true;
        }

        Save(vm);
        return true;
    }

    public void Delete(VmItemViewModel item, bool deleteFiles)
    {
        VmStore.Delete(item.Vm, deleteFiles);
        _settings.Settings.ExtraVmFolders.RemoveAll(f => string.Equals(f, item.Vm.Folder, StringComparison.OrdinalIgnoreCase));
        _settings.Save();
        Machines.Remove(item);
        item.Dispose();
    }

    public ArchitectureProfile? ProfileOf(VmConfig config) => _qemu.Catalog.Find(config.ArchitectureId);

    /// <summary>
    /// Command for a VM with the QEMU that runs its architecture (AMD/Xilinx's for its profiles); a missing
    /// QEMU gives a preview with bare file names.
    /// </summary>
    public QemuCommand? BuildCommand(StoredVm vm, int? qmpPort = null, int? consolePort = null) =>
        ProfileOf(vm.Config) is { } profile ? QemuCommandBuilder.Build(vm.Config, profile, _qemu.InstallationFor(profile), vm.Folder, qmpPort, consolePort) : null;

    /// <summary>Starts QEMU for the VM; returns an error text for the user or null.</summary>
    public LiveText? Start(VmItemViewModel item)
    {
        if (ProfileOf(item.Vm.Config) is not { } profile)
        {
            return LiveText.Format("Problem_UnknownArchitecture", item.Vm.Config.ArchitectureId);
        }

        if (_qemu.InstallationFor(profile) is null)
        {
            return LiveText.Get(profile.Build == QemuBuild.Xilinx ? "Vm_NoXilinxQemu" : "Vm_NoQemu");
        }

        int telnetPort = item.Vm.Config.SerialConsole == SerialConsoleMode.Builtin ? item.Vm.Config.ConsoleTelnetPort : 0;
        int port;
        do
        {
            port = VmProcess.GetFreePort();
        }
        while (port == telnetPort);

        int? consolePort = null;
        if (item.Vm.Config.SerialConsole == SerialConsoleMode.Builtin)
        {
            do
            {
                consolePort = VmProcess.GetFreePort();
            }
            while (consolePort == port || consolePort == telnetPort);
        }

        var command = BuildCommand(item.Vm, port, consolePort)!;
        if (consolePort is { } cp && !command.Arguments.Contains(QemuCommandBuilder.ConsoleSerialTarget(cp)))
        {
            // The extra arguments set up the serial ports themselves (see ProblemKind.ConsoleSerialTaken).
            consolePort = null;
        }
        if (!command.CanStart)
        {
            var errors = command.Problems.Where(p => p.IsError).ToList();
            return LiveText.Of(() => string.Join(Environment.NewLine, errors.Select(Describe)));
        }

        try
        {
            var process = VmProcess.Start(command, port, Path.Combine(item.Vm.Folder, "qemu.log"), consolePort, Path.Combine(item.Vm.Folder, "console.log"));
            LiveText? warning = null;
            if (process.Console is not null && telnetPort > 0)
            {
                try
                {
                    process.OpenTelnet(telnetPort);
                }
                catch (System.Net.Sockets.SocketException)
                {
                    warning = LiveText.Format("Vm_TelnetPortTaken", telnetPort);
                }
            }

            item.Attach(process);
            if (process.Console is not null && item.Vm.Config.OpenConsoleWindow && !App.IsSmokeTest)
            {
                _consoles.Open(item);
            }
            item.Vm.Config.LastStarted = DateTimeOffset.Now;
            try
            {
                VmStore.Save(item.Vm);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            return warning;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        {
            return LiveText.Plain(ex.Message);
        }
    }

    public async Task StopAllAsync()
    {
        await Task.WhenAll(Machines.Where(m => m.IsRunning).Select(m => m.StopProcessAsync()));
    }

    public static string Describe(BuildProblem problem) => Loc.Format($"Problem_{problem.Kind}", problem.Detail ?? string.Empty);

    public void Dispose()
    {
        foreach (var item in Machines)
        {
            item.Dispose();
        }
    }

    /// <summary>Runs <paramref name="action"/> on the UI thread.</summary>
    internal static void OnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.BeginInvoke(action);
        }
    }

    private static bool IsInside(string folder, string root)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar));
        return string.Equals(parent, Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Opens pages from view models (the window registers itself when it is created).</summary>
public sealed class Navigator
{
    private Action<Type>? _show;

    public void Attach(Action<Type> show) => _show = show;

    public void Show(Type page) => _show?.Invoke(page);
}
