using System.Text.RegularExpressions;

namespace Copit.Core.Obsidian;

public class ArchApp
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";
    /// <summary>Ordner relativ zum Repo ("" = Wurzel).</summary>
    public string Dir { get; set; } = "";
    public int Files { get; set; }
    public Dictionary<string, int> Languages { get; } = [];
    public List<ArchService> Services { get; } = [];
    /// <summary>Externe Systeme aus der Konfiguration (appsettings, .env …): Host → Schlüssel.</summary>
    public Dictionary<string, string> ConfigSystems { get; } = new(StringComparer.OrdinalIgnoreCase);
}

public class ArchService
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Lang { get; set; } = "";
    public ArchApp App { get; set; } = null!;
    public string File { get; set; } = "";
    public int Line { get; set; }
    public HashSet<string> Uses { get; } = [];
    public HashSet<string> Tools { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Systems { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<ArchCall> Calls { get; } = [];
    public List<ArchEndpoint> Endpoints { get; } = [];
    internal string Text = "";
    public string Key => App.Name + "." + Name;
}

/// <summary>Ausgehender HTTP-Aufruf. <see cref="System"/> = Host (extern) oder "" (relativ).</summary>
public class ArchCall
{
    public ArchService From { get; set; } = null!;
    public string Method { get; set; } = "";
    public string Path { get; set; } = "";
    public string System { get; set; } = "";
    public string File { get; set; } = "";
    public int Line { get; set; }
    /// <summary>Passender Endpunkt in einer anderen App des Repos.</summary>
    public ArchEndpoint? Target { get; set; }
}

public class ArchEndpoint
{
    public ArchService Service { get; set; } = null!;
    public string Method { get; set; } = "";
    public string Path { get; set; } = "";
    public string File { get; set; } = "";
    public int Line { get; set; }
}

public class ArchModel
{
    public string Repo { get; set; } = "";
    public List<ArchApp> Apps { get; } = [];
    public List<ArchService> Services => [.. Apps.SelectMany(a => a.Services)];
    /// <summary>Externes System → Services, die darauf zugreifen.</summary>
    public Dictionary<string, List<ArchService>> Systems { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Werkzeug → Services, die es starten.</summary>
    public Dictionary<string, List<ArchService>> Tools { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Service, zu dem eine Datei gehört (für „geänderte Dateien → Services“).</summary>
    public IEnumerable<ArchService> ServicesOfFile(string relFile)
    {
        var f = relFile.Replace('\\', '/');
        return Services.Where(s => string.Equals(s.File, f, StringComparison.OrdinalIgnoreCase));
    }

    public ArchApp? AppOfFile(string relFile)
    {
        var f = relFile.Replace('\\', '/');
        return Apps.Where(a => a.Dir.Length == 0 || f.StartsWith(a.Dir + "/", StringComparison.OrdinalIgnoreCase)).OrderByDescending(a => a.Dir.Length).FirstOrDefault();
    }
}

/// <summary>
/// Statische Architektur-Analyse eines Repos (C#, TypeScript/JavaScript, Python, Go, Java/Kotlin/PHP):
/// Applikationen (Projektdateien), Services (Klassen), ausgehende HTTP-Aufrufe, bereitgestellte Endpunkte,
/// externe Systeme (Hosts aus Code und Konfiguration), gestartete Werkzeuge und Service-Abhängigkeiten.
/// </summary>
public static partial class ArchitectureScanner
{
    private static readonly HashSet<string> Ignore = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "bin", "obj", "node_modules", "dist", "dist-test", "out", "build", ".vs", ".idea", ".vscode", "artifacts", "packages", "coverage",
        ".copit", "TestResults", "vendor", "__pycache__", ".venv", "venv", "target", ".next", ".claude", ".obsidian",
    };
    private static readonly HashSet<string> SourceExt = new(StringComparer.OrdinalIgnoreCase) { ".cs", ".ts", ".tsx", ".js", ".jsx", ".mjs", ".py", ".go", ".php", ".java", ".kt", ".vue", ".svelte" };
    private static readonly string[] MarkerNames = ["package.json", "pyproject.toml", "go.mod", "composer.json", "pom.xml", "build.gradle", "Cargo.toml"];
    private static readonly HashSet<string> NoTools = new(StringComparer.OrdinalIgnoreCase) { "cmd", "sh", "bash", "zsh", "start", "open", "xdg-open", "select", "insert", "update", "delete", "create", "drop", "pragma" };

    public static ArchModel Scan(string repo, int maxFiles = 6000)
    {
        repo = Path.GetFullPath(repo).TrimEnd('\\', '/');
        var model = new ArchModel { Repo = repo };
        var files = new List<string>();
        Walk(repo, files, maxFiles);

        // ---------------- Applikationen
        foreach (var marker in files.Where(IsMarker).OrderBy(f => f.Length))
        {
            var dir = Rel(repo, Path.GetDirectoryName(marker)!);
            if (model.Apps.Any(a => a.Dir.Equals(dir, StringComparison.OrdinalIgnoreCase))) continue;
            // package.json in Unterordnern eines .NET-Projekts (z. B. wwwroot) nicht als eigene App
            if (Path.GetFileName(marker) == "package.json" && model.Apps.Any(a => a.Kind.StartsWith(".NET") && (a.Dir.Length == 0 || dir.StartsWith(a.Dir + "/")))) continue;
            model.Apps.Add(new ArchApp { Name = AppName(marker), Kind = AppKind(marker), Dir = dir });
        }
        if (model.Apps.Count == 0) model.Apps.Add(new ArchApp { Name = Path.GetFileName(repo), Kind = "Repo", Dir = "" });

        // ---------------- Dateien analysieren
        foreach (var full in files)
        {
            var rel = Rel(repo, full);
            var name = Path.GetFileName(full);
            var app = model.AppOfFile(rel);
            if (app == null) continue;
            if (ConfigRx().IsMatch(name))
            {
                string ct; try { ct = File.ReadAllText(full); } catch { continue; }
                foreach (Match m in ConfigUrlRx().Matches(ct))
                {
                    var h = HostOf(m.Groups[2].Value);
                    if (h.Length > 0 && !LocalHostRx().IsMatch(h)) app.ConfigSystems.TryAdd(h, m.Groups[1].Value);
                }
                continue;
            }
            var ext = Path.GetExtension(full);
            if (!SourceExt.Contains(ext)) continue;
            string text;
            try { if (new FileInfo(full).Length > 600_000) continue; text = File.ReadAllText(full); } catch { continue; }
            app.Files++;
            app.Languages[ext.ToLowerInvariant()] = app.Languages.GetValueOrDefault(ext.ToLowerInvariant()) + 1;
            var code = CommentRx().Replace(text, "");   // Kommentarzeilen leeren (Zeilennummern bleiben gleich)
            var nl = LineStarts(code);
            var lang = LangOf(ext);
            var decls = ClassRx(lang)?.Matches(code).ToList() ?? [];
            var segs = new List<(string Name, int Start, int End)>();
            if (decls.Count == 0) segs.Add((Regex.Replace(Path.GetFileNameWithoutExtension(full), @"\..*$", ""), 0, code.Length));
            else for (var i = 0; i < decls.Count; i++)
                    segs.Add((decls[i].Groups[1].Value, i == 0 ? 0 : decls[i].Index, i + 1 < decls.Count ? decls[i + 1].Index : code.Length));

            foreach (var (sname, st, en) in segs)
            {
                var seg = code[st..en];
                var svc = new ArchService { Name = sname, Lang = lang, App = app, File = rel, Line = LineOf(nl, st) + (st == 0 ? 0 : 1), Text = seg };
                svc.Kind = sname.EndsWith("Controller") ? "Controller" : sname.EndsWith("Client") ? "Client"
                    : Regex.IsMatch(sname, "(Repository|Store|DbContext)$") ? "Datenzugriff" : ServiceSuffixRx().IsMatch(sname) ? "Service" : "Komponente";
                Analyze(svc, lang, seg, st, rel, nl);
                if (ServiceSuffixRx().IsMatch(sname) || svc.Calls.Count > 0 || svc.Endpoints.Count > 0 || svc.Tools.Count > 0 || svc.Systems.Count > 0)
                    app.Services.Add(svc);
            }
        }

        // ---------------- Service ↔ Service (Typname im Code, Interface → Implementierung)
        var all = model.Services;
        var byName = all.GroupBy(s => s.Name).ToDictionary(g => g.Key, g => g.First());
        var alias = new Dictionary<string, string>();
        foreach (var s in all)
        {
            var m = Regex.Match(s.Text, @"(?:class|record)\s+" + Regex.Escape(s.Name) + @"\b[^{;]*?(?::|implements)\s*([^{]+)");
            if (!m.Success) continue;
            foreach (Match i in Regex.Matches(m.Groups[1].Value, @"\bI[A-Z]\w+"))
                if (!byName.ContainsKey(i.Value)) alias.TryAdd(i.Value, s.Name);
        }
        var names = byName.Keys.Concat(alias.Keys).Where(n => n.Length >= 4).OrderByDescending(n => n.Length).Select(Regex.Escape).ToList();
        if (names.Count > 0)
        {
            var rxUse = new Regex(@"\b(" + string.Join("|", names) + @")\b");
            foreach (var s in all)
                foreach (Match m in rxUse.Matches(s.Text))
                {
                    var target = alias.GetValueOrDefault(m.Value, m.Value);
                    if (target != s.Name && byName.TryGetValue(target, out var t) && t.Lang == s.Lang) s.Uses.Add(target);
                }
        }

        // ---------------- Aufrufe ↔ Endpunkte, Systeme
        var endpoints = all.SelectMany(s => s.Endpoints).ToList();
        foreach (var s in all)
        {
            foreach (var c in s.Calls)
            {
                if (c.System.Length == 0)
                {
                    c.Target = endpoints.FirstOrDefault(e => e.Service.App != s.App && e.Method == c.Method && SamePath(e.Path, c.Path))
                               ?? endpoints.FirstOrDefault(e => e.Service.App != s.App && SamePath(e.Path, c.Path));
                    if (c.Target == null)
                    {
                        // Relativer Aufruf: Host aus BaseAddress, sonst Name des Clients (JiraClient → Jira)
                        c.System = s.Systems.FirstOrDefault() ?? (s.Kind == "Client" ? s.Name[..^"Client".Length] : "");
                    }
                }
                if (c.System.Length > 0) s.Systems.Add(c.System);
            }
            foreach (var sys in s.Systems) Add(model.Systems, sys, s);
            foreach (var t in s.Tools) Add(model.Tools, t, s);
        }
        foreach (var a in model.Apps) foreach (var h in a.ConfigSystems.Keys) if (!model.Systems.ContainsKey(h)) model.Systems[h] = [];
        foreach (var s in all) s.Text = "";   // Speicher freigeben
        return model;
    }

    private static void Add(Dictionary<string, List<ArchService>> map, string key, ArchService s)
    {
        if (!map.TryGetValue(key, out var l)) map[key] = l = [];
        if (!l.Contains(s)) l.Add(s);
    }

    /// <summary>Pfade gleich, Platzhalter ({id}, :id) passen auf alles.</summary>
    public static bool SamePath(string a, string b)
    {
        var x = a.Trim('/').Split('/'); var y = b.Trim('/').Split('/');
        if (x.Length != y.Length) return false;
        for (var i = 0; i < x.Length; i++)
        {
            bool Ph(string s) => s.StartsWith('{') || s.StartsWith(':') || s.StartsWith('<');
            if (Ph(x[i]) || Ph(y[i])) continue;
            if (!x[i].Equals(y[i], StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    private static void Analyze(ArchService svc, string lang, string seg, int off, string rel, int[] nl)
    {
        int L(int idx) => LineOf(nl, off + idx);

        // ---- ausgehende HTTP-Aufrufe
        foreach (var rx in CallRx(lang))
            foreach (Match m in rx.Matches(seg)) AddCall(svc, m.Groups[1].Value, m.Groups[2].Value, rel, L(m.Index));
        if (lang == "ts")
            foreach (Match m in FetchRx().Matches(seg)) AddCall(svc, m.Groups[2].Success ? m.Groups[2].Value : "GET", m.Groups[1].Value, rel, L(m.Index));
        foreach (Match m in BaseUrlRx().Matches(seg)) { var h = HostOf(m.Groups[1].Value); if (h.Length > 0 && !LocalHostRx().IsMatch(h)) svc.Systems.Add(h); }

        // ---- bereitgestellte Endpunkte
        var eps = new List<(string Method, string Route, int Index)>();
        if (lang == "cs")
        {
            var classRoute = "";
            var cm = Regex.Match(seg, @"\[Route\(""([^""]*)""\)\][\s\S]{0,300}?class\s+(\w+?)(Controller)?\b");
            if (cm.Success) classRoute = cm.Groups[1].Value.Replace("[controller]", cm.Groups[2].Value.ToLowerInvariant());
            foreach (Match m in Regex.Matches(seg, @"\[Http(Get|Post|Put|Delete|Patch)(?:\(\s*""([^""]*)""[^)]*\))?\]"))
            {
                var sub = m.Groups[2].Value;
                eps.Add((m.Groups[1].Value, sub.StartsWith('/') || sub.StartsWith('~') ? sub.TrimStart('~') : (classRoute.TrimEnd('/') + "/" + sub).TrimEnd('/'), m.Index));
            }
            foreach (Match m in Regex.Matches(seg, @"\.Map(Get|Post|Put|Delete|Patch)\(\s*""([^""]+)""")) eps.Add((m.Groups[1].Value, m.Groups[2].Value, m.Index));
        }
        else if (lang == "ts")
        {
            foreach (Match m in Regex.Matches(seg, @"\b(?:app|router|server|fastify)\.(get|post|put|delete|patch)\(\s*[`'""](/[^`'""]*)[`'""]")) eps.Add((m.Groups[1].Value, m.Groups[2].Value, m.Index));
            var nest = Regex.Match(seg, @"@Controller\(\s*['""]([^'""]*)['""]");
            if (nest.Success)
                foreach (Match m in Regex.Matches(seg, @"@(Get|Post|Put|Delete|Patch)\(\s*(?:['""]([^'""]*)['""])?\s*\)")) eps.Add((m.Groups[1].Value, nest.Groups[1].Value + "/" + m.Groups[2].Value, m.Index));
        }
        else if (lang == "py")
            foreach (Match m in Regex.Matches(seg, @"@\w+\.(get|post|put|delete|patch|route)\(\s*['""]([^'""]+)['""]")) eps.Add((m.Groups[1].Value == "route" ? "GET" : m.Groups[1].Value, m.Groups[2].Value, m.Index));
        else if (lang == "jv")
            foreach (Match m in Regex.Matches(seg, @"@(Get|Post|Put|Delete|Patch)Mapping\(\s*(?:value\s*=\s*)?""([^""]*)""")) eps.Add((m.Groups[1].Value, m.Groups[2].Value, m.Index));
        foreach (var (method, route, idx) in eps)
            svc.Endpoints.Add(new ArchEndpoint { Service = svc, Method = method.ToUpperInvariant(), Path = "/" + NormalizePath(route).Trim('/'), File = rel, Line = L(idx) });

        // ---- gestartete Werkzeuge
        foreach (var rx in ToolRx(lang))
            foreach (Match m in rx.Matches(seg))
            {
                var tool = Regex.Replace(m.Groups[1].Value, @"\.exe$", "", RegexOptions.IgnoreCase).ToLowerInvariant();
                if (tool.Length > 1 && !NoTools.Contains(tool)) svc.Tools.Add(tool);
            }
    }

    private static void AddCall(ArchService svc, string method, string raw, string rel, int line)
    {
        var path = NormalizePath(raw);
        if (path.Length == 0 || Regex.IsMatch(path, @"\s") || path.Length > 200 || Regex.IsMatch(path, @"^\{[^}]*\}$")) return;
        var system = "";
        var m = Regex.Match(path, @"^(https?)://([^/{}]+)(.*)$");
        if (m.Success)
        {
            system = Regex.Replace(m.Groups[2].Value, @"^www\.", "").Split(':')[0];
            path = m.Groups[3].Value;
            if (LocalHostRx().IsMatch(system)) system = "localhost";
        }
        if (path.Length == 0) path = "/";
        if (!path.StartsWith('/')) path = "/" + path;
        svc.Calls.Add(new ArchCall { From = svc, Method = method.ToUpperInvariant(), Path = path, System = system, File = rel, Line = line });
    }

    /// <summary>Interpolationen → {name}, Query abschneiden.</summary>
    public static string NormalizePath(string p)
    {
        p = Regex.Replace(p.Trim(), @"\$?\{([^{}]*(?:\{[^{}]*\}[^{}]*)*)\}", m =>
        {
            var tok = Regex.Matches(m.Groups[1].Value, @"[A-Za-z_]\w*");
            return tok.Count > 0 ? "{" + tok[^1].Value.ToLowerInvariant() + "}" : "{x}";
        });
        return p.Split('?')[0];
    }

    private static string HostOf(string url)
    {
        var m = Regex.Match(url, @"^https?://([^/:""'\s]+)");
        return m.Success ? Regex.Replace(m.Groups[1].Value, @"^www\.", "") : "";
    }

    private static void Walk(string dir, List<string> files, int max)
    {
        var stack = new Stack<string>(); stack.Push(dir);
        while (stack.Count > 0 && files.Count < max)
        {
            var d = stack.Pop();
            try
            {
                foreach (var f in Directory.EnumerateFiles(d)) { files.Add(f); if (files.Count >= max) return; }
                foreach (var s in Directory.EnumerateDirectories(d))
                    if (!Ignore.Contains(Path.GetFileName(s)) && !Path.GetFileName(s).StartsWith('.')) stack.Push(s);
            }
            catch { /* kein Zugriff */ }
        }
    }

    private static bool IsMarker(string f)
    {
        var n = Path.GetFileName(f);
        return Regex.IsMatch(n, @"\.(cs|fs)proj$", RegexOptions.IgnoreCase) || MarkerNames.Contains(n);
    }

    private static string AppName(string marker)
    {
        var n = Path.GetFileName(marker);
        if (Regex.IsMatch(n, @"proj$")) return Path.GetFileNameWithoutExtension(n);
        if (n == "package.json")
            try
            {
                var m = Regex.Match(File.ReadAllText(marker), @"""name""\s*:\s*""([^""]+)""");
                if (m.Success) return m.Groups[1].Value;
            }
            catch { }
        return Path.GetFileName(Path.GetDirectoryName(marker)!);
    }

    private static string AppKind(string marker)
    {
        var n = Path.GetFileName(marker);
        if (Regex.IsMatch(n, @"proj$"))
        {
            string t; try { t = File.ReadAllText(marker); } catch { return ".NET"; }
            var sdk = Regex.Match(t, @"Microsoft\.NET\.Sdk\.(Web|Worker|Razor|BlazorWebAssembly)");
            if (sdk.Success) return ".NET " + sdk.Groups[1].Value;
            if (t.Contains("<UseMaui>true")) return ".NET MAUI";
            if (Regex.IsMatch(t, "xunit|nunit|MSTest", RegexOptions.IgnoreCase)) return ".NET Tests";
            return ".NET";
        }
        return n switch
        {
            "package.json" => "Node/TypeScript", "pyproject.toml" => "Python", "go.mod" => "Go", "Cargo.toml" => "Rust",
            "pom.xml" or "build.gradle" => "Java", "composer.json" => "PHP", _ => "",
        };
    }

    private static string Rel(string repo, string full) => full.Length <= repo.Length ? "" : full[(repo.Length + 1)..].Replace('\\', '/');

    private static string LangOf(string ext) => ext.ToLowerInvariant() switch
    {
        ".cs" => "cs", ".ts" or ".tsx" or ".js" or ".jsx" or ".mjs" or ".vue" or ".svelte" => "ts", ".py" => "py",
        ".java" or ".kt" or ".php" => "jv", ".go" => "go", _ => "",
    };

    private static int[] LineStarts(string s)
    {
        var l = new List<int>();
        for (var i = 0; i < s.Length; i++) if (s[i] == '\n') l.Add(i);
        return [.. l];
    }

    private static int LineOf(int[] nl, int index)
    {
        var i = Array.BinarySearch(nl, index);
        if (i < 0) i = ~i;
        return i + 1;
    }

    private static Regex? ClassRx(string lang) => lang switch
    {
        "cs" => CsClassRx(), "ts" => TsClassRx(), "py" => PyClassRx(), "jv" => JvClassRx(), _ => null,
    };

    private static Regex[] CallRx(string lang) => lang switch
    {
        "cs" => [new(@"(?<![\w])(Get|Post|Put|Delete|Patch)(?:Async|FromJsonAsync|AsJsonAsync|StringAsync|StreamAsync|ByteArrayAsync)(?:<[^<>()]*(?:<[^<>()]*>)?[^<>()]*>)?\(\s*\$?@?""([^""]*)"""), new(@"HttpRequestMessage\(\s*HttpMethod\.(\w+)\s*,\s*\$?@?""([^""]*)""")],
        "ts" => [new(@"\b(?:axios|http|https|api|client|this\.http|this\.client|\$http|ky)\.(get|post|put|delete|patch)\(\s*[`'""]([^`'""]+)[`'""]")],
        "py" => [new(@"\b(?:requests|httpx|session|client|self\.session|self\.client)\.(get|post|put|delete|patch)\(\s*f?['""]([^'""]+)['""]")],
        "go" => [new(@"\bhttp\.(Get|Post|Head)\(\s*""([^""]+)""")],
        "jv" => [new(@"\.(get|post|put|delete|patch)(?:ForObject|ForEntity)?\(\s*""([^""]+)""")],
        _ => [],
    };

    private static Regex[] ToolRx(string lang) => lang switch
    {
        "cs" => [new(@"RunAsync\(\s*""([\w.\-]+)"""), new(@"Process\.Start\(\s*""([\w.\-]+)"""), new(@"FileName\s*=\s*""([\w.\-]+)"""), new(@"ProcessStartInfo\(\s*""([\w.\-]+)""")],
        "ts" => [new(@"(?<![\w.])(?:spawn|spawnSync|execFile|execFileSync|execa)\(\s*['""]([\w.\-]+)['""]"), new(@"(?:child_process|cp|childProcess)\.(?:spawn|spawnSync|execFile|execFileSync|exec|execSync)\(\s*[`'""]([\w.\-]+)[\s`'""]")],
        "py" => [new(@"subprocess\.\w+\(\s*\[\s*['""]([\w.\-]+)['""]"), new(@"subprocess\.\w+\(\s*['""]([\w.\-]+)[\s'""]")],
        "go" => [new(@"exec\.Command\(\s*""([\w.\-]+)""")],
        _ => [],
    };

    [GeneratedRegex(@"\b(?:class|record)\s+(\w+)")] private static partial Regex CsClassRx();
    [GeneratedRegex(@"\bclass\s+(\w+)")] private static partial Regex TsClassRx();
    [GeneratedRegex(@"(?m)^class\s+(\w+)")] private static partial Regex PyClassRx();
    [GeneratedRegex(@"\b(?:class|object)\s+(\w+)")] private static partial Regex JvClassRx();
    [GeneratedRegex(@"(Service|Client|Repository|Store|Controller|Handler|Gateway|Provider|Manager|Api|Adapter|Worker|Job|DbContext)$")] private static partial Regex ServiceSuffixRx();
    [GeneratedRegex(@"(?m)^[ \t]*(//|#(?![\[!])|\*|/\*).*$")] private static partial Regex CommentRx();
    [GeneratedRegex(@"\bfetch\(\s*[`'""]([^`'""]+)[`'""](?:\s*,\s*\{[\s\S]{0,200}?method\s*:\s*['""](\w+)['""])?")] private static partial Regex FetchRx();
    [GeneratedRegex(@"(?:BaseAddress\s*=\s*new\s+Uri\(|baseURL\s*:\s*|base_url\s*=\s*)\$?[`'""](https?://[^/""'`{]+)")] private static partial Regex BaseUrlRx();
    [GeneratedRegex(@"^(appsettings.*\.json|config\.json|settings\.json|application.*\.(ya?ml|properties)|\.env.*)$", RegexOptions.IgnoreCase)] private static partial Regex ConfigRx();
    [GeneratedRegex(@"(?im)[""']?([\w.]*?(?:url|uri|endpoint|baseaddress|host|server))[""']?\s*[:=]\s*[""']?(https?://[^""'\s,}]+)")] private static partial Regex ConfigUrlRx();
    [GeneratedRegex(@"^(localhost|127\.0\.0\.1|0\.0\.0\.0|\*|\+)$")] private static partial Regex LocalHostRx();
}
