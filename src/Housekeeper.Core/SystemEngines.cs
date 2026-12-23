using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Housekeeper.Core;

public record JunkItem(string Path, string Name, string Category, long SizeBytes);
public record SpaceEntry(string Path, string Name, bool IsDirectory, long SizeBytes);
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
    string? ChecksumsUrl = null);
public record SelfUpdateInstallResult(bool Ok, bool Restarting, string Message, string? FallbackUrl = null);

public static class SystemEngines
{
    public const string CurrentVersion = "0.2.2";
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
        if (string.IsNullOrWhiteSpace(rawPath)) return true;
        string full;
        try { full = Path.GetFullPath(rawPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch { return true; }

        if (full.Length <= 3) return true; // Drive root like C:\ or /
        string[] blocked =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            QuarantineRoot
        ];

        foreach (var b in blocked)
        {
            if (string.IsNullOrWhiteSpace(b)) continue;
            var norm = Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(full, norm, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static List<JunkItem> ScanSafeJunk()
    {
        var items = new List<JunkItem>();
        var tempDir = Path.GetTempPath();
        if (Directory.Exists(tempDir))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(tempDir).Take(120))
            {
                try
                {
                    if (IsProtectedPath(entry)) continue;
                    var name = Path.GetFileName(entry);
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    long size = MeasurePathBytes(entry, maxDepth: 2);
                    if (size > 0)
                        items.Add(new JunkItem(entry, name, "Temp Files", size));
                }
                catch { }
            }
        }
        return items.OrderByDescending(i => i.SizeBytes).ToList();
    }

    /// <summary>
    /// Moves items to ~/Housekeeper Quarantine instead of deleting them permanently.
    /// Refuses protected system/user roots.
    /// </summary>
    public static int MoveToQuarantine(IEnumerable<string> paths)
    {
        var safeList = paths.Where(p => !IsProtectedPath(p)).ToList();
        if (safeList.Count == 0) return 0;

        Directory.CreateDirectory(QuarantineRoot);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var batchDir = Path.Combine(QuarantineRoot, stamp);
        Directory.CreateDirectory(batchDir);
        int moved = 0;

        foreach (var path in safeList)
        {
            try
            {
                var name = Path.GetFileName(path);
                if (string.IsNullOrWhiteSpace(name)) continue;
                var dest = Path.Combine(batchDir, name);
                if (File.Exists(path))
                {
                    File.Move(path, dest, overwrite: true);
                    moved++;
                }
                else if (Directory.Exists(path))
                {
                    Directory.Move(path, dest);
                    moved++;
                }
            }
            catch { }
        }
        return moved;
    }

    public static List<SpaceEntry> BrowseFolder(string folderPath)
    {
        var results = new List<SpaceEntry>();
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return results;

        foreach (var dir in Directory.EnumerateDirectories(folderPath))
        {
            try
            {
                results.Add(new SpaceEntry(dir, Path.GetFileName(dir), true, MeasurePathBytes(dir, maxDepth: 2)));
            }
            catch { }
        }
        foreach (var file in Directory.EnumerateFiles(folderPath))
        {
            try
            {
                var fi = new FileInfo(file);
                results.Add(new SpaceEntry(file, fi.Name, false, fi.Length));
            }
            catch { }
        }
        return results.OrderByDescending(r => r.SizeBytes).Take(80).ToList();
    }

    public static long MeasurePathBytes(string path, int maxDepth = 3)
    {
        try
        {
            if (File.Exists(path)) return new FileInfo(path).Length;
            if (!Directory.Exists(path) || maxDepth < 0) return 0;
            long total = 0;
            foreach (var f in Directory.EnumerateFiles(path))
            {
                try { total += new FileInfo(f).Length; } catch { }
            }
            if (maxDepth > 0)
            {
                foreach (var d in Directory.EnumerateDirectories(path))
                {
                    var attrs = File.GetAttributes(d);
                    if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                    total += MeasurePathBytes(d, maxDepth - 1);
                }
            }
            return total;
        }
        catch { return 0; }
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

    public static bool IsNewerVersion(string candidate, string current)
    {
        var a = ParseSemver(candidate);
        var b = ParseSemver(current);
        for (int i = 0; i < 3; i++)
        {
            if (a[i] > b[i]) return true;
            if (a[i] < b[i]) return false;
        }
        return false;
    }

    private static int[] ParseSemver(string raw)
    {
        var clean = (raw ?? "").Trim().TrimStart('v', 'V').Split('-', '+')[0];
        var parts = clean.Split('.');
        int[] nums = [0, 0, 0];
        for (int i = 0; i < Math.Min(3, parts.Length); i++)
            _ = int.TryParse(parts[i], out nums[i]);
        return nums;
    }

    public static (string? AssetName, string? DownloadUrl, string? ChecksumsUrl) SelectWindowsAsset(
        JsonElement releaseRoot,
        Architecture arch)
    {
        if (!releaseRoot.TryGetProperty("assets", out var assetsEl) || assetsEl.ValueKind != JsonValueKind.Array)
            return (null, null, null);

        string preferred = arch == Architecture.Arm64 ? "Windows-arm64.zip" : "Windows-x64.zip";
        string fallback = "Windows-x64.zip";
        string? pName = null, pUrl = null, fName = null, fUrl = null, sumsUrl = null;

        foreach (var asset in assetsEl.EnumerateArray())
        {
            var name = asset.TryGetProperty("name", out var n) ? (n.GetString() ?? "") : "";
            var url = asset.TryGetProperty("browser_download_url", out var u) ? (u.GetString() ?? "") : "";
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(url)) continue;

            if (name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase)) sumsUrl = url;
            else if (name.EndsWith(preferred, StringComparison.OrdinalIgnoreCase)) { pName = name; pUrl = url; }
            else if (name.EndsWith(fallback, StringComparison.OrdinalIgnoreCase)) { fName = name; fUrl = url; }
        }
        return pUrl is not null ? (pName, pUrl, sumsUrl) : (fName, fUrl, sumsUrl);
    }

    public static string? ParseExpectedSha256(string checksumsText, string assetName)
    {
        foreach (var raw in (checksumsText ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            var parts = raw.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            var hash = parts[0].Trim().ToLowerInvariant();
            var file = parts[^1].Trim().TrimStart('*');
            if (file.Equals(assetName, StringComparison.OrdinalIgnoreCase) && hash.Length == 64)
                return hash;
        }
        return null;
    }

    public static async Task<SelfUpdateStatus> CheckSelfUpdateAsync()
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{GitHubRepo}/releases/latest");
            req.Headers.UserAgent.ParseAdd($"Housekeeper-Windows/{CurrentVersion}");
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var resp = await Http.SendAsync(req);
            if (!resp.IsSuccessStatusCode)
            {
                var fb = await CheckSelfUpdateViaRedirectAsync().ConfigureAwait(false);
                return fb ?? new SelfUpdateStatus(CurrentVersion, CurrentVersion, false, $"https://github.com/{GitHubRepo}/releases/latest", $"Housekeeper v{CurrentVersion} is up to date.");
            }
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            var tag = (root.GetProperty("tag_name").GetString() ?? CurrentVersion).Trim().TrimStart('v', 'V');
            var url = root.GetProperty("html_url").GetString() ?? $"https://github.com/{GitHubRepo}/releases/latest";
            var (assetName, downloadUrl, checksumsUrl) = SelectWindowsAsset(root, RuntimeInformation.OSArchitecture);
            bool newer = IsNewerVersion(tag, CurrentVersion);
            return new SelfUpdateStatus(
                CurrentVersion, tag, newer, url,
                newer ? $"A new update (v{tag}) is ready to install." : $"Housekeeper v{CurrentVersion} is up to date.",
                assetName, downloadUrl, checksumsUrl);
        }
        catch
        {
            var fb = await CheckSelfUpdateViaRedirectAsync().ConfigureAwait(false);
            return fb ?? new SelfUpdateStatus(CurrentVersion, CurrentVersion, false, $"https://github.com/{GitHubRepo}/releases/latest", $"Could not check GitHub right now (v{CurrentVersion}).");
        }
    }

    private static async Task<SelfUpdateStatus?> CheckSelfUpdateViaRedirectAsync()
    {
        try
        {
            var latestPage = $"https://github.com/{GitHubRepo}/releases/latest";
            using var head = new HttpRequestMessage(HttpMethod.Head, latestPage);
            head.Headers.UserAgent.ParseAdd($"Housekeeper-Windows/{CurrentVersion}");
            using var resp = await Http.SendAsync(head).ConfigureAwait(false);
            var finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? "";
            var marker = "/releases/tag/";
            var idx = finalUrl.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return null;
            var rawTag = finalUrl[(idx + marker.Length)..].Split('?')[0].Trim('/');
            var tag = rawTag.TrimStart('v', 'V');
            if (string.IsNullOrEmpty(tag)) return null;
            if (!IsNewerVersion(tag, CurrentVersion))
                return new SelfUpdateStatus(CurrentVersion, CurrentVersion, false, finalUrl, $"Housekeeper v{CurrentVersion} is up to date.");

            var sumsUrl = $"https://github.com/{GitHubRepo}/releases/download/{rawTag}/SHA256SUMS.txt";
            var sumsText = await Http.GetStringAsync(sumsUrl).ConfigureAwait(false);
            string preferred = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "Windows-arm64.zip" : "Windows-x64.zip";
            string? picked = null;
            foreach (var raw in sumsText.Split('\n'))
            {
                var parts = raw.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2) continue;
                var fname = parts[^1].TrimStart('*');
                if (fname.EndsWith(preferred, StringComparison.OrdinalIgnoreCase)) { picked = fname; break; }
                if (picked == null && fname.EndsWith("Windows-x64.zip", StringComparison.OrdinalIgnoreCase)) picked = fname;
            }
            if (picked == null) return null;
            var dlUrl = $"https://github.com/{GitHubRepo}/releases/download/{rawTag}/{picked}";
            return new SelfUpdateStatus(CurrentVersion, tag, true, finalUrl, $"A new update (v{tag}) is ready to install.", picked, dlUrl, sumsUrl);
        }
        catch { return null; }
    }

    public static bool IsAllowedUpdateUrl(string? rawUrl)
    {
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)) return false;
        var host = uri.Host.ToLowerInvariant();
        return host is "github.com" or "objects.githubusercontent.com" or "release-assets.githubusercontent.com";
    }

    public static async Task<SelfUpdateInstallResult> DownloadAndStageSelfUpdateAsync(string? currentExePath, int currentPid)
    {
        var check = await CheckSelfUpdateAsync().ConfigureAwait(false);
        if (!check.UpdateAvailable)
            return new SelfUpdateInstallResult(true, false, check.Message);

        if (string.IsNullOrWhiteSpace(check.DownloadUrl) || string.IsNullOrWhiteSpace(check.AssetName))
            return new SelfUpdateInstallResult(false, false, "No Windows package was attached to this release.", check.Url);

        if (!IsAllowedUpdateUrl(check.DownloadUrl))
            return new SelfUpdateInstallResult(false, false, "Update download link is not from an official GitHub HTTPS host; update aborted.", check.Url);

        if (string.IsNullOrWhiteSpace(check.ChecksumsUrl) || !IsAllowedUpdateUrl(check.ChecksumsUrl))
            return new SelfUpdateInstallResult(false, false, "This release is missing SHA256SUMS.txt; refusing to install an unverified update.", check.Url);

        if (string.IsNullOrWhiteSpace(currentExePath) || !File.Exists(currentExePath) ||
            !currentExePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return new SelfUpdateInstallResult(false, false, "In-app update only runs from a packaged Housekeeper.exe build.", check.Url);
        }

        var stageDir = Path.Combine(Path.GetTempPath(), $"Housekeeper-Update-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stageDir);
        var zipPath = Path.Combine(stageDir, check.AssetName);
        var extractDir = Path.Combine(stageDir, "extracted");

        try
        {
            using var dlHttp = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            dlHttp.DefaultRequestHeaders.UserAgent.ParseAdd($"Housekeeper-Windows/{CurrentVersion}");
            using (var resp = await dlHttp.GetAsync(check.DownloadUrl, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                await using var net = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
                await using var fs = File.Create(zipPath);
                await net.CopyToAsync(fs).ConfigureAwait(false);
            }

            var sums = await dlHttp.GetStringAsync(check.ChecksumsUrl).ConfigureAwait(false);
            var expected = ParseExpectedSha256(sums, check.AssetName);
            if (expected is null)
                return new SelfUpdateInstallResult(false, false, "Could not verify SHA-256 checksum from release; update aborted safely.", check.Url);
            using (var sha = SHA256.Create())
            await using (var s = File.OpenRead(zipPath))
            {
                var actual = Convert.ToHexString(sha.ComputeHash(s)).ToLowerInvariant();
                if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                    return new SelfUpdateInstallResult(false, false, "Update failed SHA-256 verification and was discarded.", check.Url);
            }

            ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);
            var newExe = Directory.GetFiles(extractDir, "Housekeeper.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (newExe is null || new FileInfo(newExe).Length < 1024 * 1024)
                return new SelfUpdateInstallResult(false, false, "Downloaded archive did not contain a valid Housekeeper.exe.", check.Url);

            var targetDir = Path.GetDirectoryName(currentExePath)!;
            var probe = Path.Combine(targetDir, $".hk-write-test-{Guid.NewGuid():N}");
            try { File.WriteAllText(probe, "ok"); File.Delete(probe); }
            catch { return new SelfUpdateInstallResult(false, false, "Housekeeper's folder is read-only. Move Housekeeper.exe to Desktop or Documents to update in 1 click.", check.Url); }

            var scriptPath = Path.Combine(stageDir, "apply-update.cmd");
            var backupPath = currentExePath + ".old";
            var script = $"""
                @echo off
                setlocal
                set "PID={currentPid}"
                set "TARGET={currentExePath}"
                set "BACKUP={backupPath}"
                set "NEWEXE={newExe}"
                set "STAGE={stageDir}"
                set /a tries=0
                :waitloop
                tasklist /FI "PID eq %PID%" 2>NUL | find /I "%PID%" >NUL
                if "%ERRORLEVEL%"=="0" (
                  set /a tries+=1
                  if %tries% LSS 30 (
                    timeout /t 1 /nobreak >NUL
                    goto waitloop
                  )
                )
                if exist "%BACKUP%" del /f /q "%BACKUP%" >NUL 2>&1
                move /Y "%TARGET%" "%BACKUP%" >NUL 2>&1
                copy /Y "%NEWEXE%" "%TARGET%" >NUL 2>&1
                if errorlevel 1 (
                  if exist "%BACKUP%" move /Y "%BACKUP%" "%TARGET%" >NUL 2>&1
                  exit /b 1
                )
                if exist "%BACKUP%" del /f /q "%BACKUP%" >NUL 2>&1
                start "" "%TARGET%"
                rmdir /s /q "%STAGE%" >NUL 2>&1
                """;
            await File.WriteAllTextAsync(scriptPath, script, Encoding.ASCII).ConfigureAwait(false);
            Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{scriptPath}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });
            return new SelfUpdateInstallResult(true, true, $"Housekeeper v{check.LatestVersion} downloaded and verified. Restarting now…");
        }
        catch (Exception ex)
        {
            try { Directory.Delete(stageDir, recursive: true); } catch { }
            return new SelfUpdateInstallResult(false, false, $"Update download did not finish: {ex.Message}", check.Url);
        }
    }
}
