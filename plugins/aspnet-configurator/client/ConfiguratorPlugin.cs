using System.Text.Json;
using System.Text.Json.Nodes;
using Copit.Plugins;

namespace Copit.Plugin.AspNetConfigurator;

/// <summary>Eine Applikation auf einem Server mit ihren appsettings-Dateien (Reihenfolge = Ladereihenfolge).</summary>
public sealed class AppEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string ServerId { get; set; } = "";
    public string Name { get; set; } = "";
    public List<string> Paths { get; set; } = [];
    public string Notes { get; set; } = "";
}

public sealed record ConfigChange(string Key, string Kind, string? Old, string? New);

/// <summary>
/// Logik des ASP.NET Configurators: Applikationen ↔ appsettings-Pfade (in Copit gespeichert),
/// wirksame Konfiguration (Dateien zusammengeführt wie ASP.NET Core), Änderungsliste und Formatieren.
/// Dateizugriffe macht die Oberfläche direkt über den Dienst (copit.host.call).
/// </summary>
public sealed class ConfiguratorPlugin : CopitPlugin
{
    private static readonly JsonDocumentOptions Jsonc = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private List<AppEntry> Apps() => Host.GetSetting<List<AppEntry>>("apps") ?? [];

    [PluginMethod("apps")]
    public List<AppEntry> ListApps(string? serverId = null) =>
        [.. Apps().Where(a => serverId == null || a.ServerId == serverId).OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)];

    [PluginMethod("saveApp")]
    public async Task<AppEntry> SaveApp(AppEntry app)
    {
        if (string.IsNullOrWhiteSpace(app.Name)) throw new ArgumentException("Name fehlt.");
        if (string.IsNullOrWhiteSpace(app.ServerId)) throw new ArgumentException("Server fehlt.");
        app.Paths = [.. app.Paths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(Order)];
        var all = Apps();
        var i = all.FindIndex(a => a.Id == app.Id);
        if (i >= 0) all[i] = app; else all.Add(app);
        await Host.SetSettingAsync("apps", all);
        return app;
    }

    [PluginMethod("removeApp")]
    public async Task<bool> RemoveApp(string id)
    {
        var all = Apps();
        var n = all.RemoveAll(a => a.Id == id);
        await Host.SetSettingAsync("apps", all);
        return n > 0;
    }

    /// <summary>Sortierung wie beim Laden: appsettings.json zuerst, dann appsettings.{Umgebung}.json, sonst alphabetisch.</summary>
    public static string Order(string path)
    {
        var name = Path.GetFileName(path.Replace('\\', '/')).ToLowerInvariant();
        return (name == "appsettings.json" ? "0" : name.StartsWith("appsettings.") ? "1" : "2") + name;
    }

    /// <summary>Wirksame Konfiguration: Dateien in Reihenfolge zusammenführen (Objekte rekursiv, Arrays über Index – wie ASP.NET Core).</summary>
    [PluginMethod("merge")]
    public JsonNode? Merge(List<string> contents)
    {
        JsonNode? result = null;
        foreach (var c in contents.Where(c => !string.IsNullOrWhiteSpace(c)))
        {
            var node = JsonNode.Parse(c, documentOptions: Jsonc);
            result = result == null ? node?.DeepClone() : MergeInto(result, node);
        }
        return result ?? new JsonObject();
    }

    private static JsonNode? MergeInto(JsonNode target, JsonNode? source)
    {
        if (source is JsonObject so && target is JsonObject to)
        {
            foreach (var (k, v) in so)
            {
                var key = to.Select(x => x.Key).FirstOrDefault(x => x.Equals(k, StringComparison.OrdinalIgnoreCase)) ?? k;   // Schlüssel sind case-insensitiv
                to[key] = to[key] is { } existing && v is JsonObject or JsonArray ? MergeInto(existing, v) : v?.DeepClone();
            }
            return to;
        }
        if (source is JsonArray sa && target is JsonArray ta)
        {
            for (var i = 0; i < sa.Count; i++)
                if (i < ta.Count) ta[i] = ta[i] is { } e && sa[i] is JsonObject or JsonArray ? MergeInto(e, sa[i]) : sa[i]?.DeepClone();
                else ta.Add(sa[i]?.DeepClone());
            return ta;
        }
        return source?.DeepClone();
    }

    /// <summary>Unterschiede als Konfigurationsschlüssel (Abschnitt:Schlüssel), für die Rückfrage vor dem Speichern.</summary>
    [PluginMethod("diff")]
    public List<ConfigChange> Diff(string oldText, string newText)
    {
        var a = Flatten(Parse(oldText)); var b = Flatten(Parse(newText));
        var changes = new List<ConfigChange>();
        foreach (var (k, v) in b)
            if (!a.TryGetValue(k, out var old)) changes.Add(new(k, "neu", null, v));
            else if (old != v) changes.Add(new(k, "geändert", old, v));
        foreach (var (k, v) in a) if (!b.ContainsKey(k)) changes.Add(new(k, "entfernt", v, null));
        return [.. changes.OrderBy(c => c.Key, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Formatieren (2 Leerzeichen). Hinweis: Kommentare gehen dabei verloren.</summary>
    [PluginMethod("format")]
    public object Format(string content)
    {
        var hadComments = content.Contains("//") || content.Contains("/*");
        var node = JsonNode.Parse(content, documentOptions: Jsonc);
        return new { content = node?.ToJsonString(Pretty) ?? "{}", lostComments = hadComments && HasComments(content) };
    }

    /// <summary>Schlüssel als Umgebungsvariablen (Abschnitt__Schlüssel) – z. B. für Docker/IIS.</summary>
    [PluginMethod("envVars")]
    public List<string> EnvVars(string content) =>
        [.. Flatten(Parse(content)).Select(x => $"{x.Key.Replace(":", "__")}={x.Value}")];

    private static JsonNode? Parse(string s) => string.IsNullOrWhiteSpace(s) ? new JsonObject() : JsonNode.Parse(s, documentOptions: Jsonc);

    public static Dictionary<string, string> Flatten(JsonNode? node)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Walk(JsonNode? n, string prefix)
        {
            switch (n)
            {
                case JsonObject o:
                    if (o.Count == 0 && prefix.Length > 0) d[prefix] = "{}";
                    foreach (var (k, v) in o) Walk(v, prefix.Length == 0 ? k : $"{prefix}:{k}");
                    break;
                case JsonArray arr:
                    if (arr.Count == 0 && prefix.Length > 0) d[prefix] = "[]";
                    for (var i = 0; i < arr.Count; i++) Walk(arr[i], $"{prefix}:{i}");
                    break;
                case null: d[prefix] = "null"; break;
                default: d[prefix] = n.GetValueKind() == JsonValueKind.String ? n.GetValue<string>() : n.ToJsonString(); break;
            }
        }
        Walk(node, "");
        return d;
    }

    /// <summary>Echte Kommentare (nicht „//“ in Strings wie URLs).</summary>
    private static bool HasComments(string text)
    {
        var inStr = false;
        for (var i = 0; i < text.Length - 1; i++)
        {
            var c = text[i];
            if (inStr) { if (c == '\\') i++; else if (c == '"') inStr = false; continue; }
            if (c == '"') inStr = true;
            else if (c == '/' && (text[i + 1] == '/' || text[i + 1] == '*')) return true;
        }
        return false;
    }
}
