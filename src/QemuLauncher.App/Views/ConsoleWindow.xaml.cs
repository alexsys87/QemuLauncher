using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using QemuLauncher.App.Localization;
using QemuLauncher.App.Services;
using QemuLauncher.Core.Qemu;
using Wpf.Ui.Controls;

namespace QemuLauncher.App.Views;

/// <summary>
/// The guest's serial console in a terminal (xterm.js in WebView2): colours, cursor movement (vi, top),
/// selection, copy and paste. The connection belongs to the running VM (<see cref="SerialConsole"/>), so the
/// window can be closed and opened again: it starts with everything the guest printed so far.
/// </summary>
public sealed partial class ConsoleWindow : FluentWindow
{
    private const int DefaultFontSize = 14;
    private static int s_fontSize = DefaultFontSize;
    private static string? s_page;

    private readonly SerialConsole _console;
    private readonly LiveText _portName;
    private readonly string _vmName;
    private string? _fallbackReason;
    private readonly string? _logPath;
    private readonly ConcurrentQueue<byte[]> _pending = new();
    private readonly Decoder _fallbackDecoder = Encoding.UTF8.GetDecoder();
    private int _flushScheduled;
    private bool _attached;
    private bool _pageReady;
    private bool _fallback;
    private bool _closed;

    public ConsoleWindow(string vmName, LiveText portName, SerialConsole console, string? logPath)
    {
        ArgumentNullException.ThrowIfNull(console);
        InitializeComponent();
        _console = console;
        _portName = portName;
        _logPath = logPath;
        _vmName = vmName;
        UpdateTexts();
        _console.ConnectionChanged += OnConnectionChanged;
        Loc.Instance.CultureChanged += OnCultureChanged;
        Loaded += async (_, _) => await InitializeTerminalAsync();
        Closed += (_, _) =>
        {
            _closed = true;
            Loc.Instance.CultureChanged -= OnCultureChanged;
            _console.ConnectionChanged -= OnConnectionChanged;
            _console.Detach(OnOutput);
        };
    }

    public SerialConsole Console => _console;

    /// <summary>The xterm.js terminal is loaded (false: still loading, or the plain text fallback).</summary>
    public bool UsesTerminal => _pageReady && !_fallback;

    /// <summary>The plain text console is shown because WebView2 could not start.</summary>
    public bool UsesFallback => _fallback;

    /// <summary>The whole terminal text (smoke test); null until the page is ready.</summary>
    public async Task<string?> AllTextAsync()
    {
        if (_fallback)
        {
            return FallbackOutput.Text;
        }

        return _pageReady ? await ScriptStringAsync("qlAllText()") : null;
    }

    /// <summary>Types text as if from the keyboard (smoke test).</summary>
    public async Task TypeAsync(string text)
    {
        if (_pageReady)
        {
            await Web.CoreWebView2.ExecuteScriptAsync($"qlTerm.input({JsonSerializer.Serialize(text)})");
        }
        else
        {
            await _console.SendAsync(Encoding.UTF8.GetBytes(text));
        }
    }

    /// <summary>console.html with xterm.css, xterm.js, its fit add-on and the licence inlined.</summary>
    private static string Page()
    {
        if (s_page is null)
        {
            static string Read(string name)
            {
                using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Console." + name)
                                   ?? throw new InvalidOperationException("Missing resource Console." + name);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                return reader.ReadToEnd();
            }

            s_page = Read("console.html")
                .Replace("<!--XTERM_LICENSE-->", "<!--\nxterm.js and @xterm/addon-fit:\n" + Read("xterm-LICENSE.txt").Replace("--", "- -") + "\n-->", StringComparison.Ordinal)
                .Replace("/*XTERM_CSS*/", Read("xterm.css"), StringComparison.Ordinal)
                .Replace("/*XTERM_JS*/", Read("xterm.js"), StringComparison.Ordinal)
                .Replace("/*FIT_JS*/", Read("addon-fit.js"), StringComparison.Ordinal);
        }

        return s_page;
    }

    private async Task InitializeTerminalAsync()
    {
        try
        {
            // The default user data folder is next to the exe, which is read-only under Program Files.
            var environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(SettingsService.DataFolder, "WebView2"));
            await Web.EnsureCoreWebView2Async(environment);
        }
        catch (Exception ex) when (ex is WebView2RuntimeNotFoundException or COMException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            ShowFallback(ex.Message);
            return;
        }

        if (_closed)
        {
            return;
        }

        var core = Web.CoreWebView2;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreBrowserAcceleratorKeysEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;
        core.Settings.IsPasswordAutosaveEnabled = false;
        core.WebMessageReceived += OnWebMessage;
        core.NewWindowRequested += (_, e) => e.Handled = true;
        Web.NavigateToString(Page());
    }

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        using var message = JsonDocument.Parse(e.WebMessageAsJson);
        var root = message.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type))
        {
            return;
        }

        switch (type.GetString())
        {
            case "ready":
                _pageReady = true;
                Post(new { type = "font", size = s_fontSize });
                Attach();
                break;
            case "input" when root.TryGetProperty("data", out var data):
                var text = data.GetString() ?? string.Empty;
                bool binary = root.TryGetProperty("binary", out var b) && b.ValueKind == JsonValueKind.True;
                _ = _console.SendAsync(binary ? Encoding.Latin1.GetBytes(text) : Encoding.UTF8.GetBytes(text));
                break;
            case "copy" when root.TryGetProperty("text", out var copied):
                SetClipboard(copied.GetString());
                break;
            case "paste":
                Paste();
                break;
            case "fontSize" when root.TryGetProperty("size", out var size) && size.TryGetInt32(out var value):
                s_fontSize = value;
                break;
        }
    }

    /// <summary>Starts receiving output: everything so far first, then new output as it comes.</summary>
    private void Attach()
    {
        if (_attached)
        {
            return;
        }

        _attached = true;
        var history = _console.Attach(OnOutput);
        if (history.Length > 0)
        {
            _pending.Enqueue(history);
        }

        Flush();
    }

    /// <summary>Output from the guest (thread pool): queued and written in batches on the UI thread.</summary>
    private void OnOutput(byte[] data)
    {
        _pending.Enqueue(data);
        if (Interlocked.Exchange(ref _flushScheduled, 1) == 0)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, Flush);
        }
    }

    private void Flush()
    {
        Interlocked.Exchange(ref _flushScheduled, 0);
        if (_closed || _pending.IsEmpty)
        {
            return;
        }

        using var batch = new MemoryStream();
        while (_pending.TryDequeue(out var chunk))
        {
            batch.Write(chunk);
        }

        var bytes = batch.ToArray();
        if (_fallback)
        {
            AppendFallback(bytes);
            return;
        }

        // Messages of at most 1 MB of base64.
        for (int offset = 0; offset < bytes.Length; offset += 768 * 1024)
        {
            Web.CoreWebView2.PostWebMessageAsString(Convert.ToBase64String(bytes, offset, Math.Min(768 * 1024, bytes.Length - offset)));
        }
    }

    private void Post(object message)
    {
        if (_pageReady)
        {
            Web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message));
        }
    }

    private async Task<string?> ScriptStringAsync(string script)
    {
        var json = await Web.CoreWebView2.ExecuteScriptAsync(script);
        return JsonSerializer.Deserialize<string?>(json);
    }

    private void Paste()
    {
        string text;
        try
        {
            text = Clipboard.ContainsText() ? Clipboard.GetText() : string.Empty;
        }
        catch (COMException)
        {
            return;
        }

        if (text.Length == 0)
        {
            return;
        }

        if (_fallback)
        {
            _ = _console.SendAsync(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\r", StringComparison.Ordinal).Replace('\n', '\r')));
        }
        else
        {
            // xterm.js sends it like typed text (CR line ends, bracketed paste when the guest asked for it).
            Post(new { type = "paste", text });
        }
    }

    private static void SetClipboard(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Clipboard.SetDataObject(text, copy: true);
                return;
            }
            catch (COMException)
            {
                // Another program holds the clipboard for a moment.
                Thread.Sleep(50);
            }
        }
    }

    private void OnConnectionChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(UpdateStatus);

    /// <summary>The texts set from code (the XAML ones follow by themselves) in the new language.</summary>
    private void OnCultureChanged(object? sender, EventArgs e) => UpdateTexts();

    private void UpdateTexts()
    {
        Title = Loc.Format("Console_Title", _vmName);
        TitleBar.Title = Title;
        UpdateStatus();
        if (_fallbackReason is not null)
        {
            FallbackNote.Text = Loc.Format("Console_NoWebView2", _fallbackReason);
        }
    }

    private void UpdateStatus()
    {
        Status.Text = _console.IsConnected
            ? Loc.Format("Console_Connected", _portName)
            : Loc.Get(_attached ? "Console_Disconnected" : "Console_Connecting");
    }

    private async void OnCopy(object sender, RoutedEventArgs e)
    {
        if (_fallback)
        {
            SetClipboard(FallbackOutput.SelectedText.Length > 0 ? FallbackOutput.SelectedText : null);
        }
        else if (_pageReady)
        {
            SetClipboard((await ScriptStringAsync("qlTerm.getSelection()"))?.TrimEnd());
            Post(new { type = "focus" });
        }
    }

    private void OnPaste(object sender, RoutedEventArgs e)
    {
        Paste();
        Post(new { type = "focus" });
    }

    private async void OnCopyAll(object sender, RoutedEventArgs e)
    {
        SetClipboard(await AllTextAsync());
        Post(new { type = "focus" });
    }

    private void OnClear(object sender, RoutedEventArgs e)
    {
        if (_fallback)
        {
            FallbackOutput.Clear();
        }

        Post(new { type = "clear" });
        Post(new { type = "focus" });
    }

    private void OnOpenLog(object sender, RoutedEventArgs e)
    {
        if (_logPath is null || !File.Exists(_logPath))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(_logPath) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Process.Start(new ProcessStartInfo("notepad.exe", $"\"{_logPath}\"") { UseShellExecute = true });
        }
    }

    private void OnFontSmaller(object sender, RoutedEventArgs e) => Post(new { type = "font", size = s_fontSize - 1 });

    private void OnFontLarger(object sender, RoutedEventArgs e) => Post(new { type = "font", size = s_fontSize + 1 });

    private void ShowFallback(string reason)
    {
        _fallback = true;
        Web.Visibility = Visibility.Collapsed;
        Fallback.Visibility = Visibility.Visible;
        _fallbackReason = reason;
        FallbackNote.Text = Loc.Format("Console_NoWebView2", reason);
        Attach();
        FallbackInput.Focus();
    }

    private void AppendFallback(byte[] bytes)
    {
        var chars = new char[_fallbackDecoder.GetCharCount(bytes, flush: false)];
        _fallbackDecoder.GetChars(bytes, chars, flush: false);
        var text = PlainText(new string(chars));
        FallbackOutput.AppendText(text);
        if (FallbackOutput.Text.Length > 2_000_000)
        {
            FallbackOutput.Text = FallbackOutput.Text[^1_000_000..];
        }

        FallbackOutput.ScrollToEnd();
    }

    /// <summary>Terminal output as plain text: escape sequences, bells and backspaces removed, CR LF → LF.</summary>
    internal static string PlainText(string text) =>
        EscapeSequence().Replace(text, string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\a", string.Empty, StringComparison.Ordinal).Replace("\b", string.Empty, StringComparison.Ordinal);

    private void OnFallbackKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _ = _console.SendAsync(Encoding.UTF8.GetBytes(FallbackInput.Text + "\r"));
            FallbackInput.Clear();
            e.Handled = true;
        }
        else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control && FallbackInput.SelectionLength == 0)
        {
            _ = _console.SendAsync([3]);
            e.Handled = true;
        }
    }

    [GeneratedRegex(@"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\)|[@-Z\\-_])")]
    private static partial Regex EscapeSequence();
}
