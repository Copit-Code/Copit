using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Copit.Plugins.ServiceKit;

// Dienst des Plugins „nginx“: Konfiguration lesen/schreiben (mit Backup), Sites (de)aktivieren, nginx -t, Reload.
// Jede Änderung wird mit nginx -t geprüft – schlägt der Test fehl, wird sie automatisch zurückgerollt.
return CopitService.Run("nginx-manager", "Copit nginx Manager", args, 7483, NginxApi.Map);

public static partial class NginxApi
{
    public static void Map(WebApplication app)
    {
        var cfg = app.Services.GetRequiredService<ServiceConfig>();
        var backups = app.Services.GetRequiredService<BackupStore>();
        var root = Path.GetFullPath(cfg.Settings.GetValueOrDefault("configRoot") is { Length: > 0 } r ? r : OperatingSystem.IsWindows() ? @"C:\nginx\conf" : "/etc/nginx");
        var nginx = cfg.Settings.GetValueOrDefault("nginx") is { Length: > 0 } n ? n : "nginx";
        var reload = cfg.Settings.GetValueOrDefault("reload") ?? "";
        // Ohne eigene erlaubte Ordner: nur der nginx-Konfigurationsordner
        var guard = new PathGuard(cfg.AllowedRoots.Count > 0 ? cfg.AllowedRoots : [root]);
        var gate = new SemaphoreSlim(1, 1);

        app.MapGet("/status", async () =>
        {
            var v = await Run(nginx, "-v");
            var t = await Test(nginx);
            return Results.Json(new
            {
                configRoot = root, version = (v.Output.Trim().Split('\n').LastOrDefault() ?? "").Trim(), test = t,
                running = await IsRunning(nginx), reloadCommand = reload.Length > 0 ? reload : $"{nginx} -s reload",
            });
        });

        app.MapGet("/files", () =>
        {
            if (!Directory.Exists(root)) throw new DirectoryNotFoundException($"nginx-Konfiguration nicht gefunden: {root}");
            var enabledDir = Path.Combine(root, "sites-enabled");
            var enabled = Directory.Exists(enabledDir)
                ? Directory.GetFileSystemEntries(enabledDir).Select(e => Path.GetFileName(e)).ToHashSet(StringComparer.Ordinal) : [];
            object Entry(string f, string group) => new
            {
                path = f, name = Path.GetFileName(f), group, size = new FileInfo(f).Length, modified = File.GetLastWriteTimeUtc(f),
                enabled = group == "sites-available" ? enabled.Contains(Path.GetFileName(f)) : (bool?)null,
            };
            var list = new List<object>();
            var main = Path.Combine(root, "nginx.conf");
            if (File.Exists(main)) list.Add(Entry(main, "main"));
            foreach (var g in new[] { "sites-available", "conf.d", "snippets", "streams-available" })
            {
                var d = Path.Combine(root, g);
                if (Directory.Exists(d)) list.AddRange(Directory.GetFiles(d).Where(f => !f.EndsWith(".copit-tmp")).OrderBy(f => f).Select(f => Entry(f, g)));
            }
            // sites-enabled ohne sites-available (direkt dort abgelegte Dateien)
            if (Directory.Exists(enabledDir))
                list.AddRange(Directory.GetFiles(enabledDir).Where(f => !IsLink(f) && !File.Exists(Path.Combine(root, "sites-available", Path.GetFileName(f)))).Select(f => Entry(f, "sites-enabled")));
            return Results.Json(list);
        });

        app.MapGet("/files/read", (string path) =>
        {
            var file = guard.Check(path);
            var content = File.ReadAllText(file);
            return Results.Json(new { path = file, content, hash = Hash(content), modified = File.GetLastWriteTimeUtc(file) });
        });

        // Schreiben → nginx -t → bei Fehler zurückrollen
        app.MapPost("/files/write", async (WriteRequest req) =>
        {
            var file = guard.Check(req.Path);
            await gate.WaitAsync();
            try
            {
                var existed = File.Exists(file);
                if (existed && req.ExpectedHash != null && Hash(File.ReadAllText(file)) != req.ExpectedHash)
                    throw new InvalidOperationException("Die Datei wurde inzwischen auf dem Server geändert. Bitte neu laden.");
                if (!existed && !req.Create) throw new FileNotFoundException($"Datei nicht gefunden: {file}");
                var old = existed ? File.ReadAllText(file) : null;
                var backup = backups.Save(file);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                await File.WriteAllTextAsync(file + ".copit-tmp", req.Content.Replace("\r\n", "\n"));
                File.Move(file + ".copit-tmp", file, true);
                var test = await Test(nginx);
                if (!test.Ok && !req.SkipTest)
                {
                    if (old != null) await File.WriteAllTextAsync(file, old); else File.Delete(file);
                    return Results.Json(new { ok = false, rolledBack = true, error = "nginx -t ist fehlgeschlagen – Änderung zurückgerollt.", test }, statusCode: 400);
                }
                var reloaded = req.Reload && test.Ok ? await Reload(nginx, reload) : null;
                return Results.Json(new { ok = true, path = file, backupId = backup, hash = Hash(req.Content.Replace("\r\n", "\n")), test, reloaded });
            }
            finally { gate.Release(); }
        });

        app.MapDelete("/files", async (string path) =>
        {
            var file = guard.Check(path);
            await gate.WaitAsync();
            try
            {
                var old = File.ReadAllText(file);
                backups.Save(file);
                var link = Path.Combine(root, "sites-enabled", Path.GetFileName(file));
                var hadLink = File.Exists(link) && IsLink(link);
                if (hadLink) File.Delete(link);
                File.Delete(file);
                var test = await Test(nginx);
                if (!test.Ok)
                {
                    await File.WriteAllTextAsync(file, old);
                    if (hadLink) File.CreateSymbolicLink(link, Path.Combine("..", "sites-available", Path.GetFileName(file)));
                    return Results.Json(new { ok = false, rolledBack = true, error = "Ohne die Datei schlägt nginx -t fehl – zurückgerollt.", test }, statusCode: 400);
                }
                return Results.Json(new { ok = true, test });
            }
            finally { gate.Release(); }
        });

        // Site aktivieren/deaktivieren (Symlink in sites-enabled)
        app.MapPost("/sites/{name}/{action}", async (string name, string action) =>
        {
            if (name.Contains('/') || name.Contains('\\') || name.StartsWith('.')) throw new ArgumentException("Ungültiger Name.");
            var available = guard.Check(Path.Combine(root, "sites-available", name));
            if (!File.Exists(available)) throw new FileNotFoundException($"sites-available/{name} nicht gefunden.");
            var enabledDir = Path.Combine(root, "sites-enabled");
            Directory.CreateDirectory(enabledDir);
            var link = Path.Combine(enabledDir, name);
            await gate.WaitAsync();
            try
            {
                var wasEnabled = File.Exists(link);
                if (action == "enable" && !wasEnabled) File.CreateSymbolicLink(link, Path.Combine("..", "sites-available", name));
                else if (action == "disable" && wasEnabled) File.Delete(link);
                else if (action is not ("enable" or "disable")) throw new ArgumentException("Aktion: enable oder disable.");
                var test = await Test(nginx);
                if (!test.Ok)
                {
                    if (action == "enable") File.Delete(link); else if (wasEnabled) File.CreateSymbolicLink(link, Path.Combine("..", "sites-available", name));
                    return Results.Json(new { ok = false, rolledBack = true, error = "nginx -t ist fehlgeschlagen – zurückgerollt.", test }, statusCode: 400);
                }
                return Results.Json(new { ok = true, enabled = action == "enable", test });
            }
            finally { gate.Release(); }
        });

        app.MapPost("/test", async () => Results.Json(await Test(nginx)));
        app.MapPost("/reload", async () =>
        {
            var test = await Test(nginx);
            if (!test.Ok) return Results.Json(new { ok = false, error = "nginx -t ist fehlgeschlagen – kein Reload.", test }, statusCode: 400);
            return Results.Json(new { ok = true, test, reload = await Reload(nginx, reload) });
        });

        app.MapGet("/files/backups", (string path) => Results.Json(backups.List(guard.Check(path))));
        app.MapGet("/files/backup", (string path, string id) => Results.Json(new { content = backups.Read(guard.Check(path), id) }));
        app.MapPost("/files/restore", async (RestoreRequest req) =>
        {
            var file = guard.Check(req.Path);
            await gate.WaitAsync();
            try
            {
                var current = File.Exists(file) ? File.ReadAllText(file) : null;
                backups.Restore(file, req.Id);
                var test = await Test(nginx);
                if (!test.Ok && current != null) { await File.WriteAllTextAsync(file, current); return Results.Json(new { ok = false, rolledBack = true, error = "Mit dem Backup schlägt nginx -t fehl – nicht übernommen.", test }, statusCode: 400); }
                var content = File.ReadAllText(file);
                return Results.Json(new { ok = true, content, hash = Hash(content), test });
            }
            finally { gate.Release(); }
        });
    }

    public record WriteRequest(string Path, string Content, string? ExpectedHash = null, bool Create = false, bool Reload = false, bool SkipTest = false);
    public record RestoreRequest(string Path, string Id);
    public record TestResult(bool Ok, string Output, int ExitCode);

    public static async Task<TestResult> Test(string nginx)
    {
        var r = await Run(nginx, "-t");
        return new TestResult(r.Exit == 0, r.Output.Trim(), r.Exit);
    }

    private static async Task<TestResult> Reload(string nginx, string custom)
    {
        var (file, args) = custom.Length > 0 ? Split(custom) : (nginx, "-s reload");
        var r = await Run(file, args);
        return new TestResult(r.Exit == 0, r.Output.Trim(), r.Exit);
    }

    private static async Task<bool> IsRunning(string nginx)
    {
        if (OperatingSystem.IsLinux())
        {
            var r = await Run("systemctl", "is-active nginx");
            if (r.Exit == 0 || r.Output.Contains("inactive")) return r.Exit == 0;
        }
        return Process.GetProcessesByName("nginx").Length > 0;
    }

    private static (string, string) Split(string cmd)
    {
        var m = CmdRx().Match(cmd.Trim());
        return (m.Groups[1].Value.Trim('"'), m.Groups[2].Value);
    }

    public static async Task<(int Exit, string Output)> Run(string file, string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(file, args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
            var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(30_000)) { try { p.Kill(true); } catch { } return (-1, "Zeitüberschreitung"); }
            return (p.ExitCode, (await o) + (await e));   // nginx schreibt -t/-v auf stderr
        }
        catch (Exception ex) { return (-1, $"{file} konnte nicht gestartet werden: {ex.Message}"); }
    }

    private static bool IsLink(string path) => new FileInfo(path).LinkTarget != null;
    public static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..16];

    [GeneratedRegex("^(\"[^\"]+\"|\\S+)\\s*(.*)$")] private static partial Regex CmdRx();
}
