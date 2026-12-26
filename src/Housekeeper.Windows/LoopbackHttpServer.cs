using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Housekeeper.Windows;

internal sealed record HttpRequestContext(
    string Method,
    string Path,
    Dictionary<string, string> Query,
    Dictionary<string, string> Headers,
    byte[] Body);

internal sealed record HttpResponsePayload(
    int StatusCode,
    string ContentType,
    byte[] Body);

/// <summary>
/// Pure loopback TCP HTTP/1.1 server bound strictly to 127.0.0.1.
/// Never touches Windows http.sys URL ACLs, never requires Admin elevation,
/// and never triggers Windows Firewall prompts on any Windows 10/11 PC.
/// </summary>
internal sealed class LoopbackHttpServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly Func<HttpRequestContext, Task<HttpResponsePayload>> _handler;
    private readonly CancellationTokenSource _cts = new();

    private readonly SemaphoreSlim _connections = new(24);
    public int Port { get; }

    public LoopbackHttpServer(Func<HttpRequestContext, Task<HttpResponsePayload>> handler)
    {
        _handler = handler;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
    }

    public void Start() => _ = Task.Run(() => AcceptLoopAsync(_cts.Token));

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { continue; }

            if (!_connections.Wait(0)) { client.Dispose(); continue; }
            _ = HandleBoundedAsync(client, ct);
        }
    }

    private async Task HandleBoundedAsync(TcpClient client, CancellationToken ct)
    {
        try { await HandleClientAsync(client, ct).ConfigureAwait(false); }
        finally { _connections.Release(); }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            client.ReceiveTimeout = 20000;
            client.SendTimeout = 20000;
            try
            {
                await using var stream = client.GetStream();
                using var readDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readDeadline.CancelAfter(TimeSpan.FromSeconds(10));
                var req = await ReadRequestAsync(stream, readDeadline.Token).ConfigureAwait(false);
                if (req is null) return;

                HttpResponsePayload resp;
                if (!LoopbackRules.Trusted(req, Port))
                {
                    var blocked = Encoding.UTF8.GetBytes("{\"error\":\"Cross-site or non-loopback request blocked.\"}");
                    resp = new HttpResponsePayload(403, "application/json; charset=utf-8", blocked);
                }
                else if (LoopbackRules.MethodFor(req.Path) is not {} expected)
                    resp = new HttpResponsePayload(404, "application/json", "{\"error\":\"Unknown endpoint\"}"u8.ToArray());
                else if (expected != req.Method)
                    resp = new HttpResponsePayload(405, "application/json", "{\"error\":\"Method not allowed\"}"u8.ToArray());
                else
                {
                    try { resp = await _handler(req).ConfigureAwait(false); }
                    catch (System.Text.Json.JsonException) { resp = new HttpResponsePayload(400,"application/json","{\"error\":\"Invalid request data\"}"u8.ToArray()); }
                    catch (Exception)
                    {
                        var err = Encoding.UTF8.GetBytes("{\"error\":\"Housekeeper could not complete the request.\"}");
                        resp = new HttpResponsePayload(500, "application/json; charset=utf-8", err);
                    }
                }

                using var writeDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                writeDeadline.CancelAfter(TimeSpan.FromSeconds(10));
                await WriteResponseAsync(stream, resp, writeDeadline.Token).ConfigureAwait(false);
            }
            catch { }
        }
    }

    private static async Task<HttpRequestContext?> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var headerBuf = new MemoryStream();
        var one = new byte[1];
        int match = 0;

        while (headerBuf.Length < 64 * 1024)
        {
            int n = await stream.ReadAsync(one, ct).ConfigureAwait(false);
            if (n <= 0) return null;
            byte b = one[0];
            headerBuf.WriteByte(b);
            if ((match == 0 && b == '\r') || (match == 1 && b == '\n') || (match == 2 && b == '\r') || (match == 3 && b == '\n'))
            {
                match++;
                if (match == 4) break;
            }
            else match = b == '\r' ? 1 : 0;
        }
        if (match != 4) return null;

        var lines = Encoding.ASCII.GetString(headerBuf.ToArray()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return null;
        var reqLine = lines[0].Split(' ');
        if (reqLine.Length != 3 || reqLine[2] != "HTTP/1.1" || !reqLine[1].StartsWith('/') || reqLine[1].StartsWith("//", StringComparison.Ordinal)) return null;

        string method = reqLine[0].Trim().ToUpperInvariant();
        string rawTarget = reqLine[1].Trim();
        string path = rawTarget;
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        int qIdx = rawTarget.IndexOf('?');
        if (qIdx >= 0)
        {
            path = rawTarget[..qIdx];
            foreach (var pair in rawTarget[(qIdx + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                if (eq >= 0)
                    query[Uri.UnescapeDataString(pair[..eq].Replace('+', ' '))] = Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
                else
                    query[Uri.UnescapeDataString(pair)] = "";
            }
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) return null;
            var name = lines[i][..colon];
            if (name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-') || !headers.TryAdd(name,lines[i][(colon + 1)..].Trim())) return null;
        }

        int contentLength = 0;
        if (headers.ContainsKey("Transfer-Encoding")) return null;
        if (headers.TryGetValue("Content-Length", out var clRaw) &&
            (!int.TryParse(clRaw, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out contentLength) || contentLength > 4 * 1024 * 1024)) return null;

        byte[] body = contentLength > 0 ? new byte[contentLength] : Array.Empty<byte>();
        int offset = 0;
        while (offset < contentLength)
        {
            int read = await stream.ReadAsync(body.AsMemory(offset, contentLength - offset), ct).ConfigureAwait(false);
            if (read <= 0) return null;
            offset += read;
        }

        return new HttpRequestContext(method, path, query, headers, body);
    }

    private static async Task WriteResponseAsync(NetworkStream stream, HttpResponsePayload resp, CancellationToken ct)
    {
        string reason = resp.StatusCode switch { 200 => "OK", 400 => "Bad Request", 403 => "Forbidden", 404 => "Not Found", 405 => "Method Not Allowed", _ => "Internal Server Error" };
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {resp.StatusCode} {reason}\r\n" +
            $"Content-Type: {resp.ContentType}\r\n" +
            $"Content-Length: {resp.Body.Length}\r\n" +
            "Cache-Control: no-store\r\n" +
            "Referrer-Policy: same-origin\r\n" +
            "X-Content-Type-Options: nosniff\r\n" +
            "X-Frame-Options: DENY\r\n" +
            "Content-Security-Policy: default-src 'self'; connect-src 'self'; img-src 'self' data:; style-src 'self' 'unsafe-inline'; script-src 'self' 'unsafe-inline'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'\r\n" +
            "Connection: close\r\n\r\n");
        await stream.WriteAsync(head, ct).ConfigureAwait(false);
        if (resp.Body.Length > 0)
            await stream.WriteAsync(resp.Body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        try { _cts.Dispose(); } catch { }
    }
}
