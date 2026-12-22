using Copit.Core.Ai;
using Copit.Core.Models;

namespace Copit.Core.Tests;

public class TeamTests
{
    private static AgentTeam Team() => TeamRoles.DefaultTeam(); // Lea (Leiter), Ben (Entwickler), Tom (Tester), Rita (Reviewer)

    [Fact]
    public void DefaultTeamHasLeadAndWorkers()
    {
        var t = Team();
        Assert.Equal("Lea", t.Lead!.Name);
        Assert.True(t.Lead.IsLead);
        Assert.Equal(["Ben", "Tom", "Rita"], t.Workers.Select(w => w.Name));
        Assert.Equal(AgentMode.Ask, t.Members.Single(m => m.Role == "Reviewer").Mode);
        Assert.Equal("BE", new TeamMember { Name = "Ben Eck" }.Initials);
    }

    [Fact]
    public void ParsesOrdersByNameOrRole()
    {
        var t = Team();
        var text = """
            Ich teile das so auf:
            <auftrag an="Ben">
            Baue den Login-Endpunkt in AuthController.cs.
            </auftrag>
            <auftrag an=„Tester“>Schreibe Tests für den Login.</auftrag>
            <AUFTRAG an='rita (Reviewer)'>Review bitte.</AUFTRAG>
            <auftrag an="Karl">Gibt es nicht.</auftrag>
            <auftrag an="Ben">   </auftrag>
            """;
        var (orders, unknown) = TeamProtocol.Parse(text, t);
        Assert.Equal(["Ben", "Tom", "Rita"], orders.Select(o => o.Member.Name));
        Assert.Equal("Baue den Login-Endpunkt in AuthController.cs.", orders[0].Task);
        Assert.Equal(["Karl"], unknown);
        Assert.Equal("Ich teile das so auf:", TeamProtocol.StripOrders(text).Split('\n')[0].Trim());
    }

    [Fact]
    public void LeadCannotDelegateToItself()
    {
        var (orders, unknown) = TeamProtocol.Parse("<auftrag an=\"Lea\">mach selbst</auftrag>", Team());
        Assert.Empty(orders);
        Assert.Equal(["Lea"], unknown);
    }

    [Fact]
    public void PromptsDescribeTeamAndProtocol()
    {
        var t = Team();
        var lead = TeamProtocol.LeadPrompt(t);
        Assert.Contains("Du bist Lea, Teamleiter des Teams „Dev-Team“", lead);
        Assert.Contains("- Ben (Entwickler, Modus ändern)", lead);
        Assert.Contains("- Rita (Reviewer, Modus nur lesen)", lead);
        Assert.Contains("<auftrag an=\"Name\">", lead);
        Assert.Contains("nacheinander", lead);
        t.Parallel = true;
        Assert.Contains("GLEICHZEITIG", TeamProtocol.LeadPrompt(t));

        var member = TeamProtocol.MemberPrompt(t, t.Members[2]);
        Assert.Contains("Du bist Tom, Tester im Team „Dev-Team“", member);
        Assert.Contains("Teamleiter Lea", member);
        Assert.Contains("Stelle keine Rückfragen", member);
    }

    [Fact]
    public void FormatsResultsForLead()
    {
        var t = Team();
        var s = TeamProtocol.FormatResults([new(t.Members[1], "fertig", "Endpunkt gebaut."), new(t.Members[2], "fehlgeschlagen", new string('x', 50))], ["Karl"], maxChars: 10);
        Assert.Contains("<ergebnis von=\"Ben\" rolle=\"Entwickler\" status=\"fertig\">\nEndpunkt g\n…(gekürzt)", s);
        Assert.Contains("status=\"fehlgeschlagen\"", s);
        Assert.Contains("„Karl“", s);
        Assert.EndsWith("fasse für den Nutzer zusammen.", s);
    }
}
