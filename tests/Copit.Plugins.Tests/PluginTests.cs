using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Copit.Core.Plugins;
using Copit.Core.Services;
using Copit.Core.Storage;
using Copit.Plugin.AspNetConfigurator;
using Copit.Plugin.NginxManager;
using Copit.Plugins;
using Copit.Plugins.ServiceKit;
using Microsoft.AspNetCore.Builder;

namespace Copit.Plugins.Tests;

internal static class Util
{
    public static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0); l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
        return p;
    }

    /// <summary>Dienst eines Plugins auf freiem Port starten (Datenordner temporär).</summary>
    public static async Task<(WebApplication App, string Url, ServiceConfig Cfg)> StartService(string id, Action<WebApplication> map, bool https = false, Dictionary<string, string>? settings = null, List<string>? roots = null)
    {
        Environment.SetEnvironmentVariable("COPIT_SERVICE_DATA", Directory.CreateTempSubdirectory("svc-" + id).FullName);
        var cfg = new ServiceConfig { Token = CopitService.NewToken(), Port = FreePort(), Https = https, Settings = settings ?? [], AllowedRoots = roots ?? [] };
        var app = CopitService.Build(id, id, cfg, [], map);
        await app.StartAsync();
        return (app, $"{(https ? "https" : "http")}://127.0.0.1:{cfg.Port}", cfg);
    }

    public static HttpClient Client(string url, string token)
    {
        var h = new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true };
        var c = new HttpClient(h) { BaseAddress = new Uri(url + "/") };
        c.DefaultRequestHeaders.Authorization = new("Bearer", token);
        return c;
    }

    public static string RepoRoot()
    {
        var d = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(d, "Copit.slnx"))) d = Path.GetDirectoryName(d)!;
        return d;
    }

    public static string PluginOutput(string plugin, string project)
    {
        var config = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}") ? "Release" : "Debug";
        return Path.Combine(RepoRoot(), "plugins", plugin, "client", "bin", config, "net9.0");
    }
}

public class ServiceKitTests
{
    [Fact]
    public async Task RequiresTokenExceptForHealth()
    {
        var (app, url, cfg) = await Util.StartService("demo", a => a.MapGet("/hello", () => "hi"));
        await using var _ = app;
        using var anon = new HttpClient { BaseAddress = new Uri(url + "/") };
        var health = await anon.GetFromJsonAsync<JsonObject>("copit/health");
        Assert.Equal("demo", health!["id"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("hello")).StatusCode);
        anon.DefaultRequestHeaders.Authorization = new("Bearer", "falsch");
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("hello")).StatusCode);
        Assert.Equal("hi", await Util.Client(url, cfg.Token).GetStringAsync("hello"));
    }

    [Fact]
    public void PathGuardBlocksOutsideRoots()
    {
        var root = Directory.CreateTempSubdirectory("guard").FullName;
        var g = new PathGuard([root]);
        Assert.Equal(Path.Combine(root, "a.json"), g.Check(Path.Combine(root, "a.json")));
        Assert.Throws<UnauthorizedAccessException>(() => g.Check(Path.Combine(root, "..", "x.json")));
        Assert.Throws<UnauthorizedAccessException>(() => g.Check(root + "-other/x.json"));
    }

    [Fact]
    public void BackupsKeepHistoryAndRestore()
    {
        var dir = Directory.CreateTempSubdirectory("bk").FullName;
        var file = Path.Combine(dir, "a.txt");
        var store = new BackupStore(Path.Combine(dir, "backups"));
        File.WriteAllText(file, "v1");
        var id = store.Save(file)!;
        File.WriteAllText(file, "v2");
        Assert.Equal("v1", store.Read(file, id));
        store.Restore(file, id);
        Assert.Equal("v1", File.ReadAllText(file));
        Assert.Equal(2, store.List(file).Count);   // v1 + automatisch gesicherte v2
        Assert.Throws<ArgumentException>(() => store.Read(file, "../../etc/passwd"));
    }
}

public class ConfiguratorTests
{
    [Fact]
    public async Task ReadWriteWithBackupConflictAndValidation()
    {
        var root = Directory.CreateTempSubdirectory("apps").FullName;
        var file = Path.Combine(root, "Shop", "appsettings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "{\n  // Kommentar\n  \"Logging\": { \"LogLevel\": { \"Default\": \"Information\" } },\n}\n");
        var (app, url, cfg) = await Util.StartService("aspnet-configurator", ConfiguratorApi.Map, roots: [root]);
        await using var _ = app;
        var c = Util.Client(url, cfg.Token);

        var read = await c.GetFromJsonAsync<JsonObject>("files/read?path=" + Uri.EscapeDataString(file));
        Assert.Contains("Kommentar", read!["content"]!.GetValue<string>());
        Assert.Null(read["valid"]);   // JSON mit Kommentaren/Trailing Comma ist gültig

        var bad = await c.PostAsJsonAsync("files/write", new { path = file, content = "{ \"a\": ", expectedHash = read["hash"]!.GetValue<string>() });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        var ok = await c.PostAsJsonAsync("files/write", new { path = file, content = "{ \"Logging\": { \"LogLevel\": { \"Default\": \"Warning\" } } }", expectedHash = read["hash"]!.GetValue<string>() });
        Assert.True(ok.IsSuccessStatusCode, await ok.Content.ReadAsStringAsync());
        Assert.Contains("Warning", File.ReadAllText(file));

        // alter Hash → Konflikt
        var conflict = await c.PostAsJsonAsync("files/write", new { path = file, content = "{}", expectedHash = read["hash"]!.GetValue<string>() });
        Assert.Equal(HttpStatusCode.BadRequest, conflict.StatusCode);

        var backups = await c.GetFromJsonAsync<JsonArray>("files/backups?path=" + Uri.EscapeDataString(file));
        Assert.Single(backups!);
        var restore = await c.PostAsJsonAsync("files/restore", new { path = file, id = backups![0]!["id"]!.GetValue<string>() });
        Assert.True(restore.IsSuccessStatusCode);
        Assert.Contains("Kommentar", File.ReadAllText(file));

        // außerhalb der erlaubten Ordner
        Assert.Equal(HttpStatusCode.Forbidden, (await c.GetAsync("files/read?path=" + Uri.EscapeDataString(Path.GetTempPath()))).StatusCode);

        var found = await c.GetFromJsonAsync<JsonArray>("discover?root=" + Uri.EscapeDataString(root));
        Assert.Single(found!);
    }

    [Fact]
    public void MergeLikeAspNetCoreAndDiff()
    {
        var p = new ConfiguratorPlugin();
        var merged = p.Merge([
            """{ "Logging": { "LogLevel": { "Default": "Information" } }, "Urls": ["a", "b"], "Name": "Shop" }""",
            "// Produktion\n{ \"logging\": { \"LogLevel\": { \"Microsoft\": \"Warning\" } }, \"Urls\": [\"c\"], }",
        ])!;
        Assert.Equal("Information", merged["Logging"]!["LogLevel"]!["Default"]!.GetValue<string>());
        Assert.Equal("Warning", merged["Logging"]!["LogLevel"]!["Microsoft"]!.GetValue<string>());   // Schlüssel case-insensitiv
        Assert.Equal(["c", "b"], merged["Urls"]!.AsArray().Select(x => x!.GetValue<string>()));       // Arrays über Index

        var d = p.Diff("""{ "A": { "B": 1, "C": "x" } }""", """{ "A": { "B": 2, "D": true } }""");
        Assert.Equal([("A:B", "geändert"), ("A:C", "entfernt"), ("A:D", "neu")], d.Select(x => (x.Key, x.Kind)));
        Assert.Equal(["A__B=2"], p.EnvVars("""{ "A": { "B": 2 } }"""));
        Assert.Equal(["appsettings.json", "appsettings.Production.json", "other.json"],
            new[] { "other.json", "appsettings.Production.json", "appsettings.json" }.OrderBy(ConfiguratorPlugin.Order));
    }
}

public class NginxTests
{
    private const string Site = """
        # Shop
        server {
            listen 80;
            server_name shop.example.com;   # Kommentar am Zeilenende
            location /api {
                proxy_pass http://127.0.0.1:5000;
                proxy_set_header Host $host;
            }
            location ~ ^/img/(?<name>.+)$ { return 301 "/images/${name}"; }
        }
        """;

    [Fact]
    public void ParsesAndFormatsWithComments()
    {
        var nodes = NginxConfig.Parse(Site);
        Assert.Equal("#", nodes[0].Name);
        var server = nodes[1];
        Assert.Equal("server", server.Name);
        var loc = server.Children!.Where(c => c.Name == "location").ToList();
        Assert.Equal(["/api"], loc[0].Args);
        Assert.Equal(["~", "^/img/(?<name>.+)$"], loc[1].Args);
        Assert.Equal(["301", "\"/images/${name}\""], loc[1].Children![0].Args);
        var text = NginxConfig.Format(nodes);
        Assert.Equal(NginxConfig.Format(NginxConfig.Parse(text)), text);   // stabil
        Assert.Contains("# Shop", text);
        var summary = JsonSerializer.Serialize(NginxConfig.Summary(nodes));
        Assert.Contains("proxy_pass http://127.0.0.1:5000", summary);
    }

    [Theory]
    [InlineData("server { listen 80 }", "Fehlendes")]
    [InlineData("server { listen 80;", "Fehlendes „}“")]
    [InlineData("listen 80; }", "Unerwartetes")]
    public void ReportsSyntaxErrors(string text, string expected)
    {
        var e = Assert.Throws<FormatException>(() => NginxConfig.Parse(text));
        Assert.Contains(expected, e.Message);
    }

    [Fact]
    public void TemplatesParse()
    {
        var p = new NginxPlugin();
        foreach (var kind in new[] { "proxy", "static", "redirect" })
            Assert.NotEmpty(NginxConfig.Parse(p.Template(kind, "shop.example.com", null, 80, kind == "proxy")));
    }

    [Fact]
    public async Task WritesTestsAndRollsBackOnFailure()
    {
        if (OperatingSystem.IsWindows()) return;   // Fake-nginx als Shell-Skript
        var root = Directory.CreateTempSubdirectory("nginx").FullName;
        Directory.CreateDirectory(Path.Combine(root, "sites-available"));
        Directory.CreateDirectory(Path.Combine(root, "sites-enabled"));
        File.WriteAllText(Path.Combine(root, "nginx.conf"), "events {}\nhttp { include sites-enabled/*; }\n");
        // Fake: -t schlägt fehl, sobald eine aktive Site „BROKEN“ enthält
        var fake = Path.Combine(root, "fake-nginx.sh");
        File.WriteAllText(fake, $"#!/bin/sh\nif [ \"$1\" = \"-t\" ]; then if grep -rqs BROKEN {root}/sites-available {root}/sites-enabled; then echo 'nginx: [emerg] unknown directive BROKEN' >&2; exit 1; fi; echo 'nginx: configuration file test is successful' >&2; exit 0; fi\nif [ \"$1\" = \"-v\" ]; then echo 'nginx version: nginx/1.26.0' >&2; exit 0; fi\necho reloaded; exit 0\n");
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var (app, url, cfg) = await Util.StartService("nginx-manager", NginxApi.Map, settings: new() { ["configRoot"] = root, ["nginx"] = fake });
        await using var _ = app;
        var c = Util.Client(url, cfg.Token);
        var site = Path.Combine(root, "sites-available", "shop");

        var create = await c.PostAsJsonAsync("files/write", new { path = site, content = Site, create = true });
        Assert.True(create.IsSuccessStatusCode, await create.Content.ReadAsStringAsync());

        var en = await c.PostAsync("sites/shop/enable", null);
        Assert.True(en.IsSuccessStatusCode);
        Assert.True(File.Exists(Path.Combine(root, "sites-enabled", "shop")));

        var read = await c.GetFromJsonAsync<JsonObject>("files/read?path=" + Uri.EscapeDataString(site));
        var broken = await c.PostAsJsonAsync("files/write", new { path = site, content = Site + "\nBROKEN;\n", expectedHash = read!["hash"]!.GetValue<string>() });
        Assert.Equal(HttpStatusCode.BadRequest, broken.StatusCode);
        Assert.Contains("rolledBack", await broken.Content.ReadAsStringAsync());
        Assert.DoesNotContain("BROKEN", File.ReadAllText(site));   // zurückgerollt

        var files = await c.GetFromJsonAsync<JsonArray>("files");
        Assert.Contains(files!, f => f!["name"]!.GetValue<string>() == "shop" && f["enabled"]!.GetValue<bool>());

        var reload = await c.PostAsync("reload", null);
        Assert.True(reload.IsSuccessStatusCode, await reload.Content.ReadAsStringAsync());

        // außerhalb des Konfigurationsordners verboten
        Assert.Equal(HttpStatusCode.Forbidden, (await c.GetAsync("files/read?path=" + Uri.EscapeDataString("/etc/passwd"))).StatusCode);

        var dis = await c.PostAsync("sites/shop/disable", null);
        Assert.True(dis.IsSuccessStatusCode);
        Assert.False(File.Exists(Path.Combine(root, "sites-enabled", "shop")));
    }
}

/// <summary>Ende-zu-Ende: echtes Plugin (DLL) installieren, über die Brücke aufrufen, Server mit HTTPS + Pinning verbinden.</summary>
public class PluginHostTests
{
    private static async Task<JsonObject> Post(HttpClient c, string path, object body, string token)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        req.Headers.Add("X-Copit-Session", token);
        var resp = await c.SendAsync(req);
        return (await resp.Content.ReadFromJsonAsync<JsonObject>())!;
    }

    [Fact]
    public async Task InstallsLoadsAndBridgesRealPlugin()
    {
        AppPaths.Root = Directory.CreateTempSubdirectory("copit-plugins-home").FullName;
        var settings = new SettingsService(new PlainProtector());
        var mgr = new PluginManager(settings, Path.Combine(AppPaths.Root, "plugins"), "0.7.0");
        var output = Util.PluginOutput("aspnet-configurator", "client");
        Assert.True(File.Exists(Path.Combine(output, "plugin.json")), output);

        var (m, restart) = mgr.InstallFromFolder(output);
        Assert.Equal("aspnet-configurator", m.Id);
        Assert.False(restart);
        var p = mgr.Get("aspnet-configurator")!;
        Assert.Null(p.Error);
        Assert.NotNull(p.Instance);
        Assert.True(p.HasUi);
        Assert.False(File.Exists(Path.Combine(p.Directory, "Copit.Plugins.Abstractions.dll")));   // Schnittstelle kommt von Copit

        using var bridge = new PluginBridge(mgr);
        var url = bridge.UrlFor(p);
        using var http = new HttpClient();
        var html = await http.GetStringAsync(url);
        Assert.Contains("window.__copit", html);                                   // Token nur mit ?copit=
        Assert.DoesNotContain("window.__copit", await http.GetStringAsync(url.Split('?')[0]));
        Assert.Contains("copit.ui", await http.GetStringAsync($"http://127.0.0.1:{bridge.Port}/copit/sdk.js"));
        var baseUrl = $"http://127.0.0.1:{bridge.Port}";

        // Ohne Sitzungs-Token kein API-Zugriff
        var anon = await http.PostAsJsonAsync($"{baseUrl}/api/aspnet-configurator/invoke", new { method = "apps" });
        Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode);

        // Plugin-DLL aufrufen
        var merged = await Post(http, $"{baseUrl}/api/aspnet-configurator/invoke", new { method = "merge", args = new { contents = new[] { """{"A":1}""", """{"B":2}""" } } }, bridge.SessionToken);
        Assert.True(merged["ok"]!.GetValue<bool>(), merged.ToJsonString());
        Assert.Equal(2, merged["result"]!["B"]!.GetValue<int>());

        // Dienst mit HTTPS starten und als Server eintragen → Zertifikat wird gemerkt, Token geprüft
        var root = Directory.CreateTempSubdirectory("apps").FullName;
        File.WriteAllText(Path.Combine(root, "appsettings.json"), """{ "X": 1 }""");
        var (app, svcUrl, cfg) = await Util.StartService("aspnet-configurator", ConfiguratorApi.Map, https: true, roots: [root]);
        await using var _ = app;
        var saved = await Post(http, $"{baseUrl}/api/aspnet-configurator/host/saveServer", new { server = new { name = "Test", url = svcUrl }, token = cfg.Token }, bridge.SessionToken);
        Assert.True(saved["ok"]!.GetValue<bool>(), saved.ToJsonString());
        Assert.Null(saved["result"]!["error"]);
        Assert.True(saved["result"]!["health"]!["tokenOk"]!.GetValue<bool>());
        var serverId = saved["result"]!["id"]!.GetValue<string>();
        Assert.NotNull(p.Host.Servers.Single().CertThumbprint);

        // Über die Brücke den Dienst aufrufen (Token/Pinning macht Copit)
        var read = await Post(http, $"{baseUrl}/api/aspnet-configurator/host/service", new { serverId, method = "GET", path = "files/read?path=" + Uri.EscapeDataString(Path.Combine(root, "appsettings.json")) }, bridge.SessionToken);
        Assert.Equal(200, read["result"]!["status"]!.GetValue<int>());
        Assert.Contains("\"X\"", read["result"]!["json"]!["content"]!.GetValue<string>());

        // Anderes Zertifikat → Verbindung wird verweigert
        var server = p.Host.Servers.Single();
        server.CertThumbprint = new string('0', 64);
        p.Host.SaveServer(server, null);
        var refused = await Post(http, $"{baseUrl}/api/aspnet-configurator/host/service", new { serverId, method = "GET", path = "copit/health" }, bridge.SessionToken);
        Assert.False(refused["ok"]!.GetValue<bool>());

        // Einstellungen des Plugins + Apps über die DLL
        var savedApp = await Post(http, $"{baseUrl}/api/aspnet-configurator/invoke", new { method = "saveApp", args = new { app = new { serverId, name = "Shop", paths = new[] { "x/appsettings.Production.json", "x/appsettings.json" } } } }, bridge.SessionToken);
        Assert.Equal("x/appsettings.json", savedApp["result"]!["paths"]![0]!.GetValue<string>());
        Assert.True(File.Exists(Path.Combine(AppPaths.Root, "plugin-data", "aspnet-configurator", "settings.json")));

        // Entfernen: geladene DLL → beim nächsten Start
        Assert.True(mgr.Uninstall("aspnet-configurator"));
        Assert.True(File.Exists(Path.Combine(mgr.Root, "aspnet-configurator.remove")));
        var mgr2 = new PluginManager(settings, mgr.Root, "0.7.0");
        Assert.Empty(mgr2.Plugins);
    }

    [Fact]
    public void HtmlOnlyPluginAndZipInstall()
    {
        AppPaths.Root = Directory.CreateTempSubdirectory("copit-plugins-home").FullName;
        var settings = new SettingsService(new PlainProtector());
        var mgr = new PluginManager(settings, Path.Combine(AppPaths.Root, "plugins"), "0.7.0");
        var src = Path.Combine(Util.RepoRoot(), "plugins", "iis-manager", "client");
        var zip = Path.Combine(Path.GetTempPath(), "iis-" + Guid.NewGuid() + ".zip");
        System.IO.Compression.ZipFile.CreateFromDirectory(src, zip, System.IO.Compression.CompressionLevel.Fastest, includeBaseDirectory: true);
        var (m, restart) = mgr.InstallFromZip(zip);
        Assert.Equal("iis-manager", m.Id);
        Assert.False(restart);
        var p = mgr.Get("iis-manager")!;
        Assert.Null(p.Instance);   // keine DLL
        Assert.True(p.HasUi);
        Assert.False(mgr.Uninstall("iis-manager"));   // ohne DLL sofort entfernt
        Assert.Empty(mgr.Plugins);
    }

    [Fact]
    public void RejectsInvalidManifests()
    {
        Assert.Throws<InvalidDataException>(() => new PluginManifest { Id = "../böse" }.Validate());
        Assert.Throws<InvalidDataException>(() => new PluginManifest { Id = "ok", Assembly = "../x.dll" }.Validate());
        Assert.True(PluginManager.IsNewer("1.2.0", "1.1.9"));
        Assert.False(PluginManager.IsNewer("1.0.0", "1.0.0"));
    }

    [Fact]
    public void MarketIndexInRepoIsValid()
    {
        var file = Path.Combine(Util.RepoRoot(), "plugins", "index.json");
        var index = JsonSerializer.Deserialize<MarketIndex>(File.ReadAllText(file), PluginManifest.Json)!;
        Assert.Equal(["aspnet-configurator", "iis-manager", "nginx-manager"], index.Plugins.Select(p => p.Id).OrderBy(x => x));
        foreach (var e in index.Plugins)
        {
            var manifest = PluginManifest.Load(Path.Combine(Util.RepoRoot(), "plugins", e.Id, "client", "plugin.json"));
            Assert.Equal(manifest.Version, e.Version);
            Assert.StartsWith("https://github.com/", e.Download);
        }
    }

    [Fact]
    public void ParsesGitHubReleaseUrls()
    {
        var r = PluginManager.ParseGitHubReleaseUrl("https://github.com/Copit-Code/Copit/releases/download/plugin-nginx-manager-v1.0.0/nginx-manager-1.0.0.zip");
        Assert.Equal(("Copit-Code", "Copit", "plugin-nginx-manager-v1.0.0", "nginx-manager-1.0.0.zip"), r);
        Assert.Null(PluginManager.ParseGitHubReleaseUrl("https://example.com/Copit-Code/Copit/releases/download/t/x.zip"));
        Assert.Null(PluginManager.ParseGitHubReleaseUrl("https://github.com/Copit-Code/Copit/archive/main.zip"));
        Assert.Null(PluginManager.ParseGitHubReleaseUrl("C:\\plugins\\x.zip"));
    }
}
