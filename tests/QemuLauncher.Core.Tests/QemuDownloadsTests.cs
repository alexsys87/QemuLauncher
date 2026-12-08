using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using QemuLauncher.Core.Qemu;

namespace QemuLauncher.Core.Tests;

public sealed class QemuDownloadsTests
{
    private const string Index = """
        <tr><td valign="top"><img src="/icons/binary.gif" alt="[   ]"></td><td><a href="qemu-w64-setup-20261204.exe">qemu-w64-setup-20261204.exe</a></td><td align="right">2026-12-04 17:24  </td><td align="right">196M</td></tr>
        <tr><td valign="top"><img src="/icons/unknown.gif" alt="[   ]"></td><td><a href="qemu-w64-setup-20261204.sha512">qemu-w64-setup-20261204.sha512</a></td></tr>
        <tr><td valign="top"><img src="/icons/binary.gif" alt="[   ]"></td><td><a href="qemu-w64-setup-20261205.exe">qemu-w64-setup-20261205.exe</a></td><td align="right">2026-12-05 11:49  </td><td align="right">196M</td></tr>
        <tr><td><a href="2025/">2025/</a></td></tr>
        """;

    [Fact]
    public void Weilnetz_index_lists_installers_newest_first()
    {
        var files = QemuDownloader.ParseWeilnetzIndex(Index);
        Assert.Equal(2, files.Count);
        Assert.Equal("qemu-w64-setup-20261205.exe", files[0].FileName);
        Assert.Equal(new DateOnly(2026, 12, 5), files[0].Date);

        var arm = QemuDownloader.ParseWeilnetzIndex("<a href=\"qemu-arm-setup-20260811.exe\">x</a>");
        Assert.Equal("qemu-arm-setup-20260811.exe", arm.Single().FileName);
        Assert.Empty(QemuDownloader.ParseWeilnetzIndex("<html>nothing</html>"));
    }

    [Fact]
    public void Checksum_files_are_parsed()
    {
        var sha512 = new string('a', 128);
        Assert.Equal(sha512, QemuDownloader.ParseChecksum($"{sha512.ToUpperInvariant()}  qemu-w64-setup-20261205.exe\n", "qemu-w64-setup-20261205.exe", 128));
        Assert.Equal(sha512, QemuDownloader.ParseChecksum($"{sha512} *dir/qemu.exe\r\n", "qemu.exe", 128));
        Assert.Equal(sha512, QemuDownloader.ParseChecksum(sha512, "anything.exe", 128));
        Assert.Null(QemuDownloader.ParseChecksum($"{sha512}  other.exe", "qemu.exe", 128));
        Assert.Null(QemuDownloader.ParseChecksum("not a hash", "qemu.exe", 64));
    }

    [Fact]
    public void Xilinx_release_gives_the_newest_win64_build_also_to_arm64()
    {
        const string json = """
            {
              "tag_name": "qemu-xilinx",
              "html_url": "https://github.com/o/r/releases/tag/qemu-xilinx",
              "assets": [
                { "name": "qemu-xilinx-2025.2-win64-portable.zip", "size": 10, "browser_download_url": "https://example.test/old.zip" },
                { "name": "qemu-xilinx-2026.2-win64-portable.zip", "size": 30, "browser_download_url": "https://example.test/new.zip" },
                { "name": "qemu-xilinx-2026.2-win64-portable.zip.sha256", "size": 1, "browser_download_url": "https://example.test/new.zip.sha256" },
                { "name": "qemu-10.1.2-win64-portable.zip", "size": 100, "browser_download_url": "https://example.test/upstream.zip" }
              ]
            }
            """;
        var x64 = QemuDownloader.ParseGitHubXilinxRelease(json, QemuHost.X64)!;
        Assert.Equal("2026.2", x64.Version);
        Assert.Equal("2026.2", x64.FolderName);
        Assert.Equal(new Uri("https://example.test/new.zip"), x64.DownloadUrl);
        Assert.Equal(new Uri("https://example.test/new.zip.sha256"), x64.ChecksumUrl);
        Assert.Equal(QemuSource.GitHubXilinx, x64.Source);
        Assert.False(x64.IsInstaller);

        // Windows on ARM runs the x64 build; nothing is built for 32-bit Windows.
        Assert.Equal(x64.DownloadUrl, QemuDownloader.ParseGitHubXilinxRelease(json, QemuHost.Arm64)!.DownloadUrl);
        Assert.Null(QemuDownloader.ParseGitHubXilinxRelease(json, QemuHost.X86));
        Assert.Null(QemuDownloader.ParseGitHubXilinxRelease("""{ "assets": [] }""", QemuHost.X64));
    }

    [Fact]
    public void Portable_release_asset_is_chosen_for_the_host()
    {
        const string json = """
            {
              "tag_name": "qemu-portable",
              "html_url": "https://github.com/o/r/releases/tag/qemu-portable",
              "assets": [
                { "name": "qemu-10.1.2-win64-portable.zip", "size": 100, "browser_download_url": "https://example.test/x64.zip",
                  "digest": "sha256:ABCDEF0000000000000000000000000000000000000000000000000000000000" },
                { "name": "qemu-10.1.2-arm64-portable.zip", "size": 90, "browser_download_url": "https://example.test/arm.zip" },
                { "name": "qemu-10.1.2-arm64-portable.zip.sha256", "size": 1, "browser_download_url": "https://example.test/arm.zip.sha256" }
              ]
            }
            """;
        var x64 = QemuDownloader.ParseGitHubPortableRelease(json, QemuHost.X64)!;
        Assert.Equal("10.1.2", x64.Version);
        Assert.Equal("abcdef0000000000000000000000000000000000000000000000000000000000", x64.ExpectedHash);
        Assert.Equal(QemuSource.GitHubPortable, x64.Source);
        Assert.False(x64.IsInstaller);

        var arm = QemuDownloader.ParseGitHubPortableRelease(json, QemuHost.Arm64)!;
        Assert.Null(arm.ExpectedHash);
        Assert.Equal(new Uri("https://example.test/arm.zip.sha256"), arm.ChecksumUrl);

        Assert.Null(QemuDownloader.ParseGitHubPortableRelease("""{ "assets": [] }""", QemuHost.X64));
        Assert.Null(QemuDownloader.ParseGitHubPortableRelease(json, QemuHost.X86));

        var x86 = QemuDownloader.ParseGitHubPortableRelease(
            """{ "assets": [ { "name": "qemu-10.1.2-win32-portable.zip", "size": 5, "browser_download_url": "https://example.test/x86.zip" } ] }""", QemuHost.X86)!;
        Assert.Equal("10.1.2", x86.Version);
        const string both = """{ "assets": [ { "name": "qemu-11.1.4-win64-portable.zip", "size": 9, "browser_download_url": "https://e.test/full.zip" }, { "name": "qemu-11.1.4-win64-arm32-portable.zip", "size": 1, "browser_download_url": "https://e.test/lite.zip" } ] }""";
        Assert.Equal("full.zip", QemuDownloader.ParseGitHubPortableRelease(both, QemuHost.X64)!.DownloadUrl.Segments[^1]);
        var lite = QemuDownloader.ParseGitHubPortableRelease(both, QemuHost.X64, "arm")!;
        Assert.Equal("lite.zip", lite.DownloadUrl.Segments[^1]);
        Assert.Equal("11.1.4-arm32", lite.FolderName);
        Assert.Equal("arm", lite.Target);
        Assert.Null(QemuDownloader.ParseGitHubPortableRelease(both, QemuHost.Arm64, "arm"));

        // No light zip for this emulator: the full zip holds it.
        var full = QemuDownloader.ParseGitHubPortableRelease(both, QemuHost.X64, "riscv64")!;
        Assert.Equal("full.zip", full.DownloadUrl.Segments[^1]);
        Assert.Null(full.Target);
        Assert.Equal("11.1.4", full.FolderName);

        // Light zips of other emulators are named after the emulator.
        const string riscv = """{ "assets": [ { "name": "qemu-11.1.4-win64-portable.zip", "size": 9, "browser_download_url": "https://e.test/full.zip" }, { "name": "qemu-11.1.4-win64-riscv64-portable.zip", "size": 1, "browser_download_url": "https://e.test/rv.zip" } ] }""";
        var rv = QemuDownloader.ParseGitHubPortableRelease(riscv, QemuHost.X64, "riscv64")!;
        Assert.Equal("rv.zip", rv.DownloadUrl.Segments[^1]);
        Assert.Equal("11.1.4-riscv64", rv.FolderName);
        Assert.Equal("full.zip", QemuDownloader.ParseGitHubPortableRelease(riscv, QemuHost.X64)!.DownloadUrl.Segments[^1]);
        Assert.Equal("https://qemu.weilnetz.de/w32/", QemuDownloader.WeilnetzIndex(QemuHost.X86).ToString());
        Assert.Equal("qemu-w32-setup-20240101.exe", QemuDownloader.ParseWeilnetzIndex("<a href=\"qemu-w32-setup-20240101.exe\">x</a>").Single().FileName);
    }

    [Theory]
    [InlineData("qemu-system-arm", "arm")]
    [InlineData("qemu-system-x86_64.exe", "x86_64")]
    [InlineData("C:/qemu/qemu-system-RISCV64.EXE", "riscv64")]
    [InlineData("qemu-img", null)]
    [InlineData("qemu-system-", null)]
    [InlineData("", null)]
    public void Emulator_target_comes_from_the_executable(string executable, string? expected) =>
        Assert.Equal(expected, QemuDownloader.EmulatorTarget(executable));

    [Fact]
    public async Task Download_verifies_sha512_and_keeps_nothing_on_mismatch()
    {
        var payload = Encoding.UTF8.GetBytes("installer bytes");
        var hash = Convert.ToHexString(SHA512.HashData(payload)).ToLowerInvariant();
        var handler = new StubHandler(new Dictionary<string, byte[]>
        {
            ["https://q.test/w64/qemu-w64-setup-20261205.exe"] = payload,
            ["https://q.test/w64/qemu-w64-setup-20261205.sha512"] = Encoding.ASCII.GetBytes($"{hash}  qemu-w64-setup-20261205.exe\n"),
            ["https://q.test/w64/bad.sha512"] = Encoding.ASCII.GetBytes($"{new string('0', 128)}  qemu-w64-setup-20261205.exe\n"),
        });
        var downloader = new QemuDownloader(new HttpClient(handler));
        using var temp = new TempDir();
        var package = new QemuPackage(QemuSource.Weilnetz, "qemu-w64-setup-20261205.exe", new Uri("https://q.test/w64/qemu-w64-setup-20261205.exe"),
            "2026-12-05", HashKind.Sha512, null, new Uri("https://q.test/w64/qemu-w64-setup-20261205.sha512"), null, null);

        var path = await downloader.DownloadAsync(package, temp.Path);
        Assert.Equal(payload, File.ReadAllBytes(path));
        Assert.True(package.IsInstaller);

        File.Delete(path);
        var bad = package with { ChecksumUrl = new Uri("https://q.test/w64/bad.sha512") };
        await Assert.ThrowsAsync<QemuDownloadException>(() => downloader.DownloadAsync(bad, temp.Path));
        Assert.Empty(Directory.GetFiles(temp.Path));

        var none = package with { ChecksumUrl = null };
        await Assert.ThrowsAsync<QemuDownloadException>(() => downloader.DownloadAsync(none, temp.Path));
    }

    [Fact]
    public void Portable_zip_with_a_top_folder_is_unwrapped()
    {
        using var temp = new TempDir();
        var zip = temp.File("q.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            archive.CreateEntry("qemu-10.1.2/bin/qemu-system-arm.exe");
            archive.CreateEntry("qemu-10.1.2/share/qemu/edk2-arm-code.fd");
        }

        var target = Path.Combine(temp.Path, "qemu", "10.1.2");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "old.txt"), "old");
        QemuDownloader.ExtractPortable(zip, target);

        Assert.True(File.Exists(Path.Combine(target, "bin", "qemu-system-arm.exe")));
        Assert.False(File.Exists(Path.Combine(target, "old.txt")));
        Assert.False(Directory.Exists(target + ".new"));
        Assert.NotNull(QemuInstallation.TryOpen(target));
    }

    [Fact]
    public void Installer_arguments_put_target_last_without_quotes()
    {
        var info = QemuDownloader.InstallerStartInfo("setup.exe", Path.Combine(Path.GetTempPath(), "My QEMU") + Path.DirectorySeparatorChar);
        Assert.True(info.UseShellExecute);
        Assert.StartsWith("/S /D=", info.Arguments, StringComparison.Ordinal);
        Assert.False(info.Arguments.Contains('"'));
        Assert.EndsWith("My QEMU", info.Arguments, StringComparison.Ordinal);
    }

    private sealed class StubHandler(Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = files.TryGetValue(request.RequestUri!.ToString(), out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
            return Task.FromResult(response);
        }
    }
}
