using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using QemuLauncher.App.Localization;
using QemuLauncher.App.Services;
using QemuLauncher.Core.Machines;
using QemuLauncher.Core.Qemu;

namespace QemuLauncher.App.ViewModels;

public enum VmState
{
    Stopped,
    Running,
    Paused,
}

/// <summary>One VM in the list: its configuration, running process and status text.</summary>
public sealed partial class VmItemViewModel : LocalizedViewModel, IDisposable
{
    private readonly VmManager _manager;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRunning), nameof(IsStopped), nameof(IsPaused), nameof(StatusText))]
    private VmState _state;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LastError))]
    private LiveText? _lastErrorText;

    /// <summary><see cref="LastErrorText"/> in the current language (it follows a language switch).</summary>
    public string? LastError => LastErrorText?.ToString();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Name), nameof(ArchitectureName), nameof(Summary), nameof(Id))]
    private StoredVm _vm;

    public VmItemViewModel(StoredVm vm, VmManager manager)
    {
        _vm = vm;
        _manager = manager;
    }

    public Guid Id => Vm.Config.Id;

    public string Name => Vm.Config.Name;

    public string ArchitectureName => _manager.ProfileOf(Vm.Config)?.DisplayName ?? Vm.Config.ArchitectureId;

    /// <summary>"2 cores · 4 GB · q35 · 1 disk".</summary>
    public string Summary
    {
        get
        {
            var c = Vm.Config;
            var memory = c.MemoryMb >= 1024 && c.MemoryMb % 1024 == 0
                ? Loc.Format("Vm_MemoryGb", (c.MemoryMb / 1024).ToString(CultureInfo.CurrentCulture))
                : Loc.Format("Vm_MemoryMb", c.MemoryMb.ToString(CultureInfo.CurrentCulture));
            var parts = new List<string> { Loc.Format("Vm_Cores", c.Cores), memory };
            var machine = string.IsNullOrWhiteSpace(c.Machine) ? _manager.ProfileOf(c)?.DefaultMachine : c.Machine;
            if (!string.IsNullOrWhiteSpace(machine))
            {
                parts.Add(machine);
            }

            parts.Add(Loc.Format("Vm_Disks", c.Disks.Count));
            return string.Join(" · ", parts);
        }
    }

    public bool IsRunning => State != VmState.Stopped;

    public bool IsStopped => State == VmState.Stopped;

    public bool IsPaused => State == VmState.Paused;

    /// <summary>The VM runs with the built-in console: the "Console" button opens its window.</summary>
    public bool HasConsole => Process?.Console is not null;

    /// <summary>"Telnet: 127.0.0.1:port" while the console is shared over Telnet, else null.</summary>
    public string? TelnetText => Process?.Telnet is { } telnet ? Loc.Format("Vm_TelnetAddress", telnet.Address) : null;

    public string StatusText => Loc.Get($"VmState_{State}");

    public VmProcess? Process { get; private set; }

    public void Update(StoredVm vm) => Vm = vm;

    public void Attach(VmProcess process)
    {
        Process = process;
        LastErrorText = null;
        State = VmState.Running;
        OnPropertyChanged(nameof(HasConsole));
        OnPropertyChanged(nameof(TelnetText));
        process.Exited += OnProcessExited;
    }

    public async Task StopProcessAsync()
    {
        if (Process is { } process)
        {
            await process.StopAsync();
        }
    }

    public void Dispose() => Process?.Dispose();

    private void OnProcessExited(object? sender, EventArgs e)
    {
        var process = (VmProcess)sender!;
        var exitCode = process.ExitCode ?? 0;
        var output = process.RecentOutput.Trim();
        VmManager.OnUi(() =>
        {
            if (!ReferenceEquals(Process, process))
            {
                return;
            }

            State = VmState.Stopped;
            Process = null;
            OnPropertyChanged(nameof(HasConsole));
            OnPropertyChanged(nameof(TelnetText));
            process.Dispose();

            // QEMU prints the reason ("could not open disk image…") and exits with 1.
            if (exitCode != 0)
            {
                LastErrorText = LiveText.Format("Vm_ExitedWithError", exitCode, output.Length > 0 ? output : "—");
            }
        });
    }
}
