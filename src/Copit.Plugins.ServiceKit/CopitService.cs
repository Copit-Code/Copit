using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Copit.Plugins.ServiceKit;

/// <summary>Konfiguration eines Plugin-Dienstes (copit-service.json im Datenordner, wird beim ersten Start angelegt).</summary>
public sealed class ServiceConfig
{
    /// <summary>Zugangs-Token, das Copit bei jeder Anfrage mitschickt (Authorization: Bearer …).</summary>
    public string Token { get; set; } = "";
    public int Port { get; set; }
    /// <summary>Ordner, auf die der Dienst zugreifen darf (leer = alle).</summary>
    public List<string> AllowedRoots { get; set; } = [];
    /// <summary>HTTPS mit eigenem Zertifikat (Standard). false = nur HTTP (z. B. hinter einem Reverse Proxy).</summary>
    public bool Https { get; set; } = true;
    /// <summary>Weitere Einstellungen des Plugins.</summary>
    public Dictionary<string, string> Settings { get; set; } = [];
}

/// <summary>
/// Startet den Server-Dienst eines Copit-Plugins:
/// <code>
/// CopitService.Run("aspnet-configurator", "Copit ASP.NET Configurator", args, 7481, app =>
/// {
///     app.MapGet("/files", ...);
/// });
/// </code>
/// Kommandozeile: <c>token</c> (Token anzeigen), <c>install</c> / <c>uninstall</c> (Windows-Dienst bzw. systemd), <c>--port 7481</c>.
/// </summary>
public static class CopitService
{
    public static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>Datenordner des Dienstes (Konfiguration, Zertifikat, Backups).</summary>
    public static string DataDir(string pluginId)
    {
        var env = Environment.GetEnvironmentVariable("COPIT_SERVICE_DATA");
        if (!string.IsNullOrWhiteSpace(env)) return Directory.CreateDirectory(env).FullName;
        var root = OperatingSystem.IsWindows()
            ? Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
            : (Environment.UserName == "root" ? "/var/lib" : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share"));
        return Directory.CreateDirectory(Path.Combine(root, "copit-plugins", pluginId)).FullName;
    }

    public static ServiceConfig LoadConfig(string pluginId, int defaultPort)
    {
        var file = Path.Combine(DataDir(pluginId), "copit-service.json");
        ServiceConfig cfg;
        try { cfg = File.Exists(file) ? JsonSerializer.Deserialize<ServiceConfig>(File.ReadAllText(file), Json) ?? new() : new(); }
        catch (Exception e) { throw new InvalidDataException($"{file} ist ungültig: {e.Message}"); }
        var changed = !File.Exists(file);
        if (string.IsNullOrWhiteSpace(cfg.Token)) { cfg.Token = NewToken(); changed = true; }
        if (cfg.Port <= 0) { cfg.Port = defaultPort; changed = true; }
        if (changed) SaveConfig(pluginId, cfg);
        return cfg;
    }

    public static void SaveConfig(string pluginId, ServiceConfig cfg)
    {
        var file = Path.Combine(DataDir(pluginId), "copit-service.json");
        File.WriteAllText(file, JsonSerializer.Serialize(cfg, Json));
        if (!OperatingSystem.IsWindows()) try { File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
    }

    public static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Startet den Dienst (oder führt ein Kommando wie „token“/„install“ aus).</summary>
    public static int Run(string pluginId, string displayName, string[] args, int defaultPort, Action<WebApplication> map, Action<IServiceCollection>? services = null)
    {
        var cfg = LoadConfig(pluginId, defaultPort);
        var cmd = args.FirstOrDefault()?.ToLowerInvariant();
        switch (cmd)
        {
            case "token":
                Console.WriteLine(cfg.Token);
                return 0;
            case "info":
                Console.WriteLine($"{displayName}\nPort: {cfg.Port}\nHTTPS: {cfg.Https}\nDaten: {DataDir(pluginId)}\nToken: {cfg.Token}\nZertifikat (SHA-256): {(cfg.Https ? Thumbprint(LoadOrCreateCertificate(pluginId)) : "-")}");
                return 0;
            case "install": return Install(pluginId, displayName, cfg);
            case "uninstall": return Uninstall(pluginId);
            case "new-token":
                cfg.Token = NewToken(); SaveConfig(pluginId, cfg); Console.WriteLine(cfg.Token);
                return 0;
        }
        var portArg = Array.IndexOf(args, "--port");
        if (portArg >= 0 && portArg + 1 < args.Length && int.TryParse(args[portArg + 1], out var p)) cfg.Port = p;
        var app = Build(pluginId, displayName, cfg, args, map, services);
        app.Run();
        return 0;
    }

    /// <summary>Baut die App (auch für Tests: ohne HTTPS, auf beliebigem Port).</summary>
    public static WebApplication Build(string pluginId, string displayName, ServiceConfig cfg, string[] args, Action<WebApplication> map, Action<IServiceCollection>? services = null, bool listen = true)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
        builder.Host.UseWindowsService(o => o.ServiceName = ServiceName(pluginId));
        builder.Host.UseSystemd();
        if (listen)
            builder.WebHost.ConfigureKestrel(k =>
            {
                if (cfg.Https) k.ListenAnyIP(cfg.Port, o => o.UseHttps(LoadOrCreateCertificate(pluginId)));
                else k.ListenAnyIP(cfg.Port);
            });
        builder.Services.AddSingleton(cfg);
        builder.Services.AddSingleton(new PathGuard(cfg.AllowedRoots));
        builder.Services.AddSingleton(new BackupStore(Path.Combine(DataDir(pluginId), "backups")));
        builder.Services.ConfigureHttpJsonOptions(o => { o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase; o.SerializerOptions.PropertyNameCaseInsensitive = true; });
        services?.Invoke(builder.Services);
        var app = builder.Build();
        UseCopit(app, pluginId, displayName, cfg);
        map(app);
        return app;
    }

    /// <summary>Token-Prüfung, Fehler als JSON und /copit/health.</summary>
    public static void UseCopit(WebApplication app, string pluginId, string displayName, ServiceConfig cfg)
    {
        var version = Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "1.0.0";
        var expected = Encoding.UTF8.GetBytes(cfg.Token);
        app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Path.StartsWithSegments("/copit/health")) { await next(); return; }
            var auth = ctx.Request.Headers.Authorization.ToString();
            var given = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? Encoding.UTF8.GetBytes(auth[7..].Trim()) : [];
            if (given.Length != expected.Length || !CryptographicOperations.FixedTimeEquals(given, expected))
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await ctx.Response.WriteAsJsonAsync(new { error = "Token fehlt oder ist falsch." });
                return;
            }
            try { await next(); }
            catch (Exception e) when (e is InvalidOperationException or UnauthorizedAccessException or IOException or InvalidDataException or ArgumentException or JsonException)
            {
                if (ctx.Response.HasStarted) throw;
                ctx.Response.StatusCode = e is UnauthorizedAccessException ? StatusCodes.Status403Forbidden : e is FileNotFoundException or DirectoryNotFoundException ? StatusCodes.Status404NotFound : StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsJsonAsync(new { error = e.Message });
            }
        });
        app.MapGet("/copit/health", () => Results.Json(new
        {
            id = pluginId, name = displayName, version, machine = Environment.MachineName,
            os = RuntimeInformation.OSDescription, platform = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : "other",
        }));
    }

    // ------------------------------------------------------------------ Zertifikat

    /// <summary>Selbstsigniertes Zertifikat (10 Jahre), wird im Datenordner gespeichert. Copit merkt sich den Fingerabdruck beim ersten Verbinden.</summary>
    public static X509Certificate2 LoadOrCreateCertificate(string pluginId)
    {
        var file = Path.Combine(DataDir(pluginId), "service.pfx");
        if (File.Exists(file)) return X509CertificateLoader.LoadPkcs12FromFile(file, null, X509KeyStorageFlags.Exportable);
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest($"CN={Environment.MachineName}, O=Copit Plugin {pluginId}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(Environment.MachineName); san.AddDnsName("localhost"); san.AddIpAddress(IPAddress.Loopback);
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        File.WriteAllBytes(file, cert.Export(X509ContentType.Pfx));
        if (!OperatingSystem.IsWindows()) try { File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
        return X509CertificateLoader.LoadPkcs12FromFile(file, null, X509KeyStorageFlags.Exportable);
    }

    public static string Thumbprint(X509Certificate2 cert) => Convert.ToHexString(SHA256.HashData(cert.RawData));

    // ------------------------------------------------------------------ Installation

    public static string ServiceName(string pluginId) => "copit-" + pluginId;

    private static int Install(string pluginId, string displayName, ServiceConfig cfg)
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Programmpfad unbekannt.");
        var name = ServiceName(pluginId);
        if (OperatingSystem.IsWindows())
        {
            if (Exec("sc.exe", $"create {name} binPath= \"\\\"{exe}\\\"\" start= auto DisplayName= \"{displayName}\"") != 0) return 1;
            Exec("sc.exe", $"description {name} \"Copit-Plugin-Dienst ({pluginId})\"");
            Exec("sc.exe", $"failure {name} reset= 86400 actions= restart/5000/restart/5000/restart/30000");
            Exec("netsh", $"advfirewall firewall add rule name=\"{displayName}\" dir=in action=allow protocol=TCP localport={cfg.Port}");
            Exec("sc.exe", $"start {name}");
        }
        else if (OperatingSystem.IsLinux())
        {
            var unit = $"""
                [Unit]
                Description={displayName}
                After=network.target

                [Service]
                Type=notify
                ExecStart={exe}
                WorkingDirectory={Path.GetDirectoryName(exe)}
                Restart=always
                RestartSec=5
                Environment=DOTNET_CLI_TELEMETRY_OPTOUT=1

                [Install]
                WantedBy=multi-user.target
                """;
            File.WriteAllText($"/etc/systemd/system/{name}.service", unit);
            Exec("systemctl", "daemon-reload");
            if (Exec("systemctl", $"enable --now {name}") != 0) return 1;
        }
        else { Console.Error.WriteLine("Installation wird nur unter Windows und Linux unterstützt."); return 1; }
        Console.WriteLine($"""

            {displayName} ist installiert und gestartet.
              Adresse : {(cfg.Https ? "https" : "http")}://{Environment.MachineName}:{cfg.Port}
              Token   : {cfg.Token}
            In Copit → Plugin → Server hinzufügen: Adresse und Token eintragen.
            """);
        return 0;
    }

    private static int Uninstall(string pluginId)
    {
        var name = ServiceName(pluginId);
        if (OperatingSystem.IsWindows()) { Exec("sc.exe", $"stop {name}"); return Exec("sc.exe", $"delete {name}"); }
        if (OperatingSystem.IsLinux())
        {
            Exec("systemctl", $"disable --now {name}");
            try { File.Delete($"/etc/systemd/system/{name}.service"); } catch { }
            return Exec("systemctl", "daemon-reload");
        }
        return 1;
    }

    private static int Exec(string file, string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = false })!;
            p.WaitForExit();
            if (p.ExitCode != 0) Console.Error.WriteLine($"{file} {args} → Exit {p.ExitCode}");
            return p.ExitCode;
        }
        catch (Exception e) { Console.Error.WriteLine($"{file}: {e.Message}"); return 1; }
    }
}

/// <summary>Erlaubt nur Zugriffe innerhalb der konfigurierten Ordner (leer = alle).</summary>
public sealed class PathGuard(IEnumerable<string> roots)
{
    private readonly List<string> _roots = [.. roots.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => Path.GetFullPath(r).TrimEnd('\\', '/'))];
    public IReadOnlyList<string> Roots => _roots;

    /// <summary>Normalisierter Pfad, sonst <see cref="UnauthorizedAccessException"/>.</summary>
    public string Check(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Pfad fehlt.");
        var full = Path.GetFullPath(path);
        if (_roots.Count == 0) return full;
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (_roots.Any(r => full.Equals(r, cmp) || full.StartsWith(r + Path.DirectorySeparatorChar, cmp))) return full;
        throw new UnauthorizedAccessException($"Zugriff auf „{full}“ ist nicht erlaubt (erlaubte Ordner: {string.Join(", ", _roots)}).");
    }
}

/// <summary>Backups vor jeder Änderung: &lt;Datenordner&gt;/backups/&lt;hash&gt;/JJJJMMTT-HHmmss-fff.bak.</summary>
public sealed class BackupStore(string dir)
{
    public string Directory { get; } = dir;

    private string DirFor(string file) => Path.Combine(Directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(file).ToLowerInvariant())))[..16]);

    /// <summary>Sichert die aktuelle Datei (falls vorhanden) und gibt die Backup-ID zurück.</summary>
    public string? Save(string file, int keep = 30)
    {
        if (!File.Exists(file)) return null;
        var d = DirFor(file);
        System.IO.Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(d, "path.txt"), Path.GetFullPath(file));
        var id = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff");
        File.Copy(file, Path.Combine(d, id + ".bak"), true);
        foreach (var old in System.IO.Directory.GetFiles(d, "*.bak").OrderByDescending(f => f).Skip(keep)) File.Delete(old);
        return id;
    }

    public List<BackupInfo> List(string file)
    {
        var d = DirFor(file);
        if (!System.IO.Directory.Exists(d)) return [];
        return [.. System.IO.Directory.GetFiles(d, "*.bak").OrderByDescending(f => f).Select(f =>
        {
            var id = Path.GetFileNameWithoutExtension(f);
            DateTime.TryParseExact(id, "yyyyMMdd-HHmmss-fff", null, System.Globalization.DateTimeStyles.AssumeUniversal, out var at);
            return new BackupInfo(id, at, new FileInfo(f).Length);
        })];
    }

    public string Read(string file, string id) => File.ReadAllText(PathOf(file, id));

    /// <summary>Stellt ein Backup wieder her (die aktuelle Fassung wird vorher selbst gesichert).</summary>
    public void Restore(string file, string id)
    {
        var src = PathOf(file, id);
        Save(file);
        File.Copy(src, file, true);
    }

    private string PathOf(string file, string id)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(id, @"^\d{8}-\d{6}-\d{3}$")) throw new ArgumentException("Ungültige Backup-ID.");
        var p = Path.Combine(DirFor(file), id + ".bak");
        return File.Exists(p) ? p : throw new FileNotFoundException("Backup nicht gefunden.");
    }
}

public record BackupInfo(string Id, DateTime At, long Size);
