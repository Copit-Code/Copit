using System.Text;
using System.Text.RegularExpressions;
using Copit.Core.Models;

namespace Copit.Core.Ai;

/// <summary>Ein Auftrag des Teamleiters an ein Mitglied.</summary>
public record TeamOrder(TeamMember Member, string Task);

/// <summary>Ergebnis eines Mitglieds für den Leiter.</summary>
public record TeamResult(TeamMember Member, string Status, string Text);

/// <summary>
/// Wie Leiter und Mitglieder miteinander reden: Der Leiter schreibt &lt;auftrag an="Name"&gt;…&lt;/auftrag&gt;-Blöcke,
/// Copit führt sie mit den Mitgliedern aus und schickt die Antworten als &lt;ergebnis von="Name"&gt;…&lt;/ergebnis&gt; zurück.
/// Funktioniert mit jedem Anbieter (Claude, Copilot), weil nur Text ausgetauscht wird.
/// </summary>
public static partial class TeamProtocol
{
    [GeneratedRegex("""<auftrag\s+an\s*=\s*["“„']?([^"”“'>]+)["”“']?\s*>(.*?)</auftrag>""", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex OrderRx();

    public static string LeadPrompt(AgentTeam team)
    {
        var lead = team.Lead!;
        var sb = new StringBuilder();
        sb.Append($"Du bist {lead.Name}, {Role(lead)} des Teams „{team.Name}“. Der Nutzer spricht mit dir; du verteilst die Arbeit an dein Team.\n");
        if (!string.IsNullOrWhiteSpace(lead.Instructions)) sb.Append(lead.Instructions.Trim()).Append('\n');
        sb.Append("\nDein Team:\n");
        foreach (var m in team.Workers)
            sb.Append($"- {m.Name} ({m.Role}, Modus {ModeText(m.Mode)}){(string.IsNullOrWhiteSpace(m.Instructions) ? "" : ": " + OneLine(m.Instructions))}\n");
        sb.Append("""

            So vergibst du Aufträge – am ENDE deiner Antwort, ein Block pro Auftrag:
            <auftrag an="Name">
            Was genau zu tun ist, mit allem nötigen Kontext (Dateien, Hintergrund, Akzeptanzkriterien).
            </auftrag>
            Regeln:
            - Die Mitglieder sehen weder den Chat noch andere Aufträge – gib jedem den vollständigen Kontext mit.
            - Nach deinen Aufträgen endet deine Antwort. Copit führt sie aus und schickt dir die Antworten als <ergebnis von="Name">…</ergebnis>.
            - Prüfe Ergebnisse kritisch: vergib Nacharbeit, beauftrage Test oder Review, oder fasse für den Nutzer zusammen, wenn alles erledigt ist.
            - Delegiere nur, was sich lohnt. Fragen beantworten, planen und zusammenfassen machst du selbst.
            - Schreibe keine <auftrag>-Blöcke, wenn du nur mit dem Nutzer sprichst oder fertig bist.
            """);
        sb.Append(team.Parallel
            ? "- Aufträge einer Runde laufen GLEICHZEITIG im selben Arbeitsordner: teile die Arbeit so, dass sich die Dateien nicht überschneiden. Was aufeinander aufbaut, gehört in die nächste Runde.\n"
            : "- Aufträge einer Runde laufen nacheinander in der Reihenfolge deiner Blöcke im selben Arbeitsordner.\n");
        return sb.ToString().TrimEnd();
    }

    public static string MemberPrompt(AgentTeam team, TeamMember member)
    {
        var lead = team.Lead;
        var sb = new StringBuilder();
        sb.Append($"Du bist {member.Name}, {member.Role} im Team „{team.Name}“. Deine Aufträge kommen vom Teamleiter {lead?.Name ?? "des Teams"}, nicht direkt vom Nutzer.\n");
        if (!string.IsNullOrWhiteSpace(member.Instructions)) sb.Append(member.Instructions.Trim()).Append('\n');
        sb.Append("Arbeite den Auftrag vollständig ab. Stelle keine Rückfragen – triff sinnvolle Annahmen und nenne sie. " +
                  "Beende deine Antwort mit einer knappen Rückmeldung an den Leiter: was erledigt ist, welche Dateien betroffen sind, " +
                  "was offen oder problematisch ist.");
        return sb.ToString();
    }

    /// <summary>Liest die Aufträge aus der Antwort des Leiters. Mitglieder werden über Name oder Rolle gefunden.</summary>
    public static (List<TeamOrder> Orders, List<string> Unknown) Parse(string text, AgentTeam team)
    {
        var orders = new List<TeamOrder>();
        var unknown = new List<string>();
        foreach (Match m in OrderRx().Matches(text ?? ""))
        {
            var who = m.Groups[1].Value.Trim();
            var task = m.Groups[2].Value.Trim();
            if (task.Length == 0) continue;
            var member = Resolve(who, team);
            if (member == null) unknown.Add(who);
            else orders.Add(new TeamOrder(member, task));
        }
        return (orders, unknown);
    }

    public static TeamMember? Resolve(string who, AgentTeam team)
    {
        var workers = team.Workers.ToList();
        return workers.FirstOrDefault(x => x.Name.Equals(who, StringComparison.OrdinalIgnoreCase))
            ?? workers.FirstOrDefault(x => x.Role.Equals(who, StringComparison.OrdinalIgnoreCase))
            ?? workers.FirstOrDefault(x => who.Contains(x.Name, StringComparison.OrdinalIgnoreCase) && x.Name.Length > 1)
            ?? workers.FirstOrDefault(x => who.Contains(x.Role, StringComparison.OrdinalIgnoreCase) && x.Role.Length > 1);
    }

    /// <summary>Entfernt die Auftragsblöcke (für Zusammenfassungen).</summary>
    public static string StripOrders(string text) => OrderRx().Replace(text ?? "", "").Trim();

    public static string FormatResults(IReadOnlyList<TeamResult> results, IReadOnlyList<string>? unknown = null, int maxChars = 6000)
    {
        var sb = new StringBuilder();
        foreach (var r in results)
        {
            var t = r.Text.Trim();
            if (t.Length > maxChars) t = t[..maxChars] + "\n…(gekürzt)";
            sb.Append($"<ergebnis von=\"{r.Member.Name}\" rolle=\"{r.Member.Role}\" status=\"{r.Status}\">\n{(t.Length == 0 ? "(keine Antwort)" : t)}\n</ergebnis>\n\n");
        }
        if (unknown is { Count: > 0 })
            sb.Append($"Hinweis: Im Team gibt es niemanden namens {string.Join(", ", unknown.Select(u => $"„{u}“"))} – diese Aufträge wurden nicht ausgeführt.\n\n");
        sb.Append("Prüfe die Ergebnisse. Vergib bei Bedarf weitere Aufträge, sonst fasse für den Nutzer zusammen.");
        return sb.ToString();
    }

    /// <summary>Werkzeuge, die Copit für Team-Sessions verwaltet (werden bei jeder Nachricht neu gesetzt).</summary>
    public static readonly string[] ManagedTools =
        ["Bash", "Bash(git status:*)", "Bash(git diff:*)", "Bash(git log:*)", "Bash(git show:*)", "Bash(git branch:*)"];

    /// <summary>Freigaben für ein Mitglied: lesende git-Befehle immer, alle Terminal-Befehle bei „Terminal erlauben“ im Modus ändern/selbstständig.</summary>
    public static List<string> AllowedTools(TeamMember m)
    {
        if (m.AllowShell && m.Mode is AgentMode.Edit or AgentMode.Auto) return ["Bash"];
        return [.. ManagedTools.Skip(1)];
    }

    public static string ModeText(AgentMode m) => m switch
    {
        AgentMode.Ask => "nur lesen",
        AgentMode.Plan => "planen",
        AgentMode.Edit => "ändern",
        _ => "selbstständig",
    };

    private static string Role(TeamMember m) => string.IsNullOrWhiteSpace(m.Role) ? "Leiter" : m.Role;
    private static string OneLine(string s) { s = s.Replace('\n', ' ').Trim(); return s.Length > 220 ? s[..220] + "…" : s; }
}
