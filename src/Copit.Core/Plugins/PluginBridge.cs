using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Copit.Plugins;

namespace Copit.Core.Plugins;

/// <summary>
/// Lokaler HTTP-Server (nur 127.0.0.1, zufälliger Port, Sitzungs-Token) zwischen Plugin-Oberfläche (WebView) und Copit:
/// <list type="bullet">
/// <item><c>GET /p/&lt;id&gt;/…</c> – Dateien des Plugins (wwwroot); das Sitzungs-Token wird nur in die von Copit geöffnete Startseite eingesetzt</item>
/// <item><c>GET /copit/sdk.js</c>, <c>/copit/ui.css</c> – Brücke und Standard-Styles</item>
/// <item><c>POST /api/&lt;id&gt;/invoke</c> – Methode der Plugin-DLL</item>
/// <item><c>POST /api/&lt;id&gt;/host/&lt;op&gt;</c> – Server, Einstellungen, Dienst-Aufrufe, Hinweise</item>
/// </list>
/// Ohne http.sys/Admin-Rechte (eigener TcpListener).
/// </summary>
public sealed class PluginBridge : IDisposable
{
    private readonly PluginManager _mgr;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    public string SessionToken { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    public int Port { get; private set; }

    public PluginBridge(PluginManager mgr) => _mgr = mgr;

    public void Start()
    {
        if (_listener != null) return;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _cts = new CancellationTokenSource();
        _ = AcceptLoopAsync(_cts.Token);
    }

    /// <summary>Startseite eines Plugins (mit Sitzungs-Token).</summary>
    public string UrlFor(LoadedPlugin p)
    {
        Start();
        return $"http://127.0.0.1:{Port}/p/{p.Id}/{p.Manifest.Ui.TrimStart('/')}?copit={SessionToken}";
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener!.AcceptTcpClientAsync(ct); } catch { return; }
            _ = Task.Run(() => HandleAsync(client, ct), ct);
        }
    }

    private async Task HandleAsync(TcpClient client, CancellationToken ct)
    {
        using var _ = client;
        try
        {
            var stream = client.GetStream();
            var req = await ReadRequestAsync(stream, ct);
            if (req == null) return;
            var (status, type, body) = await RouteAsync(req, ct);
            await WriteResponseAsync(stream, status, type, body, ct);
        }
        catch { /* Verbindung abgebrochen */ }
    }

    private sealed record Request(string Method, string Path, string Query, Dictionary<string, string> Headers, byte[] Body);

    private static async Task<Request?> ReadRequestAsync(NetworkStream s, CancellationToken ct)
    {
        var buf = new List<byte>();
        var one = new byte[1];
        while (buf.Count < 64 * 1024)
        {
            if (await s.ReadAsync(one, ct) == 0) return null;
            buf.Add(one[0]);
            var n = buf.Count;
            if (n >= 4 && buf[n - 4] == '\r' && buf[n - 3] == '\n' && buf[n - 2] == '\r' && buf[n - 1] == '\n') break;
        }
        var head = Encoding.ASCII.GetString([.. buf]).Split("\r\n");
        var first = head[0].Split(' ');
        if (first.Length < 2) return null;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in head.Skip(1)) { var i = h.IndexOf(':'); if (i > 0) headers[h[..i].Trim()] = h[(i + 1)..].Trim(); }
        byte[] body;
        if (headers.TryGetValue("Transfer-Encoding", out var te) && te.Contains("chunked", StringComparison.OrdinalIgnoreCase))
            body = await ReadChunkedAsync(s, ct);
        else
        {
            var len = headers.TryGetValue("Content-Length", out var cl) && int.TryParse(cl, out var l) ? Math.Min(l, MaxBody) : 0;
            body = new byte[len];
            var read = 0;
            while (read < len) { var r = await s.ReadAsync(body.AsMemory(read), ct); if (r == 0) break; read += r; }
        }
        var target = first[1];
        var q = target.IndexOf('?');
        return new Request(first[0].ToUpperInvariant(), Uri.UnescapeDataString(q >= 0 ? target[..q] : target), q >= 0 ? target[(q + 1)..] : "", headers, body);
    }

    private const int MaxBody = 50 * 1024 * 1024;

    private static async Task<string> ReadLineAsync(NetworkStream s, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        while (sb.Length < 1024)
        {
            if (await s.ReadAsync(one, ct) == 0) break;
            if (one[0] == '\n') break;
            if (one[0] != '\r') sb.Append((char)one[0]);
        }
        return sb.ToString();
    }

    private static async Task<byte[]> ReadChunkedAsync(NetworkStream s, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        while (true)
        {
            var sizeLine = (await ReadLineAsync(s, ct)).Split(';')[0].Trim();
            if (!int.TryParse(sizeLine, System.Globalization.NumberStyles.HexNumber, null, out var size) || size == 0) { await ReadLineAsync(s, ct); break; }
            if (ms.Length + size > MaxBody) throw new InvalidDataException("Anfrage zu groß.");
            var buf = new byte[size];
            var read = 0;
            while (read < size) { var r = await s.ReadAsync(buf.AsMemory(read), ct); if (r == 0) break; read += r; }
            ms.Write(buf, 0, read);
            await ReadLineAsync(s, ct);   // CRLF nach dem Chunk
        }
        return ms.ToArray();
    }

    private static async Task WriteResponseAsync(NetworkStream s, int status, string type, byte[] body, CancellationToken ct)
    {
        var reason = status switch { 200 => "OK", 400 => "Bad Request", 401 => "Unauthorized", 403 => "Forbidden", 404 => "Not Found", _ => "Error" };
        var head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n";
        await s.WriteAsync(Encoding.ASCII.GetBytes(head), ct);
        await s.WriteAsync(body, ct);
        await s.FlushAsync(ct);
    }

    private static (int, string, byte[]) Json(object? o, int status = 200) =>
        (status, "application/json; charset=utf-8", JsonSerializer.SerializeToUtf8Bytes(o, PluginManifest.Json));

    private static (int, string, byte[]) Error(string message, int status = 400) => Json(new { ok = false, error = message }, status);

    private async Task<(int, string, byte[])> RouteAsync(Request r, CancellationToken ct)
    {
        // ---- Standard-Dateien der Brücke
        if (r.Method == "GET" && r.Path is "/copit/sdk.js" or "/copit/ui.css")
        {
            var name = Path.GetFileName(r.Path);
            using var res = Assembly.GetExecutingAssembly().GetManifestResourceStream("Copit.Plugins.Web." + name);
            if (res == null) return (404, "text/plain", []);
            using var ms = new MemoryStream(); await res.CopyToAsync(ms, ct);
            return (200, name.EndsWith(".js") ? "text/javascript; charset=utf-8" : "text/css; charset=utf-8", ms.ToArray());
        }

        var parts = r.Path.Trim('/').Split('/', 3);
        // ---- Plugin-Dateien (statisch, Token in der Startseiten-URL bzw. als Cookie)
        if (r.Method == "GET" && parts.Length >= 2 && parts[0] == "p")
        {
            var p = _mgr.Get(parts[1]);
            if (p == null) return (404, "text/plain", Encoding.UTF8.GetBytes("Plugin nicht gefunden"));
            var rel = parts.Length == 3 ? parts[2] : p.Manifest.Ui;
            var full = Path.GetFullPath(Path.Combine(p.Directory, rel.Replace('/', Path.DirectorySeparatorChar)));
            if (!full.StartsWith(Path.GetFullPath(p.Directory) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return (403, "text/plain", []);
            if (Directory.Exists(full)) full = Path.Combine(full, "index.html");
            if (!File.Exists(full)) return (404, "text/plain", Encoding.UTF8.GetBytes("Datei nicht gefunden"));
            var bytes = await File.ReadAllBytesAsync(full, ct);
            if (full.EndsWith(".html", StringComparison.OrdinalIgnoreCase) && Authorized(r, allowQuery: true))
            {
                // Sitzungs-Token für die Brücke einsetzen
                var html = Encoding.UTF8.GetString(bytes).Replace("</head>", $"<script>window.__copit={{token:'{SessionToken}',plugin:'{p.Id}'}};</script></head>", StringComparison.OrdinalIgnoreCase);
                bytes = Encoding.UTF8.GetBytes(html);
            }
            return (200, Mime(full), bytes);
        }

        // ---- API
        if (r.Method != "POST" || parts.Length < 3 || parts[0] != "api") return (404, "text/plain", []);
        if (!Authorized(r, allowQuery: false)) return Error("Sitzung ungültig", 401);
        var plugin = _mgr.Get(parts[1]);
        if (plugin == null) return Error("Plugin nicht gefunden", 404);
        JsonElement args;
        try { args = r.Body.Length == 0 ? default : JsonDocument.Parse(r.Body).RootElement.Clone(); }
        catch { return Error("Ungültiges JSON"); }

        try
        {
            if (parts[2] == "invoke")
            {
                if (plugin.Instance == null) return Error(plugin.Error ?? "Dieses Plugin hat keine Logik (DLL).");
                var method = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("method", out var m) ? m.GetString() ?? "" : "";
                var a = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("args", out var aa) ? aa : default;
                var result = await plugin.Instance.InvokeAsync(method, a, ct);
                return Json(new { ok = true, result });
            }
            if (parts[2].StartsWith("host/")) return Json(new { ok = true, result = await HostOpAsync(plugin, parts[2][5..], args, ct) });
            return Error("Unbekannter Aufruf", 404);
        }
        catch (Exception e) { return Error((e is TargetInvocationException { InnerException: { } ie } ? ie : e).Message); }
    }

    private bool Authorized(Request r, bool allowQuery)
    {
        if (r.Headers.TryGetValue("X-Copit-Session", out var h) && h == SessionToken) return true;
        return allowQuery && r.Query.Split('&').Contains("copit=" + SessionToken);
    }

    private static string S(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private async Task<object?> HostOpAsync(LoadedPlugin p, string op, JsonElement a, CancellationToken ct)
    {
        var host = p.Host;
        PluginServer Server(string id) => host.Servers.FirstOrDefault(s => s.Id == id) ?? throw new InvalidOperationException("Server nicht gefunden.");
        switch (op)
        {
            case "info":
                return new { manifest = p.Manifest, copitVersion = host.CopitVersion, servers = host.Servers.Count };
            case "servers":
                return host.Servers.Select(s => new { s.Id, s.Name, s.Url, s.Notes, pinned = s.CertThumbprint != null, hasToken = host.HasToken(s) });
            case "saveServer":
            {
                var s = a.TryGetProperty("server", out var se) ? se.Deserialize<PluginServer>(PluginManifest.Json)! : throw new ArgumentException("server fehlt");
                var existing = host.Servers.FirstOrDefault(x => x.Id == s.Id);
                if (existing != null && string.Equals(existing.Url.TrimEnd('/'), s.Url.Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) s.CertThumbprint = existing.CertThumbprint;
                var token = a.TryGetProperty("token", out var t) && t.ValueKind == JsonValueKind.String && t.GetString()!.Length > 0 ? t.GetString() : null;
                host.SaveServer(s, token);
                JsonObject? health = null; string? error = null;
                try { health = await host.TestServerAsync(host.Servers.First(x => x.Id == s.Id), ct); } catch (Exception e) { error = e.Message; }
                return new { id = s.Id, health, error };
            }
            case "removeServer": host.RemoveServer(S(a, "id")); return true;
            case "testServer": return await host.TestServerAsync(Server(S(a, "id")), ct);
            case "resetCert":
            {
                var s = Server(S(a, "id")); s.CertThumbprint = null; host.SaveServer(s, null);
                return await host.TestServerAsync(s, ct);
            }
            case "service":
            {
                var body = a.TryGetProperty("body", out var b) && b.ValueKind != JsonValueKind.Null && b.ValueKind != JsonValueKind.Undefined ? b.GetRawText() : null;
                return await host.CallServiceAsync(Server(S(a, "serverId")), S(a, "method") is { Length: > 0 } m ? m : "GET", S(a, "path"), body, ct);
            }
            case "getSetting": return host.GetSettingNode(S(a, "key"));
            case "setSetting":
                await host.SetSettingAsync(S(a, "key"), a.TryGetProperty("value", out var v) ? JsonNode.Parse(v.GetRawText()) : null);
                return true;
            case "notify": host.Notify(S(a, "title"), S(a, "message"), S(a, "level") is { Length: > 0 } l ? l : "info"); return true;
            default: throw new InvalidOperationException($"Unbekannte Host-Funktion „{op}“.");
        }
    }

    private static string Mime(string file) => Path.GetExtension(file).ToLowerInvariant() switch
    {
        ".html" or ".htm" => "text/html; charset=utf-8", ".js" or ".mjs" => "text/javascript; charset=utf-8", ".css" => "text/css; charset=utf-8",
        ".json" => "application/json; charset=utf-8", ".svg" => "image/svg+xml", ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg",
        ".woff2" => "font/woff2", ".woff" => "font/woff", ".ico" => "image/x-icon", ".map" => "application/json", _ => "application/octet-stream",
    };

    public void Dispose() { _cts?.Cancel(); _listener?.Stop(); }
}
