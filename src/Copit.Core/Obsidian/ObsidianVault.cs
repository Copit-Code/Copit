using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Copit.Core.Obsidian;

/// <summary>
/// Obsidian-Vault: Notizpfade, Wikilinks, Notizen mit Frontmatter und generierten Blöcken.
/// Format kompatibel mit der früheren Extension „copit-obsidian“: Copit ersetzt nur Blöcke zwischen
/// <c>%% copit:&lt;key&gt;:start … %%</c> und <c>%% copit:&lt;key&gt;:end %%</c> sowie eigene Frontmatter-Keys –
/// alles andere (Text unter „## Notizen“, eigene Properties) bleibt erhalten.
/// </summary>
public sealed partial class ObsidianVault
{
    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly string[] UnionKeys = ["tags", "aliases", "projects"];

    /// <summary>Absoluter Pfad des Vaults.</summary>
    public string Path { get; }
    /// <summary>Unterordner im Vault, z. B. „Copit“.</summary>
    public string Root { get; }
    /// <summary>In diesem Lauf geschriebene/geprüfte Notizen (Note-IDs).</summary>
    public HashSet<string> Touched { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int Created { get; private set; }
    public int Updated { get; private set; }

    public ObsidianVault(string path, string? root = null)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("Kein Obsidian-Vault festgelegt.");
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException($"Vault-Ordner existiert nicht: {path}");
        Path = System.IO.Path.GetFullPath(path).TrimEnd('\\', '/');
        Root = string.IsNullOrWhiteSpace(root) ? "Copit" : root.Trim().Trim('\\', '/');
    }

    // ------------------------------------------------------------------ Vault finden

    /// <summary>Zuletzt geöffnete Vaults der Obsidian-App (obsidian.json), geöffnete zuerst.</summary>
    public static List<string> KnownVaults()
    {
        var files = new List<string>
        {
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "obsidian", "obsidian.json"),
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "obsidian", "obsidian.json"),
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "obsidian", "obsidian.json"),
        };
        var list = new List<(string Path, bool Open, long Ts)>();
        foreach (var f in files.Distinct().Where(System.IO.File.Exists))
        {
            try
            {
                using var doc = JsonDocument.Parse(System.IO.File.ReadAllText(f));
                if (!doc.RootElement.TryGetProperty("vaults", out var vaults) || vaults.ValueKind != JsonValueKind.Object) continue;
                foreach (var v in vaults.EnumerateObject())
                {
                    var p = v.Value.TryGetProperty("path", out var pp) ? pp.GetString() : null;
                    if (string.IsNullOrWhiteSpace(p) || !Directory.Exists(p)) continue;
                    var open = v.Value.TryGetProperty("open", out var o) && o.ValueKind == JsonValueKind.True;
                    var ts = v.Value.TryGetProperty("ts", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetInt64() : 0;
                    list.Add((p!, open, ts));
                }
            }
            catch { /* unlesbar */ }
        }
        return [.. list.OrderByDescending(x => x.Open).ThenByDescending(x => x.Ts).Select(x => x.Path).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Ist der Ordner ein Obsidian-Vault (hat .obsidian)?</summary>
    public static bool IsVault(string path) => Directory.Exists(System.IO.Path.Combine(path, ".obsidian"));

    // ------------------------------------------------------------------ Namen & Links

    /// <summary>Für Dateinamen und Wikilinks unkritischer Name.</summary>
    public static string SafeName(string? text, int max = 90)
    {
        var s = Regex.Replace(text ?? "", @"[\\/:*?""<>|#^\[\]]", "-");
        s = Regex.Replace(s, @"\s+", " ");
        s = Regex.Replace(s, "-{2,}", "-").Trim(' ', '.', '-');
        if (s.Length > max) s = s[..max].Trim(' ', '.', '-');
        return s.Length == 0 ? "Unbenannt" : s;
    }

    /// <summary>Stabile Kurz-ID (gleich über Läufe hinweg).</summary>
    public static string StableId(string text) =>
        Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(text)))[..16].ToLowerInvariant();

    public static string Join(params string?[] parts) =>
        string.Join("/", parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim('/', '\\')));

    /// <summary>Wikilink mit vollem Pfad (eindeutig) und Anzeigetext.</summary>
    public static string Link(string noteId, string? alias = null)
    {
        alias = string.IsNullOrWhiteSpace(alias) ? noteId.Split('/')[^1] : alias;
        alias = Regex.Replace(alias.Replace("|", "/").Replace("[", "(").Replace("]", ")"), @"\s+", " ").Trim();
        return $"[[{noteId}|{alias}]]";
    }

    /// <summary>Wikilinks in Tabellenzellen: „|“ muss maskiert werden.</summary>
    public static string Cell(string text) => Regex.Replace(text.Replace("\r", " ").Replace("\n", " "), @"\[\[[^\]]*\]\]|\|", m => m.Value == "|" ? "\\|" : m.Value.Replace("|", "\\|"));

    public string ProjectId(string project) => Join(Root, "Projekte", SafeName(project));
    public string ProblemsId(string project) => Join(Root, "Projekte", SafeName(project) + " – Probleme");
    public string TicketId(string key) => Join(Root, "Tickets", SafeName(key.ToUpperInvariant()));
    public string SystemId(string system) => Join(Root, "Systeme", SafeName(system));
    public string ToolId(string tool) => Join(Root, "Werkzeuge", SafeName(tool));
    public string ArchFolder(string project) => Join(Root, "Architektur", SafeName(project));
    public string ArchId(string project) => Join(ArchFolder(project), SafeName(project) + " – Architektur");
    public string AppId(string project, string app) => Join(ArchFolder(project), "Applikationen", SafeName(app));
    public string ServiceId(string project, string app, string service) => Join(ArchFolder(project), "Services", SafeName(app + "." + service));
    public string AgentId(string project, DateTime created, string title, string id) =>
        Join(Root, "Agents", SafeName(project), $"{created:yyyy-MM-dd} {SafeName(title, 60)} ({id[..Math.Min(6, id.Length)]})");

    public string File(string noteId) => System.IO.Path.Combine(Path, noteId.Replace('/', System.IO.Path.DirectorySeparatorChar) + ".md");
    public bool Exists(string noteId) => System.IO.File.Exists(File(noteId));

    // ------------------------------------------------------------------ Notizen schreiben

    /// <summary>Schreibt/aktualisiert eine Notiz. Neue Notizen bekommen Überschrift, Intro, Blöcke und „## Notizen“.</summary>
    /// <returns>true = Datei geändert.</returns>
    public bool Write(string noteId, IReadOnlyList<(string Key, object? Value)> front, IReadOnlyList<(string Key, string Content)> blocks, string? title = null, string? intro = null)
    {
        Touched.Add(noteId);
        var file = File(noteId);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        string body; List<(string Key, List<string> Lines)> entries; var exists = System.IO.File.Exists(file);
        string old = "";
        if (exists)
        {
            old = System.IO.File.ReadAllText(file).Replace("\r\n", "\n");
            (entries, body) = SplitNote(old);
        }
        else
        {
            var sb = new StringBuilder($"# {title ?? noteId.Split('/')[^1]}\n\n");
            if (!string.IsNullOrWhiteSpace(intro)) sb.Append(intro.Trim()).Append("\n\n");
            sb.Append("## Notizen\n\n");
            body = sb.ToString();
            entries = [];
        }
        foreach (var (k, c) in blocks) body = SetBlock(body, k, c);
        var text = "---\n" + MergeFrontmatter(entries, front) + "\n---\n" + body.TrimStart('\r', '\n');
        if (exists && old == text) return false;
        System.IO.File.WriteAllText(file, text, Utf8);
        if (exists) Updated++; else Created++;
        return true;
    }

    /// <summary>Setzt einzelne Frontmatter-Keys einer bestehenden Notiz (z. B. veraltet: true).</summary>
    public void SetFront(string noteId, IReadOnlyList<(string Key, object? Value)> front)
    {
        var file = File(noteId);
        if (!System.IO.File.Exists(file)) return;
        var old = System.IO.File.ReadAllText(file).Replace("\r\n", "\n");
        var (entries, body) = SplitNote(old);
        var keep = entries.Where(e => front.All(f => f.Key != e.Key)).ToList();
        var merged = new List<(string, object?)>(front);
        var text = "---\n" + string.Join("\n", merged.Select(f => YamlEntry(f.Item1, MergeUnion(entries, f.Item1, f.Item2)))
            .Concat(keep.SelectMany(e => e.Lines))) + "\n---\n" + body.TrimStart('\r', '\n');
        if (text != old) { System.IO.File.WriteAllText(file, text, Utf8); Updated++; }
    }

    public static (List<(string Key, List<string> Lines)> Entries, string Body) SplitNote(string text)
    {
        var entries = new List<(string, List<string>)>();
        var m = FrontRx().Match(text);
        if (!m.Success) return (entries, text);
        List<string>? current = null;
        foreach (var line in m.Groups[1].Value.Split('\n'))
        {
            var km = KeyRx().Match(line);
            if (km.Success) { current = [line]; entries.Add((km.Groups[1].Value.Trim(), current)); }
            else current?.Add(line);
        }
        return (entries, text[m.Length..]);
    }

    private static object? MergeUnion(List<(string Key, List<string> Lines)> entries, string key, object? value, bool revived = false)
    {
        if (!UnionKeys.Contains(key) || value is not IEnumerable<string> list) return value;
        var old = entries.FirstOrDefault(e => e.Key == key).Lines;
        var merged = old == null ? list.ToList() : list.Concat(YamlList(old)).Distinct().ToList();
        if (revived && key == "tags") merged.Remove("copit/veraltet");   // wieder gefunden → nicht mehr veraltet
        return merged;
    }

    private static string MergeFrontmatter(List<(string Key, List<string> Lines)> entries, IReadOnlyList<(string Key, object? Value)> front)
    {
        var revived = front.Any(f => f.Key == "veraltet" && f.Value is false);
        var lines = front.Select(f => YamlEntry(f.Key, MergeUnion(entries, f.Key, f.Value, revived))).ToList();
        foreach (var (k, l) in entries) if (front.All(f => f.Key != k)) lines.AddRange(l);
        return string.Join("\n", lines);
    }

    public static List<string> YamlList(List<string> lines)
    {
        var vals = new List<string>();
        var first = Regex.Replace(lines[0], @"^[^:]*:\s*", "");
        var inline = Regex.Match(first, @"^\[(.*)\]$");
        if (inline.Success) vals.AddRange(inline.Groups[1].Value.Split(','));
        else if (first.Trim().Length > 0) vals.Add(first);
        foreach (var l in lines.Skip(1)) { var m = Regex.Match(l, @"^\s*-\s*(.*)$"); if (m.Success) vals.Add(m.Groups[1].Value); }
        return [.. vals.Select(v => v.Trim().Trim('"', '\'').Replace("\\\"", "\"")).Where(v => v.Length > 0)];
    }

    private static string YamlScalar(object? v) => v switch
    {
        null => "\"\"",
        bool b => b ? "true" : "false",
        int or long or double or decimal => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)!,
        _ => "\"" + v.ToString()!.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", " ").Replace("\n", " ") + "\"",
    };

    private static string YamlEntry(string key, object? value)
    {
        if (value is IEnumerable<string> list)
        {
            var items = list.Where(x => !string.IsNullOrEmpty(x)).ToList();
            return items.Count == 0 ? $"{key}: []" : $"{key}:\n" + string.Join("\n", items.Select(i => "  - " + YamlScalar(i)));
        }
        return $"{key}: {YamlScalar(value)}";
    }

    public static string SetBlock(string body, string key, string content)
    {
        var block = $"%% copit:{key}:start – von Copit erzeugt, wird bei jedem Lauf ersetzt %%\n{content.TrimEnd()}\n%% copit:{key}:end %%";
        var rx = new Regex("%% copit:" + Regex.Escape(key) + @":start[^\n]*%%[\s\S]*?%% copit:" + Regex.Escape(key) + ":end %%");
        if (rx.IsMatch(body)) return rx.Replace(body, _ => block, 1);
        var notes = Regex.Match(body, @"(?m)^## Notizen\s*$");
        return notes.Success ? body[..notes.Index] + block + "\n\n" + body[notes.Index..] : body.TrimEnd() + "\n\n" + block + "\n";
    }

    public static string GetBlock(string body, string key)
    {
        var m = Regex.Match(body, "%% copit:" + Regex.Escape(key) + @":start[^\n]*%%\n([\s\S]*?)\n%% copit:" + Regex.Escape(key) + ":end %%");
        return m.Success ? m.Groups[1].Value : "";
    }

    // ------------------------------------------------------------------ Linkprüfung

    /// <summary>Prüft alle Wikilinks in Notizen unter <paramref name="folder"/>: Ziel muss als Notiz existieren.</summary>
    /// <returns>Defekte Links als (Notiz, Linkziel).</returns>
    public List<(string Note, string Target)> CheckLinks(string? folder = null)
    {
        var dir = System.IO.Path.Combine(Path, (folder ?? Root).Replace('/', System.IO.Path.DirectorySeparatorChar));
        var broken = new List<(string, string)>();
        if (!Directory.Exists(dir)) return broken;
        // Obsidian löst auch reine Dateinamen auf → Index aller Notizen im Vault
        var all = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in Directory.EnumerateFiles(Path, "*.*", SearchOption.AllDirectories))
        {
            if (f.Contains(System.IO.Path.DirectorySeparatorChar + ".obsidian" + System.IO.Path.DirectorySeparatorChar)) continue;
            var rel = f[(Path.Length + 1)..].Replace('\\', '/');
            all.Add(rel);
            if (rel.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) { all.Add(rel[..^3]); names.Add(System.IO.Path.GetFileNameWithoutExtension(f)); }
            else names.Add(System.IO.Path.GetFileName(f));
        }
        foreach (var f in Directory.EnumerateFiles(dir, "*.md", SearchOption.AllDirectories))
        {
            var rel = f[(Path.Length + 1)..].Replace('\\', '/')[..^3];
            var text = System.IO.File.ReadAllText(f);
            text = Regex.Replace(text, "```[\\s\\S]*?```", "");   // Codeblöcke (Mermaid) ignorieren
            foreach (Match m in WikiRx().Matches(text))
            {
                var target = m.Groups[1].Value.Split('#')[0].Replace("\\", "").Trim();
                if (target.Length == 0) continue;
                if (all.Contains(target) || names.Contains(target) || all.Contains(target + ".md")) continue;
                broken.Add((rel, target));
            }
        }
        return broken;
    }

    [GeneratedRegex(@"^﻿?---\n([\s\S]*?)\n---[ \t]*(\n|$)")]
    private static partial Regex FrontRx();
    [GeneratedRegex(@"^([^\s#\-][^:]*):(.*)$")]
    private static partial Regex KeyRx();
    [GeneratedRegex(@"!?\[\[([^\]|]+)(?:\\?\|[^\]]*)?\]\]")]
    private static partial Regex WikiRx();
}
