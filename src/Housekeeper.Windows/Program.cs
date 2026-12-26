using System.Diagnostics;
using System.Drawing;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;
using Housekeeper.Core;

namespace Housekeeper.Windows;

internal static class Program
{
    private const string MutexName = "Local\\HousekeeperWindows_SingleInstance_v1";
    private const string WakePipeName = "HousekeeperWindows_WakePipe_v1";

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static string _html = "";
    private static byte[] _iconBytes = Array.Empty<byte>();
    private static string _token = "";
    private static string _baseUrl = "";
    private static readonly Lazy<ReviewedQuarantine> Cleanup = new(ReviewedQuarantine.ForCurrentUser);
    private static readonly Lazy<HomeSpaceLens> Space = new(HomeSpaceLens.ForCurrentUser);
    private static Control? _dispatcher;

    [STAThread]
    static void Main(string[] args)
    {
        if (args.FirstOrDefault() == "--finish-update") { UpdateRunner.Finish(args); return; }
        UpdateRunner.CaptureHealthEvent();
        using var mutex = new Mutex(initiallyOwned: true, MutexName, out bool isPrimary);
        if (!isPrimary)
        {
            TryWakeExistingInstance();
            return;
        }

        ApplicationConfiguration.Initialize();
        using var dispatcher = new Control();
        _ = dispatcher.Handle;
        _dispatcher = dispatcher;
        UpdateRunner.TidyCompleted();
        _html = LoadEmbeddedText("Housekeeper.Windows.index.html");
        _iconBytes = LoadEmbeddedBytes("Housekeeper.Windows.Icon.ico");
        _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        using var server = new LoopbackHttpServer(HandleRequestAsync);
        server.Start();
        _baseUrl = $"http://127.0.0.1:{server.Port}/#token={_token}";

        using var wakeCts = new CancellationTokenSource();
        _ = Task.Run(() => ListenForWakeAsync(wakeCts.Token));

        using var trayIcon = LoadTrayIcon();
        using var tray = new NotifyIcon
        {
            Icon = trayIcon,
            Text = $"Housekeeper v{SystemEngines.CurrentVersion} — Made by Morad",
            Visible = true
        };

        var menu = new ContextMenuStrip();
        menu.Items.Add("Open Housekeeper", null, (_, _) => OpenAppWindow(_baseUrl));
        menu.Items.Add("Start Guided Tour", null, (_, _) => OpenAppWindow(_baseUrl + "&tour=1"));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Cloudflare Clean VPN", null, (_, _) => OpenAppWindow(_baseUrl + "&tab=vpn"));
        menu.Items.Add("Clean Up (Safe Quarantine)", null, (_, _) => OpenAppWindow(_baseUrl + "&tab=clean"));
        menu.Items.Add("Space Lens", null, (_, _) => OpenAppWindow(_baseUrl + "&tab=space"));
        menu.Items.Add("Speed Test", null, (_, _) => OpenAppWindow(_baseUrl + "&tab=speed"));
        menu.Items.Add("DNS Switcher", null, (_, _) => OpenAppWindow(_baseUrl + "&tab=dns"));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Open Quarantine Folder", null, (_, _) =>
        {
            if (!TryOpenQuarantine()) MessageBox.Show("No accessible Quarantine folder yet. Files you move will appear there.", "Housekeeper");
        });
        menu.Items.Add("Quit Housekeeper", null, (_, _) =>
        {
            wakeCts.Cancel();
            tray.Visible = false;
            Application.Exit();
        });
        tray.ContextMenuStrip = menu;
        tray.DoubleClick += (_, _) => OpenAppWindow(_baseUrl);

        OpenAppWindow(_baseUrl);
        Application.Run();
    }

    private static void TryWakeExistingInstance()
    {
        try
        {
            using var client = new NamedPipeClientStream(".", WakePipeName, PipeDirection.Out);
            client.Connect(1200);
            var msg = Encoding.UTF8.GetBytes("OPEN");
            client.Write(msg, 0, msg.Length);
            client.Flush();
        }
        catch { }
    }

    private static async Task ListenForWakeAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(WakePipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(2));
                var wake = new byte[4];
                await pipe.ReadExactlyAsync(wake, deadline.Token).ConfigureAwait(false);
                if (wake.AsSpan().SequenceEqual("OPEN"u8)) OpenAppWindow(_baseUrl);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch { await Task.Delay(300, ct).ConfigureAwait(false); }
        }
    }

    private static Icon LoadTrayIcon()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
            {
                var extracted = Icon.ExtractAssociatedIcon(exe);
                if (extracted is not null) return extracted;
            }
        }
        catch { }

        try
        {
            if (_iconBytes.Length > 0)
            {
                using var ms = new MemoryStream(_iconBytes);
                return new Icon(ms);
            }
        }
        catch { }

        return (Icon)SystemIcons.Shield.Clone();
    }

    private static void OpenAppWindow(string url)
    {
        try
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var profileDir = Path.Combine(localAppData, "Housekeeper", "AppShell");
            Directory.CreateDirectory(profileDir);

            string? browser = FindChromiumHost();
            if (browser is not null)
            {
                var args =
                    $"--app=\"{url}\" " +
                    $"--user-data-dir=\"{profileDir}\" " +
                    "--window-size=1180,790 " +
                    "--no-first-run " +
                    "--no-default-browser-check " +
                    "--disable-extensions " +
                    "--disable-background-mode";
                Process.Start(new ProcessStartInfo(browser, args) { UseShellExecute = false });
                return;
            }
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { }
    }

    private static string? FindChromiumHost()
    {
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        string[] candidates =
        [
            Path.Combine(pf86, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(pf, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(local, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(pf, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(pf86, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(local, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(pf, "BraveSoftware", "Brave-Browser", "Application", "brave.exe")
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    private static async Task<HttpResponsePayload> HandleRequestAsync(HttpRequestContext req)
    {
        if (req.Path == "/" || req.Path == "/index.html")
            return new HttpResponsePayload(200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(_html));

        if (req.Path == "/favicon.ico")
            return new HttpResponsePayload(200, "image/x-icon", _iconBytes);

        if (!req.Headers.TryGetValue("X-HK-Token", out var supplied) || supplied != _token)
            return JsonResp(403, new { error = "Forbidden" });

        var expectedMethod = LoopbackRules.MethodFor(req.Path);
        if (expectedMethod == null) return JsonResp(404, new { error = "Unknown endpoint" });
        if (req.Method != expectedMethod) return JsonResp(405, new { error = "Method not allowed" });
        object result = req.Path switch
        {
            "/api/review" => ReviewPc(),
            "/api/ask" => await AskAsync(req.Body).ConfigureAwait(false),
            "/api/info" => new
            {
                model = Suggested, machine = Environment.MachineName,
                os = RuntimeInformation.OSDescription,
                arch = RuntimeInformation.OSArchitecture.ToString(),
                version = SystemEngines.CurrentVersion,
                commit = SystemEngines.SourceCommit,
                home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                quarantine = SystemEngines.QuarantineRoot,
                warpEndpoints = CloudflareVpnEngine.WarpEndpoints,
                dnsPresets = SystemEngines.DnsPresets
            },
            "/api/warp" => await HandleWarpAsync(req.Body).ConfigureAwait(false),
            "/api/cf/verify" => await HandleCfVerifyAsync(req.Body).ConfigureAwait(false),
            "/api/cf/scan" => await CloudflareVpnEngine.ScanCleanIpsAsync(24, 443).ConfigureAwait(false),
            "/api/clean/scan" => Cleanup.Value.Scan(),
            "/api/clean/quarantine" => HandleQuarantine(req.Body),
            "/api/quarantine/open" => OpenQuarantineEndpoint(),
            "/api/space" => Space.Value.Browse(req.Query.GetValueOrDefault("path")),
            "/api/speed" => await SystemEngines.RunSpeedTestAsync().ConfigureAwait(false),
            "/api/ui-ready" => ConfirmUiReady(),
            "/api/update" => await UpdateRunner.Review().ConfigureAwait(false),
            "/api/update/install" => await HandleUpdateInstallAsync(req.Body).ConfigureAwait(false),
            "/api/open-url" => HandleOpenUrl(req.Body),
            _ => new { error = "Unknown endpoint" }
        };

        return JsonResp(200, result);
    }

    private static readonly HttpClient Local = new(new HttpClientHandler { UseProxy = false, UseCookies = false, AllowAutoRedirect = false })
    {
        BaseAddress = new Uri("http://127.0.0.1:11434/api/"), Timeout = TimeSpan.FromMinutes(15)
    };

    private static string Suggested => new Microsoft.VisualBasic.Devices.ComputerInfo().TotalPhysicalMemory >= 15UL << 30
        ? "qwen2.5:3b" : "qwen2.5:1.5b";

    private static object ReviewPc()
    {
        var disk = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory)!);
        var items = Cleanup.Value.CountForOverview();
        var free = disk.AvailableFreeSpace;
        var total = disk.TotalSize;
        var summary = $"System drive: {free / 1073741824.0:F1} GiB free of {total / 1073741824.0:F1} GiB. " +
            (free < total / 10 ? "Under 10% remains. Start with Space Lens. " : "") +
            $"Clean Up preview: {items.Count} eligible files ({items.Bytes / 1048576.0:F1} MiB) in a limited scan. " +
            "Review them in Clean Up before quarantining anything. Permissions and startup apps were not checked.";
        return new { summary };
    }

    private static async Task<object> AskAsync(byte[] body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        bool pull = root.TryGetProperty("download", out var flag) && flag.ValueKind == JsonValueKind.True;
        string question = root.TryGetProperty("question", out var q) ? q.GetString()?.Trim() ?? "" : "";
        if (!pull && question.Length is 0 or > 1500) return new { error = "Enter a question of up to 1,500 characters." };
        try
        {
            object request = pull ? new { model = Suggested, stream = false } : new {
                model = Suggested, stream = false, prompt = question,
                system = "You are Housekeeper on Windows. Answer directly in plain language with one reversible next step. Only the supplied scan is evidence. Never claim to inspect permissions or change files. Never recommend deleting system files or disabling protection. " + JsonSerializer.Serialize(ReviewPc()),
                options = new { temperature = 0.2, num_predict = 320 }
            };
            using var response = await Local.PostAsync(pull ? "pull" : "generate",
                new StringContent(JsonSerializer.Serialize(request), Encoding.UTF8, "application/json")).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return new { error = pull ? "Download failed. Check disk space and connection." : "Check that the recommended model is installed in Ollama." };
            using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
            return new { answer = pull ? (result.RootElement.GetProperty("status").GetString() == "success" ? "Model ready." : "Download incomplete.") : result.RootElement.GetProperty("response").GetString() };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException)
        { return new { error = "Could not complete the request. Check that Ollama is running on this PC." }; }
    }

    private static async Task<object> HandleWarpAsync(byte[] body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var ep = root.TryGetProperty("endpoint", out var e) ? e.GetString() ?? CloudflareVpnEngine.WarpEndpoints[0] : CloudflareVpnEngine.WarpEndpoints[0];
        var heavy = root.TryGetProperty("heavyJunk", out var h) && h.GetBoolean();
        return await CloudflareVpnEngine.GenerateAmneziaWarpAsync(ep, heavy, amnezia3x: true, registerOnline: true).ConfigureAwait(false);
    }

    private static async Task<object> HandleCfVerifyAsync(byte[] body)
    {
        using var doc = JsonDocument.Parse(body);
        var tok = doc.RootElement.GetProperty("token").GetString() ?? "";
        return await CloudflareVpnEngine.VerifyTokenAsync(tok).ConfigureAwait(false);
    }

    private static object HandleQuarantine(byte[] body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("reviewId", out var r) || r.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("ids", out var ids) || ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() is < 1 or > 40 ||
            ids.EnumerateArray().Any(id => id.ValueKind != JsonValueKind.String))
            return new CleanupResult(0, 0, "Scan again and choose files from the current list. No files moved.");
        return Cleanup.Value.Quarantine(r.GetString(), ids.EnumerateArray().Select(id => id.GetString()!).ToArray());
    }

    private static object OpenQuarantineEndpoint()
    {
        return TryOpenQuarantine() ? new { ok = true, message = "Opened Quarantine in Explorer." } :
            new { ok = false, message = "No accessible Quarantine folder yet. Files you move will appear there." };
    }

    private static object ConfirmUiReady() { UpdateRunner.ConfirmReady(); return new { ok = true }; }

    private static async Task<object> HandleUpdateInstallAsync(byte[] body)
    {
        using var doc = JsonDocument.Parse(body);
        var ticket = doc.RootElement.TryGetProperty("ticket", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        var res = await UpdateRunner.Start(ticket).ConfigureAwait(false);
        if (res.Restarting)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(350).ConfigureAwait(false);
                if (_dispatcher is { IsDisposed: false } dispatcher) dispatcher.BeginInvoke((Action)Application.Exit);
            });
        }
        return res;
    }

    private static object HandleOpenUrl(byte[] body)
    {
        using var doc = JsonDocument.Parse(body);
        var url = doc.RootElement.TryGetProperty("url", out var u) ? (u.GetString() ?? "") : "";
        if (!LoopbackRules.PublicProject(url)) return new { ok = false, error = "This link is not in the app directory." };
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); return new { ok = true }; }
        catch (System.ComponentModel.Win32Exception) { return new { ok = false, error = "Could not open your browser." }; }
    }

    private static bool TryOpenQuarantine()
    {
        try
        {
            if (!Cleanup.Value.CanOpenRecovery()) return false;
            using var explorer = Process.Start(new ProcessStartInfo("explorer.exe") {
                UseShellExecute = false, ArgumentList = { SystemEngines.QuarantineRoot }
            });
            return explorer != null;
        }
        catch { return false; }
    }

    private static HttpResponsePayload JsonResp(int status, object data)
        => new(status, "application/json; charset=utf-8", JsonSerializer.SerializeToUtf8Bytes(data, JsonOpts));

    private static string LoadEmbeddedText(string name)
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Missing resource {name}");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static byte[] LoadEmbeddedBytes(string name)
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream(name);
        if (stream is null) return Array.Empty<byte>();
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }
}
