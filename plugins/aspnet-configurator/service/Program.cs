using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Copit.Plugins.ServiceKit;

// Dienst des Plugins „ASP.NET Configurator“: appsettings-Dateien auf dem Server lesen und schreiben (mit Backup).
return CopitService.Run("aspnet-configurator", "Copit ASP.NET Configurator", args, 7481, ConfiguratorApi.Map);

public static class ConfiguratorApi
{
    private static readonly JsonDocumentOptions Jsonc = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    public static void Map(WebApplication app)
    {
        var guard = app.Services.GetRequiredService<PathGuard>();
        var backups = app.Services.GetRequiredService<BackupStore>();

        // Ordner durchsuchen (ohne Pfad: erlaubte Ordner bzw. Laufwerke)
        app.MapGet("/files/browse", (string? path) =>
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                var roots = guard.Roots.Count > 0 ? guard.Roots.ToList()
                    : OperatingSystem.IsWindows() ? DriveInfo.GetDrives().Where(d => d.IsReady).Select(d => d.RootDirectory.FullName).ToList() : ["/"];
                return Results.Json(new { path = "", parent = (string?)null, dirs = roots.Select(r => new { name = r, path = r }), files = Array.Empty<object>() });
            }
            var dir = guard.Check(path);
            if (!Directory.Exists(dir)) throw new DirectoryNotFoundException($"Ordner nicht gefunden: {dir}");
            var parent = Directory.GetParent(dir)?.FullName;
            if (parent != null) try { guard.Check(parent); } catch { parent = null; }
            var dirs = SafeList(() => Directory.GetDirectories(dir)).OrderBy(d => d, StringComparer.OrdinalIgnoreCase).Select(d => new { name = Path.GetFileName(d), path = d });
            var files = SafeList(() => Directory.GetFiles(dir)).OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .Select(f => new FileInfo(f)).Select(f => new { name = f.Name, path = f.FullName, size = f.Length, modified = f.LastWriteTimeUtc, json = f.Extension.Equals(".json", StringComparison.OrdinalIgnoreCase) });
            return Results.Json(new { path = dir, parent, dirs, files });
        });

        app.MapGet("/files/read", (string path) =>
        {
            var file = guard.Check(path);
            if (!File.Exists(file)) throw new FileNotFoundException($"Datei nicht gefunden: {file}");
            var fi = new FileInfo(file);
            if (fi.Length > 5 * 1024 * 1024) throw new InvalidDataException("Datei ist größer als 5 MB.");
            var content = File.ReadAllText(file);
            return Results.Json(new { path = file, content, size = fi.Length, modified = fi.LastWriteTimeUtc, hash = Hash(content), valid = Validate(file, content) });
        });

        // Schreiben: JSON prüfen, Konflikt erkennen (expectedHash), Backup, atomar ersetzen
        app.MapPost("/files/write", (WriteRequest req) =>
        {
            var file = guard.Check(req.Path);
            if (Validate(file, req.Content) is { } err) throw new InvalidDataException("Ungültiges JSON: " + err);
            if (File.Exists(file) && req.ExpectedHash != null && Hash(File.ReadAllText(file)) != req.ExpectedHash)
                throw new InvalidOperationException("Die Datei wurde inzwischen auf dem Server geändert. Bitte neu laden.");
            if (!File.Exists(file) && !req.Create) throw new FileNotFoundException($"Datei nicht gefunden: {file}");
            var backup = backups.Save(file);
            var tmp = file + ".copit-tmp";
            var encoding = File.Exists(file) && HasBom(file) ? new UTF8Encoding(true) : new UTF8Encoding(false);
            File.WriteAllText(tmp, req.Content, encoding);
            File.Move(tmp, file, true);
            return Results.Json(new { path = file, backupId = backup, hash = Hash(req.Content), modified = File.GetLastWriteTimeUtc(file) });
        });

        app.MapGet("/files/backups", (string path) => Results.Json(backups.List(guard.Check(path))));
        app.MapGet("/files/backup", (string path, string id) => Results.Json(new { content = backups.Read(guard.Check(path), id) }));
        app.MapPost("/files/restore", (RestoreRequest req) =>
        {
            var file = guard.Check(req.Path);
            backups.Restore(file, req.Id);
            var content = File.ReadAllText(file);
            return Results.Json(new { path = file, content, hash = Hash(content) });
        });

        // appsettings*.json unterhalb eines Ordners finden (Vorschläge beim Zuweisen)
        app.MapGet("/discover", (string root, int? depth) =>
        {
            var dir = guard.Check(root);
            var found = new List<string>();
            Find(dir, Math.Clamp(depth ?? 4, 1, 8), found);
            return Results.Json(found.Take(500));
        });

        // IIS: Sites/Applikationen mit physischem Pfad und gefundenen appsettings (nur Windows, liest applicationHost.config)
        app.MapGet("/iis/apps", () =>
        {
            if (!OperatingSystem.IsWindows()) return Results.Json(Array.Empty<object>());
            var cfg = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "inetsrv", "config", "applicationHost.config");
            if (!File.Exists(cfg)) return Results.Json(Array.Empty<object>());
            var xml = XDocument.Load(cfg);
            var list = new List<object>();
            foreach (var site in xml.Descendants("site"))
                foreach (var appEl in site.Elements("application"))
                {
                    var vdir = appEl.Elements("virtualDirectory").FirstOrDefault(v => (string?)v.Attribute("path") == "/");
                    var phys = Environment.ExpandEnvironmentVariables((string?)vdir?.Attribute("physicalPath") ?? "");
                    if (phys.Length == 0) continue;
                    var settings = Directory.Exists(phys) ? SafeList(() => Directory.GetFiles(phys, "appsettings*.json")).OrderBy(f => f.Length).ToList() : [];
                    list.Add(new
                    {
                        site = (string?)site.Attribute("name"), app = (string?)appEl.Attribute("path") ?? "/", pool = (string?)appEl.Attribute("applicationPool") ?? "",
                        path = phys, appsettings = settings,
                    });
                }
            return Results.Json(list);
        });
    }

    public static string? Validate(string file, string content)
    {
        if (!file.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return null;
        try { using var _ = JsonDocument.Parse(content, Jsonc); return null; }
        catch (JsonException e) { return $"{e.Message}"; }
    }

    public static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..16];

    private static bool HasBom(string file)
    {
        using var fs = File.OpenRead(file);
        Span<byte> b = stackalloc byte[3];
        return fs.Read(b) == 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF;
    }

    private static void Find(string dir, int depth, List<string> found)
    {
        if (found.Count >= 500) return;
        found.AddRange(SafeList(() => Directory.GetFiles(dir, "appsettings*.json")));
        if (depth <= 0) return;
        foreach (var d in SafeList(() => Directory.GetDirectories(dir)))
        {
            var n = Path.GetFileName(d);
            if (n is "node_modules" or ".git" or "obj" or "wwwroot" or "logs" || n.StartsWith('.')) continue;
            Find(d, depth - 1, found);
        }
    }

    private static string[] SafeList(Func<string[]> f) { try { return f(); } catch { return []; } }

    public record WriteRequest(string Path, string Content, string? ExpectedHash = null, bool Create = false);
    public record RestoreRequest(string Path, string Id);
}
