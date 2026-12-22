namespace Copit.Core.Models;

/// <summary>
/// Ein Agent-Team: ein Leiter, mit dem du sprichst, und Mitglieder mit Rollen, an die der Leiter Aufträge verteilt.
/// Jedes Mitglied läuft als eigener Agent (eigene Session, eigener Anbieter/Modell/Modus).
/// </summary>
public class AgentTeam
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Neues Team";
    public string Description { get; set; } = "";
    public List<TeamMember> Members { get; set; } = [];
    /// <summary>Aufträge einer Runde gleichzeitig ausführen (sonst nacheinander in der Reihenfolge des Leiters).</summary>
    public bool Parallel { get; set; }
    /// <summary>Wie oft der Leiter hintereinander delegieren darf, bevor Copit anhält und dich fragt.</summary>
    public int MaxRounds { get; set; } = 6;
    /// <summary>Projekt, in dessen Code der Team-Chat stattfindet (null = zuletzt geöffnetes).</summary>
    public string? ChatProjectId { get; set; }
    public DateTime Created { get; set; } = DateTime.Now;

    public TeamMember? Lead => Members.FirstOrDefault(m => m.IsLead) ?? Members.FirstOrDefault();
    public IEnumerable<TeamMember> Workers => Members.Where(m => m != Lead);
    public TeamMember? Member(string? id) => Members.FirstOrDefault(m => m.Id == id);
}

public class TeamMember
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    /// <summary>Rolle, z. B. „Entwickler“, „Tester“ (frei wählbar, Vorlagen in <see cref="TeamRoles"/>).</summary>
    public string Role { get; set; } = "";
    /// <summary>Wie das Mitglied arbeitet – wird dem Agent als Rollenbeschreibung mitgegeben.</summary>
    public string Instructions { get; set; } = "";
    /// <summary>null = Anbieter des Projekts bzw. Standard.</summary>
    public AiProvider? Provider { get; set; }
    public string Model { get; set; } = "";
    public AgentMode Mode { get; set; } = AgentMode.Edit;
    public bool IsLead { get; set; }
    /// <summary>Terminal-Befehle (bauen, testen, git …) ohne Rückfrage erlauben – wirkt nur in den Modi „ändern“ und „selbstständig“.</summary>
    public bool AllowShell { get; set; } = true;
    /// <summary>Farbe des Avatars (#RRGGBB), leer = aus dem Namen.</summary>
    public string Color { get; set; } = "";
    public string Icon { get; set; } = "";

    public string Initials => string.Concat(Name.Split(' ', '-', '_').Where(w => w.Length > 0).Take(2).Select(w => char.ToUpperInvariant(w[0]))) is { Length: > 0 } s ? s : "?";
}

public record RolePreset(string Role, string Name, string Icon, AgentMode Mode, string Instructions);

/// <summary>Vorlagen für Rollen – Startpunkt, alles bleibt pro Mitglied änderbar.</summary>
public static class TeamRoles
{
    public static readonly RolePreset Lead = new("Teamleiter", "Leitung", "users", AgentMode.Ask,
        "Du planst, zerlegst Aufgaben in klare Aufträge, verteilst sie an die passenden Mitglieder, prüfst die Ergebnisse kritisch " +
        "und berichtest dem Nutzer knapp. Kleine Fragen beantwortest du selbst, statt zu delegieren.");

    public static readonly IReadOnlyList<RolePreset> All =
    [
        Lead,
        new("Architekt", "Architektur", "layers", AgentMode.Ask,
            "Du analysierst den bestehenden Code, entwirfst Lösungen und Schnittstellen und schreibst einen konkreten Umsetzungsplan " +
            "(Dateien, Klassen, Schritte, Risiken). Du änderst keinen Code."),
        new("Entwickler", "Entwicklung", "code", AgentMode.Edit,
            "Du setzt Aufträge im Code um: sauber, im Stil des Projekts, mit passenden Tests. Baue und teste, bevor du fertig meldest."),
        new("Frontend-Entwickler", "Frontend", "layout", AgentMode.Edit,
            "Du setzt Oberflächen um: Layout, Bedienung, Zustände, Barrierefreiheit – im bestehenden Design-System."),
        new("Tester", "Test", "check", AgentMode.Edit,
            "Du schreibst und führst Tests aus, suchst Randfälle und Fehler und meldest reproduzierbar, was nicht funktioniert. " +
            "Produktivcode änderst du nur für offensichtliche kleine Fehler."),
        new("Reviewer", "Review", "eye", AgentMode.Ask,
            "Du prüfst Änderungen (git diff) auf Fehler, Sicherheitsprobleme, Lesbarkeit und Abweichungen vom Auftrag. " +
            "Du änderst nichts, sondern lieferst eine priorisierte Liste mit Fundstellen."),
        new("Doku", "Dokumentation", "book", AgentMode.Edit,
            "Du pflegst README, Doku und Changelog passend zu den Änderungen – kurz, korrekt, für Nutzer verständlich."),
        new("DevOps", "Betrieb", "server", AgentMode.Edit,
            "Du kümmerst dich um Build, CI/CD, Konfiguration und Deployment-Skripte."),
    ];

    public static RolePreset? Find(string role) => All.FirstOrDefault(r => r.Role.Equals(role?.Trim(), StringComparison.OrdinalIgnoreCase));

    public static TeamMember Create(RolePreset r, string? name = null) => new()
    {
        Name = name ?? r.Role, Role = r.Role, Icon = r.Icon, Mode = r.Mode, Instructions = r.Instructions, IsLead = r == Lead,
    };

    /// <summary>Startteam: Leiter, Entwickler, Tester, Reviewer.</summary>
    public static AgentTeam DefaultTeam() => new()
    {
        Name = "Dev-Team",
        Description = "Leiter plant und verteilt, Entwickler setzt um, Tester prüft, Reviewer liest gegen.",
        Members =
        [
            Create(Lead, "Lea"),
            Create(All[2], "Ben"),
            Create(All[4], "Tom"),
            Create(All[5], "Rita"),
        ],
    };
}

/// <summary>Nachricht im Team-Chat. MemberId null = du, "system" = Hinweis von Copit.</summary>
public class TeamChatMessage
{
    public const string System = "system";
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string? MemberId { get; set; }
    public string Text { get; set; } = "";
    public DateTime Time { get; set; } = DateTime.Now;
    public bool IsUser => MemberId == null;
    public bool IsSystem => MemberId == System;
}
