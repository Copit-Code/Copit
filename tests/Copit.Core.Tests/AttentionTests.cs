using Copit.Core.Models;
using Copit.Core.Services;

namespace Copit.Core.Tests;

public class AttentionTests
{
    private static JiraIssue Issue(string key, string status, string cat, string assignee, TicketGitInfo git) =>
        new() { Key = key, Summary = "S " + key, Status = status, StatusCategory = cat, Assignee = assignee, Git = git, Url = "u/" + key };

    private static GitLabMergeRequest Mr(long iid, string? detailed, bool draft = false, string? pipeline = null) =>
        new(iid, 7, "MR " + iid, "", "opened", "feature/x", "main", "me", "https://gl/" + iid, detailed, draft, DateTime.Now, pipeline);

    [Fact]
    public void QuietProjectHasNoItems()
    {
        var items = AttentionRules.Evaluate(new AttentionInput { Git = new("main", "origin/main", 0, 0, [], true), PipelineStatus = "success" });
        Assert.Empty(items);
    }

    [Fact]
    public void RulesFindWhatNeedsAttention()
    {
        var open = TicketGitInfo.From([("feature/A-1", 2)], false, "main");
        var merged = TicketGitInfo.From([], true, "main");
        var x = new AttentionInput
        {
            Git = new("feature/A-9", "origin/feature/A-9", 1, 3, [new("M", "a.cs"), new("??", "b.cs")], true),
            DefaultBranch = "origin/main",
            PipelineStatus = "failed",
            MainPipelineStatus = "success",
            MyName = "Ich",
            Sessions =
            [
                new() { Title = "Fix", Status = AgentStatus.NeedInput },
                new() { Title = "Alt", Status = AgentStatus.NeedInput, Archived = true },
                new() { Title = "Läuft", Status = AgentStatus.InProgress },
                new() { Title = "Fertig", Status = AgentStatus.Review },
            ],
            Issues =
            [
                Issue("A-1", "Done", "done", "Andere", open),                    // erledigt, Branch offen
                Issue("A-2", "In Progress", "indeterminate", "Ich", merged),     // gemergt, Ticket offen
                Issue("A-3", "In Progress", "indeterminate", "Ich", TicketGitInfo.Empty), // in Arbeit ohne Branch
                Issue("A-4", "In Progress", "indeterminate", "Andere", TicketGitInfo.Empty), // nicht meins → nichts
                Issue("A-5", "Done", "done", "Ich", merged),                     // alles gut → nichts
            ],
            MyMergeRequests = [Mr(1, "mergeable"), Mr(2, "ci_still_running", pipeline: "failed"), Mr(3, "draft_status", draft: true)],
            ReviewRequests = [Mr(4, "mergeable")],
        };
        var items = AttentionRules.Evaluate(x);
        var kinds = items.Select(i => i.Kind).ToList();

        Assert.Contains(AttentionKind.PipelineFailed, kinds);
        Assert.DoesNotContain(AttentionKind.MainPipelineFailed, kinds);
        Assert.Single(items, i => i.Kind == AttentionKind.AgentNeedsInput);
        Assert.Contains(AttentionKind.AgentReview, kinds);
        Assert.Contains(items, i => i.Kind == AttentionKind.Uncommitted && i.Text.StartsWith("2 nicht committete Änderungen"));
        Assert.Contains(AttentionKind.Unpushed, kinds);
        Assert.Contains(AttentionKind.Behind, kinds);
        Assert.Contains(items, i => i.Kind == AttentionKind.TicketDoneNotMerged && i.Ticket == "A-1");
        Assert.Contains(items, i => i.Kind == AttentionKind.TicketMergedStillOpen && i.Ticket == "A-2" && i.Text.Contains("in main"));
        Assert.Contains(items, i => i.Kind == AttentionKind.TicketInProgressNoBranch && i.Ticket == "A-3");
        Assert.DoesNotContain(items, i => i.Ticket is "A-4" or "A-5");
        Assert.Contains(items, i => i.Kind == AttentionKind.MrReady && i.Url == "https://gl/1");
        Assert.Contains(items, i => i.Kind == AttentionKind.MrPipelineFailed && i.Level == AttentionLevel.Urgent);
        Assert.Contains(items, i => i.Kind == AttentionKind.MrOpen && i.Text.Contains("Entwurf"));
        Assert.Contains(AttentionKind.ReviewRequested, kinds);

        // dringendste zuerst
        Assert.Equal(AttentionLevel.Urgent, items[0].Level);
        Assert.True(items.Zip(items.Skip(1)).All(p => p.First.Level >= p.Second.Level));
    }

    [Fact]
    public void MainPipelineCountsWhenNotOnMain()
    {
        var items = AttentionRules.Evaluate(new AttentionInput { Git = new("feature/x", null, 0, 0, [], true), DefaultBranch = "main", MainPipelineStatus = "failed" });
        Assert.Single(items, i => i.Kind == AttentionKind.MainPipelineFailed && i.Text.EndsWith("main"));
        // auf main selbst nur einmal (über die eigene Pipeline)
        items = AttentionRules.Evaluate(new AttentionInput { Git = new("main", null, 0, 0, [], true), DefaultBranch = "main", PipelineStatus = "failed", MainPipelineStatus = "failed" });
        Assert.Single(items);
    }

    [Fact]
    public void ScoreSortsUrgentFirst()
    {
        var p = new CopitProject();
        var urgent = new ProjectAttention { Project = p, Items = [new(AttentionKind.AgentNeedsInput, AttentionLevel.Urgent, "x")] };
        var todos = new ProjectAttention { Project = p, Items = [.. Enumerable.Range(0, 5).Select(_ => new AttentionItem(AttentionKind.Uncommitted, AttentionLevel.Todo, "y"))] };
        var info = new ProjectAttention { Project = p, Items = [new(AttentionKind.Behind, AttentionLevel.Info, "z")] };
        Assert.True(urgent.Score > todos.Score && todos.Score > info.Score);
        Assert.True(info.Quiet);
        Assert.False(todos.Quiet);
    }
}
