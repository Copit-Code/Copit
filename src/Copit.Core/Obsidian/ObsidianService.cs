using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Copit.Core.Models;
using Copit.Core.Services;

namespace Copit.Core.Obsidian;

public class ObsidianResult
{
    public string Vault { get; set; } = "";
    public string ProjectNote { get; set; } = "";
    public int Created { get; set; }
    public int Updated { get; set; }
    public int Tickets { get; set; }
    public int Apps { get; set; }
    public int Services { get; set; }
    public int Systems { get; set; }
    public int Agents { get; set; }
    public int Problems { get; set; }
    public int Stale { get; set; }
    public List<(string Note, string Target)> BrokenLinks { get; set; } = [];
    public List<string> Warnings { get; } = [];
    public TimeSpan Duration { get; set; }
}

/// <summary>Commit mit den geänderten Dateien (für Ticket-Umsetzung und Service-Zuordnung).</summary>
public record DocCommit(string Sha, string Author, DateTime Date, string Subject, List<string> Files, List<string> Keys)
{
    public string Short => Sha.Length > 8 ? Sha[..8] : Sha;
}

/// <summary>
/// Dokumentiert ein Copit-Projekt als verlinkten Wissensgraphen in Obsidian:
/// Projekt → Tickets (Jira + Umsetzung: Commits, MRs, Agents, Services) → Architektur (Applikationen, Services,
/// API-Aufrufe, Endpunkte, externe Systeme, Werkzeuge) → Probleme (offene Bugs, rote Pipelines, fehlgeschlagene Agents)
/// und Projektwissen (Notizen). Eigene Texte in den Notizen bleiben erhalten.
/// </summary>
public partial class ObsidianService(SettingsService settings, DataService data, SessionStore sessions, ConnectionHub hub, GitService git, TicketScopeService scope)
{
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ObsidianSettings Settings => settings.Settings.Obsidian;

    /// <summary>Vault aus den Einstellungen, sonst der zuletzt geöffnete der Obsidian-App.</summary>
    public string? VaultPath() =>
        !string.IsNullOrWhiteSpace(Settings.Vault) ? Settings.Vault : ObsidianVault.KnownVaults().FirstOrDefault();

    public ObsidianVault OpenVault() =>
        new(VaultPath() ?? throw new InvalidOperationException("Kein Obsidian-Vault gefunden. Bitte auf der Seite „Obsidian“ einen Vault wählen."), Settings.Folder);

    // ======================================================================== Ganzes Projekt

    public async Task<ObsidianResult> DocumentProjectAsync(CopitProject p, Action<string>? progress = null, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try { return await DocumentProjectCoreAsync(p, progress ?? (_ => { }), ct); }
        finally { _gate.Release(); }
    }

    private async Task<ObsidianResult> DocumentProjectCoreAsync(CopitProject p, Action<string> progress, CancellationToken ct)
    {
        var started = DateTime.Now;
        var vault = OpenVault();
        var res = new ObsidianResult { Vault = vault.Path };
        var repo = string.IsNullOrWhiteSpace(p.SourceFolder) || !Directory.Exists(p.SourceFolder) ? null : p.SourceFolder;
        var isGit = repo != null && GitService.IsRepo(repo);
        if (repo == null) res.Warnings.Add("Kein Quellordner – Architektur und Git-Verlauf fehlen.");

        // ---------------- Daten sammeln
        ArchModel? model = null;
        if (repo != null)
        {
            progress("Architektur analysieren");
            model = await Task.Run(() => ArchitectureScanner.Scan(repo), ct);
        }

        var issues = new List<JiraIssue>();
        if (hub.Jira is { } jira && !string.IsNullOrWhiteSpace(p.EpicKey))
        {
            progress("Jira-Tickets laden");
            try
            {
                var all = await jira.GetEpicIssuesAsync(p.EpicKey, ct);
                var scoped = await scope.ScopeAsync(p, all, ct);
                issues = [.. all.Where(i => scoped.Visible(i.Key))];
            }
            catch (Exception e) { res.Warnings.Add("Jira: " + e.Message); }
        }
        else if (hub.Jira == null) res.Warnings.Add("Jira nicht verbunden – Tickets nur aus Commits und Agents.");

        var commits = new List<DocCommit>();
        if (isGit)
        {
            progress("Git-Verlauf lesen");
            commits = await CommitsAsync(repo!, Settings.HistoryDays, ct);
        }

        var mrs = new List<GitLabMergeRequest>();
        var pipelines = new List<GitLabPipeline>();
        if (hub.GitLab is { } gl && !string.IsNullOrWhiteSpace(p.GitLabProject))
        {
            progress("GitLab lesen");
            try { mrs = await gl.GetMergeRequestsAsync(p.GitLabProject, "all", null, ct); } catch (Exception e) { res.Warnings.Add("GitLab-MRs: " + e.Message); }
            try { pipelines = await gl.GetPipelinesAsync(p.GitLabProject, null, 30, ct); } catch (Exception e) { res.Warnings.Add("GitLab-Pipelines: " + e.Message); }
        }

        var agents = sessions.ForProject(p.Id).OrderByDescending(a => a.CreatedAt).Take(200).ToList();

        // Tickets aus Commits/Agents, die nicht im Epic stehen, nachladen (z. B. Bugs außerhalb des Epics)
        var keys = new HashSet<string>(issues.Select(i => i.Key), StringComparer.OrdinalIgnoreCase);
        var extra = commits.SelectMany(c => c.Keys).Concat(agents.Where(a => !string.IsNullOrWhiteSpace(a.Ticket)).Select(a => a.Ticket!.Trim().ToUpperInvariant()))
            .Where(k => !keys.Contains(k)).Distinct(StringComparer.OrdinalIgnoreCase).Take(150).ToList();
        if (extra.Count > 0 && hub.Jira is { } j2)
        {
            progress($"{extra.Count} weitere Tickets aus Commits laden");
            for (var i = 0; i < extra.Count; i += 50)
            {
                try { issues.AddRange((await j2.SearchAsync($"key in ({string.Join(",", extra.Skip(i).Take(50))})", 60, ct)).Where(x => keys.Add(x.Key))); }
                catch { /* einzelne Keys existieren nicht → ignorieren */ }
            }
        }
        foreach (var k in extra.Where(k => !keys.Contains(k)))   // ohne Jira: Ticket nur mit Key
            if (ProjectKeyRx().IsMatch(k)) { issues.Add(new JiraIssue { Key = k, Summary = "", Status = "unbekannt" }); keys.Add(k); }

        ct.ThrowIfCancellationRequested();

        // ---------------- Schreiben
        var name = p.Name;
        var projectLink = ObsidianVault.Link(vault.ProjectId(name), name);
        var slug = Slug(name);

        progress("Architektur schreiben");
        if (model != null) WriteArchitecture(vault, p, model, res);

        progress($"{issues.Count} Tickets schreiben");
        var byTicket = commits.SelectMany(c => c.Keys.Select(k => (k, c))).GroupBy(x => x.k, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Select(x => x.c).ToList(), StringComparer.OrdinalIgnoreCase);
        foreach (var i in issues)
        {
            ct.ThrowIfCancellationRequested();
            var ticketCommits = byTicket.GetValueOrDefault(i.Key) ?? [];
            var ticketMrs = mrs.Where(m => KeyIn(i.Key, m.Title) || KeyIn(i.Key, m.SourceBranch)).ToList();
            var ticketAgents = agents.Where(a => string.Equals(a.Ticket?.Trim(), i.Key, StringComparison.OrdinalIgnoreCase)).ToList();
            WriteTicket(vault, p, i, ticketCommits, ticketMrs, ticketAgents, model, slug, projectLink);
        }
        res.Tickets = issues.Count;

        progress($"{agents.Count} Agents schreiben");
        foreach (var a in agents)
        {
            ct.ThrowIfCancellationRequested();
            var files = await AgentFilesAsync(a, ct);
            WriteAgent(vault, p, a, files, model);
        }
        res.Agents = agents.Count;

        progress("Probleme sammeln");
        res.Problems = WriteProblems(vault, p, issues, pipelines, agents, model, projectLink);

        progress("Projekt-Notiz schreiben");
        WriteProject(vault, p, issues, commits, mrs, agents, model, res);
        res.ProjectNote = vault.ProjectId(name);

        // Architektur-Notizen, die es nicht mehr gibt → veraltet markieren (nicht löschen)
        var archDir = vault.File(vault.ArchFolder(name))[..^3];
        if (model != null && Directory.Exists(archDir))
            foreach (var f in Directory.EnumerateFiles(archDir, "*.md", SearchOption.AllDirectories))
            {
                var id = f[(vault.Path.Length + 1)..].Replace('\\', '/')[..^3];
                if (vault.Touched.Contains(id)) continue;
                vault.SetFront(id, [("veraltet", true), ("tags", new List<string> { "copit/veraltet" })]);
                res.Stale++;
            }

        progress("Links prüfen");
        res.BrokenLinks = vault.CheckLinks();
        res.Created = vault.Created; res.Updated = vault.Updated;
        res.Duration = DateTime.Now - started;
        Settings.LastRun[p.Id] = DateTime.Now;
        await settings.SaveAsync();
        return res;
    }

    // ======================================================================== Einzelner Agent (Ticket-Umsetzung)

    /// <summary>Agent-Notiz und Umsetzung im Ticket aktualisieren (z. B. wenn ein Agent fertig ist).</summary>
    public async Task<string?> DocumentAgentAsync(ChatSession a, CancellationToken ct = default)
    {
        var p = data.Project(a.ProjectId);
        if (p == null) return null;
        await _gate.WaitAsync(ct);
        try
        {
            var vault = OpenVault();
            ArchModel? model = null;
            if (!string.IsNullOrWhiteSpace(p.SourceFolder) && Directory.Exists(p.SourceFolder))
                model = await Task.Run(() => ArchitectureScanner.Scan(p.SourceFolder), ct);
            var files = await AgentFilesAsync(a, ct);
            var id = WriteAgent(vault, p, a, files, model);
            if (!string.IsNullOrWhiteSpace(a.Ticket))
            {
                var key = a.Ticket.Trim().ToUpperInvariant();
                JiraIssue issue = new() { Key = key, Status = "unbekannt" };
                if (hub.Jira is { } jira) try { issue = await jira.GetIssueAsync(key, ct) ?? issue; } catch { }
                var commits = GitService.IsRepo(p.SourceFolder) ? (await CommitsAsync(p.SourceFolder, Settings.HistoryDays, ct)).Where(c => c.Keys.Contains(key, StringComparer.OrdinalIgnoreCase)).ToList() : [];
                var agents = sessions.ForProject(p.Id).Where(x => string.Equals(x.Ticket?.Trim(), key, StringComparison.OrdinalIgnoreCase)).ToList();
                var mrs = new List<GitLabMergeRequest>();
                if (hub.GitLab is { } gl && !string.IsNullOrWhiteSpace(p.GitLabProject))
                    try { mrs = (await gl.GetMergeRequestsAsync(p.GitLabProject, "all", null, ct)).Where(m => KeyIn(key, m.Title) || KeyIn(key, m.SourceBranch)).ToList(); } catch { }
                WriteTicket(vault, p, issue, commits, mrs, agents, model, Slug(p.Name), ObsidianVault.Link(vault.ProjectId(p.Name), p.Name));
            }
            return id;
        }
        finally { _gate.Release(); }
    }

    // ======================================================================== Notizen

    private void WriteProject(ObsidianVault v, CopitProject p, List<JiraIssue> issues, List<DocCommit> commits, List<GitLabMergeRequest> mrs,
        List<ChatSession> agents, ArchModel? model, ObsidianResult res)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"> Epic {(string.IsNullOrWhiteSpace(p.EpicKey) ? "–" : ObsidianVault.Link(v.TicketId(p.EpicKey), p.EpicKey))}"
                      + (string.IsNullOrWhiteSpace(p.GitLabProject) ? "" : $" · GitLab `{p.GitLabProject}`")
                      + (string.IsNullOrWhiteSpace(p.SourceFolder) ? "" : $" · Repo `{p.SourceFolder}`"));
        sb.AppendLine($"> Stand {DateTime.Now:dd.MM.yyyy HH:mm} · {issues.Count} Tickets · {commits.Count} Commits ({Settings.HistoryDays} Tage) · {agents.Count} Agents" +
                      (model != null ? $" · {model.Apps.Count} Applikationen · {model.Services.Count} Services · {model.Systems.Count} Systeme" : ""));
        sb.AppendLine();
        sb.AppendLine("## Überblick");
        if (model != null) sb.AppendLine($"- Architektur: {ObsidianVault.Link(v.ArchId(p.Name), "Architektur")}");
        sb.AppendLine($"- Probleme: {ObsidianVault.Link(v.ProblemsId(p.Name), $"{res.Problems} offen")}");
        var notes = data.NotesFor(p.Id).Take(15).ToList();

        foreach (var group in issues.GroupBy(i => i.Bucket).OrderBy(g => g.Key))
        {
            var title = group.Key switch { IssueBucket.Open => "Offen", IssueBucket.InProgress => "In Arbeit", IssueBucket.Review => "Review", _ => "Erledigt" };
            sb.AppendLine($"\n## Tickets · {title} ({group.Count()})");
            sb.AppendLine("| Ticket | Titel | Typ | Status | Zuständig | Commits |");
            sb.AppendLine("|---|---|---|---|---|---|");
            foreach (var i in group.OrderByDescending(i => i.Updated ?? DateTime.MinValue).Take(group.Key == IssueBucket.Done ? 60 : 200))
                sb.AppendLine(FixRow($"| {ObsidianVault.Link(v.TicketId(i.Key), i.Key)} | {Esc(i.Summary)} | {i.IssueType} | {i.Status} | {i.Assignee} | {commits.Count(c => c.Keys.Contains(i.Key, StringComparer.OrdinalIgnoreCase))} |"));
        }

        if (mrs.Count > 0)
        {
            sb.AppendLine($"\n## Merge Requests (offen {mrs.Count(m => m.State == "opened")})");
            sb.AppendLine("| MR | Titel | Status | Branch | Tickets |");
            sb.AppendLine("|---|---|---|---|---|");
            foreach (var m in mrs.OrderByDescending(m => m.UpdatedAt ?? DateTime.MinValue).Take(25))
            {
                var tk = string.Join(", ", issues.Where(i => KeyIn(i.Key, m.Title) || KeyIn(i.Key, m.SourceBranch)).Select(i => ObsidianVault.Link(v.TicketId(i.Key), i.Key)));
                sb.AppendLine(FixRow($"| [!{m.Iid}]({m.WebUrl}) | {Esc(m.Title)} | {m.State}{(m.PipelineStatus != null ? " · Pipeline " + m.PipelineStatus : "")} | `{m.SourceBranch}` | {tk} |"));
            }
        }

        if (agents.Count > 0)
        {
            sb.AppendLine("\n## Letzte Agents");
            foreach (var a in agents.Take(15))
                sb.AppendLine($"- {a.CreatedAt:dd.MM.} {ObsidianVault.Link(v.AgentId(p.Name, a.CreatedAt, a.Title, a.Id), a.Title)}" +
                              (string.IsNullOrWhiteSpace(a.Ticket) ? "" : " · " + ObsidianVault.Link(v.TicketId(a.Ticket), a.Ticket.Trim().ToUpperInvariant())) + $" · {AgentStatusInfo.Title(a.Status)}");
        }

        if (model != null && model.Systems.Count > 0)
        {
            sb.AppendLine("\n## Externe Systeme");
            foreach (var (sys, svcs) in model.Systems.OrderBy(x => x.Key))
                sb.AppendLine($"- {ObsidianVault.Link(v.SystemId(sys), sys)}" + (svcs.Count > 0 ? " ← " + string.Join(", ", svcs.Take(6).Select(s => ObsidianVault.Link(v.ServiceId(p.Name, s.App.Name, s.Name), s.Name))) : " (aus Konfiguration)"));
        }

        if (notes.Count > 0)
        {
            sb.AppendLine("\n## Projektwissen (Notizen aus Copit)");
            foreach (var n in notes) sb.AppendLine($"- **{n.Date:dd.MM.yyyy}**{(n.Pinned ? " 📌" : "")}: {Esc(n.Text).Replace("\n", " ")}");
        }

        v.Write(v.ProjectId(p.Name),
        [
            ("type", "project"), ("tags", new List<string> { "copit", "copit/projekt" }), ("epic", p.EpicKey), ("repo", p.SourceFolder),
            ("gitlab", p.GitLabProject), ("tickets", issues.Count), ("copit_aktualisiert", DateTime.Now.ToString("yyyy-MM-dd HH:mm")),
        ],
        [("projekt", sb.ToString())], p.Name, "Von Copit gepflegte Projektübersicht. Eigene Notizen unter „Notizen“ bleiben erhalten.");
    }

    private void WriteTicket(ObsidianVault v, CopitProject p, JiraIssue i, List<DocCommit> commits, List<GitLabMergeRequest> mrs,
        List<ChatSession> agents, ArchModel? model, string slug, string projectLink)
    {
        var id = v.TicketId(i.Key);
        var files = commits.SelectMany(c => c.Files).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var services = model == null ? [] : files.SelectMany(model.ServicesOfFile).Distinct().ToList();
        var apps = model == null ? [] : files.Select(model.AppOfFile).Where(a => a != null).Distinct().ToList();

        var info = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(i.Summary)) info.AppendLine($"**{Esc(i.Summary)}**").AppendLine();
        else info.AppendLine("_Keine Jira-Daten – Ticket nur aus Commits/Agents bekannt._").AppendLine();
        info.AppendLine($"- Projekt: {projectLink}");
        var meta = new[] { string.IsNullOrWhiteSpace(i.IssueType) ? null : "Typ: " + i.IssueType, string.IsNullOrWhiteSpace(i.Status) || i.Status == "unbekannt" ? null : $"Status: **{i.Status}**",
            string.IsNullOrWhiteSpace(i.Priority) ? null : "Priorität: " + i.Priority, string.IsNullOrWhiteSpace(i.Assignee) ? null : "Zuständig: " + i.Assignee }.Where(x => x != null).ToList();
        if (meta.Count > 0) info.AppendLine("- " + string.Join(" · ", meta));
        if (i.OriginalEstimateSeconds > 0 || i.TimeSpentSeconds > 0) info.AppendLine($"- Aufwand: {i.TimeSpentSeconds / 3600.0:0.#} h gebucht" + (i.OriginalEstimateSeconds > 0 ? $" von {i.OriginalEstimateSeconds / 3600.0:0.#} h geschätzt" : ""));
        if (!string.IsNullOrWhiteSpace(i.Url)) info.AppendLine($"- Jira: [{i.Key}]({i.Url})");
        if (!string.IsNullOrWhiteSpace(i.Description))
        {
            var d = i.Description.Trim();
            info.AppendLine().AppendLine("### Beschreibung (Jira)").AppendLine(d.Length > 2500 ? d[..2500] + " …" : d);
        }

        var impl = new StringBuilder();
        if (commits.Count == 0 && mrs.Count == 0 && agents.Count == 0) impl.AppendLine("_Noch keine Umsetzung gefunden (keine Commits, MRs oder Agents mit diesem Ticket)._");
        if (apps.Count > 0 || services.Count > 0)
        {
            impl.AppendLine("### Betroffene Architektur");
            foreach (var a in apps) impl.AppendLine($"- Applikation {ObsidianVault.Link(v.AppId(p.Name, a!.Name), a.Name)}");
            foreach (var s in services.Take(30)) impl.AppendLine($"- {s.Kind} {ObsidianVault.Link(v.ServiceId(p.Name, s.App.Name, s.Name), s.Name)}");
            impl.AppendLine();
        }
        if (agents.Count > 0)
        {
            impl.AppendLine("### Agents");
            foreach (var a in agents.OrderBy(a => a.CreatedAt))
                impl.AppendLine($"- {a.CreatedAt:dd.MM.yyyy} {ObsidianVault.Link(v.AgentId(p.Name, a.CreatedAt, a.Title, a.Id), a.Title)} · {a.Provider} · {AgentStatusInfo.Title(a.Status)}" +
                                (a.Cost > 0 ? $" · ${a.Cost.ToString("0.00", Inv)}" : "") + (a.LinesAdded + a.LinesRemoved > 0 ? $" · +{a.LinesAdded}/−{a.LinesRemoved}" : ""));
            impl.AppendLine();
        }
        if (mrs.Count > 0)
        {
            impl.AppendLine("### Merge Requests");
            foreach (var m in mrs) impl.AppendLine($"- [!{m.Iid} {Esc(m.Title)}]({m.WebUrl}) · {m.State} · `{m.SourceBranch}` → `{m.TargetBranch}`" + (m.PipelineStatus != null ? $" · Pipeline {m.PipelineStatus}" : ""));
            impl.AppendLine();
        }
        if (commits.Count > 0)
        {
            impl.AppendLine($"### Commits ({commits.Count})");
            impl.AppendLine("| Datum | Commit | Autor | Nachricht | Dateien |");
            impl.AppendLine("|---|---|---|---|---|");
            foreach (var c in commits.OrderByDescending(c => c.Date).Take(40))
                impl.AppendLine(FixRow($"| {c.Date:dd.MM.yyyy} | `{c.Short}` | {Esc(c.Author)} | {Esc(c.Subject)} | {c.Files.Count} |"));
            if (files.Count > 0)
            {
                impl.AppendLine().AppendLine($"### Geänderte Dateien ({files.Count})");
                foreach (var f in files.Take(60)) impl.AppendLine($"- `{f}`");
                if (files.Count > 60) impl.AppendLine($"- … und {files.Count - 60} weitere");
            }
        }

        var statusTag = "copit/status/" + Slug(i.Status.Length > 0 ? i.Status : "unbekannt");
        v.Write(id,
        [
            ("type", "ticket"), ("tags", new List<string> { "copit", "copit/ticket", statusTag }), ("key", i.Key), ("summary", i.Summary),
            ("status", i.Status), ("issuetype", i.IssueType), ("priority", i.Priority), ("assignee", i.Assignee),
            ("projects", new List<string> { projectLink }),
            ("services", services.Select(s => ObsidianVault.Link(v.ServiceId(p.Name, s.App.Name, s.Name), s.Name)).ToList()),
            ("commits", commits.Count), ("url", i.Url), ("copit_aktualisiert", DateTime.Now.ToString("yyyy-MM-dd HH:mm")),
        ],
        [("ticket", info.ToString()), ("umsetzung-" + slug, "## Umsetzung · " + p.Name + "\n" + impl)], $"{i.Key} {i.Summary}".Trim());
    }

    private string WriteAgent(ObsidianVault v, CopitProject p, ChatSession a, List<string> files, ArchModel? model)
    {
        var id = v.AgentId(p.Name, a.CreatedAt, a.Title, a.Id);
        var services = model == null ? [] : files.SelectMany(model.ServicesOfFile).Distinct().ToList();
        var prompt = a.Messages.FirstOrDefault(m => m.Role == ChatRole.User)?.Text ?? "";
        var sb = new StringBuilder();
        sb.AppendLine($"- Projekt: {ObsidianVault.Link(v.ProjectId(p.Name), p.Name)}" + (string.IsNullOrWhiteSpace(a.Ticket) ? "" : $" · Ticket: {ObsidianVault.Link(v.TicketId(a.Ticket), a.Ticket.Trim().ToUpperInvariant())}"));
        sb.AppendLine($"- Werkzeug: {ObsidianVault.Link(v.ToolId(a.Provider.ToString().ToLowerInvariant()), a.Provider.ToString())}{(string.IsNullOrWhiteSpace(a.Model) ? "" : $" ({a.Model})")} · Modus {a.Mode} · Status **{AgentStatusInfo.Title(a.Status)}**");
        if (!string.IsNullOrWhiteSpace(a.Branch)) sb.AppendLine($"- Branch: `{a.Branch}`");
        sb.AppendLine($"- Agent-Zeit {TimeSpan.FromMilliseconds(a.AgentMs):h\\:mm} h · KI-Zeit {TimeSpan.FromMilliseconds(a.AiMs):h\\:mm} h · {a.Tokens:#,0} Tokens · ${a.Cost.ToString("0.00", Inv)} · +{a.LinesAdded}/−{a.LinesRemoved} Zeilen in {a.FilesChanged} Dateien");
        if (!string.IsNullOrWhiteSpace(prompt)) sb.AppendLine().AppendLine("### Auftrag").AppendLine(Quote(prompt, 1500));
        if (!string.IsNullOrWhiteSpace(a.Summary)) sb.AppendLine().AppendLine("### Ergebnis").AppendLine(Quote(a.Summary!, 3000));
        if (!string.IsNullOrWhiteSpace(a.Error)) sb.AppendLine().AppendLine("### Fehler").AppendLine(Quote(a.Error!, 1500));
        if (services.Count > 0) { sb.AppendLine().AppendLine("### Betroffene Services"); foreach (var s in services) sb.AppendLine($"- {ObsidianVault.Link(v.ServiceId(p.Name, s.App.Name, s.Name), s.Name)}"); }
        if (files.Count > 0) { sb.AppendLine().AppendLine($"### Geänderte Dateien ({files.Count})"); foreach (var f in files.Take(50)) sb.AppendLine($"- `{f}`"); }

        EnsureShared(v, v.ToolId(a.Provider.ToString().ToLowerInvariant()), "werkzeug", a.Provider.ToString(), p.Name);
        v.Write(id,
        [
            ("type", "agent"), ("tags", new List<string> { "copit", "copit/agent", "copit/status/" + Slug(a.Status.ToString()) }), ("agent_id", a.Id),
            ("ticket", string.IsNullOrWhiteSpace(a.Ticket) ? "" : ObsidianVault.Link(v.TicketId(a.Ticket), a.Ticket.Trim().ToUpperInvariant())),
            ("projects", new List<string> { ObsidianVault.Link(v.ProjectId(p.Name), p.Name) }), ("provider", a.Provider.ToString()), ("status", a.Status.ToString()),
            ("cost_usd", Math.Round(a.Cost, 2)), ("created", a.CreatedAt.ToString("yyyy-MM-dd HH:mm")),
            ("services", services.Select(s => ObsidianVault.Link(v.ServiceId(p.Name, s.App.Name, s.Name), s.Name)).ToList()),
        ],
        [("agent", sb.ToString())], a.Title);
        return id;
    }

    private int WriteProblems(ObsidianVault v, CopitProject p, List<JiraIssue> issues, List<GitLabPipeline> pipelines, List<ChatSession> agents, ArchModel? model, string projectLink)
    {
        var sb = new StringBuilder();
        var bugs = issues.Where(i => i.Bucket != IssueBucket.Done && BugRx().IsMatch(i.IssueType + " " + i.Priority)).ToList();
        var red = pipelines.Where(x => x.Status is "failed" or "canceled").GroupBy(x => x.Ref).Select(g => g.OrderByDescending(x => x.CreatedAt).First())
            .Where(x => pipelines.Where(y => y.Ref == x.Ref).OrderByDescending(y => y.CreatedAt).First().Status is "failed" or "canceled").ToList();   // nur, wenn die letzte Pipeline des Branches rot ist
        var failed = agents.Where(a => a.Status == AgentStatus.Failed || (!string.IsNullOrWhiteSpace(a.Error) && a.Status != AgentStatus.Done)).Take(30).ToList();
        var blocked = issues.Where(i => i.Bucket != IssueBucket.Done && BlockedRx().IsMatch(i.Status)).ToList();

        sb.AppendLine($"Projekt {projectLink} · Stand {DateTime.Now:dd.MM.yyyy HH:mm}");
        void Section(string title, int count) => sb.AppendLine($"\n## {title} ({count})");
        Section("Offene Bugs und kritische Tickets", bugs.Count);
        foreach (var i in bugs.OrderByDescending(i => i.Priority)) sb.AppendLine($"- {ObsidianVault.Link(v.TicketId(i.Key), i.Key)} {Esc(i.Summary)} · {i.IssueType} · {i.Priority} · {i.Status}");
        if (blocked.Count > 0) { Section("Blockiert / wartet", blocked.Count); foreach (var i in blocked) sb.AppendLine($"- {ObsidianVault.Link(v.TicketId(i.Key), i.Key)} {Esc(i.Summary)} · {i.Status}"); }
        Section("Rote Pipelines (letzter Lauf je Branch)", red.Count);
        foreach (var x in red)
        {
            var tk = issues.FirstOrDefault(i => KeyIn(i.Key, x.Ref));
            sb.AppendLine($"- [`{x.Ref}` #{x.Id}]({x.WebUrl}) · {x.Status} · {x.CreatedAt:dd.MM. HH:mm}" + (tk != null ? " · " + ObsidianVault.Link(v.TicketId(tk.Key), tk.Key) : ""));
        }
        Section("Fehlgeschlagene Agents", failed.Count);
        foreach (var a in failed)
            sb.AppendLine($"- {a.CreatedAt:dd.MM.} {ObsidianVault.Link(v.AgentId(p.Name, a.CreatedAt, a.Title, a.Id), a.Title)}" + (string.IsNullOrWhiteSpace(a.Ticket) ? "" : " · " + ObsidianVault.Link(v.TicketId(a.Ticket), a.Ticket.Trim().ToUpperInvariant())) +
                          (string.IsNullOrWhiteSpace(a.Error) ? "" : $" · {Esc(OneLine(a.Error!, 160))}"));
        if (model != null)
        {
            var unknown = model.Services.SelectMany(s => s.Calls.Where(c => c.System.Length == 0 && c.Target == null)).ToList();
            if (unknown.Count > 0)
            {
                Section("Aufrufe ohne erkanntes Ziel", unknown.Count);
                foreach (var c in unknown.Take(40)) sb.AppendLine($"- {ObsidianVault.Link(v.ServiceId(p.Name, c.From.App.Name, c.From.Name), c.From.Name)} → `{c.Method} {c.Path}` ({c.File}:{c.Line})");
            }
        }
        var total = bugs.Count + red.Count + failed.Count + blocked.Count;
        v.Write(v.ProblemsId(p.Name),
        [("type", "probleme"), ("tags", new List<string> { "copit", "copit/probleme" }), ("projects", new List<string> { projectLink }), ("offen", total), ("copit_aktualisiert", DateTime.Now.ToString("yyyy-MM-dd HH:mm"))],
        [("probleme", sb.ToString())], $"{p.Name} – Probleme");
        return total;
    }

    private void WriteArchitecture(ObsidianVault v, CopitProject p, ArchModel m, ObsidianResult res)
    {
        var projectLink = ObsidianVault.Link(v.ProjectId(p.Name), p.Name);
        var archLink = ObsidianVault.Link(v.ArchId(p.Name), "Architektur");
        var slug = Slug(p.Name);
        string Svc(ArchService s) => ObsidianVault.Link(v.ServiceId(p.Name, s.App.Name, s.Name), s.Name);
        string App(ArchApp a) => ObsidianVault.Link(v.AppId(p.Name, a.Name), a.Name);
        string Sys(string s) => ObsidianVault.Link(v.SystemId(s), s);
        string Tool(string t) => ObsidianVault.Link(v.ToolId(t), t);
        var byName = m.Services.GroupBy(s => s.Name).ToDictionary(g => g.Key, g => g.First());

        // ---- Services
        foreach (var s in m.Services)
        {
            var usedBy = m.Services.Where(o => o.Uses.Contains(s.Name)).ToList();
            var calledBy = m.Services.SelectMany(o => o.Calls.Where(c => c.Target?.Service == s)).ToList();
            var sb = new StringBuilder();
            sb.AppendLine($"{s.Kind} in {App(s.App)} · `{s.File}:{s.Line}` · {projectLink}");
            if (s.Uses.Count > 0) sb.AppendLine("\n### Nutzt").AppendLine(string.Join("\n", s.Uses.Where(byName.ContainsKey).Select(u => "- " + Svc(byName[u]))));
            if (usedBy.Count > 0) sb.AppendLine("\n### Wird genutzt von").AppendLine(string.Join("\n", usedBy.Select(o => "- " + Svc(o))));
            if (s.Endpoints.Count > 0)
            {
                sb.AppendLine("\n### Stellt bereit (Endpunkte)").AppendLine("| Methode | Pfad | Datei | Aufgerufen von |").AppendLine("|---|---|---|---|");
                foreach (var e in s.Endpoints)
                {
                    var callers = calledBy.Where(c => c.Target == e).Select(c => Svc(c.From)).Distinct();
                    sb.AppendLine(FixRow($"| {e.Method} | `{e.Path}` | {e.File}:{e.Line} | {string.Join(", ", callers)} |"));
                }
            }
            if (s.Calls.Count > 0)
            {
                sb.AppendLine("\n### Greift zu auf (API-Aufrufe)").AppendLine("| Methode | Pfad | Ziel | Datei |").AppendLine("|---|---|---|---|");
                foreach (var c in s.Calls)
                {
                    var target = c.Target != null ? $"{Svc(c.Target.Service)} ({App(c.Target.Service.App)})" : c.System.Length > 0 ? Sys(c.System) : "?";
                    sb.AppendLine(FixRow($"| {c.Method} | `{c.Path}` | {target} | {c.File}:{c.Line} |"));
                }
            }
            if (s.Systems.Count > 0) sb.AppendLine("\n### Externe Systeme").AppendLine(string.Join("\n", s.Systems.Select(x => "- " + Sys(x))));
            if (s.Tools.Count > 0) sb.AppendLine("\n### Startet Werkzeuge").AppendLine(string.Join("\n", s.Tools.Select(x => "- " + Tool(x))));
            v.Write(v.ServiceId(p.Name, s.App.Name, s.Name),
            [
                ("type", "service"), ("tags", new List<string> { "copit", "copit/service", "copit/" + Slug(s.Kind) }), ("kind", s.Kind), ("app", App(s.App)),
                ("projects", new List<string> { projectLink }), ("file", s.File),
                ("uses", s.Uses.Where(byName.ContainsKey).Select(u => Svc(byName[u])).ToList()),
                ("systems", s.Systems.Select(Sys).ToList()), ("tools", s.Tools.Select(Tool).ToList()), ("veraltet", false),
            ],
            [("service", sb.ToString())], s.Name);
        }

        // ---- Applikationen
        foreach (var a in m.Apps)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"{a.Kind} · Ordner `{(a.Dir.Length == 0 ? "/" : a.Dir)}` · {a.Files} Quelldateien · {projectLink} · {archLink}");
            foreach (var g in a.Services.GroupBy(s => s.Kind).OrderBy(g => g.Key))
                sb.AppendLine($"\n### {g.Key} ({g.Count()})").AppendLine(string.Join("\n", g.OrderBy(s => s.Name).Select(s => "- " + Svc(s))));
            var eps = a.Services.SelectMany(s => s.Endpoints).ToList();
            if (eps.Count > 0)
            {
                sb.AppendLine($"\n### Endpunkte ({eps.Count})").AppendLine("| Methode | Pfad | Service |").AppendLine("|---|---|---|");
                foreach (var e in eps.OrderBy(e => e.Path)) sb.AppendLine(FixRow($"| {e.Method} | `{e.Path}` | {Svc(e.Service)} |"));
            }
            var systems = a.Services.SelectMany(s => s.Systems).Concat(a.ConfigSystems.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (systems.Count > 0) sb.AppendLine("\n### Externe Systeme").AppendLine(string.Join("\n", systems.Select(x => "- " + Sys(x) + (a.ConfigSystems.TryGetValue(x, out var key) ? $" (Konfiguration `{key}`)" : ""))));
            var otherApps = a.Services.SelectMany(s => s.Calls).Where(c => c.Target != null && c.Target.Service.App != a).Select(c => c.Target!.Service.App).Distinct().ToList();
            if (otherApps.Count > 0) sb.AppendLine("\n### Ruft andere Applikationen auf").AppendLine(string.Join("\n", otherApps.Select(x => "- " + App(x))));
            v.Write(v.AppId(p.Name, a.Name),
            [("type", "applikation"), ("tags", new List<string> { "copit", "copit/applikation" }), ("kind", a.Kind), ("projects", new List<string> { projectLink }), ("services", a.Services.Count), ("veraltet", false)],
            [("applikation", sb.ToString())], a.Name);
        }

        // ---- Systeme und Werkzeuge (projektübergreifend, je Projekt ein Block)
        foreach (var (sys, svcs) in m.Systems)
        {
            var sb = new StringBuilder($"### {p.Name}\n");
            var calls = svcs.SelectMany(s => s.Calls.Where(c => string.Equals(c.System, sys, StringComparison.OrdinalIgnoreCase))).ToList();
            if (calls.Count > 0)
            {
                sb.AppendLine("| Service | Methode | Pfad | Datei |").AppendLine("|---|---|---|---|");
                foreach (var c in calls) sb.AppendLine(FixRow($"| {Svc(c.From)} | {c.Method} | `{c.Path}` | {c.File}:{c.Line} |"));
            }
            foreach (var s in svcs.Where(s => calls.All(c => c.From != s))) sb.AppendLine($"- {Svc(s)} (Basis-Adresse)");
            foreach (var a in m.Apps.Where(a => a.ConfigSystems.ContainsKey(sys))) sb.AppendLine($"- Konfiguriert in {App(a)}: `{a.ConfigSystems[sys]}`");
            EnsureShared(v, v.SystemId(sys), "system", sys, p.Name, ("projekt-" + slug, sb.ToString()));
        }
        foreach (var (tool, svcs) in m.Tools)
            EnsureShared(v, v.ToolId(tool), "werkzeug", tool, p.Name, ("projekt-" + slug, $"### {p.Name}\n" + string.Join("\n", svcs.Select(s => "- gestartet von " + Svc(s)))));

        // ---- Übersicht mit Mermaid
        var ov = new StringBuilder();
        ov.AppendLine($"{projectLink} · {m.Apps.Count} Applikationen · {m.Services.Count} Services · {m.Systems.Count} externe Systeme · {m.Tools.Count} Werkzeuge · Stand {DateTime.Now:dd.MM.yyyy HH:mm}");
        ov.AppendLine("\n## Applikationen");
        foreach (var a in m.Apps) ov.AppendLine($"- {App(a)} · {a.Kind} · {a.Services.Count} Services · {a.Services.Sum(s => s.Endpoints.Count)} Endpunkte");
        ov.AppendLine("\n## Zugriffe auf externe Systeme").AppendLine("| System | Zugriff durch | Aufrufe |").AppendLine("|---|---|---|");
        foreach (var (sys, svcs) in m.Systems.OrderBy(x => x.Key))
            ov.AppendLine(FixRow($"| {Sys(sys)} | {string.Join(", ", svcs.Take(8).Select(Svc))} | {svcs.Sum(s => s.Calls.Count(c => string.Equals(c.System, sys, StringComparison.OrdinalIgnoreCase)))} |"));
        var internalCalls = m.Services.SelectMany(s => s.Calls.Where(c => c.Target != null)).ToList();
        if (internalCalls.Count > 0)
        {
            ov.AppendLine("\n## Aufrufe zwischen Applikationen").AppendLine("| Von | Aufruf | Nach |").AppendLine("|---|---|---|");
            foreach (var c in internalCalls.Take(80)) ov.AppendLine(FixRow($"| {Svc(c.From)} | {c.Method} `{c.Path}` | {Svc(c.Target!.Service)} |"));
        }
        ov.AppendLine("\n## Diagramm").AppendLine(Mermaid(m));
        v.Write(v.ArchId(p.Name),
        [("type", "architektur"), ("tags", new List<string> { "copit", "copit/architektur" }), ("projects", new List<string> { projectLink }), ("apps", m.Apps.Count), ("services", m.Services.Count), ("veraltet", false)],
        [("architektur", ov.ToString())], $"{p.Name} – Architektur");

        res.Apps = m.Apps.Count; res.Services = m.Services.Count; res.Systems = m.Systems.Count;
    }

    private static string Mermaid(ArchModel m)
    {
        static string Id(string s) => "n" + ObsidianVault.StableId(s)[..10];
        static string Lbl(string s) => s.Replace("\"", "'");
        var interesting = m.Services.Where(s => s.Uses.Count > 0 || s.Calls.Count > 0 || s.Systems.Count > 0 || s.Endpoints.Count > 0 || m.Services.Any(o => o.Uses.Contains(s.Name))).Take(60).ToHashSet();
        var sb = new StringBuilder("```mermaid\nflowchart LR\n");
        foreach (var a in m.Apps)
        {
            var svcs = a.Services.Where(interesting.Contains).ToList();
            if (svcs.Count == 0) continue;
            sb.AppendLine($"  subgraph {Id("app:" + a.Name)}[\"{Lbl(a.Name)}\"]");
            foreach (var s in svcs) sb.AppendLine($"    {Id(s.Key)}[\"{Lbl(s.Name)}\"]");
            sb.AppendLine("  end");
        }
        var byName = m.Services.GroupBy(s => s.Name).ToDictionary(g => g.Key, g => g.First());
        var edges = new HashSet<string>();
        foreach (var s in interesting)
        {
            foreach (var u in s.Uses) if (byName.TryGetValue(u, out var t) && interesting.Contains(t)) edges.Add($"  {Id(s.Key)} --> {Id(t.Key)}");
            foreach (var c in s.Calls.Where(c => c.Target != null && interesting.Contains(c.Target.Service))) edges.Add($"  {Id(s.Key)} -. \"{c.Method}\" .-> {Id(c.Target!.Service.Key)}");
            foreach (var sys in s.Systems) { edges.Add($"  {Id("sys:" + sys)}[(\"{Lbl(sys)}\")]"); edges.Add($"  {Id(s.Key)} ==> {Id("sys:" + sys)}"); }
        }
        foreach (var e in edges.Take(250)) sb.AppendLine(e);
        return sb.Append("```").ToString();
    }

    private static void EnsureShared(ObsidianVault v, string id, string type, string title, string project, params (string Key, string Content)[] blocks)
    {
        var projectLink = ObsidianVault.Link(v.ProjectId(project), project);
        v.Write(id, [("type", type), ("tags", new List<string> { "copit", "copit/" + type }), ("projects", new List<string> { projectLink })], blocks, title,
            type == "system" ? "Externes System – welche Projekte und Services darauf zugreifen und wofür." : "Werkzeug – welche Projekte und Services es nutzen.");
    }

    // ======================================================================== Daten

    /// <summary>Commits aller Branches im Zeitraum mit Dateien und Ticket-Keys (aus Betreff und Refs).</summary>
    public async Task<List<DocCommit>> CommitsAsync(string repo, int days, CancellationToken ct)
    {
        const char Rs = '\u001e', Us = '\u001f';
        var r = await git.RunAsync(repo, ct, "log", "--all", $"--since={Math.Max(1, days)}.days", "--date=iso-strict",
            $"--pretty=format:{Rs}%H{Us}%an{Us}%ad{Us}%s{Us}%D", "--name-only", "-n", "3000");
        var outp = new List<DocCommit>();
        foreach (var block in r.StdOut.Replace("\r", "").Split(Rs, StringSplitOptions.RemoveEmptyEntries))
        {
            var lines = block.Split('\n');
            var head = lines[0].Split(Us);
            if (head.Length < 4) continue;
            DateTime.TryParse(head[2], Inv, DateTimeStyles.None, out var date);
            var keys = KeyRx().Matches((head[3] + " " + (head.Length > 4 ? head[4] : "")).ToUpperInvariant()).Select(m => m.Value).Distinct().ToList();
            outp.Add(new DocCommit(head[0], head[1], date, head[3], [.. lines.Skip(1).Where(l => l.Trim().Length > 0).Select(l => l.Trim())], keys));
        }
        return outp;
    }

    /// <summary>Vom Agent geänderte Dateien: Diff ab dem Start-Commit (inkl. nicht committeter Änderungen).</summary>
    private async Task<List<string>> AgentFilesAsync(ChatSession a, CancellationToken ct)
    {
        var dir = !string.IsNullOrWhiteSpace(a.Cwd) && Directory.Exists(a.Cwd) ? a.Cwd : data.Project(a.ProjectId)?.SourceFolder;
        if (string.IsNullOrWhiteSpace(dir) || !GitService.IsRepo(dir) || string.IsNullOrWhiteSpace(a.BaseSha)) return [];
        try
        {
            var r = await git.RunAsync(dir, ct, "diff", "--name-only", a.BaseSha!);
            return [.. r.StdOut.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct()];
        }
        catch { return []; }
    }

    // ======================================================================== Helfer

    private static bool KeyIn(string key, string? text) =>
        !string.IsNullOrEmpty(text) && Regex.IsMatch(text, @"(?<![A-Za-z0-9])" + Regex.Escape(key) + @"(?![0-9])", RegexOptions.IgnoreCase);

    public static string Slug(string s)
    {
        var x = Regex.Replace(s.ToLowerInvariant().Replace('.', '-'), "[^a-z0-9äöüß\\-]+", "-");
        x = Regex.Replace(x, "-{2,}", "-").Trim('-');
        return x.Length == 0 ? "x" : x;
    }

    private static string Esc(string? s) => (s ?? "").Replace("\r", "").Replace("|", "/").Replace("[[", "[ [").Trim();
    private static string OneLine(string s, int max) { var t = Regex.Replace(s, @"\s+", " ").Trim(); return t.Length > max ? t[..max] + " …" : t; }
    private static string Quote(string s, int max) { var t = s.Trim(); if (t.Length > max) t = t[..max] + " …"; return string.Join("\n", t.Split('\n').Select(l => "> " + l.TrimEnd())); }

    /// <summary>Tabellenzeile: „|“ in Wikilinks maskieren, damit Obsidian die Spalten nicht zerreißt.</summary>
    private static string FixRow(string row) => Regex.Replace(row, @"\[\[([^\]|]*)\|([^\]]*)\]\]", m => $"[[{m.Groups[1].Value}\\|{m.Groups[2].Value}]]");

    [GeneratedRegex(@"\b[A-Z][A-Z0-9]+-\d+\b")] private static partial Regex KeyRx();
    [GeneratedRegex(@"^[A-Z][A-Z0-9]+-\d+$")] private static partial Regex ProjectKeyRx();
    [GeneratedRegex(@"bug|fehler|defect|incident|störung|critical|kritisch|blocker|highest", RegexOptions.IgnoreCase)] private static partial Regex BugRx();
    [GeneratedRegex(@"block|wartet|waiting|on hold|pausiert", RegexOptions.IgnoreCase)] private static partial Regex BlockedRx();
}
