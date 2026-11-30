using System.IO.Compression;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Copit.Core.Services;
using Copit.Core.Storage;
using Copit.Plugins;

namespace Copit.Core.Plugins;

/// <summary>Ein gefundenes (und ggf. geladenes) Plugin.</summary>
public sealed class LoadedPlugin
{
    public required PluginManifest Manifest { get; init; }
    public required string Directory { get; init; }
    public ICopitPlugin? Instance { get; internal set; }
    public PluginHostImpl Host { get; internal set; } = null!;
    public string? Error { get; internal set; }
    public bool Disabled { get; internal set; }
    /// <summary>Update/Entfernen wartet auf den nächsten Start (DLL ist geladen).</summary>
    public string? Pending { get; internal set; }
    public string Id => Manifest.Id;
    public bool HasUi => File.Exists(Path.Combine(Directory, Manifest.Ui.Replace('/', Path.DirectorySeparatorChar)));
}

/// <summary>Eintrag im Marktplatz-Index.</summary>
public sealed class MarketEntry
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Author { get; set; } = "";
    public string Icon { get; set; } = "package";
    public string Version { get; set; } = "";
    public string Homepage { get; set; } = "";
    /// <summary>ZIP mit plugin.json, DLLs und wwwroot.</summary>
    public string Download { get; set; } = "";
    public List<string> Tags { get; set; } = [];
    public string MinCopit { get; set; } = "";
    public MarketService? Service { get; set; }
}

public sealed class MarketService
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public List<string> Platforms { get; set; } = [];
    /// <summary>Downloads des Dienstes je Plattform (windows/linux → URL).</summary>
    public Dictionary<string, string> Downloads { get; set; } = [];
}

public sealed class MarketIndex
{
    public int Version { get; set; } = 1;
    public List<MarketEntry> Plugins { get; set; } = [];
}

/// <summary>
/// Native Plugins: Ordner unter %LOCALAPPDATA%\Copit\plugins\&lt;id&gt; mit plugin.json, optional DLLs und wwwroot.
/// Lädt DLLs in eigene <see cref="AssemblyLoadContext"/>s (Abhängigkeiten pro Plugin), installiert aus ZIP, Ordner oder dem Marktplatz.
/// Ist ein Plugin geladen, werden Update/Entfernen beim nächsten Start ausgeführt (DLLs sind gesperrt).
/// </summary>
public sealed class PluginManager
{
    private readonly SettingsService _settings;
    private readonly List<LoadedPlugin> _plugins = [];
    private bool _loaded;
    public string Root { get; }
    public string CopitVersion { get; }

    /// <summary>Hinweise aus Plugins (Titel, Text, Stufe).</summary>
    public event Action<string, string, string>? Notified;
    public event Action? Changed;

    public PluginManager(SettingsService settings, string? root = null, string? copitVersion = null)
    {
        _settings = settings;
        Root = root ?? AppPaths.Dir("plugins");
        Directory.CreateDirectory(Root);
        CopitVersion = copitVersion ?? (Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "0.0.0");
    }

    public IReadOnlyList<LoadedPlugin> Plugins { get { EnsureLoaded(); return _plugins; } }
    public LoadedPlugin? Get(string id) => Plugins.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    public string DataDir(string id) => Directory.CreateDirectory(Path.Combine(AppPaths.Dir("plugin-data"), id)).FullName;

    internal void RaiseNotified(string t, string m, string l) => Notified?.Invoke(t, m, l);

    // ------------------------------------------------------------------ Laden

    private void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        ApplyPending();
        foreach (var dir in Directory.EnumerateDirectories(Root))
        {
            var name = Path.GetFileName(dir);
            if (name.EndsWith(".pending") || name.EndsWith(".remove") || name.StartsWith('.')) continue;
            var mf = Path.Combine(dir, "plugin.json");
            if (!File.Exists(mf)) continue;
            PluginManifest m;
            try { m = PluginManifest.Load(mf); }
            catch (Exception e) { _plugins.Add(new LoadedPlugin { Manifest = new PluginManifest { Id = name, Name = name }, Directory = dir, Error = "plugin.json: " + e.Message }); continue; }
            var lp = new LoadedPlugin { Manifest = m, Directory = dir };
            lp.Host = new PluginHostImpl(this, _settings, lp);
            lp.Disabled = _settings.Settings.Plugins.Disabled.Contains(m.Id, StringComparer.OrdinalIgnoreCase);
            if (!lp.Disabled) Load(lp);
            _plugins.Add(lp);
        }
    }

    private static void Load(LoadedPlugin lp)
    {
        var m = lp.Manifest;
        if (!string.IsNullOrWhiteSpace(m.MinCopit) && Version.TryParse(m.MinCopit, out var min) && Version.TryParse(lp.Host.CopitVersion, out var cur) && cur < min)
        { lp.Error = $"Benötigt Copit {m.MinCopit} (installiert: {lp.Host.CopitVersion})."; return; }
        if (string.IsNullOrWhiteSpace(m.Assembly)) return;   // reines HTML/JS-Plugin
        try
        {
            var path = Path.Combine(lp.Directory, m.Assembly.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path)) { lp.Error = $"{m.Assembly} fehlt im Plugin-Ordner."; return; }
            var ctx = new PluginLoadContext(path);
            var asm = ctx.LoadFromAssemblyPath(path);
            var type = !string.IsNullOrWhiteSpace(m.EntryType) ? asm.GetType(m.EntryType, true)!
                : asm.GetExportedTypes().FirstOrDefault(t => typeof(ICopitPlugin).IsAssignableFrom(t) && t is { IsAbstract: false, IsInterface: false })
                  ?? throw new InvalidOperationException("Keine Klasse mit ICopitPlugin gefunden.");
            var inst = (ICopitPlugin)Activator.CreateInstance(type)!;
            inst.InitializeAsync(lp.Host).GetAwaiter().GetResult();
            lp.Instance = inst;
        }
        catch (Exception e) { lp.Error = (e is TargetInvocationException { InnerException: { } ie } ? ie : e).Message; }
    }

    /// <summary>Auf den nächsten Start verschobene Updates/Entfernungen ausführen.</summary>
    private void ApplyPending()
    {
        foreach (var marker in Directory.EnumerateFiles(Root, "*.remove"))
        {
            var dir = Path.Combine(Root, Path.GetFileNameWithoutExtension(marker));
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); File.Delete(marker); } catch { }
        }
        foreach (var pending in Directory.EnumerateDirectories(Root, "*.pending"))
        {
            var dir = pending[..^".pending".Length];
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
                Directory.Move(pending, dir);
            }
            catch { /* noch gesperrt → nächster Start */ }
        }
    }

    // ------------------------------------------------------------------ Installieren

    /// <summary>Installiert ein Plugin aus einem Ordner (mit plugin.json). true = Neustart nötig.</summary>
    public (PluginManifest Manifest, bool NeedsRestart) InstallFromFolder(string source)
    {
        var mf = FindManifest(source) ?? throw new InvalidDataException("Keine plugin.json gefunden.");
        var m = PluginManifest.Load(mf);
        var src = Path.GetDirectoryName(mf)!;
        var existing = Get(m.Id);
        var loadedDll = existing?.Instance != null;
        var target = Path.Combine(Root, m.Id + (loadedDll ? ".pending" : ""));
        if (Directory.Exists(target)) Directory.Delete(target, true);
        CopyDir(src, target);
        if (!loadedDll)
        {
            _plugins.RemoveAll(p => p.Id.Equals(m.Id, StringComparison.OrdinalIgnoreCase));
            var lp = new LoadedPlugin { Manifest = m, Directory = target };
            lp.Host = new PluginHostImpl(this, _settings, lp);
            Load(lp);
            _plugins.Add(lp);
        }
        else existing!.Pending = $"Update auf {m.Version} – wird beim nächsten Start aktiv";
        Changed?.Invoke();
        return (m, loadedDll);
    }

    /// <summary>Installiert ein Plugin aus einer ZIP-Datei.</summary>
    public (PluginManifest Manifest, bool NeedsRestart) InstallFromZip(string zipFile)
    {
        var tmp = Directory.CreateTempSubdirectory("copit-plugin").FullName;
        try
        {
            using (var zip = ZipFile.OpenRead(zipFile))
                foreach (var e in zip.Entries)
                {
                    var dest = Path.GetFullPath(Path.Combine(tmp, e.FullName));
                    if (!dest.StartsWith(tmp + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw new InvalidDataException("Ungültiger Pfad im ZIP.");
                    if (e.FullName.EndsWith('/')) { Directory.CreateDirectory(dest); continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    e.ExtractToFile(dest, true);
                }
            return InstallFromFolder(tmp);
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    /// <summary>Lädt ein Plugin (ZIP) herunter und installiert es.</summary>
    public async Task<(PluginManifest Manifest, bool NeedsRestart)> InstallFromUrlAsync(string url, CancellationToken ct = default)
    {
        using var http = Http();
        var tmp = Path.Combine(Path.GetTempPath(), "copit-plugin-" + Guid.NewGuid().ToString("N") + ".zip");
        try
        {
            // Private Repos: GitHub liefert Release-Assets über die Browser-URL nur mit Login-Cookie,
            // mit Token nur über die API (Accept: application/octet-stream). Daher zuerst die API.
            var download = await ResolveGitHubAssetAsync(http, url, ct) ?? url;
            using var req = new HttpRequestMessage(HttpMethod.Get, download);
            if (download != url) req.Headers.Accept.ParseAdd("application/octet-stream");
            using (var resp = await http.SendAsync(req, ct))
            {
                if (!resp.IsSuccessStatusCode)
                    throw new HttpRequestException($"Download fehlgeschlagen ({(int)resp.StatusCode}): {url}" +
                        (resp.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Unauthorized && string.IsNullOrWhiteSpace(_settings.GetSecret(SecretKeys.GitHubToken))
                            ? " – privates Repo? Dann unter Einstellungen einen GitHub-Token hinterlegen." : ""));
                await using var fs = File.Create(tmp);
                await resp.Content.CopyToAsync(fs, ct);
            }
            return InstallFromZip(tmp);
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    /// <summary>Zerlegt https://github.com/{owner}/{repo}/releases/download/{tag}/{datei}.</summary>
    public static (string Owner, string Repo, string Tag, string File)? ParseGitHubReleaseUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || !u.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)) return null;
        var parts = u.AbsolutePath.Trim('/').Split('/');
        if (parts.Length != 6 || parts[2] != "releases" || parts[3] != "download") return null;
        return (parts[0], parts[1], Uri.UnescapeDataString(parts[4]), Uri.UnescapeDataString(parts[5]));
    }

    /// <summary>API-URL des Release-Assets, wenn ein GitHub-Token hinterlegt ist (sonst null → Browser-URL).</summary>
    private async Task<string?> ResolveGitHubAssetAsync(HttpClient http, string url, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_settings.GetSecret(SecretKeys.GitHubToken))) return null;
        if (ParseGitHubReleaseUrl(url) is not { } r) return null;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{r.Owner}/{r.Repo}/releases/tags/{Uri.EscapeDataString(r.Tag)}");
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var resp = await http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("assets", out var assets)) return null;
            foreach (var a in assets.EnumerateArray())
                if (a.TryGetProperty("name", out var n) && n.GetString() == r.File && a.TryGetProperty("url", out var api))
                    return api.GetString();
        }
        catch (Exception) when (!ct.IsCancellationRequested) { }
        return null;
    }

    /// <summary>Entfernt ein Plugin (bei geladener DLL beim nächsten Start). Daten und Einstellungen bleiben.</summary>
    public bool Uninstall(string id)
    {
        var p = Get(id) ?? throw new InvalidOperationException($"Plugin {id} ist nicht installiert.");
        if (p.Instance != null)
        {
            File.WriteAllText(Path.Combine(Root, p.Id + ".remove"), DateTime.Now.ToString("O"));
            p.Pending = "Wird beim nächsten Start entfernt";
            Changed?.Invoke();
            return true;
        }
        Directory.Delete(p.Directory, true);
        _plugins.Remove(p);
        Changed?.Invoke();
        return false;
    }

    public async Task SetDisabledAsync(string id, bool disabled)
    {
        var list = _settings.Settings.Plugins.Disabled;
        list.RemoveAll(x => x.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (disabled) list.Add(id);
        await _settings.SaveAsync();
        if (Get(id) is { } p) p.Disabled = disabled;
        Changed?.Invoke();
    }

    // ------------------------------------------------------------------ Marktplatz

    public async Task<MarketIndex> FetchIndexAsync(CancellationToken ct = default)
    {
        var url = string.IsNullOrWhiteSpace(_settings.Settings.Plugins.IndexUrl) ? Copit.Core.Models.PluginDefaults.IndexUrl : _settings.Settings.Plugins.IndexUrl;
        string json;
        if (File.Exists(url)) json = await File.ReadAllTextAsync(url, ct);
        else
        {
            using var http = Http();
            json = await http.GetStringAsync(url, ct);
        }
        return JsonSerializer.Deserialize<MarketIndex>(json, PluginManifest.Json) ?? new MarketIndex();
    }

    /// <summary>Ist die Marktplatz-Version neuer als die installierte?</summary>
    public static bool IsNewer(string market, string installed) =>
        Version.TryParse(market.Split('-')[0], out var a) && Version.TryParse(installed.Split('-')[0], out var b) ? a > b : !string.Equals(market, installed, StringComparison.OrdinalIgnoreCase);

    private HttpClient Http()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Copit/" + CopitVersion);
        var token = _settings.GetSecret(SecretKeys.GitHubToken);
        if (!string.IsNullOrWhiteSpace(token)) http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return http;
    }

    private static string? FindManifest(string dir)
    {
        var direct = Path.Combine(dir, "plugin.json");
        if (File.Exists(direct)) return direct;
        return Directory.EnumerateDirectories(dir).Select(d => Path.Combine(d, "plugin.json")).FirstOrDefault(File.Exists);
    }

    private static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(src, f);
            var to = Path.Combine(dst, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(f, to, true);
        }
    }
}

/// <summary>Eigener Load-Context je Plugin: Abhängigkeiten aus dem Plugin-Ordner, die Plugin-Schnittstelle aber immer aus Copit.</summary>
internal sealed class PluginLoadContext(string mainAssembly) : AssemblyLoadContext(Path.GetFileNameWithoutExtension(mainAssembly), isCollectible: false)
{
    private readonly AssemblyDependencyResolver _resolver = new(mainAssembly);
    private static readonly HashSet<string> Shared = new(StringComparer.OrdinalIgnoreCase) { "Copit.Plugins.Abstractions" };

    protected override Assembly? Load(AssemblyName name)
    {
        if (name.Name != null && (Shared.Contains(name.Name) || Default.Assemblies.Any(a => a.GetName().Name == name.Name && name.Name.StartsWith("System.")))) return null;
        var path = _resolver.ResolveAssemblyToPath(name);
        if (path != null) return LoadFromAssemblyPath(path);
        var local = Path.Combine(Path.GetDirectoryName(mainAssembly)!, name.Name + ".dll");
        return File.Exists(local) ? LoadFromAssemblyPath(local) : null;
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        var path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
        return path != null ? LoadUnmanagedDllFromPath(path) : IntPtr.Zero;
    }
}
