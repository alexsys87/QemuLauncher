using Microsoft.Win32;
using QemuLauncher.App.Localization;
using Wpf.Ui;
using Wpf.Ui.Controls;

namespace QemuLauncher.App.Services;

public enum DialogChoice
{
    None,
    Primary,
    Secondary,
}

/// <summary>Confirmation dialogs as Fluent ContentDialog shown in MainWindow's ContentDialogHost; file pickers.</summary>
public sealed class DialogService
{
    private readonly IContentDialogService _contentDialogs;

    public DialogService(IContentDialogService contentDialogs) => _contentDialogs = contentDialogs;

    public async Task<bool> ConfirmAsync(string title, string message, string primaryText, bool destructive = false, string? closeText = null)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = Text(message),
            PrimaryButtonText = primaryText,
            CloseButtonText = closeText ?? Loc.Get("Cancel"),
            DefaultButton = ContentDialogButton.Close,
            PrimaryButtonAppearance = destructive ? ControlAppearance.Danger : ControlAppearance.Primary,
        };

        var result = await _contentDialogs.ShowAsync(dialog, CancellationToken.None);
        return result == ContentDialogResult.Primary;
    }

    /// <summary>Two actions and Cancel; the secondary one is shown as destructive.</summary>
    public async Task<DialogChoice> ChooseAsync(string title, string message, string primaryText, string secondaryText)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = Text(message),
            PrimaryButtonText = primaryText,
            SecondaryButtonText = secondaryText,
            CloseButtonText = Loc.Get("Cancel"),
            DefaultButton = ContentDialogButton.Close,
            PrimaryButtonAppearance = ControlAppearance.Primary,
            SecondaryButtonAppearance = ControlAppearance.Danger,
        };

        return await _contentDialogs.ShowAsync(dialog, CancellationToken.None) switch
        {
            ContentDialogResult.Primary => DialogChoice.Primary,
            ContentDialogResult.Secondary => DialogChoice.Secondary,
            _ => DialogChoice.None,
        };
    }

    public static string? PickFolder(string title, string? initial = null)
    {
        var dialog = new OpenFolderDialog { Title = title };
        if (!string.IsNullOrWhiteSpace(initial) && System.IO.Directory.Exists(initial))
        {
            dialog.InitialDirectory = initial;
        }

        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }

    /// <param name="filter">A localization key of a file dialog filter ("Images|*.iso|All files|*.*").</param>
    public static string? OpenFile(string filterKey, string? initialFolder = null)
    {
        var dialog = new OpenFileDialog { Filter = Loc.Get(filterKey), CheckFileExists = true };
        if (!string.IsNullOrWhiteSpace(initialFolder) && System.IO.Directory.Exists(initialFolder))
        {
            dialog.InitialDirectory = initialFolder;
        }

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    public static string? SaveFile(string filterKey, string fileName, string? initialFolder = null)
    {
        var dialog = new SaveFileDialog { Filter = Loc.Get(filterKey), FileName = fileName, OverwritePrompt = true };
        if (!string.IsNullOrWhiteSpace(initialFolder))
        {
            System.IO.Directory.CreateDirectory(initialFolder);
            dialog.InitialDirectory = initialFolder;
        }

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    private static System.Windows.Controls.TextBlock Text(string message) =>
        new() { Text = message, TextWrapping = System.Windows.TextWrapping.Wrap, MaxWidth = 460 };
}
