using System.Net;
using System.Net.Sockets;
using System.Text;
using QemuLauncher.Core.Qemu;
using static QemuLauncher.Core.Qemu.TelnetCodec;

namespace QemuLauncher.Core.Tests;

public sealed class TelnetConsoleTests
{
    [Fact]
    public void Enter_becomes_a_single_cr_and_commands_are_removed()
    {
        var codec = new TelnetCodec();
        var reply = new List<byte>();

        // CR LF and CR NUL (Telnet's two forms of Enter) are one CR, as a serial terminal sends it.
        Assert.Equal("ls\r", Ascii(codec.Decode("ls\r\n"u8, reply)));
        Assert.Equal("a\rb", Ascii(codec.Decode("a\r\0b"u8, reply)));

        // Split between reads.
        Assert.Equal("x\r", Ascii(codec.Decode("x\r"u8, reply)));
        Assert.Equal("y", Ascii(codec.Decode("\ny"u8, reply)));

        // IAC IAC is the byte 0xFF; IP is Ctrl+C; NOP, window size and an unknown command disappear.
        byte[] input = [(byte)'a', Iac, Iac, Iac, InterruptProcess, Iac, 241, Iac, Sb, 31, 0, 80, 0, 24, Iac, Se, (byte)'b'];
        Assert.Equal(new byte[] { (byte)'a', 0xFF, 3, (byte)'b' }, codec.Decode(input, reply));
        Assert.Empty(reply);

        // A command split between reads.
        Assert.Empty(codec.Decode([Iac], reply));
        Assert.Empty(codec.Decode([Sb, 24, 0], reply));
        Assert.Equal("z"u8.ToArray(), codec.Decode([(byte)'x', Iac, Se, (byte)'z'], reply));
    }

    [Fact]
    public void Options_are_answered_without_loops()
    {
        var codec = new TelnetCodec();
        var reply = new List<byte>();

        // The answers to the greeting (WILL ECHO, WILL SGA) are not answered.
        codec.Decode([Iac, Do, OptionEcho, Iac, Do, OptionSuppressGoAhead], reply);
        Assert.Empty(reply);

        // Terminal type and window size (WILL 24, WILL 31) are refused; the client's SGA is accepted.
        codec.Decode([Iac, Will, 24, Iac, Will, 31, Iac, Will, OptionSuppressGoAhead], reply);
        Assert.Equal(new byte[] { Iac, Dont, 24, Iac, Dont, 31, Iac, Do, OptionSuppressGoAhead }, reply.ToArray());

        // A request for the state the option already has gets no answer.
        reply.Clear();
        codec.Decode([Iac, Will, OptionSuppressGoAhead, Iac, Do, OptionEcho, Iac, Wont, 24], reply);
        Assert.Empty(reply);

        // DONT ECHO after it was agreed: the server stops echoing and says so once.
        codec.Decode([Iac, Dont, OptionEcho, Iac, Dont, OptionEcho], reply);
        Assert.Equal(new byte[] { Iac, Wont, OptionEcho }, reply.ToArray());

        // An option the server does not have.
        reply.Clear();
        codec.Decode([Iac, Do, 5], reply);
        Assert.Equal(new byte[] { Iac, Wont, 5 }, reply.ToArray());
    }

    [Fact]
    public void Output_doubles_iac()
    {
        Assert.Equal(new byte[] { 1, 0xFF, 0xFF, 2 }, Escape([1, 0xFF, 2]));
        Assert.Equal("text"u8.ToArray(), Escape("text"u8));
    }

    [Fact]
    public async Task Terminals_get_the_history_and_type_into_the_console()
    {
        // Stands in for QEMU's "-serial tcp:127.0.0.1:N,server=on,wait=on".
        var qemu = new TcpListener(IPAddress.Loopback, 0);
        qemu.Start();
        using var console = new SerialConsole(((IPEndPoint)qemu.LocalEndpoint).Port, logPath: null);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var run = console.RunAsync(() => true, cts.Token);
        using var guest = await qemu.AcceptTcpClientAsync(cts.Token);
        var guestStream = guest.GetStream();
        await guestStream.WriteAsync(Encoding.UTF8.GetBytes("U-Boot\r\nlogin: "), cts.Token);
        await WaitFor(() => console.History().Length == 15, cts.Token);

        using var server = new TelnetConsoleServer(console);
        Assert.StartsWith("127.0.0.1:", server.Address);

        // Two terminals at once (and the console window would be a third).
        using var first = new TcpClient();
        await first.ConnectAsync(IPAddress.Loopback, server.Port, cts.Token);
        var a = first.GetStream();
        var expectedStart = Greeting.Concat(Encoding.ASCII.GetBytes("U-Boot\r\nlogin: ")).ToArray();
        Assert.Equal(expectedStart, await ReadAsync(a, expectedStart.Length, cts.Token));

        using var second = new TcpClient();
        await second.ConnectAsync(IPAddress.Loopback, server.Port, cts.Token);
        var b = second.GetStream();
        await ReadAsync(b, Greeting.Length + 15, cts.Token);
        await WaitFor(() => server.ClientCount == 2, cts.Token);

        // Typing: the client's Enter (CR LF) reaches the guest as CR; option requests get answers.
        await a.WriteAsync(new byte[] { Iac, Will, 24 }.Concat("root\r\n"u8.ToArray()).ToArray(), cts.Token);
        Assert.Equal(new byte[] { Iac, Dont, 24 }, await ReadAsync(a, 3, cts.Token));
        Assert.Equal("root\r", Encoding.ASCII.GetString(await ReadAsync(guestStream, 5, cts.Token)));

        // The guest's output goes to both terminals, with 0xFF doubled.
        await guestStream.WriteAsync(new byte[] { (byte)'#', 0xFF, (byte)' ' }, cts.Token);
        var expected = new byte[] { (byte)'#', 0xFF, 0xFF, (byte)' ' };
        Assert.Equal(expected, await ReadAsync(a, 4, cts.Token));
        Assert.Equal(expected, await ReadAsync(b, 4, cts.Token));

        // A terminal that leaves does not disturb the others.
        first.Close();
        await WaitFor(() => server.ClientCount == 1, cts.Token);
        await guestStream.WriteAsync("ok"u8.ToArray(), cts.Token);
        Assert.Equal("ok", Encoding.ASCII.GetString(await ReadAsync(b, 2, cts.Token)));

        // Closing the server closes the terminals' connections.
        server.Dispose();
        Assert.Equal(0, await b.ReadAsync(new byte[1], cts.Token));

        guest.Close();
        qemu.Stop();
        cts.Cancel();
        await run;
    }

    [Fact]
    public void A_taken_port_is_reported()
    {
        using var console = new SerialConsole(VmProcess.GetFreePort(), logPath: null);
        using var first = new TelnetConsoleServer(console);
        Assert.Throws<SocketException>(() => new TelnetConsoleServer(console, first.Port));
    }

    private static string Ascii(byte[] data) => Encoding.ASCII.GetString(data);

    private static async Task<byte[]> ReadAsync(NetworkStream stream, int count, CancellationToken token)
    {
        var buffer = new byte[count];
        await stream.ReadExactlyAsync(buffer, token);
        return buffer;
    }

    private static async Task WaitFor(Func<bool> condition, CancellationToken token)
    {
        while (!condition())
        {
            await Task.Delay(10, token);
        }
    }
}
