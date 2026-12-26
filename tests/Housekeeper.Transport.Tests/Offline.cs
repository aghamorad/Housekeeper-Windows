using System.Net;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Housekeeper.Core;
using Housekeeper.Windows;

internal static class Offline
{
    const string Repo = "https://github.com/aghamorad/Housekeeper-Windows";
    const string Tag = "v0.3.0";
    const string Prefix = Repo + "/releases/download/" + Tag + "/";
    const string Api = "https://api.github.com/repos/aghamorad/Housekeeper-Windows/releases/latest";
    const string Name = "Housekeeper-0.3.0-Windows-x64.zip";
    const string Page = Repo + "/releases/tag/" + Tag;
    static HttpResponseMessage Reply(HttpStatusCode code, string text = "") => new(code) { Content = new StringContent(text) };
    static HttpResponseMessage Redirect(string to) { var r = Reply(HttpStatusCode.Found); r.Headers.Location = new Uri(to, UriKind.RelativeOrAbsolute); return r; }
    static byte[] Zip(string exeName = "Housekeeper.exe", bool extra = false)
    {
        // Unexecuted .NET test-assembly bytes padded for archive/PE identity checks; no executable ever launched.
        var image = File.ReadAllBytes(typeof(Offline).Assembly.Location); Array.Resize(ref image, 1 << 20);
        int pe = BitConverter.ToInt32(image, 0x3c); image[pe + 4] = 0x64; image[pe + 5] = 0x86;
        using var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            using (var o = z.CreateEntry(exeName).Open()) o.Write(image);
            if (extra) z.CreateEntry("Another.exe");
        }
        return ms.ToArray();
    }
    sealed class Fixture(Func<HttpRequestMessage, HttpResponseMessage> next) : HttpMessageHandler
    {
        public readonly List<string> Calls = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested(); Calls.Add(req.Method + " " + req.RequestUri!.AbsoluteUri);
            return Task.FromResult(next(req));
        }
    }
    sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    public static async Task Run(Action<bool, string> check)
    {
        byte[] zip = Zip(); string hash = Convert.ToHexString(SHA256.HashData(zip)).ToLowerInvariant();
        const string cdn = "https://release-assets.githubusercontent.com/fixture?ticket=synthetic";
        string json = System.Text.Json.JsonSerializer.Serialize(new
        {
            tag_name = Tag,
            html_url = Page,
            draft = false,
            prerelease = false,
            assets = new[]{
            new{name=Name,browser_download_url=Prefix+Name},new{name="SHA256SUMS.txt",browser_download_url=Prefix+"SHA256SUMS.txt"}}
        });
        var wire = new Fixture(r => r.RequestUri!.AbsoluteUri switch
        {
            Api => Reply(HttpStatusCode.OK, json),
            Prefix + "SHA256SUMS.txt" => Reply(HttpStatusCode.OK, hash + "  " + Name),
            Prefix + Name => Redirect(cdn),
            cdn => new(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) },
            _ => throw new Exception("Unexpected fixture request")
        });
        using var h = new HttpClient(wire);
        var offer = await WindowsRelease.CheckAsync(h, Architecture.X64);
        check(offer.UpdateAvailable && offer.ExpectedSha256 == hash && offer.AssetName == Name, "offer binds verified release, architecture and manifest digest");
        var clock = new Clock(); var shelf = new UpdateReviewShelf(clock);
        var ticket = shelf.Remember(offer); var other = shelf.Remember(offer with { LatestVersion = "0.3.1" });
        check(ticket != null && other != ticket && shelf.Begin(ticket) == offer, "two windows retain their independently reviewed offers");
        check(shelf.Begin(other) == null, "parallel update cannot start"); shelf.End();
        check(shelf.Begin(ticket) == null, "consumed ticket cannot be reused");
        clock.Now = clock.Now.AddMinutes(15); check(shelf.Begin(other) == null, "expired offer cannot start");
        check(shelf.Remember(offer with { UpdateAvailable = false }) == null, "unavailable release gets no install ticket");
        check(LoopbackRules.PublicProject("https://github.com/aghamorad/Housekeeper") && !LoopbackRules.PublicProject("https://example.invalid"), "open-project action is limited to displayed directory");
        var tmp = Directory.CreateTempSubdirectory("hk-contract-");
        try
        {
            int before = wire.Calls.Count;
            await WindowsRelease.StageExeAsync(offer, tmp.FullName, Architecture.X64, h);
            check(wire.Calls.Skip(before).SequenceEqual(new[] { "GET " + Prefix + Name, "GET " + cdn }), "install uses reviewed offer; does not resolve latest or manifest again");
            check(tmp.EnumerateFiles().Select(x => x.Name).SequenceEqual(new[] { "Housekeeper.exe" }), "verified executable only; no archive left behind");
            int fakeRequests = 0;
            async Task Rejected(string label, SelfUpdateStatus o, Func<HttpRequestMessage, HttpResponseMessage> response, Type? failure = null)
            {
                using var f = new HttpClient(new Fixture(r => { fakeRequests++; return response(r); }));
                var stage = tmp.CreateSubdirectory(Guid.NewGuid().ToString("N"));
                try { await WindowsRelease.StageExeAsync(o, stage.FullName, Architecture.X64, f); check(false, label); }
                catch (Exception e) when (e is IOException or BadImageFormatException or InvalidDataException)
                { check((failure == null || failure.IsInstanceOfType(e)) && !File.Exists(Path.Combine(stage.FullName, "package.zip")), label); }
            }
            await Rejected("changed package refused on byte hash", offer, _ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 1, 2 }) });
            var bad = Zip("Housekeeper.exe", true);
            await Rejected("package with unexpected member refused", offer with { ExpectedSha256 = Convert.ToHexString(SHA256.HashData(bad)) }, _ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bad) });
            var badDir = Zip("stale/Housekeeper.exe"); await Rejected("nested executable refused", offer with { ExpectedSha256 = Convert.ToHexString(SHA256.HashData(badDir)) }, _ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(badDir) });
            await Rejected("unexpected download destination refused", offer, _ => Redirect("https://example.invalid/release"));
            int n = fakeRequests;
            await Rejected("reviewed release/asset mismatch refused before download", offer with { DownloadUrl = Prefix + "different.zip" }, _ => throw new Exception("unexpected send"));
            check(n == fakeRequests, "identity mismatch made no transport call");
            using var down = new HttpClient(new Fixture(r => Reply(HttpStatusCode.ServiceUnavailable)));
            var offline = await WindowsRelease.CheckAsync(down, Architecture.X64);
            check(!offline.UpdateAvailable && offline.LatestVersion == "" && offline.Message.Contains("Could not"), "offline check is unknown, not up to date");
            using var fallback = new HttpClient(new Fixture(r => r.RequestUri!.AbsoluteUri switch
            {
                Api => Reply(HttpStatusCode.TooManyRequests),
                WindowsRelease.Latest => Redirect("/aghamorad/Housekeeper-Windows/releases/tag/v0.3.0"),
                Prefix + "SHA256SUMS.txt" => Reply(HttpStatusCode.OK, hash + "  " + Name),
                _ => throw new Exception("unexpected call")
            }));
            var via = await WindowsRelease.CheckAsync(fallback, Architecture.X64); check(via == offer, "rate-limit fallback produces identical reviewed offer");
            using var obsolete = new HttpClient(new Fixture(_ => Reply(HttpStatusCode.OK, json.Replace("0.3.0", "0.1.0"))));
            check((await WindowsRelease.CheckAsync(obsolete, Architecture.X64)).LatestVersion == "0.1.0", "confirmed older latest separately reported");
            using var preview = new HttpClient(new Fixture(_ => Reply(HttpStatusCode.OK, json.Replace("\"prerelease\":false", "\"prerelease\":true"))));
            check(!(await WindowsRelease.CheckAsync(preview, Architecture.X64)).UpdateAvailable, "marked prerelease not offered");
            await SwapCases(tmp.FullName, check);
        }
        finally { tmp.Delete(true); }
        const int port = 48123;
        Dictionary<string, string> normal = new() { ["Host"] = "127.0.0.1:48123", ["Origin"] = "http://127.0.0.1:48123", ["Content-Type"] = "application/json; charset=utf-8", ["Sec-Fetch-Site"] = "same-origin" };
        HttpRequestContext Req(Dictionary<string, string> hd) => new("POST", "/api/ui-ready", new(), hd, []);
        check(LoopbackRules.Trusted(Req(normal), port), "exact browser origin and host accepted");
        var noOrigin = new Dictionary<string, string>(normal); noOrigin.Remove("Origin");
        check(LoopbackRules.Trusted(Req(noOrigin), port), "same-origin browser metadata allows omitted Origin");
        check(!LoopbackRules.Trusted(Req(new(normal) { ["Origin"] = "http://127.0.0.1:48124" }), port), "unrelated local port not accepted as same origin");
        check(!LoopbackRules.Trusted(Req(new(normal) { ["Origin"] = "null" }), port), "opaque origin not accepted");
        check(!LoopbackRules.Trusted(Req(new(normal) { ["Host"] = "localhost:48123" }), port), "other authority is not the bound authority");
        check(LoopbackRules.MethodFor("/api/update/install") == "POST" && LoopbackRules.MethodFor("/api/update") == "GET", "install requires POST; review is read-only");
        check(LoopbackRules.MethodFor("/not-an-endpoint") == null, "unknown endpoints remain unknown");
    }
    static async Task SwapCases(string dir, Action<bool, string> check)
    {
        string target = Path.Combine(dir, "installed.txt"), newFile = Path.Combine(dir, "candidate.txt");
        await File.WriteAllTextAsync(target, "working"); await File.WriteAllTextAsync(newFile, "candidate");
        var old = WindowsUpdateSwap.Digest(target); var next = WindowsUpdateSwap.Digest(newFile);
        var r = await WindowsUpdateSwap.Apply(target, newFile, old, next, () => Task.FromResult(false));
        check(!r.Updated && r.Restored && File.ReadAllText(target) == "working", "unhealthy new startup restores exact previous bytes");
        r = await WindowsUpdateSwap.Apply(target, newFile, old, next, () => throw new IOException("test launch unavailable"));
        check(!r.Updated && r.Restored && File.ReadAllText(target) == "working", "launch failure restores exact previous bytes");
        r = await WindowsUpdateSwap.Apply(target, newFile, next, next, () => throw new Exception());
        check(!r.Updated && !r.Restored && File.ReadAllText(target) == "working", "changed precondition leaves installed bytes untouched");
        r = await WindowsUpdateSwap.Apply(target, newFile, old, next, () => Task.FromResult(true));
        check(r.Updated && File.ReadAllText(target) == "candidate" && File.ReadAllText(r.Backup!) == "working", "healthy startup retains distinct previous executable");
        await File.WriteAllTextAsync(target, "working");
        r = await WindowsUpdateSwap.Apply(target, newFile, old, next, () => { File.WriteAllText(target, "independent"); return Task.FromResult(false); });
        check(!r.Updated && !r.Restored && File.ReadAllText(target) == "independent" && File.ReadAllText(r.Backup!) == "working", "independently changed destination preserved on rollback");
    }
}
