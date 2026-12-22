using Copit.Core.Ai;
using Copit.Core.Models;
using Copit.Core.Services;

namespace Copit.Services;

/// <summary>
/// Führt Agent-Teams aus: Du sprichst mit dem Leiter (eine normale Session). Endet eine Antwort des Leiters mit
/// &lt;auftrag&gt;-Blöcken, startet bzw. setzt Copit die Sessions der Mitglieder fort, wartet auf ihre Antworten
/// und gibt sie dem Leiter als Ergebnisse zurück – bis der Leiter ohne Aufträge antwortet oder das Rundenlimit erreicht ist.
/// </summary>
public class TeamService
{
    /// <summary>Anzeige-Text der Ergebnis-Nachricht an den Leiter (daran erkennt Copit eigene Runden).</summary>
    public const string ResultsMarker = "Team-Ergebnisse";

    private readonly SessionManager _mgr;
    private readonly DataService _data;
    private readonly SettingsService _settings;
    private readonly ToastService _toast;
    private readonly HashSet<string> _attached = [];
    private readonly HashSet<string> _busy = [];

    /// <summary>Etwas am Team-Zustand hat sich geändert (Auftrag gestartet/fertig).</summary>
    public event Action? Changed;

    public TeamService(SessionManager mgr, DataService data, SettingsService settings, ToastService toast)
    {
        _mgr = mgr; _data = data; _settings = settings; _toast = toast;
        _mgr.AgentsChanged += AttachAll;
        AttachAll();
    }

    public List<AgentTeam> Teams => _data.Teams.Value.Teams;
    public AgentTeam? Team(string? id) => Teams.FirstOrDefault(t => t.Id == id);
    public void Save() { _data.Teams.Save(); Changed?.Invoke(); }

    /// <summary>Läuft gerade eine Team-Runde (Mitglieder arbeiten) für diese Leiter-Session?</summary>
    public bool IsDelegating(string leadSessionId) { lock (_busy) return _busy.Contains(leadSessionId); }

    /// <summary>Leiter-Sessions eines Teams (neueste zuerst).</summary>
    public List<ChatSession> LeadSessions(string teamId) =>
        [.. _mgr.Agents.Where(s => s.TeamId == teamId && s.IsTeamLead).OrderByDescending(s => s.UpdatedAt)];

    /// <summary>Sessions der Mitglieder zu einer Leiter-Session.</summary>
    public List<ChatSession> MemberSessions(string leadSessionId) =>
        [.. _mgr.Agents.Where(s => s.TeamLeadSessionId == leadSessionId)];

    /// <summary>Neues Gespräch mit dem Leiter des Teams im Projekt starten.</summary>
    public async Task<SessionHost> StartAsync(AgentTeam team, CopitProject project, string? ticket = null)
    {
        var lead = team.Lead ?? throw new InvalidOperationException("Das Team hat noch keinen Leiter.");
        if (!team.Workers.Any()) throw new InvalidOperationException("Das Team hat noch keine Mitglieder.");
        var h = await _mgr.CreateAgentAsync(project, $"{team.Name} · {lead.Name}", ticket, null, lead.Mode,
            lead.Provider ?? project.Provider ?? _settings.Settings.Ai.DefaultProvider, lead.Model, worktree: false);
        h.Session.TeamId = team.Id;
        h.Session.MemberId = lead.Id;
        h.Session.RolePrompt = TeamProtocol.LeadPrompt(team);
        h.Save();
        Attach(h);
        _mgr.RaiseAgentsChanged();
        return h;
    }

    private void AttachAll()
    {
        foreach (var s in _mgr.Agents.Where(s => s.IsTeamLead).ToList()) Attach(_mgr.Host(s));
    }

    private void Attach(SessionHost lead)
    {
        lock (_attached) if (!_attached.Add(lead.Session.Id)) return;
        lead.RunFinished += () => _ = OnLeadFinishedAsync(lead);
    }

    private async Task OnLeadFinishedAsync(SessionHost lead)
    {
        var s = lead.Session;
        var team = Team(s.TeamId);
        if (team == null || s.Error is { Length: > 0 }) return;
        // Rollenbeschreibung aktuell halten (Team kann sich seit dem Start geändert haben)
        s.RolePrompt = TeamProtocol.LeadPrompt(team);

        var last = lead.Messages.LastOrDefault(m => m.IsAssistant && !m.IsSub)?.Text ?? "";
        var (orders, unknown) = TeamProtocol.Parse(last, team);
        if (orders.Count == 0 && unknown.Count == 0) return;

        // Wie viele Runden hat der Leiter seit deiner letzten Nachricht schon selbst angestoßen?
        var rounds = s.Messages.Where(m => m.Role == ChatRole.User).Reverse().TakeWhile(m => m.Text.StartsWith(ResultsMarker)).Count();
        if (rounds >= Math.Max(1, team.MaxRounds))
        {
            lead.AddSystem($"Team angehalten: {rounds} Runden ohne deine Rückmeldung (Limit {team.MaxRounds}). Schreib dem Leiter, wie es weitergehen soll.");
            lead.Save();
            return;
        }

        lock (_busy) _busy.Add(s.Id);
        Changed?.Invoke();
        try
        {
            if (orders.Count > 0)
                lead.AddSystem("Aufträge: " + string.Join(" · ", orders.Select(o => $"{o.Member.Name} ({o.Member.Role})")));
            var results = new List<TeamResult>();
            if (team.Parallel)
                results.AddRange(await Task.WhenAll(orders.Select(o => RunOrderAsync(team, lead, o))));
            else
                foreach (var o in orders) results.Add(await RunOrderAsync(team, lead, o));

            var names = string.Join(", ", results.Select(r => r.Member.Name));
            var display = $"{ResultsMarker}: {(names.Length > 0 ? names : "keine")}";
            await MainThread.InvokeOnMainThreadAsync(() => lead.SendAsync(TeamProtocol.FormatResults(results, unknown), display));
        }
        catch (Exception e)
        {
            lead.AddSystem("Team-Runde fehlgeschlagen: " + e.Message);
            _toast.Error(e, "Team");
        }
        finally
        {
            lock (_busy) _busy.Remove(s.Id);
            Changed?.Invoke();
        }
    }

    private async Task<TeamResult> RunOrderAsync(AgentTeam team, SessionHost lead, TeamOrder order)
    {
        var m = order.Member;
        try
        {
            var host = await MemberHostAsync(team, lead, m);
            // Läuft das Mitglied noch (z. B. von Hand angestoßen), erst abwarten
            if (host.IsRunning)
            {
                var done = new TaskCompletionSource();
                void Finished() => done.TrySetResult();
                host.RunFinished += Finished;
                if (host.IsRunning) await done.Task;
                host.RunFinished -= Finished;
            }
            host.Session.RolePrompt = TeamProtocol.MemberPrompt(team, m);
            host.Session.Error = null;
            var before = host.Messages.Count;
            Changed?.Invoke();
            await MainThread.InvokeOnMainThreadAsync(() => { Sync(host, m, lead.Project); return host.SendAsync($"Auftrag von {team.Lead?.Name ?? "deinem Teamleiter"}:\n\n{order.Task}"); });

            var (rawAnswer, deniedCmds) = LastAnswer(host, before);
            var answer = QuestionParser.Extract(rawAnswer).CleanText;
            var st = host.Session.Status switch
            {
                AgentStatus.Failed => "fehlgeschlagen",
                AgentStatus.NeedInput when host.Denials.Count > 0 => "wartet auf Freigabe",
                AgentStatus.NeedInput => "hat Rückfragen",
                _ when host.Session.Error == "Abgebrochen" => "abgebrochen",
                _ when deniedCmds.Count > 0 => "teilweise – Befehle abgelehnt",
                _ => "fertig",
            };
            if (deniedCmds.Count > 0)
                answer += "\n\nNicht erlaubte Befehle (der Nutzer kann im Team-Editor „Terminal-Befehle erlauben“ einschalten): " +
                          string.Join(", ", deniedCmds);
            if (host.Session.Error is { Length: > 0 } err && st != "fertig") answer += "\n\nFehler: " + err;
            return new TeamResult(m, st, answer);
        }
        catch (Exception e)
        {
            return new TeamResult(m, "fehlgeschlagen", e.Message);
        }
        finally { Changed?.Invoke(); }
    }

    // ================================================================ Team-Chat

    private readonly Dictionary<string, HashSet<string>> _typing = [];
    private readonly Dictionary<string, SemaphoreSlim> _chatGates = [];

    /// <summary>Im Team-Chat hat sich etwas getan (Team-ID).</summary>
    public event Action<string>? ChatChanged;

    public List<TeamChatMessage> Chat(string teamId)
    {
        var chats = _data.Teams.Value.Chats;
        if (!chats.TryGetValue(teamId, out var list)) chats[teamId] = list = [];
        return list;
    }

    /// <summary>Mitglieder, die gerade schreiben.</summary>
    public List<string> Typing(string teamId) { lock (_typing) return _typing.TryGetValue(teamId, out var t) ? [.. t] : []; }

    public CopitProject? ChatProject(AgentTeam team) =>
        _data.Projects.Value.Projects.FirstOrDefault(p => p.Id == team.ChatProjectId)
        ?? _data.Projects.Value.Projects.OrderByDescending(p => p.LastOpened).FirstOrDefault();

    public void ClearChat(AgentTeam team)
    {
        Chat(team.Id).Clear();
        _data.Teams.Save();
        ChatChanged?.Invoke(team.Id);
    }

    private void AddChat(AgentTeam team, TeamChatMessage m)
    {
        var list = Chat(team.Id);
        lock (list)
        {
            list.Add(m);
            if (list.Count > 400) list.RemoveRange(0, list.Count - 400);
        }
        _data.Teams.Save();
        ChatChanged?.Invoke(team.Id);
    }

    private void SetTyping(string teamId, string memberId, bool on)
    {
        lock (_typing)
        {
            if (!_typing.TryGetValue(teamId, out var t)) _typing[teamId] = t = [];
            if (on) t.Add(memberId); else t.Remove(memberId);
        }
        ChatChanged?.Invoke(teamId);
    }

    /// <summary>
    /// Deine Nachricht in den Team-Chat. Es antworten die Erwähnten (@Name, @alle), sonst der Leiter.
    /// Erwähnt ein Mitglied in seiner Antwort einen Kollegen, antwortet der auch (höchstens <see cref="TeamChatProtocol.MaxChain"/> Mal).
    /// </summary>
    public async Task PostAsync(AgentTeam team, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        AddChat(team, new TeamChatMessage { Text = text.Trim() });
        var project = ChatProject(team);
        if (project == null) { AddChat(team, new TeamChatMessage { MemberId = TeamChatMessage.System, Text = "Lege zuerst ein Projekt an – das Team braucht Code, über den es reden kann." }); return; }

        SemaphoreSlim? gate;
        lock (_chatGates) if (!_chatGates.TryGetValue(team.Id, out gate)) _chatGates[team.Id] = gate = new SemaphoreSlim(1, 1);
        await gate.WaitAsync();
        try
        {
            var queue = new Queue<TeamMember>(TeamChatProtocol.Recipients(text, team));
            var answered = new HashSet<string>();
            var chain = 0;
            while (queue.Count > 0)
            {
                var m = queue.Dequeue();
                if (!answered.Add(m.Id)) continue;
                var reply = await ChatReplyAsync(team, m, project);
                if (reply == null) continue;
                AddChat(team, new TeamChatMessage { MemberId = m.Id, Text = reply });
                foreach (var other in TeamChatProtocol.Mentions(reply, team).Members.Where(o => o != m && !answered.Contains(o.Id)))
                    if (chain++ < TeamChatProtocol.MaxChain) queue.Enqueue(other);
            }
        }
        finally { gate.Release(); }
    }

    private async Task<string?> ChatReplyAsync(AgentTeam team, TeamMember m, CopitProject project)
    {
        SetTyping(team.Id, m.Id, true);
        try
        {
            var host = await ChatHostAsync(team, m, project);
            if (host.IsRunning)
            {
                var done = new TaskCompletionSource();
                void Finished() => done.TrySetResult();
                host.RunFinished += Finished;
                if (host.IsRunning) await done.Task;
                host.RunFinished -= Finished;
            }
            host.Session.RolePrompt = TeamChatProtocol.RolePrompt(team, m);
            List<TeamChatMessage> snapshot;
            var list = Chat(team.Id);
            lock (list) snapshot = [.. list];
            var before = host.Messages.Count;
            await MainThread.InvokeOnMainThreadAsync(() => { Sync(host, m, project); return host.SendAsync(TeamChatProtocol.Prompt(team, m, snapshot)); });

            var (raw, denied) = LastAnswer(host, before);
            var answer = TeamChatProtocol.Clean(raw, m);
            if (denied.Count > 0)
                answer += (answer.Length > 0 ? "\n\n" : "") + CopilotOutput.DeniedNote(denied);
            if (answer.Length == 0)
            {
                AddChat(team, new TeamChatMessage { MemberId = TeamChatMessage.System, Text = $"{m.Name} konnte nicht antworten{(host.Session.Error is { Length: > 0 } e ? ": " + e : ".")}" });
                return null;
            }
            return answer;
        }
        catch (Exception e)
        {
            AddChat(team, new TeamChatMessage { MemberId = TeamChatMessage.System, Text = $"{m.Name} konnte nicht antworten: {e.Message}" });
            return null;
        }
        finally { SetTyping(team.Id, m.Id, false); }
    }

    /// <summary>Modus, Anbieter und Modell der Session an das Mitglied angleichen (es kann seit dem Anlegen geändert worden sein).</summary>
    private void Sync(SessionHost h, TeamMember m, CopitProject? project)
    {
        h.Mode = m.Mode;
        h.Provider = m.Provider ?? project?.Provider ?? _settings.Settings.Ai.DefaultProvider;
        h.Model = m.Model;
        h.Session.AllowedTools.RemoveAll(t => TeamProtocol.ManagedTools.Contains(t));
        h.Session.AllowedTools.AddRange(TeamProtocol.AllowedTools(m));
    }

    /// <summary>Letzte Antwort seit <paramref name="before"/> – bei Copilot ohne Werkzeug-Protokoll, plus abgelehnte Befehle.</summary>
    private static (string Text, List<string> Denied) LastAnswer(SessionHost host, int before)
    {
        var raw = host.Messages.Skip(before).LastOrDefault(x => x.IsAssistant && !x.IsSub)?.Text ?? "";
        if (host.Provider != AiProvider.Copilot) return (raw, [.. host.Denials.Select(d => d.ToolName).Distinct()]);
        var (answer, denied) = CopilotOutput.Parse(raw);
        return (answer, denied);
    }

    /// <summary>Chat-Session eines Mitglieds (pro Projekt eine, damit es den Faden behält).</summary>
    public SessionHost? ChatHost(AgentTeam team, TeamMember m, CopitProject project) =>
        _mgr.Agents.FirstOrDefault(x => x.TeamChat && x.TeamId == team.Id && x.MemberId == m.Id && x.ProjectId == project.Id) is { } s ? _mgr.Host(s) : null;

    private async Task<SessionHost> ChatHostAsync(AgentTeam team, TeamMember m, CopitProject project)
    {
        if (ChatHost(team, m, project) is { } existing) return existing;
        var h = await _mgr.CreateAgentAsync(project, $"Team-Chat · {m.Name}", null, null, m.Mode,
            m.Provider ?? project.Provider ?? _settings.Settings.Ai.DefaultProvider, m.Model, worktree: false);
        h.Session.TeamChat = true;
        h.Session.TeamId = team.Id;
        h.Session.MemberId = m.Id;
        h.Session.RolePrompt = TeamChatProtocol.RolePrompt(team, m);
        h.Save();
        return h;
    }

    /// <summary>Session des Mitglieds zu dieser Leiter-Session – wird über Runden wiederverwendet, damit es den Faden behält.</summary>
    private async Task<SessionHost> MemberHostAsync(AgentTeam team, SessionHost lead, TeamMember m)
    {
        var existing = _mgr.Agents.FirstOrDefault(x => x.TeamLeadSessionId == lead.Session.Id && x.MemberId == m.Id);
        if (existing != null) return _mgr.Host(existing);
        var project = lead.Project ?? throw new InvalidOperationException("Projekt der Leiter-Session nicht gefunden.");
        var h = await _mgr.CreateAgentAsync(project, $"{team.Name} · {m.Name} ({m.Role})", lead.Session.Ticket, null, m.Mode,
            m.Provider ?? project.Provider ?? _settings.Settings.Ai.DefaultProvider, m.Model, worktree: false);
        // Alle arbeiten im Ordner des Leiters (gleicher Branch/Worktree)
        h.Session.Cwd = lead.Session.Cwd ?? project.SourceFolder;
        h.Session.Branch = lead.Session.Branch;
        h.Session.TeamId = team.Id;
        h.Session.MemberId = m.Id;
        h.Session.TeamLeadSessionId = lead.Session.Id;
        h.Session.RolePrompt = TeamProtocol.MemberPrompt(team, m);
        h.Save();
        _mgr.RaiseAgentsChanged();
        return h;
    }
}
