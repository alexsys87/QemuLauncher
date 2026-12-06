using System.Diagnostics;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QemuLauncher.App.Localization;
using QemuLauncher.App.Services;
using QemuLauncher.App.Views.Pages;
using QemuLauncher.Core.Qemu;

namespace QemuLauncher.App.ViewModels;

/// <summary>The VM list: create, start, shut down, edit, delete.</summary>
public sealed partial class HomePageViewModel : LocalizedViewModel
{
    private readonly VmManager _manager;
    private readonly DialogService _dialogs;
    private readonly Navigator _navigator;
    private readonly VmEditorPageViewModel _editor;

    [ObservableProperty]
    private string? _message;

    public HomePageViewModel(VmManager manager, DialogService dialogs, Navigator navigator, VmEditorPageViewModel editor)
    {
        _manager = manager;
        _dialogs = dialogs;
        _navigator = navigator;
        _editor = editor;
        Qemu = manager.Qemu;
        Machines.CollectionChanged += (_, _) => OnPropertyChanged(nameof(IsEmpty));
    }

    public QemuService Qemu { get; }

    public System.Collections.ObjectModel.ObservableCollection<VmItemViewModel> Machines => _manager.Machines;

    public bool IsEmpty => Machines.Count == 0;

    [RelayCommand]
    private void Refresh() => _manager.Reload();

    [RelayCommand]
    private void Create()
    {
        _editor.LoadBlank();
        _navigator.Show(typeof(VmEditorPage));
    }

    [RelayCommand]
    private void Edit(VmItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        _editor.Load(item.Vm, item.IsRunning);
        _navigator.Show(typeof(VmEditorPage));
    }

    [RelayCommand]
    private void Start(VmItemViewModel? item)
    {
        if (item is null || item.IsRunning)
        {
            return;
        }

        item.LastError = _manager.Start(item);
    }

    /// <summary>ACPI power button: the guest shuts itself down.</summary>
    [RelayCommand]
    private Task ShutdownAsync(VmItemViewModel? item) => Control(item, p => p.PowerdownAsync());

    [RelayCommand]
    private Task ResetAsync(VmItemViewModel? item) => Control(item, p => p.ResetAsync());

    [RelayCommand]
    private async Task PauseAsync(VmItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        if (item.IsPaused)
        {
            await Control(item, p => p.ResumeAsync());
            item.State = item.Process is null ? VmState.Stopped : VmState.Running;
        }
        else
        {
            await Control(item, p => p.PauseAsync());
            if (item.Process is not null && item.LastError is null)
            {
                item.State = VmState.Paused;
            }
        }
    }

    /// <summary>Pulls the plug: unsaved data in the guest is lost.</summary>
    [RelayCommand]
    private async Task StopAsync(VmItemViewModel? item)
    {
        if (item?.Process is null)
        {
            return;
        }

        if (await _dialogs.ConfirmAsync(Loc.Get("Vm_StopTitle"), Loc.Format("Vm_StopMessage", item.Name), Loc.Get("Vm_Stop"), destructive: true))
        {
            await item.StopProcessAsync();
        }
    }

    [RelayCommand]
    private async Task DeleteAsync(VmItemViewModel? item)
    {
        if (item is null || item.IsRunning)
        {
            return;
        }

        var choice = await _dialogs.ChooseAsync(
            Loc.Get("Vm_DeleteTitle"),
            Loc.Format("Vm_DeleteMessage", item.Name, item.Vm.Folder),
            Loc.Get("Vm_DeleteKeepFiles"),
            Loc.Get("Vm_DeleteWithFiles"));
        if (choice == DialogChoice.None)
        {
            return;
        }

        try
        {
            _manager.Delete(item, deleteFiles: choice == DialogChoice.Secondary);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Message = ex.Message;
        }
    }

    [RelayCommand]
    private void OpenFolder(VmItemViewModel? item)
    {
        if (item is not null && Directory.Exists(item.Vm.Folder))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{item.Vm.Folder}\"") { UseShellExecute = true });
        }
    }

    [RelayCommand]
    private void CopyCommandLine(VmItemViewModel? item)
    {
        if (item is not null && _manager.BuildCommand(item.Vm) is { } command)
        {
            Clipboard.SetText(command.ToCommandLine());
            Message = Loc.Get("Vm_CommandCopied");
        }
    }

    [RelayCommand]
    private void AddExisting()
    {
        if (DialogService.PickFolder(Loc.Get("Vm_AddExistingTitle"), _manager.VmsFolder) is { } folder)
        {
            Message = _manager.AddExisting(folder) ? null : Loc.Format("Vm_NotAVmFolder", folder);
        }
    }

    [RelayCommand]
    private void OpenQemuPage() => _navigator.Show(typeof(QemuPage));

    private async Task Control(VmItemViewModel? item, Func<VmProcess, Task> action)
    {
        if (item?.Process is not { } process)
        {
            return;
        }

        try
        {
            await action(process);
        }
        catch (Exception ex) when (ex is QmpException or IOException or System.Net.Sockets.SocketException or OperationCanceledException)
        {
            item.LastError = Loc.Format("Vm_ControlFailed", ex.Message);
        }
    }
}
