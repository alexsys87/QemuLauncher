using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace QemuLauncher.Core.Qemu;

public enum QemuSource
{
    /// <summary>Stefan Weil's Windows builds linked from qemu.org (NSIS installer, SHA-512 next to it).</summary>
    Weilnetz,

    /// <summary>A portable zip built by this project's GitHub Actions from MSYS2 packages.</summary>
    GitHubPortable,

    /// <summary>AMD/Xilinx's QEMU built from source by this project's GitHub Actions ("qemu-xilinx" release).</summary>
    GitHubXilinx,
}

/// <summary>The Windows build of QEMU to download: what the program that runs QEMU is compiled for.</summary>
public enum QemuHost
{
    /// <summary>64-bit Windows on x86-64.</summary>
    X64,

    /// <summary>Windows on ARM.</summary>
    Arm64,

    /// <summary>32-bit Windows (x86).</summary>
    X86,
}

public enum HashKind
{
    Sha256,
    Sha512,
}

/// <summary>A QEMU build that can be downloaded.</summary>
/// <param name="Version">Build date (weilnetz) or QEMU version (portable zip) as shown to the user.</param>
/// <param name="ExpectedHash">Lower-case hex; null when it has to be fetched from <paramref name="ChecksumUrl"/>.</param>
public sealed record QemuPackage(
    QemuSource Source,
    string FileName,
    Uri DownloadUrl,
    string Version,
    HashKind HashKind,
    string? ExpectedHash,
    Uri? ChecksumUrl,
    long? Size,
    Uri? InfoUrl,
    string? LiteSuffix = null)
{
    /// <summary>
    /// Emulator a light zip holds ("arm" for qemu-system-arm); null for a build with all emulators.
    /// </summary>
    public string? Target => QemuDownloader.LiteTarget(LiteSuffix);

    /// <summary>Folder name under the managed QEMU folder: a light zip must not replace the full one of the same version.</summary>
    public string FolderName => LiteSuffix is null ? Version : Version + "-" + LiteSuffix;

    public bool IsInstaller => FileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
}

public readonly record struct DownloadProgress(long BytesReceived, long? TotalBytes)
{
    public double? Fraction => TotalBytes is > 0 ? (double)BytesReceived / TotalBytes.Value : null;
}

public sealed class QemuDownloadException : Exception
{
    public QemuDownloadException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}

/// <summary>Finds, downloads (with checksum verification) and installs QEMU for Windows.</summary>
public sealed partial class QemuDownloader
{
    public const string PortableTag = "qemu-portable";

    /// <summary>Release with AMD/Xilinx's QEMU for Windows (workflow qemu-xilinx.yml).</summary>
    public const string XilinxTag = "qemu-xilinx";

    private readonly HttpClient _http;

    public QemuDownloader(HttpClient http) => _http = http;

    public Uri GitHubApi { get; init; } = new("https://api.github.com/");

    /// <summary>Directory listing with the installers for this host.</summary>
    public static Uri WeilnetzIndex(QemuHost host) => new(host switch
    {
        QemuHost.Arm64 => "https://qemu.weilnetz.de/aarch64/",
        QemuHost.X86 => "https://qemu.weilnetz.de/w32/",
        _ => "https://qemu.weilnetz.de/w64/",
    });

    /// <summary>Suffix of portable zip names ("qemu-&lt;version&gt;-&lt;suffix&gt;-portable.zip").</summary>
    public static string PortableSuffix(QemuHost host) => host switch
    {
        QemuHost.Arm64 => "arm64",
        QemuHost.X86 => "win32",
        _ => "win64",
    };

    /// <summary>
    /// Emulator name of a qemu-system-* executable: "arm" for "qemu-system-arm.exe"; null when the name
    /// is not one of a system emulator.
    /// </summary>
    public static string? EmulatorTarget(string? executable)
    {
        if (string.IsNullOrWhiteSpace(executable))
        {
            return null;
        }

        var name = Path.GetFileName(executable.Trim());
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }

        const string prefix = "qemu-system-";
        return name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && name.Length > prefix.Length
            ? name[prefix.Length..].ToLowerInvariant()
            : null;
    }

    /// <summary>
    /// Emulator of a light zip from its name part ("-win64-&lt;suffix&gt;-portable.zip"). "arm32" is the name
    /// the first light zip (qemu-system-arm) was published under.
    /// </summary>
    public static string? LiteTarget(string? liteSuffix) => liteSuffix?.ToLowerInvariant() switch
    {
        null or "" => null,
        "arm32" => "arm",
        var other => other,
    };

    /// <summary>Installers in an Apache directory listing, newest first.</summary>
    public static IReadOnlyList<(string FileName, DateOnly Date)> ParseWeilnetzIndex(string html)
    {
        var found = new Dictionary<string, DateOnly>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in WeilnetzInstaller().Matches(html ?? string.Empty))
        {
            if (DateOnly.TryParseExact(m.Groups["date"].Value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                found[m.Groups["file"].Value] = date;
            }
        }

        return found.Select(kv => (kv.Key, kv.Value)).OrderByDescending(f => f.Value).ThenByDescending(f => f.Key, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Hash of <paramref name="fileName"/> from a checksum file: "hash  name", "hash *name" or a bare hash.
    /// <paramref name="hexLength"/> is 64 for SHA-256, 128 for SHA-512.
    /// </summary>
    public static string? ParseChecksum(string? text, string fileName, int hexLength)
    {
        string? bare = null;
        foreach (var raw in (text ?? string.Empty).Split('\n'))
        {
            var line = raw.Trim().TrimStart('﻿');
            if (line.Length < hexLength || line.StartsWith('#'))
            {
                continue;
            }

            var hash = line[..hexLength];
            if (!hash.All(char.IsAsciiHexDigit) || (line.Length > hexLength && !char.IsWhiteSpace(line[hexLength])))
            {
                continue;
            }

            var name = line[hexLength..].Trim().TrimStart('*');
            if (name.Length == 0)
            {
                bare ??= hash.ToLowerInvariant();
            }
            else if (string.Equals(Path.GetFileName(name), fileName, StringComparison.OrdinalIgnoreCase))
            {
                return hash.ToLowerInvariant();
            }
        }

        return bare;
    }

    /// <summary>The newest installer on qemu.weilnetz.de for this host, or null when the listing has none.</summary>
    public async Task<QemuPackage?> FindWeilnetzAsync(QemuHost host, CancellationToken cancellationToken = default)
    {
        var index = WeilnetzIndex(host);
        string html;
        try
        {
            html = await _http.GetStringAsync(index, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new QemuDownloadException($"{index.Host}: {ex.Message}", ex);
        }

        var installers = ParseWeilnetzIndex(html);
        if (installers.Count == 0)
        {
            return null;
        }

        var latest = installers[0];

        return new QemuPackage(
            QemuSource.Weilnetz,
            latest.FileName,
            new Uri(index, latest.FileName),
            latest.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            HashKind.Sha512,
            null,
            new Uri(index, Path.ChangeExtension(latest.FileName, ".sha512")),
            null,
            new Uri("https://qemu.weilnetz.de/"));
    }

    /// <summary>
    /// The portable zip of the "qemu-portable" release in <paramref name="owner"/>/<paramref name="repository"/>.
    /// <paramref name="target"/>: the emulator wanted ("arm" for qemu-system-arm), or null for all of them.
    /// </summary>
    public async Task<QemuPackage?> FindGitHubPortableAsync(string owner, string repository, QemuHost host, string? target = null, CancellationToken cancellationToken = default) =>
        await GetReleaseAsync(owner, repository, PortableTag, cancellationToken).ConfigureAwait(false) is { } json
            ? ParseGitHubPortableRelease(json, host, target)
            : null;

    /// <summary>AMD/Xilinx's QEMU from the "qemu-xilinx" release; null when there is none for this host.</summary>
    public async Task<QemuPackage?> FindGitHubXilinxAsync(string owner, string repository, QemuHost host, CancellationToken cancellationToken = default) =>
        XilinxHost(host) is null
            ? null
            : await GetReleaseAsync(owner, repository, XilinxTag, cancellationToken).ConfigureAwait(false) is { } json
                ? ParseGitHubXilinxRelease(json, host)
                : null;

    /// <summary>
    /// The build of AMD/Xilinx's QEMU a host runs: only x64 is built, and Windows on ARM runs x64 programs;
    /// null for 32-bit Windows.
    /// </summary>
    public static string? XilinxHost(QemuHost host) => host == QemuHost.X86 ? null : PortableSuffix(QemuHost.X64);

    /// <summary>Picks "qemu-xilinx-&lt;version&gt;-win64-portable.zip" from a GitHub release JSON.</summary>
    public static QemuPackage? ParseGitHubXilinxRelease(string json, QemuHost host)
    {
        if (XilinxHost(host) is not { } hostName)
        {
            return null;
        }

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var all = ReadAssets(root);
        var found = all.Select(a => (Asset: a, Match: XilinxZip().Match(a.Name)))
            .Where(c => c.Match.Success && c.Asset.Url is not null
                        && string.Equals(c.Match.Groups["host"].Value, hostName, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(c => Version.TryParse(c.Match.Groups["version"].Value, out var v) ? v : new Version(0, 0))
            .FirstOrDefault();
        return found.Asset?.Url is null ? null : ToPackage(QemuSource.GitHubXilinx, root, all, found.Asset, found.Match.Groups["version"].Value, null);
    }

    /// <summary>The JSON of a release by tag; null when the repository has no such release.</summary>
    private async Task<string?> GetReleaseAsync(string owner, string repository, string tag, CancellationToken cancellationToken)
    {
        var url = new Uri(GitHubApi, $"repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repository)}/releases/tags/{tag}");
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new QemuDownloadException($"GitHub: {(int)response.StatusCode} {response.ReasonPhrase}");
        }

        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Picks "qemu-&lt;version&gt;-win64-portable.zip" (-arm64- or -win32-) from a GitHub release JSON. With a
    /// <paramref name="target"/> ("arm"), the light zip with only that emulator
    /// ("qemu-&lt;version&gt;-win64-arm32-portable.zip", "…-win64-riscv64-portable.zip") is preferred; without
    /// one, the full zip is returned, since it holds every emulator.
    /// </summary>
    public static QemuPackage? ParseGitHubPortableRelease(string json, QemuHost host, string? target = null)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var all = ReadAssets(root);
        var hostName = PortableSuffix(host);
        var wanted = string.IsNullOrWhiteSpace(target) ? null : target.Trim().ToLowerInvariant();
        var candidates = all
            .Select(a => (Asset: a, Match: PortableZip().Match(a.Name)))
            .Where(c => c.Match.Success && c.Asset.Url is not null
                        && string.Equals(c.Match.Groups["host"].Value, hostName, StringComparison.OrdinalIgnoreCase))
            .Select(c => (c.Asset, c.Match, Lite: c.Match.Groups["lite"].Success ? c.Match.Groups["lite"].Value.ToLowerInvariant() : null))
            .ToList();
        var index = wanted is null ? -1 : candidates.FindIndex(c => c.Lite is not null && LiteTarget(c.Lite) == wanted);
        if (index < 0)
        {
            index = candidates.FindIndex(c => c.Lite is null);
        }

        if (index < 0)
        {
            return null;
        }

        var (asset, match, lite) = candidates[index];
        return ToPackage(QemuSource.GitHubPortable, root, all, asset, match.Groups["version"].Value, lite);
    }

    private static List<ReleaseAsset> ReadAssets(JsonElement release) =>
        release.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array
            ? assets.EnumerateArray()
                .Select(a => new ReleaseAsset(
                    a.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty,
                    a.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null,
                    a.TryGetProperty("size", out var s) && s.TryGetInt64(out var size) ? size : null,
                    a.TryGetProperty("digest", out var d) ? d.GetString() : null))
                .ToList()
            : [];

    /// <summary>The package of a release asset; the SHA-256 is GitHub's digest or the "&lt;name&gt;.sha256" / SHA256SUMS asset.</summary>
    private static QemuPackage ToPackage(QemuSource source, JsonElement release, List<ReleaseAsset> all, ReleaseAsset asset, string version, string? lite)
    {
        string? hash = asset.Digest is { } digest && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? digest[7..].ToLowerInvariant() : null;
        var checksum = all.FirstOrDefault(c => string.Equals(c.Name, asset.Name + ".sha256", StringComparison.OrdinalIgnoreCase)
                                               || string.Equals(c.Name, "SHA256SUMS", StringComparison.OrdinalIgnoreCase));
        Uri? info = release.TryGetProperty("html_url", out var html) && Uri.TryCreate(html.GetString(), UriKind.Absolute, out var page) ? page : null;
        return new QemuPackage(
            source,
            asset.Name,
            new Uri(asset.Url!),
            version,
            HashKind.Sha256,
            hash,
            checksum?.Url is null ? null : new Uri(checksum.Url),
            asset.Size,
            info,
            lite);
    }

    /// <summary>
    /// Downloads the package into <paramref name="folder"/>. The checksum is required: the file appears
    /// under its name only after the hash matched.
    /// </summary>
    public async Task<string> DownloadAsync(QemuPackage package, string folder, IProgress<DownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var expected = package.ExpectedHash;
        if (expected is null && package.ChecksumUrl is not null)
        {
            var text = await _http.GetStringAsync(package.ChecksumUrl, cancellationToken).ConfigureAwait(false);
            expected = ParseChecksum(text, package.FileName, package.HashKind == HashKind.Sha512 ? 128 : 64);
        }

        if (expected is null)
        {
            throw new QemuDownloadException($"No checksum is published for {package.FileName}; the download was not started.");
        }

        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, Path.GetFileName(package.FileName));
        var partial = target + ".part";
        try
        {
            using var response = await _http.GetAsync(package.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? package.Size;
            using var hash = IncrementalHash.CreateHash(package.HashKind == HashKind.Sha512 ? HashAlgorithmName.SHA512 : HashAlgorithmName.SHA256);
            await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long received = 0;
                var lastReport = Stopwatch.StartNew();
                int read;
                while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    hash.AppendData(buffer, 0, read);
                    received += read;
                    if (lastReport.ElapsedMilliseconds > 200)
                    {
                        progress?.Report(new DownloadProgress(received, total));
                        lastReport.Restart();
                    }
                }

                progress?.Report(new DownloadProgress(received, total));
            }

            var actual = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                throw new QemuDownloadException($"The checksum of {package.FileName} does not match the published one.");
            }

            File.Move(partial, target, overwrite: true);
            return target;
        }
        catch (HttpRequestException ex)
        {
            TryDelete(partial);
            throw new QemuDownloadException(ex.Message, ex);
        }
        catch
        {
            TryDelete(partial);
            throw;
        }
    }

    /// <summary>
    /// Unpacks a portable zip into <paramref name="targetFolder"/> (replaced if it exists). The archive is
    /// extracted next to it first, so a broken archive leaves the old copy alone.
    /// </summary>
    public static void ExtractPortable(string zipPath, string targetFolder)
    {
        var full = Path.GetFullPath(targetFolder);
        var staging = full + ".new";
        if (Directory.Exists(staging))
        {
            Directory.Delete(staging, recursive: true);
        }

        ZipFile.ExtractToDirectory(zipPath, staging);

        // A zip with a single top folder ("qemu-9.2.0/…") is unwrapped.
        var source = staging;
        var entries = Directory.GetFileSystemEntries(staging);
        if (entries.Length == 1 && Directory.Exists(entries[0]))
        {
            source = entries[0];
        }

        if (Directory.Exists(full))
        {
            Directory.Delete(full, recursive: true);
        }

        Directory.Move(source, full);
        if (Directory.Exists(staging))
        {
            Directory.Delete(staging, recursive: true);
        }
    }

    /// <summary>
    /// Silent NSIS installation into <paramref name="targetFolder"/>. Shell execution lets Windows show the
    /// UAC prompt ("runas": Program Files needs administrator rights). NSIS wants /D last and without quotes.
    /// </summary>
    public static ProcessStartInfo InstallerStartInfo(string installerPath, string targetFolder) => new(installerPath)
    {
        UseShellExecute = true,
        Verb = "runas",
        Arguments = "/S /D=" + Path.GetFullPath(targetFolder).TrimEnd('\\', '/'),
    };

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    [GeneratedRegex(@"^qemu-xilinx-(?<version>\d+(?:\.\d+)+)-(?<host>win64|win32|arm64)-portable\.zip$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex XilinxZip();

    [GeneratedRegex(@"href=""(?<file>qemu-(?:w64|w32|arm)-setup-(?<date>\d{8})\.exe)""", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex WeilnetzInstaller();

    [GeneratedRegex(@"^qemu-(?<version>\d+\.\d+\.\d+(?:-rc\d+)?)-(?<host>win64|win32|arm64)(?:-(?<lite>[a-z][a-z0-9_]*))?-portable\.zip$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex PortableZip();
}

/// <summary>An asset of a GitHub release.</summary>
internal sealed record ReleaseAsset(string Name, string? Url, long? Size, string? Digest);
