using Copit.Core.Models;

namespace Copit.Core.Services;

/// <summary>Wie dringend ein Punkt ist. Bestimmt Reihenfolge und Farbe.</summary>
public enum AttentionLevel { Info = 1, Todo = 2, Urgent = 3 }

public enum AttentionKind
{
    PipelineFailed,
    MainPipelineFailed,
    AgentNeedsInput,
    AgentFailed,
    AgentReview,
    Uncommitted,
    Unpushed,
    Behind,
    ReviewRequested,
    MrReady,
    MrPipelineFailed,
    MrOpen,
    TicketDoneNotMerged,
    TicketMergedStillOpen,
    TicketInProgressNoBranch,
    TicketReview,
}

/// <summary>Ein Punkt „Was ist zu tun“. Ticket/Url/AgentId dienen als Sprungziel.</summary>
public record AttentionItem(AttentionKind Kind, AttentionLevel Level, string Text, string? Ticket = null, string? Url = null, string? AgentId = null)
{
    public string Icon => Kind switch
    {
        AttentionKind.PipelineFailed or AttentionKind.MainPipelineFailed or AttentionKind.MrPipelineFailed => "x",
        AttentionKind.AgentNeedsInput or AttentionKind.AgentFailed or AttentionKind.AgentReview => "chat",
        AttentionKind.Uncommitted or AttentionKind.Unpushed or AttentionKind.Behind => "diff",
        AttentionKind.ReviewRequested or AttentionKind.MrReady or AttentionKind.MrOpen => "merge",
        AttentionKind.TicketDoneNotMerged or AttentionKind.TicketInProgressNoBranch => "branch",
        AttentionKind.TicketMergedStillOpen => "check",
        _ => "note",
    };
    public string ColorKey => Level switch { AttentionLevel.Urgent => "Red", AttentionLevel.Todo => "Amber", _ => "Text2" };
}

/// <summary>Alles, was die Regeln für ein Projekt brauchen. Wird vom <see cref="AttentionService"/> gesammelt (testbar ohne Git/Jira/GitLab).</summary>
public class AttentionInput
{
    public GitStatus? Git { get; set; }
    public string? DefaultBranch { get; set; }
    public string? PipelineStatus { get; set; }
    public string? PipelineUrl { get; set; }
    public string? MainPipelineStatus { get; set; }
    public string? MainPipelineUrl { get; set; }
    public List<ChatSession> Sessions { get; set; } = [];
    /// <summary>Tickets des Projekts (bei geteiltem Epic schon abgegrenzt), mit <see cref="JiraIssue.Git"/>.</summary>
    public List<JiraIssue> Issues { get; set; } = [];
    public string? MyName { get; set; }
    public List<GitLabMergeRequest> MyMergeRequests { get; set; } = [];
    public List<GitLabMergeRequest> ReviewRequests { get; set; } = [];
}

/// <summary>Ergebnis pro Projekt: Punkte (dringendste zuerst), Punktzahl zum Sortieren, letzte Aktivität.</summary>
public class ProjectAttention
{
    public CopitProject Project { get; init; } = null!;
    public List<AttentionItem> Items { get; init; } = [];
    public DateTime? LastActivity { get; init; }
    public string? Error { get; init; }
    public string Branch { get; init; } = "";
    public int MyOpenTickets { get; init; }
    public int Score => Items.Sum(i => i.Level switch { AttentionLevel.Urgent => 100, AttentionLevel.Todo => 10, _ => 1 });
    public AttentionLevel? Top => Items.Count == 0 ? null : Items.Max(i => i.Level);
    public bool Quiet => Items.All(i => i.Level == AttentionLevel.Info);
}

/// <summary>Regeln für „Was ist zu tun“ – reine Funktion über <see cref="AttentionInput"/>.</summary>
public static class AttentionRules
{
    private static bool Failed(string? status) => status is "failed" or "canceled";

    public static List<AttentionItem> Evaluate(AttentionInput x)
    {
        var items = new List<AttentionItem>();
        var main = x.DefaultBranch is { Length: > 0 } d ? d[(d.LastIndexOf('/') + 1)..] : "main";
        var branch = x.Git?.Branch ?? "";

        // Pipeline
        if (Failed(x.PipelineStatus))
            items.Add(new(AttentionKind.PipelineFailed, AttentionLevel.Urgent, $"Pipeline rot auf {branch}", Url: x.PipelineUrl));
        if (Failed(x.MainPipelineStatus) && branch != main)
            items.Add(new(AttentionKind.MainPipelineFailed, AttentionLevel.Urgent, $"Pipeline rot auf {main}", Url: x.MainPipelineUrl));

        // Agents
        foreach (var s in x.Sessions.Where(s => !s.Archived && !s.TeamChat).OrderByDescending(s => s.UpdatedAt))
        {
            var t = string.IsNullOrWhiteSpace(s.Title) ? "Agent" : s.Title;
            switch (s.Status)
            {
                case AgentStatus.NeedInput: items.Add(new(AttentionKind.AgentNeedsInput, AttentionLevel.Urgent, $"Agent wartet auf dich: {t}", s.Ticket, AgentId: s.Id)); break;
                case AgentStatus.Failed: items.Add(new(AttentionKind.AgentFailed, AttentionLevel.Todo, $"Agent fehlgeschlagen: {t}", s.Ticket, AgentId: s.Id)); break;
                case AgentStatus.Review: items.Add(new(AttentionKind.AgentReview, AttentionLevel.Todo, $"Agent fertig – Ergebnis prüfen: {t}", s.Ticket, AgentId: s.Id)); break;
            }
        }

        // Lokaler Git-Stand
        if (x.Git is { IsRepo: true } g)
        {
            if (g.Changes.Count > 0)
                items.Add(new(AttentionKind.Uncommitted, AttentionLevel.Todo, $"{g.Changes.Count} nicht committete Änderung{(g.Changes.Count == 1 ? "" : "en")} auf {g.Branch}"));
            if (g.Ahead > 0)
                items.Add(new(AttentionKind.Unpushed, AttentionLevel.Todo, $"{g.Ahead} Commit{(g.Ahead == 1 ? "" : "s")} auf {g.Branch} nicht gepusht"));
            if (g.Behind > 0)
                items.Add(new(AttentionKind.Behind, AttentionLevel.Info, $"{g.Branch} ist {g.Behind} Commit{(g.Behind == 1 ? "" : "s")} hinter dem Server"));
        }

        // Merge Requests
        foreach (var mr in x.ReviewRequests)
            items.Add(new(AttentionKind.ReviewRequested, AttentionLevel.Todo, $"Review angefragt: !{mr.Iid} {mr.Title}", Url: mr.WebUrl));
        foreach (var mr in x.MyMergeRequests)
        {
            if (Failed(mr.PipelineStatus))
                items.Add(new(AttentionKind.MrPipelineFailed, AttentionLevel.Urgent, $"Pipeline rot in deinem MR !{mr.Iid} {mr.Title}", Url: mr.WebUrl));
            else if (!mr.Draft && mr.DetailedStatus == "mergeable")
                items.Add(new(AttentionKind.MrReady, AttentionLevel.Todo, $"MR !{mr.Iid} bereit zum Mergen: {mr.Title}", Url: mr.WebUrl));
            else
                items.Add(new(AttentionKind.MrOpen, AttentionLevel.Info, $"MR !{mr.Iid} offen{(mr.Draft ? " (Entwurf)" : "")}: {mr.Title}", Url: mr.WebUrl));
        }

        // Tickets ↔ Git
        bool Mine(JiraIssue i) => !string.IsNullOrEmpty(x.MyName) && string.Equals(i.Assignee, x.MyName, StringComparison.OrdinalIgnoreCase);
        foreach (var i in x.Issues.OrderByDescending(i => i.Updated))
        {
            var merged = i.Git.State is TicketGitState.Merged;
            var open = i.Git.State is TicketGitState.Open or TicketGitState.MergedWithNew;
            if (i.Bucket == IssueBucket.Done && open)
                items.Add(new(AttentionKind.TicketDoneNotMerged, AttentionLevel.Todo, $"{i.Key} ist erledigt, aber der Branch ist nicht gemergt ({i.Git.Ahead} Commit{(i.Git.Ahead == 1 ? "" : "s")})", i.Key, i.Url));
            else if (merged && i.Bucket is IssueBucket.InProgress or IssueBucket.Open && Mine(i))
                items.Add(new(AttentionKind.TicketMergedStillOpen, AttentionLevel.Todo, $"{i.Key} ist in {main} – Ticket steht noch auf „{i.Status}“", i.Key, i.Url));
            else if (i.Bucket == IssueBucket.InProgress && i.Git.State == TicketGitState.None && Mine(i))
                items.Add(new(AttentionKind.TicketInProgressNoBranch, AttentionLevel.Info, $"{i.Key} in Arbeit, noch kein Branch: {i.Summary}", i.Key, i.Url));
            else if (i.Bucket == IssueBucket.Review && Mine(i))
                items.Add(new(AttentionKind.TicketReview, AttentionLevel.Info, $"{i.Key} in Review/Test: {i.Summary}", i.Key, i.Url));
        }

        return [.. items.OrderByDescending(i => i.Level)];
    }
}

/// <summary>
/// Sammelt pro Projekt die Daten für „Was ist zu tun“: lokaler Git-Stand, Pipelines (aktueller und Hauptbranch),
/// Agents, Tickets mit Git-Stand, eigene MRs und Review-Anfragen. Fehlt Jira oder GitLab, entfallen nur diese Punkte.
/// </summary>
public class AttentionService(ConnectionHub hub, DataService data, SessionStore sessions, GitService git, TicketChangesService changes, TicketScopeService scope)
{
    private readonly Dictionary<string, long> _gitLabIds = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Alle Projekte, Ergebnis je Projekt sobald fertig (für schrittweises Anzeigen).</summary>
    public async Task<List<ProjectAttention>> LoadAllAsync(Action<ProjectAttention>? onProject = null, CancellationToken ct = default)
    {
        string? myName = null;
        List<GitLabMergeRequest> mine = [], reviews = [];
        try { if (hub.Jira != null) myName = (await hub.Jira.GetMyselfAsync(ct)).DisplayName; } catch { }
        if (hub.GitLab != null)
        {
            try { mine = await hub.GitLab.GetMyMergeRequestsAsync(ct); } catch { }
            try { reviews = await hub.GitLab.GetReviewRequestsAsync(ct); } catch { }
        }
        var projects = data.Projects.Value.Projects.ToList();
        var results = new ProjectAttention[projects.Count];
        using var gate = new SemaphoreSlim(4);
        await Task.WhenAll(projects.Select(async (p, idx) =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var r = await LoadAsync(p, myName, mine, reviews, ct);
                results[idx] = r;
                onProject?.Invoke(r);
            }
            finally { gate.Release(); }
        }));
        return [.. results];
    }

    public async Task<ProjectAttention> LoadAsync(CopitProject p, string? myName, List<GitLabMergeRequest> myMrs, List<GitLabMergeRequest> reviewMrs, CancellationToken ct = default)
    {
        var x = new AttentionInput { MyName = myName, Sessions = [.. sessions.ForProject(p.Id)] };
        var errors = new List<string>();
        var last = new List<DateTime?>();
        last.AddRange(x.Sessions.Select(s => (DateTime?)s.UpdatedAt));
        var repo = GitService.IsRepo(p.SourceFolder);
        Dictionary<string, TicketGitInfo> states = [];
        if (repo)
        {
            try
            {
                x.Git = await git.GetStatusAsync(p.SourceFolder, ct);
                x.DefaultBranch = await changes.DefaultBranchAsync(p.SourceFolder, ct);
                states = await changes.GitStatesAsync(p.SourceFolder, ct: ct);
                var commit = (await git.RunAsync(p.SourceFolder, ct, "log", "-1", "--all", "--format=%cI")).StdOut.Trim();
                if (DateTime.TryParse(commit, out var c)) last.Add(c);
            }
            catch (Exception e) { errors.Add("Git: " + e.Message); }
        }
        if (hub.GitLab is { } gl && !string.IsNullOrEmpty(p.GitLabProject))
        {
            try
            {
                if (x.Git is { Branch.Length: > 0 } st)
                {
                    var pl = (await gl.GetPipelinesAsync(p.GitLabProject, st.Branch, 1, ct)).FirstOrDefault();
                    x.PipelineStatus = pl?.Status; x.PipelineUrl = pl?.WebUrl;
                }
                var info = await gl.GetProjectAsync(p.GitLabProject, ct);
                lock (_gitLabIds) _gitLabIds[p.GitLabProject] = info.Id;
                if (info.DefaultBranch.Length > 0)
                {
                    x.DefaultBranch ??= info.DefaultBranch;
                    var mp = (await gl.GetPipelinesAsync(p.GitLabProject, info.DefaultBranch, 1, ct)).FirstOrDefault();
                    x.MainPipelineStatus = mp?.Status; x.MainPipelineUrl = mp?.WebUrl;
                }
                x.MyMergeRequests = [.. myMrs.Where(m => m.ProjectId == info.Id)];
                x.ReviewRequests = [.. reviewMrs.Where(m => m.ProjectId == info.Id)];
            }
            catch (Exception e) { errors.Add("GitLab: " + e.Message); }
        }
        var myOpen = 0;
        if (hub.Jira is { } jira && !string.IsNullOrEmpty(p.EpicKey))
        {
            try
            {
                var issues = await jira.GetEpicIssuesAsync(p.EpicKey, ct);
                var scoped = await scope.ScopeAsync(p, issues, ct);
                issues = [.. issues.Where(i => scoped.Visible(i.Key))];
                foreach (var i in issues) i.Git = states.TryGetValue(i.Key, out var g) ? g : TicketGitInfo.Empty;
                x.Issues = issues;
                last.AddRange(issues.Select(i => i.Updated));
                myOpen = issues.Count(i => i.Bucket != IssueBucket.Done && !string.IsNullOrEmpty(myName) && string.Equals(i.Assignee, myName, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception e) { errors.Add("Jira: " + e.Message); }
        }
        return new ProjectAttention
        {
            Project = p,
            Items = AttentionRules.Evaluate(x),
            LastActivity = last.Where(d => d != null).DefaultIfEmpty(null).Max(),
            Error = errors.Count > 0 ? string.Join(" · ", errors) : null,
            Branch = x.Git?.Branch ?? "",
            MyOpenTickets = myOpen,
        };
    }
}
