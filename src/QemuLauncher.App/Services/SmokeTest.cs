using System.IO;
using QemuLauncher.App.ViewModels;
using QemuLauncher.App.Views;
using QemuLauncher.App.Views.Pages;

namespace QemuLauncher.App.Services;

/// <summary>
/// "--smoke-test": exercises the real UI (every page, both themes, both languages) and exits with a code:
/// 0 = passed. Used by build.yml on the Windows runner; writes %LOCALAPPDATA%\QemuLauncher\smoke.log.
/// Add every new page to <see cref="Pages"/>.
/// </summary>
public static class SmokeTest
{
    public const string Argument = "--smoke-test";

    private static readonly Type[] Pages = [typeof(HomePage), typeof(VmEditorPage), typeof(ArchitecturesPage), typeof(QemuPage), typeof(SettingsPage), typeof(HomePage)];

    public static string LogPath => Path.Combine(SettingsService.DataFolder, "smoke.log");

    public static async Task<int> RunAsync(MainWindow window, AppearanceService appearance, VmEditorPageViewModel editor, QemuService qemu)
    {
        var log = new List<string>();
        void Step(string text) => log.Add($"{DateTime.Now:HH:mm:ss.fff} {text}");

        try
        {
            await Task.Delay(1000);
            foreach (var page in Pages)
            {
                window.ShowPage(page);
                await Task.Delay(400);
                Step($"page {page.Name}");
            }

            // The VM editor with every architecture: options, defaults and the command preview.
            window.ShowPage(typeof(VmEditorPage));
            editor.LoadBlank();
            foreach (var profile in qemu.Catalog.All)
            {
                editor.SelectedArchitecture = profile;
                await Task.Delay(200);
                if (!editor.CommandPreview.Contains(profile.ExecutableFileName, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"Preview for {profile.Id} lacks {profile.ExecutableFileName}: {editor.CommandPreview}");
                }

                Step($"editor {profile.Id}: {editor.CommandPreview}");
            }

            window.ShowPage(typeof(HomePage));

            foreach (var language in new[] { LanguageMode.English, LanguageMode.Russian })
            {
                AppearanceService.ApplyLanguage(language);
                await Task.Delay(300);
                Step($"language {language}");
            }

            foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark, AppTheme.System })
            {
                appearance.ApplyTheme(theme);
                await Task.Delay(300);
                Step($"theme {theme}");
            }

            Step("done");
            return 0;
        }
        catch (Exception ex)
        {
            Step("FAILED: " + ex);
            return 1;
        }
        finally
        {
            Directory.CreateDirectory(SettingsService.DataFolder);
            await File.WriteAllLinesAsync(LogPath, log);
        }
    }
}
