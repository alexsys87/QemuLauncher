using System.Net;
using System.Net.Sockets;
using System.Text;
using QemuLauncher.Core.Machines;
using QemuLauncher.Core.Qemu;

namespace QemuLauncher.Core.Tests;

public sealed class QemuOutputAndQmpTests
{
    [Fact]
    public void Version_is_read_from_banner()
    {
        Assert.Equal("10.1.2", QemuOutput.ParseVersion("QEMU emulator version 10.1.2 (v10.1.2-11-gabc)\r\nCopyright (c) 2003-2026 Fabrice Bellard"));
        Assert.Equal("12.0.0-rc1", QemuOutput.ParseVersion("QEMU emulator version 12.0.0-rc1"));
        Assert.Null(QemuOutput.ParseVersion("garbage"));
    }

    [Fact]
    public void Machines_are_parsed_without_none()
    {
        const string output = """
            Supported machines are:
            microvm              microvm (i386)
            pc                   Standard PC (i440FX + PIIX, 1996) (alias of pc-i440fx-10.1)
            q35                  Standard PC (Q35 + ICH9, 2009) (alias of pc-q35-10.1)
            pc-q35-10.1          Standard PC (Q35 + ICH9, 2009) (default)
            none                 empty machine
            """;
        var machines = QemuOutput.ParseMachines(output);
        Assert.Equal(["microvm", "pc", "q35", "pc-q35-10.1"], machines.Select(m => m.Name).ToList());
        Assert.Equal("Standard PC (Q35 + ICH9, 2009) (alias of pc-q35-10.1)", machines[2].Description);
    }

    [Fact]
    public void Cpu_lists_of_several_architectures_are_parsed()
    {
        const string x86 = """
            Available CPUs:
            x86 486                   (alias configured by machine type)
            x86 Haswell               Intel Core Processor (Haswell)
            x86 max                   Enables all features supported by the accelerator in the current host

            Recognized CPUID flags:
              3dnow 3dnowext 3dnowprefetch
            """;
        Assert.Equal(["486", "Haswell", "max"], QemuOutput.ParseCpus(x86).Select(c => c.Name).ToList());

        const string arm = "Available CPUs:\n  arm1026\n  cortex-a15\n  cortex-a72\n  max\n";
        Assert.Equal(["arm1026", "cortex-a15", "cortex-a72", "max"], QemuOutput.ParseCpus(arm).Select(c => c.Name).ToList());
    }

    [Fact]
    public void Image_create_arguments()
    {
        Assert.Equal(["create", "-f", "qcow2", "d.qcow2", "64G"], QemuOutput.ImageCreateArguments("d.qcow2", DiskFormat.Qcow2, 64));
        Assert.Equal(["create", "-f", "raw", "d.img", "1G"], QemuOutput.ImageCreateArguments("d.img", DiskFormat.Raw, 0));
    }

    [Fact]
    public async Task Qmp_negotiates_skips_events_and_reports_errors()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var received = new List<string>();

        var server = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync();
            using var stream = socket.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync("""{"QMP": {"version": {"qemu": {"major": 10, "minor": 1, "micro": 2}}, "capabilities": []}}""");
            for (int i = 0; i < 3; i++)
            {
                var line = await reader.ReadLineAsync();
                received.Add(line!);
                if (line!.Contains("query-status", StringComparison.Ordinal))
                {
                    await writer.WriteLineAsync("""{"event": "RESUME", "timestamp": {"seconds": 1, "microseconds": 2}}""");
                    await writer.WriteLineAsync("""{"return": {"status": "running", "running": true}}""");
                }
                else if (line.Contains("bogus", StringComparison.Ordinal))
                {
                    await writer.WriteLineAsync("""{"error": {"class": "CommandNotFound", "desc": "The command bogus has not been found"}}""");
                }
                else
                {
                    await writer.WriteLineAsync("""{"return": {}}""");
                }
            }
        });

        await using (var qmp = await QmpClient.ConnectAsync(port))
        {
            Assert.Equal("running", await qmp.QueryStatusAsync());
            var error = await Assert.ThrowsAsync<QmpException>(() => qmp.ExecuteAsync("bogus"));
            Assert.Contains("has not been found", error.Message, StringComparison.Ordinal);
        }

        await server;
        listener.Stop();
        Assert.Contains("qmp_capabilities", received[0], StringComparison.Ordinal);
        Assert.Contains("query-status", received[1], StringComparison.Ordinal);
    }
}
