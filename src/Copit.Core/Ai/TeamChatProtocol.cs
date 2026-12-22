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
    public const int MaxChain = 3;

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

    /// <summary>Wer antwortet auf deine Nachricht: Erwähnte, bei @alle alle (Leiter zuerst), sonst der Leiter.</summary>
    public static List<TeamMember> Recipients(string text, AgentTeam team)
    {
        var (all, members) = Mentions(text, team);
        if (all) return [.. team.Members.OrderByDescending(m => m == team.Lead)];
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
        sb.Append("""
            Regeln für den Chat:
            - Schreib wie in einem Team-Chat: kurz, direkt, auf Deutsch, ohne Floskeln und ohne Überschriften. Meist reichen 1–5 Sätze.
            - Ideen, Meinungen, Einschätzungen: gern, ehrlich und konkret zum Code des Projekts. Schau bei Bedarf in den Code, bevor du antwortest.
            - Wirst du gebeten, etwas zu fixen oder umzusetzen, und du darfst ändern: mach es direkt und schreib danach kurz, was du geändert hast.
            - Brauchst du einen Kollegen, sprich ihn mit @Name an – sparsam, nur wenn es wirklich hilft.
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
        return t;
    }
}
