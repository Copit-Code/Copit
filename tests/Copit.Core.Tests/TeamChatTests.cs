using Copit.Core.Ai;
using Copit.Core.Models;

namespace Copit.Core.Tests;

public class TeamChatTests
{
    private static AgentTeam Team() => TeamRoles.DefaultTeam(); // Lea (Leiter), Ben, Tom, Rita

    [Fact]
    public void WhoAnswers()
    {
        var t = Team();
        Assert.Equal(["Lea"], TeamChatProtocol.Recipients("Was meint ihr zum Caching?", t).Select(m => m.Name));
        Assert.Equal(["Tom", "Ben"], TeamChatProtocol.Recipients("@tom kannst du das testen? @Ben und du fixt es", t).Select(m => m.Name));
        Assert.Equal(["Rita"], TeamChatProtocol.Recipients("@Reviewer schau mal drüber", t).Select(m => m.Name));
        Assert.Equal(["Lea", "Ben", "Tom", "Rita"], TeamChatProtocol.Recipients("@alle kurze Frage", t).Select(m => m.Name));
        Assert.Equal(["Lea"], TeamChatProtocol.Recipients("Mail an test@example.de", t).Select(m => m.Name));
        Assert.Equal(["Ben"], TeamChatProtocol.Recipients("@Ben @Ben doppelt", t).Select(m => m.Name));
    }

    [Fact]
    public void PromptContainsOnlyUnseenMessages()
    {
        var t = Team();
        var ben = t.Members[1];
        var chat = new List<TeamChatMessage>
        {
            new() { Text = "Hallo Team" },
            new() { MemberId = ben.Id, Text = "Hi!" },
            new() { MemberId = TeamChatMessage.System, Text = "intern" },
            new() { MemberId = t.Members[2].Id, Text = "Tests sind rot" },
            new() { Text = "@Ben fix bitte" },
        };
        var p = TeamChatProtocol.Prompt(t, ben, chat);
        Assert.DoesNotContain("Hallo Team", p);
        Assert.DoesNotContain("intern", p);
        Assert.Contains("Tom: Tests sind rot", p);
        Assert.Contains("Nutzer: @Ben fix bitte", p);
        Assert.EndsWith("Antworte jetzt als Ben im Chat.", p);

        // Rita hat noch nie geschrieben → sieht den Verlauf
        Assert.Contains("Nutzer: Hallo Team", TeamChatProtocol.Prompt(t, t.Members[3], chat));
    }

    [Fact]
    public void RolePromptAndCleanup()
    {
        var t = Team();
        var rp = TeamChatProtocol.RolePrompt(t, t.Members[1]);
        Assert.Contains("Du bist Ben, Entwickler im Team „Dev-Team“", rp);
        Assert.Contains("- @Lea (Teamleiter)", rp);
        Assert.Contains("- @Tom (Tester)", rp);
        Assert.DoesNotContain("- @Ben", rp);
        Assert.Equal("Mach ich.", TeamChatProtocol.Clean("Ben: Mach ich.", t.Members[1]));
        Assert.Equal("Ok", TeamChatProtocol.Clean("**Ben:** Ok\n<auftrag an=\"Tom\">x</auftrag>", t.Members[1]));
    }
}
