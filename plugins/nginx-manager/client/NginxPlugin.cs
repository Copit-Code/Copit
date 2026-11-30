using System.Text;
using Copit.Plugins;

namespace Copit.Plugin.NginxManager;

/// <summary>Ein Knoten der nginx-Konfiguration: Direktive (<c>listen 80;</c>), Block (<c>server { … }</c>) oder Kommentar.</summary>
public sealed class NginxNode
{
    /// <summary>Name der Direktive bzw. des Blocks; "#" für Kommentare.</summary>
    public string Name { get; set; } = "";
    public List<string> Args { get; set; } = [];
    /// <summary>Kinder (nur bei Blöcken, sonst null).</summary>
    public List<NginxNode>? Children { get; set; }
    /// <summary>Kommentartext (ohne #) bei Name "#".</summary>
    public string? Comment { get; set; }
}

/// <summary>
/// Parser und Formatter für nginx-Konfigurationen. Kommentare bleiben erhalten, Anführungszeichen werden respektiert,
/// Lua-/Map-Blöcke werden als normale Blöcke behandelt.
/// </summary>
public static class NginxConfig
{
    public static List<NginxNode> Parse(string text)
    {
        var pos = 0;
        var root = ParseBlock(text, ref pos, topLevel: true);
        return root;
    }

    private static List<NginxNode> ParseBlock(string s, ref int i, bool topLevel)
    {
        var nodes = new List<NginxNode>();
        var words = new List<string>();
        while (i < s.Length)
        {
            var c = s[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '#')
            {
                var end = s.IndexOf('\n', i);
                if (end < 0) end = s.Length;
                var comment = s[(i + 1)..end].TrimEnd('\r');
                if (words.Count == 0) nodes.Add(new NginxNode { Name = "#", Comment = comment.StartsWith(' ') ? comment[1..] : comment });
                i = end;
                continue;
            }
            if (c == ';')
            {
                if (words.Count > 0) nodes.Add(new NginxNode { Name = words[0], Args = [.. words.Skip(1)] });
                words.Clear(); i++;
                continue;
            }
            if (c == '{')
            {
                i++;
                var children = ParseBlock(s, ref i, topLevel: false);
                nodes.Add(new NginxNode { Name = words.Count > 0 ? words[0] : "", Args = [.. words.Skip(1)], Children = children });
                words.Clear();
                continue;
            }
            if (c == '}')
            {
                if (topLevel) throw new FormatException($"Unerwartetes „}}“ in Zeile {Line(s, i)}.");
                i++;
                if (words.Count > 0) throw new FormatException($"Fehlendes „;“ vor Zeile {Line(s, i)}.");
                return nodes;
            }
            words.Add(ReadWord(s, ref i));
        }
        if (!topLevel) throw new FormatException("Fehlendes „}“ am Dateiende.");
        if (words.Count > 0) throw new FormatException("Fehlendes „;“ am Dateiende.");
        return nodes;
    }

    private static string ReadWord(string s, ref int i)
    {
        var sb = new StringBuilder();
        if (s[i] is '"' or '\'')
        {
            var q = s[i];
            sb.Append(q); i++;
            while (i < s.Length && s[i] != q) { if (s[i] == '\\' && i + 1 < s.Length) sb.Append(s[i++]); sb.Append(s[i++]); }
            if (i >= s.Length) throw new FormatException($"Nicht geschlossenes Anführungszeichen in Zeile {Line(s, i - 1)}.");
            sb.Append(q); i++;
            return sb.ToString();
        }
        var depth = 0;   // ${var} und Regex-Gruppen mit { } nicht als Block werten
        while (i < s.Length)
        {
            var c = s[i];
            if (c == '$' && i + 1 < s.Length && s[i + 1] == '{') { depth++; sb.Append("${"); i += 2; continue; }
            if (c == '}' && depth > 0) { depth--; sb.Append(c); i++; continue; }
            if (depth == 0 && (char.IsWhiteSpace(c) || c is ';' or '{' or '}' or '#')) break;
            sb.Append(c); i++;
        }
        return sb.ToString();
    }

    private static int Line(string s, int i) => s[..Math.Min(i, s.Length)].Count(c => c == '\n') + 1;

    public static string Format(IEnumerable<NginxNode> nodes, string indent = "    ")
    {
        var sb = new StringBuilder();
        Write(sb, nodes.ToList(), 0, indent);
        return sb.ToString();
    }

    private static void Write(StringBuilder sb, List<NginxNode> nodes, int level, string indent)
    {
        var pad = string.Concat(Enumerable.Repeat(indent, level));
        for (var n = 0; n < nodes.Count; n++)
        {
            var node = nodes[n];
            if (node.Name == "#") { sb.Append(pad).Append('#').Append(string.IsNullOrEmpty(node.Comment) ? "" : " " + node.Comment).Append('\n'); continue; }
            var head = node.Args.Count > 0 ? node.Name + " " + string.Join(" ", node.Args) : node.Name;
            if (node.Children == null) { sb.Append(pad).Append(head).Append(";\n"); continue; }
            // Leerzeile vor Blöcken auf oberster Ebene / zwischen Server-Blöcken
            if (n > 0 && level <= 1 && nodes[n - 1].Name != "#" && sb.Length > 0) sb.Append('\n');
            sb.Append(pad).Append(head).Append(" {\n");
            Write(sb, node.Children, level + 1, indent);
            sb.Append(pad).Append("}\n");
        }
    }

    /// <summary>Kurzübersicht der server-Blöcke: Ports, Namen, root, Locations mit Ziel.</summary>
    public static List<object> Summary(List<NginxNode> nodes)
    {
        var servers = new List<NginxNode>();
        void Find(List<NginxNode> list) { foreach (var n in list) { if (n.Name == "server" && n.Children != null) servers.Add(n); else if (n.Children != null) Find(n.Children); } }
        Find(nodes);
        string Arg(NginxNode s, string name) => string.Join(" ", s.Children!.Where(c => c.Name == name).SelectMany(c => c.Args));
        return [.. servers.Select(s => (object)new
        {
            listen = s.Children!.Where(c => c.Name == "listen").Select(c => string.Join(" ", c.Args)).ToList(),
            serverName = Arg(s, "server_name"), root = Arg(s, "root"),
            ssl = s.Children!.Any(c => c.Name == "ssl_certificate"),
            locations = s.Children!.Where(c => c.Name == "location" && c.Children != null).Select(l => new
            {
                path = string.Join(" ", l.Args),
                target = l.Children!.FirstOrDefault(c => c.Name is "proxy_pass" or "root" or "alias" or "return" or "try_files") is { } t ? $"{t.Name} {string.Join(" ", t.Args)}" : "",
            }).ToList(),
        })];
    }
}

/// <summary>Logik des nginx-Plugins: Parsen/Formatieren für den grafischen Editor und Vorlagen für neue Sites.</summary>
public sealed class NginxPlugin : CopitPlugin
{
    [PluginMethod("parse")]
    public object Parse(string content)
    {
        var nodes = NginxConfig.Parse(content);
        return new { nodes, servers = NginxConfig.Summary(nodes) };
    }

    [PluginMethod("format")]
    public string Format(List<NginxNode> nodes) => NginxConfig.Format(nodes);

    [PluginMethod("reformat")]
    public string Reformat(string content) => NginxConfig.Format(NginxConfig.Parse(content));

    /// <summary>Vorlage für eine neue Site. kind: proxy | static | redirect.</summary>
    [PluginMethod("template")]
    public string Template(string kind, string serverName, string? target = null, int port = 80, bool ssl = false)
    {
        var name = string.IsNullOrWhiteSpace(serverName) ? "example.com" : serverName.Trim();
        var listen = ssl ? $"listen 443 ssl;\n    listen [::]:443 ssl;\n    ssl_certificate /etc/ssl/certs/{name}.crt;\n    ssl_certificate_key /etc/ssl/private/{name}.key;" : $"listen {port};\n    listen [::]:{port};";
        var redirectHttp = ssl ? $"server {{\n    listen 80;\n    listen [::]:80;\n    server_name {name};\n    return 301 https://$host$request_uri;\n}}\n\n" : "";
        return kind switch
        {
            "proxy" => redirectHttp + $$"""
                server {
                    {{listen}}
                    server_name {{name}};

                    location / {
                        proxy_pass {{(string.IsNullOrWhiteSpace(target) ? "http://127.0.0.1:5000" : target.Trim())}};
                        proxy_http_version 1.1;
                        proxy_set_header Host $host;
                        proxy_set_header X-Real-IP $remote_addr;
                        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
                        proxy_set_header X-Forwarded-Proto $scheme;
                        proxy_set_header Upgrade $http_upgrade;
                        proxy_set_header Connection "upgrade";
                    }
                }
                """ + "\n",
            "static" => redirectHttp + $$"""
                server {
                    {{listen}}
                    server_name {{name}};
                    root {{(string.IsNullOrWhiteSpace(target) ? $"/var/www/{name}" : target.Trim())}};
                    index index.html;

                    location / {
                        try_files $uri $uri/ /index.html;
                    }
                }
                """ + "\n",
            "redirect" => $$"""
                server {
                    listen {{port}};
                    server_name {{name}};
                    return 301 {{(string.IsNullOrWhiteSpace(target) ? "https://example.org" : target.Trim())}}$request_uri;
                }
                """ + "\n",
            _ => throw new ArgumentException("Vorlage: proxy, static oder redirect."),
        };
    }
}
