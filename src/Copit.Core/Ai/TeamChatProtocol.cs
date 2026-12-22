using System.Text;
using System.Text.RegularExpressions;
using Copit.Core.Models;

namespace Copit.Core.Ai;

/// <summary>
/// Team-Chat: lockerer Gruppenchat mit dem Team. @Name spricht ein Mitglied direkt an, @alle das ganze Team,
/// ohne Erwähnung antwortet der Leiter. Mitglieder können Kollegen ebenfalls mit @Name einbeziehen (begrenzt).
/// </summary>
public static partial class TeamChatProtocol
{
    /// <summary>Wie viele Antworten Mitglieder sich pro Nachricht von dir gegenseitig auslösen dürfen.</summary>
    public const int MaxChain = 2;

    /// <summary>Längere Antworten werden im Chat gekürzt (Details stehen in der Session des Mitglieds).</summary>
    public const int MaxChars = 500;

    private static readonly string[] AllWords = ["alle", "all", "team", "everyone", "ihr"];

    [GeneratedRegex(@"@([\p{L}\p{N}_\-]+(?:\s[\p{L}\p{N}_\-]+)?)")]
    private static partial Regex MentionRx();

    /// <summary>Wer ist angesprochen? Reihenfolge wie im Text; All = @alle.</summary>
    public static (bool All, List<TeamMember> Members) Mentions(string text, AgentTeam team)
    {
        var found = new List<TeamMember>();
        var all = false;
        foreach (Match m in MentionRx().Matches(text ?? ""))
        {
            var raw = m.Groups[1].Value;
            var first = raw.Split(' ')[0];
            if (AllWords.Contains(first, StringComparer.OrdinalIgnoreCase)) { all = true; continue; }
            // Zweiwortnamen („@Ben Eck“) zuerst, dann das erste Wort, dann die Rolle
            var hit = team.Members.FirstOrDefault(x => x.Name.Equals(raw, StringComparison.OrdinalIgnoreCase))
                ?? team.Members.FirstOrDefault(x => x.Name.Equals(first, StringComparison.OrdinalIgnoreCase))
                ?? team.Members.FirstOrDefault(x => x.Role.Equals(first, StringComparison.OrdinalIgnoreCase));
            if (hit != null && !found.Contains(hit)) found.Add(hit);
        }
        return (all, found);
    }

    /// <summary>
    /// Wer antwortet auf deine Nachricht: nur die Erwähnten. Ohne Erwähnung (oder bei @alle) antwortet der Leiter –
    /// er gibt an die zuständige Person weiter, statt dass alle durcheinander schreiben.
    /// </summary>
    public static List<TeamMember> Recipients(string text, AgentTeam team)
    {
        var (_, members) = Mentions(text, team);
        if (members.Count > 0) return members;
        return team.Lead is { } lead ? [lead] : [];
    }

    public static string RolePrompt(AgentTeam team, TeamMember member)
    {
        var sb = new StringBuilder();
        var lead = member == team.Lead;
        sb.Append($"Du bist {member.Name}, {(lead ? "Teamleiter" : member.Role)} im Team „{team.Name}“. Du bist im Team-Chat mit dem Nutzer und deinen Kollegen:\n");
        foreach (var m in team.Members.Where(m => m != member))
            sb.Append($"- @{m.Name} ({(m == team.Lead ? "Teamleiter" : m.Role)}, {(CanEdit(m) ? "darf Code ändern" : "nur lesen")})\n");
        var editors = team.Members.Where(m => m != member && CanEdit(m)).Select(m => "@" + m.Name).ToList();
        sb.Append(CanEdit(member)
            ? "Du darfst im Code Dateien ändern.\n"
            : $"Du selbst kannst im Chat KEINE Dateien ändern (Modus {TeamProtocol.ModeText(member.Mode)}). " +
              (editors.Count > 0
                ? $"Soll etwas gefixt oder umgesetzt werden, sag nicht, dass es nicht geht – hol einen Kollegen, der ändern darf ({string.Join(", ", editors)}), mit @Name dazu und schreib in einem Satz, was zu tun ist.\n"
                : "Soll etwas geändert werden, beschreib den Fix konkret (Datei, Stelle, Änderung) und sag dem Nutzer, dass er einem Mitglied im Team-Editor den Modus „ändern“ geben kann.\n"));
        if (!string.IsNullOrWhiteSpace(member.Instructions)) sb.Append(member.Instructions.Trim()).Append('\n');
        if (lead)
            sb.Append("Als Leiter verteilst du im Chat: Betrifft eine Frage oder ein Wunsch eher einen Kollegen, antworte NICHT selbst inhaltlich, " +
                      "sondern gib in einem kurzen Satz an die zuständige Person weiter (z. B. „@Ben, das ist deins.“). Selbst antworten nur, wenn es dich betrifft.\n");
        sb.Append("""
            Regeln für den Chat:
            - SEHR KURZ: 1–2 Sätze, höchstens 3. Wie eine Chat-Nachricht unter Kollegen. Keine Listen, keine Überschriften, keine Codeblöcke, keine Floskeln, keine Zusammenfassung der Frage.
            - Technische Details (Dateien, Code, Begründungen) nur, wenn ausdrücklich danach gefragt wird.
            - Nach einem Fix: ein Satz, was du geändert hast – nicht wie.
            - Brauchst du einen Kollegen, hol genau EINE Person mit @Name dazu – nur wenn es wirklich nötig ist.
            - Beginne deine Antwort nicht mit deinem Namen. Keine <auftrag>- oder <rueckfrage>-Blöcke.
            """);
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Nachricht an ein Mitglied: alles, was es seit seiner letzten eigenen Chat-Nachricht nicht gesehen hat
    /// (beim ersten Mal die letzten <paramref name="firstTime"/> Nachrichten).
    /// </summary>
    public static string Prompt(AgentTeam team, TeamMember member, IReadOnlyList<TeamChatMessage> chat, int firstTime = 20, int max = 30)
    {
        var lastOwn = -1;
        for (var i = chat.Count - 1; i >= 0; i--) if (chat[i].MemberId == member.Id) { lastOwn = i; break; }
        var fresh = lastOwn >= 0 ? chat.Skip(lastOwn + 1).ToList() : chat.TakeLast(firstTime).ToList();
        if (fresh.Count > max) fresh = fresh.TakeLast(max).ToList();
        var sb = new StringBuilder($"[Team-Chat „{team.Name}“] {(lastOwn >= 0 ? "Neu seit deiner letzten Nachricht" : "Bisheriger Verlauf")}:\n\n");
        foreach (var m in fresh.Where(m => !m.IsSystem))
            sb.Append(Author(team, m)).Append(": ").Append(m.Text.Trim()).Append("\n\n");
        sb.Append($"Antworte jetzt als {member.Name} im Chat.");
        return sb.ToString();
    }

    /// <summary>Darf das Mitglied Dateien ändern (Modus „ändern“ oder „selbstständig“)?</summary>
    public static bool CanEdit(TeamMember m) => m.Mode is AgentMode.Edit or AgentMode.Auto;

    public static string Author(AgentTeam team, TeamChatMessage m) =>
        m.IsUser ? "Nutzer" : m.IsSystem ? "Copit" : team.Member(m.MemberId)?.Name ?? "Ehemaliges Mitglied";

    /// <summary>Antwort fürs Chatfenster säubern: eigenen Namen am Anfang und Steuerblöcke entfernen.</summary>
    public static string Clean(string text, TeamMember member)
    {
        var t = TeamProtocol.StripOrders(QuestionParser.Extract(text ?? "").CleanText).Trim();
        foreach (var prefix in new[] { $"{member.Name}:", $"**{member.Name}:**", $"**{member.Name}**:" })
            if (t.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) t = t[prefix.Length..].TrimStart();
        return Shorten(t);
    }

    /// <summary>Zu lange Antworten am Satzende kürzen – der Rest steht in der Session des Mitglieds.</summary>
    public static string Shorten(string t, int max = MaxChars)
    {
        if (t.Length <= max) return t;
        var cut = t[..max];
        var end = Math.Max(cut.LastIndexOf(". ", StringComparison.Ordinal), Math.Max(cut.LastIndexOf(".\n", StringComparison.Ordinal), cut.LastIndexOf("\n\n", StringComparison.Ordinal)));
        cut = end > max / 3 ? cut[..(end + 1)] : cut.TrimEnd() + "…";
        return cut.TrimEnd() + " (mehr in meinem Chat)";
    }
}

/// <summary>
/// Copilot CLI schreibt Werkzeug-Protokoll und Antwort als reinen Text (z. B. „✗ Shell Permission denied …“ mit
/// eingerückten Befehlszeilen). Für Chat und Team-Ergebnisse brauchen wir nur die eigentliche Antwort – und welche Befehle abgelehnt wurden.
/// </summary>
public static partial class CopilotOutput
{
    private const string Denied = "Permission denied because no interactive user response";

    [GeneratedRegex(@"^\s*(?:[✓✗✔✘●○•√⏺◐◑◒◓▶►]\s+\S|[/\\]\s+[A-Z][a-z]+\b)")]
    private static partial Regex ToolLineRx();

    public static (string Answer, List<string> DeniedCommands) Parse(string text)
    {
        var lines = (text ?? "").Replace("\r", "").Split('\n');
        var keep = new List<string>();
        var denied = new List<string>();
        var inTool = false;
        string? toolHeader = null;
        var toolDenied = false;
        string? firstDetail = null;

        void CloseTool()
        {
            if (inTool && toolDenied)
            {
                var cmd = (firstDetail ?? toolHeader ?? "").Trim();
                if (cmd.Length > 120) cmd = cmd[..120] + "…";
                if (cmd.Length > 0 && !denied.Contains(cmd)) denied.Add(cmd);
            }
            inTool = false; toolHeader = null; toolDenied = false; firstDetail = null;
        }

        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (ToolLineRx().IsMatch(line))
            {
                CloseTool();
                inTool = true;
                toolHeader = line.Trim();
                toolDenied = line.Contains(Denied, StringComparison.OrdinalIgnoreCase);
                continue;
            }
            var indented = line.Length > 0 && (char.IsWhiteSpace(line[0]) || line[0] is '└' or '│' or '├');
            if (inTool && (indented || line.Length == 0))
            {
                var t = line.Trim().TrimStart('└', '│', '├', '─', ' ');
                if (t.Contains(Denied, StringComparison.OrdinalIgnoreCase)) toolDenied = true;
                else if (t.Length > 0 && firstDetail == null) firstDetail = t;
                continue;
            }
            if (line.Contains(Denied, StringComparison.OrdinalIgnoreCase)) continue;
            CloseTool();
            keep.Add(line);
        }
        CloseTool();
        return (string.Join('\n', keep).Trim(), denied);
    }

    /// <summary>Kurzer Chat-Hinweis, wenn Befehle abgelehnt wurden.</summary>
    public static string DeniedNote(IReadOnlyList<string> commands) =>
        commands.Count == 0 ? "" :
        $"Ich durfte {(commands.Count == 1 ? "diesen Befehl" : "diese Befehle")} nicht ausführen: {string.Join(", ", commands.Take(3).Select(c => $"`{c}`"))}. " +
        "Schalte bei mir im Team-Editor „Terminal-Befehle erlauben“ ein (oder Modus „selbstständig“).";
}
