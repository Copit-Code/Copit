using System.Runtime.Versioning;
using System.Xml.Linq;
using Copit.Plugins.ServiceKit;
using Microsoft.Web.Administration;

// Dienst des Plugins „IIS App-Pools“: App-Pools, Sites und Worker-Prozesse über Microsoft.Web.Administration.
return CopitService.Run("iis-manager", "Copit IIS Manager", args, 7482, IisApi.Map);

public static class IisApi
{
    public static string ConfigPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "inetsrv", "config", "applicationHost.config");

    public static void Map(WebApplication app)
    {
        var backups = app.Services.GetRequiredService<BackupStore>();
        static void RequireWindows() { if (!OperatingSystem.IsWindows()) throw new InvalidOperationException("Der IIS-Dienst läuft nur unter Windows."); }

        app.MapGet("/pools", () => { RequireWindows(); return Results.Json(Pools()); });
        app.MapGet("/sites", () => { RequireWindows(); return Results.Json(Sites()); });

        app.MapPost("/pools/{name}/{action}", (string name, string action) =>
        {
            RequireWindows();
            return Results.Json(PoolAction(name, action));
        });
        app.MapPost("/sites/{name}/{action}", (string name, string action) =>
        {
            RequireWindows();
            return Results.Json(SiteAction(name, action));
        });

        // Einstellungen grafisch (bekannte Felder)
        app.MapPut("/pools/{name}", (string name, PoolSettings s) =>
        {
            RequireWindows();
            backups.Save(ConfigPath);
            return Results.Json(UpdatePool(name, s));
        });
        app.MapPost("/pools", (NewPool p) =>
        {
            RequireWindows();
            backups.Save(ConfigPath);
            return Results.Json(CreatePool(p));
        });
        app.MapDelete("/pools/{name}", (string name) =>
        {
            RequireWindows();
            backups.Save(ConfigPath);
            DeletePool(name);
            return Results.Json(new { ok = true });
        });

        // Direkt als XML (Eintrag aus applicationHost.config)
        app.MapGet("/pools/{name}/xml", (string name) =>
        {
            RequireWindows();
            var (_, el) = FindPoolXml(name);
            return Results.Json(new { xml = el.ToString() });
        });
        app.MapPut("/pools/{name}/xml", (string name, XmlBody body) =>
        {
            RequireWindows();
            XElement neu;
            try { neu = XElement.Parse(body.Xml); } catch (Exception e) { throw new InvalidDataException("XML ungültig: " + e.Message); }
            if (neu.Name.LocalName != "add" || (string?)neu.Attribute("name") != name) throw new InvalidDataException($"Erwartet wird ein <add name=\"{name}\" …>-Element.");
            backups.Save(ConfigPath);
            var (doc, el) = FindPoolXml(name);
            el.ReplaceWith(neu);
            doc.Save(ConfigPath);
            return Results.Json(new { ok = true });
        });
        app.MapGet("/config/backups", () => Results.Json(backups.List(ConfigPath)));
    }

    [SupportedOSPlatform("windows")]
    public static object Pools()
    {
        using var sm = new ServerManager();
        var appsByPool = sm.Sites.SelectMany(s => s.Applications.Select(a => (pool: a.ApplicationPoolName, name: s.Name + (a.Path == "/" ? "" : a.Path)))).ToLookup(x => x.pool, x => x.name);
        return sm.ApplicationPools.Select(p => new
        {
            name = p.Name, state = Safe(() => p.State.ToString(), "Unknown"), runtimeVersion = p.ManagedRuntimeVersion, pipelineMode = p.ManagedPipelineMode.ToString(),
            identityType = p.ProcessModel.IdentityType.ToString(), userName = p.ProcessModel.UserName, autoStart = p.AutoStart, startMode = p.StartMode.ToString(),
            enable32Bit = p.Enable32BitAppOnWin64, idleTimeoutMinutes = (int)p.ProcessModel.IdleTimeout.TotalMinutes, queueLength = p.QueueLength,
            recycleMinutes = (int)p.Recycling.PeriodicRestart.Time.TotalMinutes, maxProcesses = p.ProcessModel.MaxProcesses,
            workerProcesses = p.WorkerProcesses.Select(w => new { pid = w.ProcessId, state = w.State.ToString() }),
            apps = appsByPool[p.Name].ToList(),
        }).OrderBy(p => p.name).ToList();
    }

    [SupportedOSPlatform("windows")]
    public static object Sites()
    {
        using var sm = new ServerManager();
        return sm.Sites.Select(s => new
        {
            name = s.Name, id = s.Id, state = Safe(() => s.State.ToString(), "Unknown"),
            bindings = s.Bindings.Select(b => new { protocol = b.Protocol, info = b.BindingInformation, host = b.Host }),
            apps = s.Applications.Select(a => new { path = a.Path, pool = a.ApplicationPoolName, physicalPath = a.VirtualDirectories["/"]?.PhysicalPath }),
        }).OrderBy(s => s.name).ToList();
    }

    [SupportedOSPlatform("windows")]
    private static object PoolAction(string name, string action)
    {
        using var sm = new ServerManager();
        var p = sm.ApplicationPools[name] ?? throw new FileNotFoundException($"App-Pool „{name}“ nicht gefunden.");
        var state = action.ToLowerInvariant() switch
        {
            "start" => p.Start(), "stop" => p.Stop(), "recycle" => p.Recycle(),
            _ => throw new ArgumentException($"Unbekannte Aktion „{action}“ (start, stop, recycle)."),
        };
        return new { name, state = state.ToString() };
    }

    [SupportedOSPlatform("windows")]
    private static object SiteAction(string name, string action)
    {
        using var sm = new ServerManager();
        var s = sm.Sites[name] ?? throw new FileNotFoundException($"Site „{name}“ nicht gefunden.");
        var state = action.ToLowerInvariant() switch { "start" => s.Start(), "stop" => s.Stop(), _ => throw new ArgumentException("Aktion: start oder stop.") };
        return new { name, state = state.ToString() };
    }

    [SupportedOSPlatform("windows")]
    private static object UpdatePool(string name, PoolSettings s)
    {
        using var sm = new ServerManager();
        var p = sm.ApplicationPools[name] ?? throw new FileNotFoundException($"App-Pool „{name}“ nicht gefunden.");
        if (s.RuntimeVersion != null) p.ManagedRuntimeVersion = s.RuntimeVersion;   // "" = kein verwalteter Code (ASP.NET Core)
        if (s.PipelineMode != null) p.ManagedPipelineMode = Enum.Parse<ManagedPipelineMode>(s.PipelineMode, true);
        if (s.AutoStart != null) p.AutoStart = s.AutoStart.Value;
        if (s.StartMode != null) p.StartMode = Enum.Parse<StartMode>(s.StartMode, true);
        if (s.Enable32Bit != null) p.Enable32BitAppOnWin64 = s.Enable32Bit.Value;
        if (s.IdleTimeoutMinutes != null) p.ProcessModel.IdleTimeout = TimeSpan.FromMinutes(s.IdleTimeoutMinutes.Value);
        if (s.QueueLength != null) p.QueueLength = s.QueueLength.Value;
        if (s.RecycleMinutes != null) p.Recycling.PeriodicRestart.Time = TimeSpan.FromMinutes(s.RecycleMinutes.Value);
        if (s.MaxProcesses != null) p.ProcessModel.MaxProcesses = s.MaxProcesses.Value;
        if (s.IdentityType != null)
        {
            p.ProcessModel.IdentityType = Enum.Parse<ProcessModelIdentityType>(s.IdentityType, true);
            if (p.ProcessModel.IdentityType == ProcessModelIdentityType.SpecificUser)
            {
                if (!string.IsNullOrWhiteSpace(s.UserName)) p.ProcessModel.UserName = s.UserName;
                if (!string.IsNullOrEmpty(s.Password)) p.ProcessModel.Password = s.Password;
            }
        }
        sm.CommitChanges();
        return new { ok = true };
    }

    [SupportedOSPlatform("windows")]
    private static object CreatePool(NewPool n)
    {
        if (string.IsNullOrWhiteSpace(n.Name)) throw new ArgumentException("Name fehlt.");
        using var sm = new ServerManager();
        if (sm.ApplicationPools[n.Name] != null) throw new InvalidOperationException($"App-Pool „{n.Name}“ gibt es schon.");
        var p = sm.ApplicationPools.Add(n.Name);
        p.ManagedRuntimeVersion = n.RuntimeVersion ?? "";
        p.ManagedPipelineMode = Enum.Parse<ManagedPipelineMode>(n.PipelineMode ?? "Integrated", true);
        p.AutoStart = true;
        sm.CommitChanges();
        return new { ok = true, name = n.Name };
    }

    [SupportedOSPlatform("windows")]
    private static void DeletePool(string name)
    {
        using var sm = new ServerManager();
        var p = sm.ApplicationPools[name] ?? throw new FileNotFoundException($"App-Pool „{name}“ nicht gefunden.");
        var used = sm.Sites.SelectMany(s => s.Applications).Any(a => a.ApplicationPoolName == name);
        if (used) throw new InvalidOperationException($"App-Pool „{name}“ wird noch von Applikationen verwendet.");
        sm.ApplicationPools.Remove(p);
        sm.CommitChanges();
    }

    private static (XDocument Doc, XElement El) FindPoolXml(string name)
    {
        var doc = XDocument.Load(ConfigPath, LoadOptions.PreserveWhitespace);
        var el = doc.Descendants("applicationPools").Elements("add").FirstOrDefault(e => (string?)e.Attribute("name") == name)
                 ?? throw new FileNotFoundException($"App-Pool „{name}“ nicht in applicationHost.config gefunden.");
        return (doc, el);
    }

    private static T Safe<T>(Func<T> f, T fallback) { try { return f(); } catch { return fallback; } }

    public record PoolSettings(string? RuntimeVersion, string? PipelineMode, bool? AutoStart, string? StartMode, bool? Enable32Bit, int? IdleTimeoutMinutes,
        int? QueueLength, int? RecycleMinutes, int? MaxProcesses, string? IdentityType, string? UserName, string? Password);
    public record NewPool(string Name, string? RuntimeVersion, string? PipelineMode);
    public record XmlBody(string Xml);
}
