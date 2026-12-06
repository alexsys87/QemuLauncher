using System.Net;
using System.Net.Sockets;
using System.Text;
using QemuLauncher.Core.Qemu;

namespace QemuLauncher.Core.Tests;

public sealed class SerialConsoleTests
{
    [Fact]
    public async Task Connects_keeps_history_for_late_windows_and_sends_input()
    {
        // Stands in for QEMU's "-serial tcp:127.0.0.1:N,server=on,wait=on".
        var qemu = new TcpListener(IPAddress.Loopback, 0);
        qemu.Start();
        var port = ((IPEndPoint)qemu.LocalEndpoint).Port;
        using var temp = new TempDir();
        var log = temp.File("console.log");
        using var console = new SerialConsole(port, log);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var run = console.RunAsync(() => true, cts.Token);

        using var guest = await qemu.AcceptTcpClientAsync(cts.Token);
        var stream = guest.GetStream();
        await stream.WriteAsync(Encoding.UTF8.GetBytes("U-Boot\r\nLinux booting…\r\n"), cts.Token);
        await WaitFor(() => console.History().Length == 26, cts.Token);

        // A window opened later gets everything so far, then only new output.
        var seen = new List<byte>();
        var history = console.Attach(data => { lock (seen) { seen.AddRange(data); } });
        Assert.Equal("U-Boot\r\nLinux booting…\r\n", Encoding.UTF8.GetString(history));
        await stream.WriteAsync("login: "u8.ToArray(), cts.Token);
        await WaitFor(() => { lock (seen) { return seen.Count == 7; } }, cts.Token);

        Assert.True(console.IsConnected);
        Assert.True(await console.SendAsync("root\r"u8.ToArray(), cts.Token));
        var input = new byte[5];
        await stream.ReadExactlyAsync(input, cts.Token);
        Assert.Equal("root\r", Encoding.ASCII.GetString(input));

        // QEMU quits: the console ends; the log has the whole output.
        guest.Close();
        qemu.Stop();
        await WaitFor(() => !console.IsConnected, cts.Token);
        cts.Cancel();
        await run;
        using (var reader = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            Assert.Equal("U-Boot\r\nLinux booting…\r\nlogin: ", new StreamReader(reader).ReadToEnd());
        }
    }

    [Fact]
    public async Task History_keeps_the_last_megabyte()
    {
        var qemu = new TcpListener(IPAddress.Loopback, 0);
        qemu.Start();
        using var console = new SerialConsole(((IPEndPoint)qemu.LocalEndpoint).Port, logPath: null);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var run = console.RunAsync(() => true, cts.Token);
        using var guest = await qemu.AcceptTcpClientAsync(cts.Token);

        var line = Encoding.ASCII.GetBytes(new string('x', 99) + "\n");
        int lines = SerialConsole.HistoryLimit / line.Length + 2000;
        var all = new byte[lines * line.Length];
        for (int i = 0; i < lines; i++)
        {
            line.CopyTo(all, i * line.Length);
        }

        all[^2] = (byte)'!';
        await guest.GetStream().WriteAsync(all, cts.Token);
        await WaitFor(() => console.History() is { Length: > 0 } h && h[^2] == (byte)'!', cts.Token);
        var history = console.History();
        Assert.True(history.Length <= SerialConsole.HistoryLimit);
        Assert.True(history.Length > SerialConsole.HistoryLimit - 4096);
        Assert.Equal((byte)'x', history[0]);
        Assert.Equal(0, history.Length % line.Length);

        guest.Close();
        qemu.Stop();
        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task Sending_without_qemu_fails_quietly()
    {
        using var console = new SerialConsole(VmProcess.GetFreePort(), logPath: null);
        Assert.False(console.IsConnected);
        Assert.False(await console.SendAsync("x"u8.ToArray()));
    }

    private static async Task WaitFor(Func<bool> condition, CancellationToken token)
    {
        while (!condition())
        {
            await Task.Delay(10, token);
        }
    }
}
