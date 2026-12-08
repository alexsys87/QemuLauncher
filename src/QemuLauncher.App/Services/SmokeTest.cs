using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using QemuLauncher.App.Localization;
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

    /// <summary>
    /// The console window against a stand-in for QEMU's TCP serial port: guest output (colours, Cyrillic)
    /// appears in the terminal, typed text reaches the guest.
    /// </summary>
    private static async Task ConsoleWindowAsync(Action<string> step)
    {
        var qemu = new TcpListener(IPAddress.Loopback, 0);
        qemu.Start();
        using var console = new Core.Qemu.SerialConsole(((IPEndPoint)qemu.LocalEndpoint).Port, Path.Combine(SettingsService.DataFolder, "smoke-console.log"));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var run = console.RunAsync(() => true, cts.Token);
        using var guest = await qemu.AcceptTcpClientAsync(cts.Token);
        var stream = guest.GetStream();
        await stream.WriteAsync(Encoding.UTF8.GetBytes("U-Boot\r\n\u001b[32mOK\u001b[0m Привет\r\n"), cts.Token);

        var window = new ConsoleWindow("Smoke", LiveText.Plain("serial1")!, console, null);
        window.Show();
        try
        {
            string? text = null;
            while (text?.Contains("OK Привет", StringComparison.Ordinal) != true)
            {
                await Task.Delay(200, cts.Token);
                text = await window.AllTextAsync();
            }

            // The runner has the WebView2 runtime: the real terminal must be used, not the text fallback.
            if (!window.UsesTerminal)
            {
                throw new InvalidOperationException("The console window shows the plain text fallback instead of the terminal: " + window.FallbackNote.Text);
            }

            step("console output (xterm.js in WebView2): " + text.Replace("\n", " | ", StringComparison.Ordinal));
            await stream.WriteAsync("login: "u8.ToArray(), cts.Token);
            await window.TypeAsync("root\r");
            var typed = new byte[5];
            await stream.ReadExactlyAsync(typed, cts.Token);
            if (Encoding.ASCII.GetString(typed) != "root\r")
            {
                throw new InvalidOperationException("Console input: " + Encoding.ASCII.GetString(typed));
            }

            step("console input reached the guest");

            // The same console over Telnet (SmarTTY): the history, then typing with Telnet's CR LF.
            using var telnet = new Core.Qemu.TelnetConsoleServer(console);
            using var terminal = new TcpClient();
            await terminal.ConnectAsync(IPAddress.Loopback, telnet.Port, cts.Token);
            var terminalStream = terminal.GetStream();
            var received = new List<byte>();
            var buffer = new byte[4096];
            while (!Encoding.UTF8.GetString([.. received]).Contains("login: ", StringComparison.Ordinal))
            {
                int read = await terminalStream.ReadAsync(buffer, cts.Token);
                if (read == 0)
                {
                    throw new InvalidOperationException("Telnet: the connection closed");
                }

                received.AddRange(buffer.AsSpan(0, read).ToArray());
            }

            await terminalStream.WriteAsync("ls\r\n"u8.ToArray(), cts.Token);
            var command = new byte[3];
            await stream.ReadExactlyAsync(command, cts.Token);
            if (Encoding.ASCII.GetString(command) != "ls\r")
            {
                throw new InvalidOperationException("Telnet input: " + Encoding.ASCII.GetString(command));
            }

            step($"telnet {telnet.Address}: history ({received.Count} bytes) and input work");
        }
        finally
        {
            window.Close();
            guest.Close();
            qemu.Stop();
            await cts.CancelAsync();
            await run;
        }
    }

    /// <summary>
    /// Every page is shown in Russian (with a message made in Russian: the editor's "name required"
    /// error), then the language is switched to English: no visible text may stay in Russian.
    /// </summary>
    private static async Task LanguageSwitchAsync(MainWindow window, VmEditorPageViewModel editor, Action<string> step)
    {
        AppearanceService.ApplyLanguage(LanguageMode.Russian);
        await Task.Delay(300);
        foreach (var page in Pages)
        {
            window.ShowPage(page);
            await Task.Delay(300);
        }

        window.ShowPage(typeof(VmEditorPage));
        editor.LoadBlank();
        editor.Name = string.Empty;
        editor.SaveCommand.Execute(null);
        await Task.Delay(300);
        if (editor.Error is null || !HasCyrillic(editor.Error))
        {
            throw new InvalidOperationException("The editor shows no Russian error for an empty name: " + editor.Error);
        }

        step("language Russian: " + editor.Error);

        AppearanceService.ApplyLanguage(LanguageMode.English);
        await Task.Delay(300);
        var stale = new List<string>();
        foreach (var page in Pages.Prepend(typeof(VmEditorPage)))
        {
            if (page != typeof(VmEditorPage))
            {
                window.ShowPage(page);
            }

            await Task.Delay(400);
            stale.AddRange(CyrillicText(window).Select(t => $"{page.Name}: {t}"));
        }

        if (stale.Count > 0)
        {
            throw new InvalidOperationException("Russian text left after switching to English: " + string.Join(" | ", stale.Distinct()));
        }

        step("language English: no Russian text left on any page");
    }

    /// <summary>
    /// Visible text of the window with Cyrillic letters. Text boxes (the user's input) are skipped, and so is
    /// "Русский", the name of the language, which is shown in Russian in every language.
    /// </summary>
    private static List<string> CyrillicText(DependencyObject root)
    {
        var found = new List<string>();
        void Walk(DependencyObject node)
        {
            if (node is UIElement { IsVisible: false } or TextBox)
            {
                return;
            }

            if (node is TextBlock { Text: { } text } && HasCyrillic(text) && text != "Русский")
            {
                found.Add(text);
            }

            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            {
                Walk(VisualTreeHelper.GetChild(node, i));
            }
        }

        Walk(root);
        return found;
    }

    private static bool HasCyrillic(string text) => text.Any(c => c is >= '\u0400' and <= '\u04FF');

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

            await ConsoleWindowAsync(Step);

            await LanguageSwitchAsync(window, editor, Step);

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
