using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.IO.Compression;
using System.Reflection.PortableExecutable;

namespace Housekeeper.Core;

/// <summary>A release offer contains the reviewed tag, exact native asset and its digest, never just "latest".</summary>
public static class WindowsRelease
{
    const string Repo = "https://github.com/" + SystemEngines.GitHubRepo;
    public const string Latest = Repo + "/releases/latest";
    const string Api = "https://api.github.com/repos/" + SystemEngines.GitHubRepo + "/releases/latest";
    const long MaxArchive = 256L << 20;
    static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    { Timeout = Timeout.InfiniteTimeSpan };
    static Version? Stable(string raw)
    {
        string s = raw.StartsWith('v') ? raw[1..] : raw;
        return s.Length <= 32 && Regex.IsMatch(s, @"\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z", RegexOptions.CultureInvariant)
            && Version.TryParse(s, out var v) ? v : null;
    }
    public static bool IsNewer(string candidate, string current) => Stable(candidate) is { } a && Stable(current) is { } b && a > b;
    static string? Asset(string tag, Architecture arch) => Stable(tag) is { } v && (arch == Architecture.X64 || arch == Architecture.Arm64)
        ? $"Housekeeper-{v}-Windows-{(arch == Architecture.X64 ? "x64" : "arm64")}.zip" : null;
    static string? String(JsonElement el, string key) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    static bool IsStableRelease(JsonElement el) => el.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.False
        && el.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.False;
    public static (string? AssetName, string? DownloadUrl, string? ChecksumsUrl) Select(JsonElement el, Architecture arch)
    {
        var tag = String(el, "tag_name"); if (tag == null || Asset(tag, arch) is not { } name || !el.TryGetProperty("assets", out var list) || list.ValueKind != JsonValueKind.Array) return default;
        var prefix = Repo + "/releases/download/" + tag + "/";
        var entries = list.EnumerateArray().ToArray();
        bool Match(string file)
        {
            var named = entries.Where(a => string.Equals(String(a, "name"), file, StringComparison.OrdinalIgnoreCase)).ToArray();
            return named.Length == 1 && String(named[0], "name") == file && String(named[0], "browser_download_url") == prefix + file;
        }
        return Match(name) && Match("SHA256SUMS.txt") ? (name, prefix + name, prefix + "SHA256SUMS.txt") : default;
    }
    public static string? Checksum(string text, string name)
    {
        string? found = null;
        foreach (var line in text.Split('\n'))
        {
            var fields = line.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 2 || !string.Equals(fields[^1].TrimStart('*'), name, StringComparison.OrdinalIgnoreCase)) continue;
            if (found != null || fields.Length != 2 || (fields[1] != name && fields[1] != "*" + name) ||
               fields[0].Length != 64 || !fields[0].All(Uri.IsHexDigit)) return null;
            found = fields[0].ToLowerInvariant();
        }
        return found;
    }
    static bool IsCdn(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo == "" && uri.Fragment == ""
        && uri.Host is "objects.githubusercontent.com" or "release-assets.githubusercontent.com";
    static bool Redirect(HttpStatusCode code) => (int)code is 301 or 302 or 303 or 307 or 308;
    static HttpRequestMessage Request(HttpMethod method, string url)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.UserAgent.ParseAdd("Housekeeper-Windows/" + SystemEngines.CurrentVersion);
        return req;
    }
    // Callers construct the first URL from the fixed repo and a validated tag/file. Only release CDN hops may follow.
    static async Task<HttpResponseMessage> AssetResponse(HttpClient http, string url, CancellationToken ct)
    {
        for (int i = 0; i < 5; i++)
        {
            using var req = Request(HttpMethod.Get, url);
            var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!Redirect(resp.StatusCode))
            {
                if (resp.StatusCode == HttpStatusCode.OK) return resp;
                resp.Dispose(); throw new InvalidDataException("Release asset unavailable.");
            }
            var next = resp.Headers.Location; resp.Dispose();
            if (next is not { IsAbsoluteUri: true } || !IsCdn(next)) throw new InvalidDataException("Unrecognized release download location.");
            url = next.AbsoluteUri;
        }
        throw new InvalidDataException("Too many release redirects.");
    }
    static async Task CopyBounded(HttpResponseMessage resp, Stream dest, long limit, CancellationToken ct)
    {
        if (resp.Content.Headers.ContentLength > limit) throw new InvalidDataException("Release asset too large.");
        using var s = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        byte[] buffer = new byte[81920]; long total = 0; int n;
        while ((n = await s.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            total += n; if (total > limit) throw new InvalidDataException("Release asset too large.");
            await dest.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
        }
        if (resp.Content.Headers.ContentLength is long expected && total != expected) throw new EndOfStreamException();
    }
    static async Task<string> ReadText(HttpResponseMessage r, int limit, CancellationToken ct)
    { using var ms = new MemoryStream(); await CopyBounded(r, ms, limit, ct).ConfigureAwait(false); return Encoding.UTF8.GetString(ms.ToArray()); }
    static SelfUpdateStatus NotReady(string message) => new(SystemEngines.CurrentVersion, "", false, Latest, message);
    public static async Task<SelfUpdateStatus> CheckAsync(HttpClient? fixture = null, Architecture? architecture = null, CancellationToken ct = default)
    {
        var http = fixture ?? Client; var arch = architecture ?? RuntimeInformation.ProcessArchitecture;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(18)); ct = timeout.Token;
        try
        {
            string tag, url; string? file = null, dl = null, sums = null;
            using var req = Request(HttpMethod.Get, Api);
            bool fallback = false;
            try
            {
                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (resp.StatusCode != HttpStatusCode.OK) { fallback = true; tag = url = ""; }
                else
                {
                    using var doc = JsonDocument.Parse(await ReadText(resp, 2 << 20, ct).ConfigureAwait(false));
                    var e = doc.RootElement;
                    tag = String(e, "tag_name") ?? ""; url = String(e, "html_url") ?? "";
                    if (Stable(tag) == null || url != Repo + "/releases/tag/" + tag || !IsStableRelease(e)) return NotReady("Could not verify a stable Housekeeper release.");
                    (file, dl, sums) = Select(e, arch);
                }
            }
            catch (HttpRequestException) { fallback = true; tag = url = ""; }
            if (fallback)
            {
                using var h = Request(HttpMethod.Head, Latest);
                using var r = await http.SendAsync(h, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!Redirect(r.StatusCode) || r.Headers.Location == null) return NotReady("Could not check for updates. Try again when online.");
                url = new Uri(new Uri(Latest), r.Headers.Location).AbsoluteUri;
                const string prefix = Repo + "/releases/tag/";
                if (!url.StartsWith(prefix, StringComparison.Ordinal) || Stable(tag = url[prefix.Length..]) == null) return NotReady("Could not verify the latest Housekeeper release.");
                file = Asset(tag, arch);
                var p = Repo + "/releases/download/" + tag + "/"; dl = p + file; sums = p + "SHA256SUMS.txt";
            }
            string ver = Stable(tag)!.ToString();
            if (!IsNewer(tag, SystemEngines.CurrentVersion)) return new(SystemEngines.CurrentVersion, ver, false, url, "No newer stable version is available.");
            if (file == null || dl == null || sums == null) return NotReady("This release has no verified package and checksum for this version of Windows.");
            using var manifest = await AssetResponse(http, sums, ct).ConfigureAwait(false);
            var hash = Checksum(await ReadText(manifest, 128 << 10, ct).ConfigureAwait(false), file);
            return hash == null ? NotReady("The release checksum is missing or ambiguous. Nothing will be installed.") :
                new(SystemEngines.CurrentVersion, ver, true, url, $"Housekeeper v{ver} is available.", file, dl, sums, hash);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or HttpRequestException or JsonException or InvalidOperationException or OperationCanceledException or FormatException)
        { return NotReady("Could not verify the update. Try again later; your current app has not changed."); }
    }
    public static async Task StageExeAsync(SelfUpdateStatus offer, string workDir, Architecture arch, HttpClient? fixture = null, CancellationToken ct = default)
    {
        string prefix = Repo + "/releases/tag/";
        var tag = offer.Url.StartsWith(prefix, StringComparison.Ordinal) ? offer.Url[prefix.Length..] : "";
        var file = Asset(tag, arch);
        if (!offer.UpdateAvailable || !IsNewer(tag, SystemEngines.CurrentVersion) || file == null || offer.AssetName != file ||
           offer.DownloadUrl != Repo + "/releases/download/" + tag + "/" + file ||
           offer.ExpectedSha256 is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit)) throw new InvalidDataException("Please check the release again.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromMinutes(5)); ct = timeout.Token;
        string zip = Path.Combine(workDir, "package.zip"), exe = Path.Combine(workDir, "Housekeeper.exe");
        using var resp = await AssetResponse(fixture ?? Client, offer.DownloadUrl, ct).ConfigureAwait(false);
        await using var pkg = new FileStream(zip, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        await CopyBounded(resp, pkg, MaxArchive, ct).ConfigureAwait(false); pkg.Position = 0;
        if (!Convert.ToHexString(await SHA256.HashDataAsync(pkg, ct).ConfigureAwait(false)).Equals(hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Package differs from the release you reviewed.");
        pkg.Position = 0;
        using var archive = new ZipArchive(pkg, ZipArchiveMode.Read, true);
        if (archive.Entries.Count is < 1 or > 2 || archive.Entries.Any(e => e.FullName is not ("Housekeeper.exe" or "README-Windows.txt"))
            || archive.Entries.Count(e => e.FullName == "Housekeeper.exe") != 1) throw new InvalidDataException("Unexpected release layout.");
        var payload = archive.GetEntry("Housekeeper.exe")!;
        if (payload.Length is < (1 << 20) or > MaxArchive) throw new InvalidDataException("Unexpected executable size.");
        await using var output = new FileStream(exe, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        using var entry = payload.Open(); byte[] buffer = new byte[81920]; long count = 0; int n;
        while ((n = await entry.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            count += n; if (count > payload.Length) throw new InvalidDataException("Invalid executable size.");
            await output.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
        }
        if (count != payload.Length) throw new InvalidDataException("Incomplete executable.");
        output.Position = 0;
        using var pe = new PEReader(output, PEStreamOptions.LeaveOpen);
        if (pe.PEHeaders.CoffHeader.Machine != (arch == Architecture.X64 ? Machine.Amd64 : Machine.Arm64))
            throw new InvalidDataException("Executable is not for this Windows architecture.");
    }
}
