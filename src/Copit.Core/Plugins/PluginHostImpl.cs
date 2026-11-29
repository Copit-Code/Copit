using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using Copit.Core.Services;
using Copit.Plugins;

namespace Copit.Core.Plugins;

/// <summary>
/// Copits Seite der Plugin-Schnittstelle: Einstellungen und Server je Plugin (Tokens verschlüsselt in den Copit-Secrets),
/// HTTP-Clients zum Plugin-Dienst mit Token und Zertifikats-Pinning (Fingerabdruck wird beim ersten Verbinden gemerkt).
/// </summary>
public sealed class PluginHostImpl : IPluginHost
{
    private readonly PluginManager _mgr;
    private readonly SettingsService _settings;
    private readonly LoadedPlugin _plugin;
    private readonly object _lock = new();
    private JsonObject? _store;
    private List<PluginServer>? _servers;

    internal PluginHostImpl(PluginManager mgr, SettingsService settings, LoadedPlugin plugin)
    {
        _mgr = mgr; _settings = settings; _plugin = plugin;
    }

    public PluginManifest Manifest => _plugin.Manifest;
    public string PluginDirectory => _plugin.Directory;
    public string DataDirectory => _mgr.DataDir(Manifest.Id);
    public string CopitVersion => _mgr.CopitVersion;

    // ------------------------------------------------------------------ Einstellungen

    private string SettingsFile => Path.Combine(DataDirectory, "settings.json");
    private JsonObject Store
    {
        get
        {
            if (_store != null) return _store;
            try { _store = File.Exists(SettingsFile) ? JsonNode.Parse(File.ReadAllText(SettingsFile)) as JsonObject : null; } catch { }
            return _store ??= [];
        }
    }

    public T? GetSetting<T>(string key)
    {
        lock (_lock) return Store.TryGetPropertyValue(key, out var v) && v != null ? v.Deserialize<T>(PluginManifest.Json) : default;
    }

    public JsonNode? GetSettingNode(string key) { lock (_lock) return Store.TryGetPropertyValue(key, out var v) ? v?.DeepClone() : null; }

    public Task SetSettingAsync<T>(string key, T value)
    {
        lock (_lock)
        {
            Store[key] = JsonSerializer.SerializeToNode(value, PluginManifest.Json);
            File.WriteAllText(SettingsFile, Store.ToJsonString(PluginManifest.Json));
        }
        return Task.CompletedTask;
    }

    // ------------------------------------------------------------------ Server

    private string ServersFile => Path.Combine(DataDirectory, "servers.json");
    private string SecretKey(string serverId) => $"plugin:{Manifest.Id}:{serverId}";

    public IReadOnlyList<PluginServer> Servers
    {
        get
        {
            lock (_lock)
            {
                if (_servers == null)
                {
                    try { _servers = File.Exists(ServersFile) ? JsonSerializer.Deserialize<List<PluginServer>>(File.ReadAllText(ServersFile), PluginManifest.Json) : null; } catch { }
                    _servers ??= [];
                }
                return [.. _servers];
            }
        }
    }

    public bool HasToken(PluginServer s) => !string.IsNullOrEmpty(_settings.GetSecret(SecretKey(s.Id)));

    /// <summary>Server speichern; Token nur ändern, wenn angegeben.</summary>
    public void SaveServer(PluginServer server, string? token)
    {
        server.Url = server.Url.Trim().TrimEnd('/');
        if (!Uri.TryCreate(server.Url, UriKind.Absolute, out var u) || (u.Scheme != "https" && u.Scheme != "http")) throw new ArgumentException("Adresse muss mit https:// oder http:// beginnen.");
        if (string.IsNullOrWhiteSpace(server.Name)) server.Name = u.Host;
        lock (_lock)
        {
            _ = Servers;
            var i = _servers!.FindIndex(s => s.Id == server.Id);
            if (i >= 0)
            {
                if (!string.Equals(_servers[i].Url, server.Url, StringComparison.OrdinalIgnoreCase)) server.CertThumbprint = null;   // neue Adresse → neu vertrauen
                _servers[i] = server;
            }
            else _servers.Add(server);
            File.WriteAllText(ServersFile, JsonSerializer.Serialize(_servers, PluginManifest.Json));
        }
        if (token != null) _settings.SetSecret(SecretKey(server.Id), token.Trim());
    }

    public void RemoveServer(string id)
    {
        lock (_lock)
        {
            _ = Servers;
            _servers!.RemoveAll(s => s.Id == id);
            File.WriteAllText(ServersFile, JsonSerializer.Serialize(_servers, PluginManifest.Json));
        }
        _settings.SetSecret(SecretKey(id), "");
    }

    public HttpClient CreateServiceClient(PluginServer server) => CreateClient(server, out _);

    /// <summary>
    /// HTTP-Client zum Plugin-Dienst. Zertifikat: gemerkter Fingerabdruck muss passen; ohne gemerkten Fingerabdruck
    /// wird nur bei <paramref name="trustOnFirstUse"/> vertraut und der Fingerabdruck in <paramref name="seen"/> geliefert.
    /// </summary>
    public HttpClient CreateClient(PluginServer server, out Func<string?> seen, bool trustOnFirstUse = false)
    {
        string? thumb = null;
        seen = () => thumb;
        var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, cert, _, errors) =>
            {
                if (cert == null) return false;
                thumb = Convert.ToHexString(SHA256.HashData(cert.RawData));
                if (errors == SslPolicyErrors.None && server.CertThumbprint == null) return true;   // offizielles Zertifikat
                if (server.CertThumbprint != null) return string.Equals(thumb, server.CertThumbprint, StringComparison.OrdinalIgnoreCase);
                return trustOnFirstUse;
            },
        };
        var http = new HttpClient(handler) { BaseAddress = new Uri(server.Url.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(60) };
        var token = _settings.GetSecret(SecretKey(server.Id));
        if (!string.IsNullOrEmpty(token)) http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"Copit/{CopitVersion} ({Manifest.Id})");
        return http;
    }

    /// <summary>Verbindung prüfen: Health (ohne Token) + eine Anfrage mit Token. Merkt sich beim ersten Mal den Zertifikats-Fingerabdruck.</summary>
    public async Task<JsonObject> TestServerAsync(PluginServer server, CancellationToken ct = default)
    {
        using var http = CreateClient(server, out var seen, trustOnFirstUse: true);
        using var resp = await http.GetAsync("copit/health", ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"Dienst antwortet mit {(int)resp.StatusCode}: {Trim(body)}");
        var health = JsonNode.Parse(body) as JsonObject ?? [];
        if (health["id"]?.GetValue<string>() is { } id && !id.Equals(Manifest.Id, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Unter dieser Adresse läuft der Dienst „{id}“, nicht „{Manifest.Id}“.");
        if (server.CertThumbprint == null && seen() is { } t && server.Url.StartsWith("https", StringComparison.OrdinalIgnoreCase))
        {
            server.CertThumbprint = t;
            SaveServer(server, null);
            health["certPinned"] = t;
        }
        // Token prüfen: beliebiger Pfad mit Auth – 401 = Token falsch, 404 = Token ok
        using var auth = await http.GetAsync("copit/auth-check", ct);
        health["tokenOk"] = auth.StatusCode != System.Net.HttpStatusCode.Unauthorized;
        return health;
    }

    /// <summary>Anfrage an den Dienst (für reine HTML/JS-Plugins über die Brücke).</summary>
    public async Task<JsonObject> CallServiceAsync(PluginServer server, string method, string path, string? body, CancellationToken ct = default)
    {
        using var http = CreateServiceClient(server);
        using var req = new HttpRequestMessage(new HttpMethod(method.ToUpperInvariant()), path.TrimStart('/'));
        if (body != null) req.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        using var resp = await http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        JsonNode? json = null;
        try { if (text.Length > 0 && (text[0] == '{' || text[0] == '[')) json = JsonNode.Parse(text); } catch { }
        return new JsonObject { ["status"] = (int)resp.StatusCode, ["ok"] = resp.IsSuccessStatusCode, ["json"] = json, ["text"] = json == null ? text : null };
    }

    private static string Trim(string s) => s.Length > 300 ? s[..300] + " …" : s;

    // ------------------------------------------------------------------ Sonstiges

    public void Notify(string title, string message = "", string level = "info") => _mgr.RaiseNotified(title, message, level);

    public void Log(string message)
    {
        try { File.AppendAllText(Path.Combine(DataDirectory, "plugin.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}"); } catch { }
    }
}
