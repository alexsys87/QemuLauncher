using System.IO;
using System.Windows;
using QemuLauncher.App.Localization;
using QemuLauncher.App.ViewModels;
using QemuLauncher.App.Views;
using QemuLauncher.Core.Machines;

namespace QemuLauncher.App.Services;

/// <summary>One console window per running VM with the built-in console.</summary>
public sealed class ConsoleWindowService
{
    private readonly Dictionary<Guid, ConsoleWindow> _windows = [];

    /// <summary>The name of the console's serial port as QEMU names it (serial1 = UART1 on Zynq).</summary>
    public static string PortName(VmConfig config) => "serial" + config.ConsoleSerialPort;

    /// <summary>
    /// Shows the console of <paramref name="item"/>: brings an open window to the front, or opens one (it
    /// starts with everything the guest printed so far).
    /// </summary>
    public void Open(VmItemViewModel item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Process?.Console is not { } console)
        {
            return;
        }

        if (_windows.TryGetValue(item.Id, out var open))
        {
            if (ReferenceEquals(open.Console, console))
            {
                if (open.WindowState == WindowState.Minimized)
                {
                    open.WindowState = WindowState.Normal;
                }

                open.Activate();
                return;
            }

            // The VM was started again: the old window shows the previous run.
            open.Close();
        }

        var serial = PortName(item.Vm.Config);
        var port = item.Process.Telnet is { } telnet
            ? LiveText.Of(() => serial + ", " + Loc.Format("Vm_TelnetAddress", telnet.Address))
            : LiveText.Plain(serial)!;

        var window = new ConsoleWindow(item.Name, port, console, Path.Combine(item.Vm.Folder, "console.log"));
        _windows[item.Id] = window;
        window.Closed += (_, _) =>
        {
            if (_windows.TryGetValue(item.Id, out var current) && ReferenceEquals(current, window))
            {
                _windows.Remove(item.Id);
            }
        };
        window.Show();
    }
}
