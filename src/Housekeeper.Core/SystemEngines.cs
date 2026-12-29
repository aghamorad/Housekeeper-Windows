using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Housekeeper.Core;

public record SpeedTestOutput(double DownloadMbps, double UploadMbps, double PingMs, double JitterMs, string Verdict, string? Error = null);
public record DnsPreset(string Id, string Name, string Primary, string Secondary, string Description);
public record SelfUpdateStatus(
    string CurrentVersion,
    string LatestVersion,
    bool UpdateAvailable,
    string Url,
    string Message,
    string? AssetName = null,
    string? DownloadUrl = null,
    string? ChecksumsUrl = null,
    string? ExpectedSha256 = null);
public record SelfUpdateInstallResult(bool Ok, bool Restarting, string Message, string? FallbackUrl = null);

public static class SystemEngines
{
    public const string CurrentVersion = "0.2.4";
    public const string GitHubRepo = "aghamorad/Housekeeper-Windows";

    public static string SourceCommit
    {
        get
        {
            var attrs = typeof(SystemEngines).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>();
            return attrs.FirstOrDefault(a => a.Key == "HousekeeperCommit")?.Value ?? "dev";
        }
    }

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(12) };

    public static readonly DnsPreset[] DnsPresets =
    [
        new("auto", "Automatic (Router / DHCP)", "", "", "Restores default ISP or router DNS."),
        new("shecan", "Shecan (Iran 403 Bypass)", "178.22.122.100", "185.51.200.2", "Iranian anti-sanction DNS."),
        new("begzar", "Begzar (Iran 403 Bypass)", "185.55.226.26", "185.55.225.25", "Iranian anti-sanction DNS."),
        new("electro", "Electro Public", "194.5.193.5", "194.5.193.6", "Public Iranian gaming & developer DNS."),
        new("403", "403.online", "10.202.10.202", "10.202.10.102", "Iranian carrier-only 403 bypass DNS.")
    ];

    public static string QuarantineRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Housekeeper Quarantine");

    public static bool IsProtectedPath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath) || !Path.IsPathFullyQualified(rawPath)) return true;
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawPath));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.Equals(full,Path.GetPathRoot(full),comparison) || string.Equals(full,home,comparison)) return true;
            foreach (var root in new[] {
                Environment.GetFolderPath(Environment.SpecialFolder.Windows), Environment.GetFolderPath(Environment.SpecialFolder.System),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), Environment.GetFolderPath(Environment.SpecialFolder.Desktop), QuarantineRoot })
            {
                if (string.IsNullOrEmpty(root) || string.Equals(root,home,comparison)) continue;
                var dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
                if (string.Equals(full,dir,comparison) || full.StartsWith(dir+Path.DirectorySeparatorChar,comparison)) return true;
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException) { return true; }
    }

    public static async Task<SpeedTestOutput> RunSpeedTestAsync()
    {
        try
        {
            var rtts = new List<double>();
            for (int i = 0; i < 5; i++)
            {
                var sw = Stopwatch.StartNew();
                using var resp = await Http.GetAsync("https://speed.cloudflare.com/__down?bytes=0");
                sw.Stop();
                if (resp.IsSuccessStatusCode) rtts.Add(sw.Elapsed.TotalMilliseconds);
            }
            if (rtts.Count == 0)
                return new SpeedTestOutput(0, 0, 0, 0, "Could not reach speed test server.", "Connection failed");

            rtts.Sort();
            double ping = rtts[rtts.Count / 2];
            double jitter = rtts.Count > 1 ? Enumerable.Range(1, rtts.Count - 1).Average(i => Math.Abs(rtts[i] - rtts[i - 1])) : 0;

            var dlSw = Stopwatch.StartNew();
            var bytes = await Http.GetByteArrayAsync("https://speed.cloudflare.com/__down?bytes=10485760");
            dlSw.Stop();
            double dlMbps = (bytes.Length * 8.0) / (Math.Max(0.05, dlSw.Elapsed.TotalSeconds) * 1_000_000.0);

            var upPayload = new byte[2 * 1024 * 1024];
            var upSw = Stopwatch.StartNew();
            using var upResp = await Http.PostAsync("https://speed.cloudflare.com/__up", new ByteArrayContent(upPayload));
            upSw.Stop();
            double ulMbps = upResp.IsSuccessStatusCode
                ? (upPayload.Length * 8.0) / (Math.Max(0.05, upSw.Elapsed.TotalSeconds) * 1_000_000.0)
                : 0;

            var verdict = dlMbps >= 100 ? "Very fast connection"
                : dlMbps >= 25 ? "Good everyday connection"
                : dlMbps >= 10 ? "Moderate connection"
                : "Slow connection";

            return new SpeedTestOutput(Math.Round(dlMbps, 1), Math.Round(ulMbps, 1), Math.Round(ping, 0), Math.Round(jitter, 1), verdict);
        }
        catch (Exception ex)
        {
            return new SpeedTestOutput(0, 0, 0, 0, "Speed test incomplete", ex.Message);
        }
    }

    public static bool IsNewerVersion(string candidate, string current) => WindowsRelease.IsNewer(candidate, current);
    public static (string? AssetName, string? DownloadUrl, string? ChecksumsUrl) SelectWindowsAsset(JsonElement root, Architecture arch)
        => WindowsRelease.Select(root, arch);
    public static string? ParseExpectedSha256(string text, string name) => WindowsRelease.Checksum(text, name);
    public static Task<SelfUpdateStatus> CheckSelfUpdateAsync() => WindowsRelease.CheckAsync();
}
