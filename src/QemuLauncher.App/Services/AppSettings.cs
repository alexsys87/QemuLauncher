namespace QemuLauncher.App.Services;

/// <summary>
/// Theme choice. Not named "ThemeMode": .NET 9+ WPF has System.Windows.ThemeMode,
/// and the two clash in files that import System.Windows.
/// </summary>
public enum AppTheme
{
    System,
    Light,
    Dark,
}

public enum LanguageMode
{
    System,
    English,
    Russian,
}

/// <summary>User preferences persisted between runs (settings.json).</summary>
public sealed class AppSettings
{
    /// <summary>Format version of settings.json, see <see cref="SettingsService"/> migrations.</summary>
    public const int CurrentVersion = 1;

    public int Version { get; set; }

    public AppTheme Theme { get; set; } = AppTheme.System;

    public LanguageMode Language { get; set; } = LanguageMode.System;

    public WindowPlacement? Window { get; set; }

    /// <summary>Look for a new release on GitHub at startup (at most about once a day).</summary>
    public bool CheckForUpdates { get; set; } = true;

    /// <summary>Also offer releases marked as pre-release. Off by default.</summary>
    public bool IncludePrereleaseUpdates { get; set; }

    /// <summary>When the last successful update check happened.</summary>
    public DateTimeOffset? LastUpdateCheck { get; set; }

    /// <summary>QEMU folder chosen by the user; null = detect automatically.</summary>
    public string? QemuFolder { get; set; }

    /// <summary>Where new virtual machines are created; null = Documents\QEMU VMs.</summary>
    public string? VmsFolder { get; set; }

    /// <summary>Folders of VMs kept outside <see cref="VmsFolder"/> (opened with "Add existing").</summary>
    public List<string> ExtraVmFolders { get; set; } = [];

    /// <summary>Where "Download QEMU" looks first.</summary>
    public QemuLauncher.Core.Qemu.QemuSource QemuSource { get; set; } = QemuLauncher.Core.Qemu.QemuSource.Weilnetz;

    /// <summary>Architecture of the QEMU build to download; null = the one that fits this computer.</summary>
    public QemuLauncher.Core.Qemu.QemuHost? QemuHost { get; set; }

    /// <summary>
    /// Id of the architecture profile the downloaded QEMU is for (a light portable zip with only its
    /// emulator when there is one); null = all architectures.
    /// </summary>
    public string? QemuArchitecture { get; set; }

    /// <summary>
    /// "Run Zynq-7000 image" starts U-Boot from BOOT.BIN, which boots the card as on the board, instead of
    /// the kernel from the boot partition. Off by default; cards without a kernel boot through U-Boot anyway.
    /// </summary>
    public bool ZynqThroughUBoot { get; set; }

    /// <summary>GitHub repository (owner/name) whose "qemu-portable" release holds portable builds.</summary>
    public string PortableRepository { get; set; } = "alexsys87/QemuLauncher";
}

/// <summary>Main window bounds (in the "normal" state) and whether it was maximized.</summary>
public sealed class WindowPlacement
{
    public double Left { get; set; }

    public double Top { get; set; }

    public double Width { get; set; }

    public double Height { get; set; }

    public bool Maximized { get; set; }
}
