using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QemuLauncher.App.Localization;
using QemuLauncher.App.Services;
using QemuLauncher.App.Views.Pages;
using QemuLauncher.Core.Boards;
using QemuLauncher.Core.Machines;
using QemuLauncher.Core.Qemu;

namespace QemuLauncher.App.ViewModels;

/// <summary>The VM list: create, start, shut down, edit, delete.</summary>
public sealed partial class HomePageViewModel : LocalizedViewModel
{
    private readonly VmManager _manager;
    private readonly DialogService _dialogs;
    private readonly Navigator _navigator;
    private readonly VmEditorPageViewModel _editor;
    private readonly ConsoleWindowService _consoles;

    [ObservableProperty]
    private string? _message;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunSdImageCommand))]
    private bool _isImporting;

    public HomePageViewModel(VmManager manager, DialogService dialogs, Navigator navigator, VmEditorPageViewModel editor, ConsoleWindowService consoles)
    {
        _consoles = consoles;
        _manager = manager;
        _dialogs = dialogs;
        _navigator = navigator;
        _editor = editor;
        Qemu = manager.Qemu;
        Machines.CollectionChanged += (_, _) => OnPropertyChanged(nameof(IsEmpty));
        Qemu.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(QemuService.Installation) or nameof(QemuService.XilinxQemu))
            {
                OnPropertyChanged(nameof(CanRunZynqImages));
            }
        };
        Qemu.Catalog.Changed += (_, _) => OnPropertyChanged(nameof(CanRunZynqImages));
    }

    /// <summary>The Zynq-7000 architecture on the QEMU in use; null when the user deleted it on the Architectures page.</summary>
    private ArchitectureProfile? ZynqProfile => _manager.Qemu.Catalog.Find(ArchitectureCatalog.ZynqId);

    /// <summary>The Zynq-7000 architecture on AMD/Xilinx's QEMU; null when the user deleted it.</summary>
    private ArchitectureProfile? ZynqXilinxProfile => _manager.Qemu.Catalog.Find(ArchitectureCatalog.ZynqXilinxId);

    /// <summary>AMD/Xilinx's QEMU is there or can be downloaded, and its Zynq-7000 profile exists.</summary>
    private bool CanUseXilinx => ZynqXilinxProfile is not null && (Qemu.IsXilinxInstalled || QemuService.CanDownloadXilinx);

    /// <summary>
    /// The "Run Zynq-7000 image" button (and dropping an image) is offered only when a QEMU can run the
    /// Zynq-7000 board (AMD/Xilinx's, downloaded on first use, or the installed one), so it does not
    /// suggest that any board's card image can be started.
    /// </summary>
    public bool CanRunZynqImages => CanUseXilinx || UpstreamZynq() is not null;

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

    /// <summary>Opens (or brings forward) the console window of a running VM.</summary>
    [RelayCommand]
    private void OpenConsole(VmItemViewModel? item)
    {
        if (item is not null)
        {
            _consoles.Open(item);
        }
    }

    [RelayCommand]
    private async Task StartAsync(VmItemViewModel? item)
    {
        if (item is null || item.IsRunning)
        {
            return;
        }

        // A VM of an AMD/Xilinx profile, or a Zynq-7000 VM that no installed QEMU can run: download AMD/Xilinx's
        // QEMU first (its qemu-system-aarch64 also has xilinx-zynq-a9).
        var profile = _manager.ProfileOf(item.Vm.Config);
        var needsXilinx = profile is { Build: QemuBuild.Xilinx }
                          || (profile is { Id: ArchitectureCatalog.ZynqId } && Qemu.InstallationFor(profile)?.Supports(profile) != true);
        if (needsXilinx && !Qemu.IsXilinxInstalled && QemuService.CanDownloadXilinx)
        {
            if (await DownloadXilinxAsync() is { } failure)
            {
                item.LastError = Loc.Format("Sd_XilinxDownloadFailed", failure);
                return;
            }

            Message = null;
        }

        item.LastError = _manager.Start(item);
    }

    /// <summary>
    /// Downloads AMD/Xilinx's QEMU, showing the progress in <see cref="Message"/>; returns null when it is
    /// installed, else why not.
    /// </summary>
    private async Task<string?> DownloadXilinxAsync()
    {
        if (Qemu.IsXilinxInstalled)
        {
            return null;
        }

        Message = Loc.Get("Sd_XilinxLooking");
        try
        {
            var progress = new Progress<DownloadProgress>(p =>
                Message = Loc.Format("Sd_XilinxDownloading", Formatting.Size(p.BytesReceived), Formatting.Size(p.TotalBytes)));
            await Qemu.EnsureXilinxAsync(progress, () => Message = Loc.Get("Sd_XilinxExtracting"));
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or QemuDownloadException or TaskCanceledException or IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// The Zynq-7000 profile (xilinx-zynq-a9) and a QEMU that can run it (qemu-system-arm, or a
    /// qemu-system-aarch64, AMD/Xilinx's included) and create overlays.
    /// </summary>
    private (ArchitectureProfile Profile, QemuInstallation Qemu)? UpstreamZynq() =>
        ZynqProfile is { } profile && Qemu.InstallationFor(profile) is { ImageTool: not null } qemu && qemu.Supports(profile)
            ? (profile, qemu)
            : null;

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

    /// <summary>File types offered for drag and drop of an SD card image onto the list.</summary>
    public static bool IsSdImageFile(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".img" or ".wic" or ".raw" or ".sdcard";

    private bool CanRunSdImage() => !IsImporting;

    /// <summary>"Run SD card image": pick a Zynq-7000 card image, create a VM for it and start it.</summary>
    [RelayCommand(CanExecute = nameof(CanRunSdImage))]
    private async Task RunSdImageAsync()
    {
        if (DialogService.OpenFile("Filter_SdImages") is { } path)
        {
            await RunSdImageFileAsync(path);
        }
    }

    /// <summary>
    /// Reads the boot partition of <paramref name="imagePath"/> (kernel, device tree, ramdisk, boot
    /// arguments, console UART), creates a VM whose SD card is a qcow2 overlay over the image (the image
    /// itself is not changed) and starts it.
    /// </summary>
    public async Task RunSdImageFileAsync(string imagePath)
    {
        if (IsImporting)
        {
            return;
        }

        if (ZynqProfile is null && ZynqXilinxProfile is null)
        {
            Message = Loc.Get("Sd_NoZynqArchitecture");
            return;
        }

        IsImporting = true;
        try
        {
            // AMD/Xilinx's QEMU (two cores, the board's own device tree), downloaded on first use; the
            // installed QEMU's xilinx-zynq-a9 when that is not possible.
            ArchitectureProfile? profile = null;
            QemuInstallation? qemu = null;
            QemuInstallation? imageTool = null;
            string? fallback = null;
            if (CanUseXilinx && ZynqXilinxProfile is { } xilinxProfile)
            {
                if (await DownloadXilinxAsync() is { } failure)
                {
                    fallback = Loc.Format("Sd_XilinxFallback", failure);
                }
                else if (Qemu.XilinxQemu is { } xilinx && xilinx.Supports(xilinxProfile)
                         && (xilinx.ImageTool is not null || Qemu.Installation?.ImageTool is not null))
                {
                    (profile, qemu) = (xilinxProfile, xilinx);
                    imageTool = xilinx.ImageTool is not null ? xilinx : Qemu.Installation;
                }
                else
                {
                    fallback = Loc.Format("Sd_XilinxFallback", Qemu.XilinxQemu?.Root ?? QemuService.XilinxFolder);
                }
            }

            if (profile is null)
            {
                if (UpstreamZynq() is not { } upstream)
                {
                    var zynq = ZynqProfile ?? ZynqXilinxProfile!;
                    Message = string.Join(' ', new[] { fallback, Loc.Format("Sd_NeedQemuArm", zynq.ExecutableFileName, zynq.DisplayName) }.OfType<string>());
                    return;
                }

                (profile, qemu) = upstream;
                imageTool = upstream.Qemu;
            }

            var isXilinx = profile.Build == QemuBuild.Xilinx;
            Message = Loc.Format("Sd_Reading", Path.GetFileName(imagePath));
            var image = await Task.Run(() => ZynqSdImage.Analyze(imagePath));
            if (image.Error is { } error)
            {
                Message = Loc.Format($"Sd_Error_{error}", Path.GetFileName(imagePath), image.ErrorDetail ?? string.Empty);
                return;
            }

            var name = Path.GetFileNameWithoutExtension(imagePath);
            var folder = _manager.NewFolderFor(name);
            // xilinx-zynq-a9 has its PHY at address 7; arm-generic-fdt-7series reads it from the device tree.
            var files = await Task.Run(() => image.WriteBootFiles(folder, movePhy: !isXilinx));
            var sd = Path.Combine(folder, "sdcard.qcow2");
            if (await _manager.Qemu.CreateOverlayAsync(sd, imagePath, image.SdCardSize, imageTool) is { } overlayFailure)
            {
                Message = Loc.Format("Sd_OverlayFailed", overlayFailure);
                TryDeleteFolder(folder);
                return;
            }

            var config = image.CreateConfig(profile, name, sd, DiskFormat.Qcow2, files);
            var notes = Notes(image, isXilinx, config.Cores, fallback);
            config.Notes = Describe(image, notes);
            _manager.Save(new StoredVm(config, folder));
            if (Machines.FirstOrDefault(m => m.Id == config.Id) is { } item)
            {
                item.LastError = _manager.Start(item);
            }

            Message = string.Join(' ', new[] { Loc.Format("Sd_Started", name, image.Kernel!.Source, image.DeviceTreeFile!.Source, ConsoleText(image)) }
                .Concat(notes));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Message = Loc.Format("Sd_Failed", ex.Message);
        }
        finally
        {
            IsImporting = false;
        }
    }

    private static void TryDeleteFolder(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string ConsoleText(ZynqSdImage image) => image.ConsoleUart switch
    {
        0 => "UART0",
        1 => "UART1",
        _ => Loc.Get("Sd_ConsoleBoth"),
    };

    /// <summary>
    /// The notes on the image and on the QEMU it runs on. The moved PHY only concerns xilinx-zynq-a9:
    /// AMD/Xilinx's machine gets the card's device tree unchanged.
    /// </summary>
    private static List<string> Notes(ZynqSdImage image, bool isXilinx, int cores, string? fallback)
    {
        var notes = new List<string>();
        if (fallback is not null)
        {
            notes.Add(fallback);
        }

        notes.Add(isXilinx ? Loc.Format("Sd_Note_XilinxQemu", cores) : Loc.Get("Sd_Note_UpstreamQemu"));
        notes.AddRange(image.Notes
            .Where(n => !(isXilinx && n == SdImageNote.PhyAddressMoved))
            .Select(n => Loc.Get($"Sd_Note_{n}")));
        return notes;
    }

    /// <summary>What was found, kept in the VM's notes.</summary>
    private static string Describe(ZynqSdImage image, IEnumerable<string> notes)
    {
        var lines = new List<string>
        {
            Loc.Format("Sd_NotesImage", image.ImagePath),
            Loc.Format("Sd_NotesKernel", image.Kernel!.Source),
            Loc.Format("Sd_NotesDeviceTree", image.DeviceTreeFile!.Source),
        };
        if (image.Ramdisk is { } ramdisk)
        {
            lines.Add(Loc.Format("Sd_NotesRamdisk", ramdisk.Source));
        }

        lines.Add(Loc.Format("Sd_NotesBootArgs", Loc.Get($"Sd_BootArgs_{image.BootArgumentsFrom}")));
        lines.Add(Loc.Format("Sd_NotesConsole", ConsoleText(image)));
        lines.AddRange(notes);
        return string.Join(Environment.NewLine, lines);
    }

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
