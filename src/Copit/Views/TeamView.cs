using Copit.Core.Ai;
using Copit.Core.Models;
using Copit.Core.Services;
using Copit.Services;
using Microsoft.Maui.Controls.Shapes;
using static Copit.Views.Ui;

namespace Copit.Views;

/// <summary>
/// Team: eigene Agents zu einem Team zusammenstellen (Leiter + Mitglieder mit Rollen, Anbieter, Modell, Modus),
/// als Organigramm mit Live-Status ansehen und mit dem Leiter sprechen, der die Arbeit verteilt.
/// </summary>
public class TeamView : ContentView, IActivatable
{
    private const double ColWidth = 214;

    private readonly TeamService _teams;
    private readonly SessionManager _mgr;
    private readonly DataService _data;
    private readonly NavigationService _nav;
    private readonly ToastService _toast;
    private readonly VerticalStackLayout _root = new() { Spacing = 18, Padding = new Thickness(26, 22, 26, 30) };
    private readonly Grid _overlay = new() { IsVisible = false, BackgroundColor = Color.FromArgb("#D0100C0A"), ZIndex = 10 };
    private string? _teamId;
    private string? _leadSessionId;
    private bool _visible;
    private IDispatcherTimer? _timer;
    private string _tab = "chart";
    // Team-Chat: bleibt beim Neuzeichnen erhalten (Eingabe/Scroll-Position)
    private string? _chatTeamId;
    private View? _chatPanel;
    private readonly VerticalStackLayout _chatList = new() { Spacing = 10, Padding = new Thickness(4, 4, 12, 4) };
    private readonly ScrollView _chatScroll = new() { HeightRequest = 470 };
    private readonly Label _typing = new() { FontSize = 11.5, TextColor = Colors.Gray, FontAttributes = FontAttributes.Italic, IsVisible = false };
    private Entry? _chatInput;
    private int _chatCount = -1;

    public TeamView(TeamService teams, SessionManager mgr, DataService data, NavigationService nav, ToastService toast)
    {
        _teams = teams; _mgr = mgr; _data = data; _nav = nav; _toast = toast;
        BackgroundColor = C("Bg");
        Content = new Grid { Children = { new ScrollView { Content = _root }, _overlay } };
        mgr.AgentsChanged += () => { if (_visible) Refresh(); };
        teams.Changed += () => MainThread.BeginInvokeOnMainThread(() => { if (_visible) Refresh(); });
        teams.ChatChanged += id => MainThread.BeginInvokeOnMainThread(() => { if (_visible && _tab == "chat" && id == _chatTeamId) RenderChat(); });
        _chatScroll.Content = _chatList;
        nav.Navigated += (r, _) => { _visible = r == Routes.Team; if (!_visible) _timer?.Stop(); };
    }

    public void OnActivated(object? parameter)
    {
        _visible = true;
        if (parameter is string id && _teams.Team(id) != null) _teamId = id;
        Render();
        _timer ??= Dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(2);
        _timer.Tick -= Tick;
        _timer.Tick += Tick;
        _timer.Start();
    }

    private void Tick(object? s, EventArgs e) { if (_visible && !_overlay.IsVisible && _mgr.RunningCount > 0) Refresh(); }

    /// <summary>Im Chat-Tab nur die Nachrichten auffrischen – sonst ginge die Eingabe verloren.</summary>
    private void Refresh() { if (_tab == "chat" && _chatPanel != null) RenderChat(); else Render(); }

    private AgentTeam? Current => _teams.Team(_teamId) ?? _teams.Teams.FirstOrDefault();

    // ================================================================ Seite

    private void Render()
    {
        _root.Children.Clear();
        _root.Add(Row(
            (Stack(3, Caption("Agents"), H1("Team"),
                Wrap("Stell dir dein Team aus Agents zusammen und gib jedem eine Rolle. Du sprichst nur mit dem Leiter – er verteilt Aufträge an die Mitglieder, prüft ihre Ergebnisse und berichtet dir.", 12.5, "Muted")), Star),
            (Ghost("+ Team", NewTeam), Auto)));

        var team = Current;
        if (team == null)
        {
            _root.Add(Card(Stack(10, Wrap("Noch kein Team angelegt.", 13, "Text2"), Primary("Team anlegen", NewTeam)), new Thickness(18)));
            return;
        }
        _teamId = team.Id;

        if (_teams.Teams.Count > 1)
            _root.Add(Seg(_teams.Teams.Select(t => (t.Id, t.Name)), team.Id, id => { _teamId = id; _leadSessionId = null; Render(); }));

        var leads = _teams.LeadSessions(team.Id);
        var active = leads.FirstOrDefault(l => l.Id == _leadSessionId) ?? leads.FirstOrDefault();
        _leadSessionId = active?.Id;

        // Kopf des Teams
        var lead = team.Lead;
        _root.Add(Row(
            (Stack(3, H2(team.Name), Wrap(team.Description.Length > 0 ? team.Description : $"{team.Members.Count} Mitglieder · Aufträge {(team.Parallel ? "parallel" : "nacheinander")}", 12, "Muted")), Star),
            (HStack(8,
                IconBtn("sliders", () => EditTeam(team), "Team-Einstellungen"),
                Primary(lead != null ? $"Mit {lead.Name} sprechen" : "Mit dem Leiter sprechen", () => StartTalk(team))), Auto)));

        var unread = _teams.Typing(team.Id).Count > 0 ? " ·  schreibt…" : "";
        _root.Add(Seg([("chart", "Organigramm & Aufträge"), ("chat", "Team-Chat" + unread)], _tab, k => { _tab = k; Render(); }));
        if (_tab == "chat")
        {
            _root.Add(ChatPanel(team));
            RenderChat();
            return;
        }
        _root.Add(Chart(team, active));
        _root.Add(Conversations(team, leads, active));
    }

    // ================================================================ Team-Chat

    private View ChatPanel(AgentTeam team)
    {
        if (_chatPanel != null && _chatTeamId == team.Id) return _chatPanel;
        _chatTeamId = team.Id;
        _chatCount = -1;

        var projects = _data.Projects.Value.Projects.OrderByDescending(p => p.LastOpened).ToList();
        var project = _teams.ChatProject(team);
        var head = Row(
            (Stack(2, Text("Team-Chat", 14, "Text", true),
                Wrap($"Ideen, Fixes, kurze Fragen. @Name spricht jemanden direkt an – ohne @ antwortet {team.Lead?.Name ?? "der Leiter"} und gibt an die zuständige Person weiter.", 11.5, "Muted")), Star),
            (Stack(2, Caption("Code aus Projekt"), projects.Count == 0 ? Text("kein Projekt", 12, "Muted")
                : Pick(projects.Select(p => p.Name).ToList(), Math.Max(0, projects.FindIndex(p => p.Id == project?.Id)), i =>
                {
                    team.ChatProjectId = projects[i].Id;
                    _teams.Save();
                }, 200)), Auto),
            (IconBtn("trash", async () =>
            {
                if (await Dialogs.Confirm("Chat leeren?", "Der Verlauf im Team-Chat wird gelöscht. Die Sessions der Mitglieder bleiben.", "Leeren")) _teams.ClearChat(team);
            }, "Verlauf leeren"), Auto));

        var mentions = HStack(6, Caption("Ansprechen:"));
        foreach (var m in team.Members)
            mentions.Add(Chip("@" + m.Name, () => Mention(m.Name)));

        _chatInput = new Entry
        {
            Placeholder = $"Schreib deinem Team… (Enter sendet)", FontSize = 13.5, TextColor = C("Text"), PlaceholderColor = C("Muted"),
            BackgroundColor = Colors.Transparent, HorizontalOptions = LayoutOptions.Fill,
        };
        _chatInput.Completed += (_, _) => Send(team);
        var inputBox = new Border
        {
            Content = _chatInput, Padding = new Thickness(10, 2), BackgroundColor = C("Card"), Stroke = C("Line"),
            StrokeShape = new RoundRectangle { CornerRadius = 8 },
        };
        var input = Row((inputBox, Star), (Primary("Senden", () => Send(team)), Auto));

        _typing.TextColor = C("Muted");
        var panel = Card(Stack(12, head, Line(), _chatScroll, _typing, mentions, input), new Thickness(18, 16));
        return _chatPanel = panel;
    }

    private void Mention(string name)
    {
        if (_chatInput == null) return;
        var t = _chatInput.Text ?? "";
        _chatInput.Text = (t.Length > 0 && !t.EndsWith(' ') ? t + " " : t) + "@" + name + " ";
        _chatInput.Focus();
        _chatInput.CursorPosition = _chatInput.Text.Length;
    }

    private void Send(AgentTeam team)
    {
        var text = _chatInput?.Text?.Trim();
        if (string.IsNullOrEmpty(text)) return;
        _chatInput!.Text = "";
        _ = _teams.PostAsync(team, text);
    }

    private void RenderChat()
    {
        var team = _teams.Team(_chatTeamId);
        if (team == null) return;
        var chat = _teams.Chat(team.Id).ToList();
        var typing = _teams.Typing(team.Id).Select(id => team.Member(id)?.Name).Where(n => n != null).ToList();
        _typing.Text = typing.Count switch { 0 => "", 1 => $"{typing[0]} schreibt…", _ => $"{string.Join(", ", typing)} schreiben…" };
        _typing.IsVisible = typing.Count > 0;
        if (chat.Count == _chatCount) return;
        _chatCount = chat.Count;

        _chatList.Children.Clear();
        if (chat.Count == 0)
            _chatList.Add(Wrap($"Noch still hier. Frag zum Beispiel: „@{team.Workers.FirstOrDefault()?.Name ?? "Ben"} was hältst du von …?“ oder einfach „Ideen, wie wir … schneller machen?“", 12.5, "Muted"));
        DateTime? lastDay = null;
        foreach (var m in chat.TakeLast(150))
        {
            if (lastDay != m.Time.Date)
            {
                lastDay = m.Time.Date;
                _chatList.Add(new Label { Text = m.Time.Date == DateTime.Today ? "Heute" : m.Time.ToString("dddd, dd.MM."), FontSize = 11, TextColor = C("Muted"), HorizontalOptions = LayoutOptions.Center });
            }
            _chatList.Add(Bubble(team, m));
        }
        Dispatcher.Dispatch(async () =>
        {
            await Task.Delay(50);
            if (_chatList.Children.LastOrDefault() is Element last) await _chatScroll.ScrollToAsync(last, ScrollToPosition.End, false);
        });
    }

    private View Bubble(AgentTeam team, TeamChatMessage m)
    {
        if (m.IsSystem)
            return new Label { Text = m.Text, FontSize = 11.5, TextColor = C("Muted"), HorizontalOptions = LayoutOptions.Center, HorizontalTextAlignment = TextAlignment.Center, LineBreakMode = LineBreakMode.WordWrap };
        var text = new Label { Text = m.Text, FontSize = 13, TextColor = C("Text"), LineBreakMode = LineBreakMode.WordWrap };
        if (m.IsUser)
        {
            var b = new Border
            {
                Content = Stack(3, text, new Label { Text = m.Time.ToString("HH:mm"), FontSize = 10, TextColor = C("Muted"), HorizontalOptions = LayoutOptions.End }),
                Padding = new Thickness(12, 8), BackgroundColor = C("AccentSoft"), StrokeThickness = 0,
                StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(12, 12, 12, 2) },
                HorizontalOptions = LayoutOptions.End, MaximumWidthRequest = 640, Margin = new Thickness(80, 0, 0, 0),
            };
            return b;
        }
        var member = team.Member(m.MemberId);
        var color = member != null ? AvatarColor(member) : C("Muted");
        var avatar = new Border
        {
            WidthRequest = 30, HeightRequest = 30, BackgroundColor = color, StrokeThickness = 0, VerticalOptions = LayoutOptions.Start,
            StrokeShape = new RoundRectangle { CornerRadius = 15 },
            Content = new Label { Text = member?.Initials ?? "?", TextColor = Colors.White, FontSize = 11.5, FontAttributes = FontAttributes.Bold, HorizontalOptions = LayoutOptions.Center, VerticalOptions = LayoutOptions.Center },
        };
        var name = new Label { Text = member?.Name ?? "Ehemaliges Mitglied", FontSize = 12.5, FontAttributes = FontAttributes.Bold, TextColor = color };
        var meta = Text($"{(member == team.Lead ? "Leitung" : member?.Role ?? "")} · {m.Time:HH:mm}", 10.5, "Muted");
        View header = HStack(8, name, meta);
        if (member != null && _teams.ChatProject(team) is { } project && _teams.ChatHost(team, member, project) is { } h)
            header = OnTap(Hover(header), () => _nav.Go(Routes.Session, h));
        var bubble = new Border
        {
            Content = Stack(3, header, text), Padding = new Thickness(12, 8), BackgroundColor = C("Card"), Stroke = C("LineSoft"),
            StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(12, 12, 2, 12) }, MaximumWidthRequest = 680,
            HorizontalOptions = LayoutOptions.Start,
        };
        return Row((avatar, Px(40)), (bubble, Star));
    }

    // ================================================================ Organigramm

    private View Chart(AgentTeam team, ChatSession? active)
    {
        var workers = team.Workers.ToList();
        var cols = workers.Count + 1; // + „Mitglied hinzufügen“
        var width = cols * ColWidth;
        var members = active != null ? _teams.MemberSessions(active.Id) : [];

        var chart = new VerticalStackLayout { Spacing = 0, WidthRequest = width, HorizontalOptions = LayoutOptions.Center };
        if (team.Lead is { } lead)
        {
            var leadNode = Node(team, lead, LeadState(active), active);
            leadNode.HorizontalOptions = LayoutOptions.Center;
            chart.Add(leadNode);
            chart.Add(new BoxView { WidthRequest = 2, HeightRequest = 20, Color = C("Line"), HorizontalOptions = LayoutOptions.Center });
        }

        var grid = new Grid { ColumnSpacing = 0 };
        for (var i = 0; i < cols; i++) grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(ColWidth)));
        for (var i = 0; i < cols; i++)
        {
            // Verbindungslinien: halbe Querlinie links/rechts + Stich nach unten
            var conn = new Grid { HeightRequest = 20, ColumnDefinitions = [new(GridLength.Star), new(GridLength.Star)] };
            if (i > 0) conn.Add(new BoxView { HeightRequest = 2, Color = C("Line"), VerticalOptions = LayoutOptions.Start }, 0);
            if (i < cols - 1) conn.Add(new BoxView { HeightRequest = 2, Color = C("Line"), VerticalOptions = LayoutOptions.Start }, 1);
            var stub = new BoxView { WidthRequest = 2, Color = C("Line"), HorizontalOptions = LayoutOptions.Center };
            conn.Add(stub); Grid.SetColumnSpan(stub, 2);

            View node;
            if (i < workers.Count)
            {
                var m = workers[i];
                var ms = members.FirstOrDefault(x => x.MemberId == m.Id);
                node = Node(team, m, MemberState(ms), ms);
            }
            else node = AddTile(team);
            node.HorizontalOptions = LayoutOptions.Center;
            var col = Stack(0, conn, node);
            grid.Add(col, i);
        }
        chart.Add(grid);

        var legend = HStack(14,
            Legend("Green", "bereit / fertig"), Legend("Accent", "arbeitet"), Legend("Amber", "braucht dich"), Legend("Red", "Fehler"));
        return Card(Stack(14,
            Row((Caption(active != null ? $"Organigramm · Live: {ProjectName(active)} · {active.Title}" : "Organigramm"), Star), (legend, Auto)),
            new ScrollView { Orientation = ScrollOrientation.Horizontal, Content = chart }), new Thickness(18, 16));
    }

    private static View Legend(string color, string text) => HStack(5, Square(C(color), 7), Text(text, 11, "Muted"));

    private record NodeState(string Color, string Text, string? Detail);

    private NodeState LeadState(ChatSession? s)
    {
        if (s == null) return new("Muted", "noch kein Gespräch", null);
        var h = _mgr.Host(s);
        if (h.IsRunning) return new("Accent", "denkt nach…", h.Status);
        if (_teams.IsDelegating(s.Id)) return new("Accent", "wartet auf das Team", null);
        return s.Status switch
        {
            AgentStatus.NeedInput => new("Amber", "fragt dich", s.PendingQuestion),
            AgentStatus.Failed => new("Red", "Fehler", s.Error),
            _ => new("Green", "bereit", Snip(TeamProtocol.StripOrders(s.Summary ?? ""))),
        };
    }

    private NodeState MemberState(ChatSession? s)
    {
        if (s == null) return new("Muted", "bereit", null);
        var h = _mgr.Host(s);
        var task = s.Messages.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? "";
        var cut = task.IndexOf("\n\n", StringComparison.Ordinal);
        if (cut > 0 && task.StartsWith("Auftrag von")) task = task[(cut + 2)..];
        if (h.IsRunning) return new("Accent", "arbeitet", Snip(task));
        return s.Status switch
        {
            AgentStatus.NeedInput => new("Amber", h.Denials.Count > 0 ? "braucht Freigabe" : "braucht dich", Snip(task)),
            AgentStatus.Failed => new("Red", "Fehler", s.Error),
            _ when s.Messages.Count == 0 => new("Muted", "bereit", null),
            _ => new("Green", "fertig", Snip(s.Summary ?? "")),
        };
    }

    private static string? Snip(string? t)
    {
        if (string.IsNullOrWhiteSpace(t)) return null;
        t = t.Replace('\n', ' ').Trim();
        return t.Length > 90 ? t[..90] + "…" : t;
    }

    private View Node(AgentTeam team, TeamMember m, NodeState st, ChatSession? session)
    {
        var color = AvatarColor(m);
        var avatar = new Border
        {
            WidthRequest = 46, HeightRequest = 46, BackgroundColor = color, StrokeThickness = 0,
            StrokeShape = new RoundRectangle { CornerRadius = 23 },
            Content = new Label { Text = m.Initials, TextColor = Colors.White, FontSize = 16, FontAttributes = FontAttributes.Bold, HorizontalOptions = LayoutOptions.Center, VerticalOptions = LayoutOptions.Center },
        };
        var badge = new Border
        {
            WidthRequest = 20, HeightRequest = 20, BackgroundColor = C("Panel"), Stroke = C(st.Color == "Muted" ? "Line" : st.Color), StrokeThickness = 2,
            StrokeShape = new RoundRectangle { CornerRadius = 10 }, HorizontalOptions = LayoutOptions.End, VerticalOptions = LayoutOptions.End, Margin = new Thickness(0, 0, -4, -4),
            Content = new Copit.Controls.Icon { Name = m.IsLead || m == team.Lead ? "crown" : (m.Icon.Length > 0 ? m.Icon : "bot"), Size = 11, Color = C("Text2"), HorizontalOptions = LayoutOptions.Center, VerticalOptions = LayoutOptions.Center },
        };
        var avatarBox = new Grid { WidthRequest = 50, HeightRequest = 50, Children = { avatar, badge } };

        var provider = $"{(m.Provider?.ToString() ?? "Standard")}{(m.Model.Length > 0 ? " · " + m.Model : "")} · {TeamProtocol.ModeText(m.Mode)}{(m.AllowShell && m.Mode is AgentMode.Edit or AgentMode.Auto ? " · Terminal" : "")}";
        var body = Stack(6,
            Row((avatarBox, Px(58)), (Stack(1, Text(m.Name, 14, "Text", true), Text(m.Role, 11.5, "Muted")), Star)),
            Text(provider, 11, "Text2"),
            HStack(6, Square(C(st.Color), 8), Text(st.Text, 11.5, st.Color == "Muted" ? "Muted" : "Text", true)));
        if (st.Detail is { Length: > 0 } d) body.Add(new Label { Text = d, FontSize = 11, TextColor = C("Muted"), LineBreakMode = LineBreakMode.WordWrap, MaxLines = 3 });

        var actions = HStack(6, Chip("Bearbeiten", () => EditMember(team, m)));
        if (session != null) actions.Add(Chip("Chat", () => _nav.Go(Routes.Session, _mgr.Host(session))));
        body.Add(actions);

        var card = Card(body, new Thickness(12, 12), stroke: st.Color is "Accent" or "Amber" or "Red" ? st.Color : "Line");
        card.WidthRequest = ColWidth - 18;
        return card;
    }

    private View AddTile(AgentTeam team)
    {
        var tile = Card(Stack(6, Glyph("plus", 18, "Muted"), Text("Mitglied hinzufügen", 12.5, "Text2", true), Wrap("Rolle wählen: Entwickler, Tester, Reviewer, Architekt…", 11, "Muted")),
            new Thickness(14, 18), stroke: "Line", bg: "Bg");
        tile.WidthRequest = ColWidth - 18;
        tile.StrokeDashArray = new DoubleCollection { 4, 3 };
        return OnTap(Hover(tile), () => AddMember(team));
    }

    private static Color AvatarColor(TeamMember m) =>
        m.Color.Length > 0 ? (Color.TryParse(m.Color, out var c) ? c : ColorFor(m.Name)) : ColorFor(m.Name);

    private string ProjectName(ChatSession s) => _data.Project(s.ProjectId)?.Name ?? "Projekt";

    // ================================================================ Gespräche

    private View Conversations(AgentTeam team, List<ChatSession> leads, ChatSession? active)
    {
        var list = new VerticalStackLayout { Spacing = 6 };
        list.Add(Row((Stack(2, H2("Gespräche"), Wrap("Jedes Gespräch mit dem Leiter hat eigene Mitglieder-Sessions. Antippen zeigt es im Organigramm.", 12, "Muted")), Star),
            (Ghost("+ Neues Gespräch", () => StartTalk(team)), Auto)));
        if (leads.Count == 0)
            list.Add(Card(Wrap($"Noch kein Gespräch. „Mit {team.Lead?.Name ?? "dem Leiter"} sprechen“ startet eines in einem Projekt deiner Wahl.", 12.5, "Muted"), new Thickness(16)));
        foreach (var s in leads.Take(15))
        {
            var st = LeadState(s);
            var n = _teams.MemberSessions(s.Id).Count;
            var row = Row(
                (Square(C(st.Color), 8), Px(18)),
                (Stack(1, Text(s.Title, 13, "Text", true), Text($"{ProjectName(s)} · {st.Text} · {n} Mitglied{(n == 1 ? "" : "er")} beteiligt · {s.UpdatedAt:dd.MM. HH:mm}", 11.5, "Muted")), Star),
                (Chip("Öffnen", () => _nav.Go(Routes.Session, _mgr.Host(s))), Auto));
            row.Padding = new Thickness(12, 9);
            var box = new Border
            {
                Content = row, StrokeThickness = 1, Stroke = C(s.Id == active?.Id ? "Accent" : "LineSoft"),
                BackgroundColor = C("Card"), StrokeShape = new RoundRectangle { CornerRadius = 8 },
            };
            list.Add(OnTap(Hover(box), () => { _leadSessionId = s.Id; Render(); }));
        }
        return list;
    }

    // ================================================================ Aktionen

    private void NewTeam()
    {
        var t = TeamRoles.DefaultTeam();
        t.Name = _teams.Teams.Any(x => x.Name == t.Name) ? $"Team {_teams.Teams.Count + 1}" : t.Name;
        _teams.Teams.Add(t);
        _teams.Save();
        _teamId = t.Id; _leadSessionId = null;
        EditTeam(t);
    }

    private void StartTalk(AgentTeam team)
    {
        var projects = _data.Projects.Value.Projects.OrderByDescending(p => p.LastOpened).ToList();
        if (projects.Count == 0) { _toast.Show("Kein Projekt", "Lege zuerst ein Projekt an.", NoticeLevel.Warning); return; }
        var project = projects[0];
        string ticket = "", prompt = "";
        var form = new VerticalStackLayout { Spacing = 12 };
        form.Add(Row((Stack(2, Caption(team.Name), H2($"Mit {team.Lead?.Name ?? "dem Leiter"} sprechen")), Star), (IconBtn("x", Close, "Schließen"), Auto)));
        form.Add(Stack(4, Caption("Projekt"), Pick(projects.Select(p => $"{p.Name}{(string.IsNullOrEmpty(p.EpicKey) ? "" : " · " + p.EpicKey)}").ToList(), 0, i => project = projects[i])));
        form.Add(Stack(4, Caption("Ticket (optional)"), Input("", "SHOP-123", v => ticket = v)));
        form.Add(Stack(4, Caption("Worum geht's?"), Area("", "Beschreibe, was das Team erreichen soll. Der Leiter plant und verteilt die Arbeit.", v => prompt = v, 120)));
        form.Add(Wrap($"Mitglieder: {string.Join(", ", team.Workers.Select(w => $"{w.Name} ({w.Role})"))}. Alle arbeiten im Quellordner des Projekts.", 11.5, "Muted"));
        form.Add(Row((new BoxView(), Star), (Ghost("Abbrechen", Close), Auto), (Primary("Gespräch starten", async () =>
        {
            Close();
            try
            {
                var h = await _teams.StartAsync(team, project, ticket);
                _leadSessionId = h.Session.Id;
                if (!string.IsNullOrWhiteSpace(prompt))
                {
                    var full = string.IsNullOrWhiteSpace(ticket) ? prompt : $"Ticket {ticket.Trim().ToUpperInvariant()}: {prompt}";
                    _ = h.SendAsync(full, prompt);
                }
                _nav.Go(Routes.Session, h);
            }
            catch (Exception e) { _toast.Error(e, "Team starten"); }
        }), Auto)));
        ShowOverlay(form, 560);
    }

    private void EditTeam(AgentTeam team)
    {
        string name = team.Name, desc = team.Description;
        var parallel = team.Parallel;
        int[] rounds = [2, 4, 6, 8, 12, 20];
        var roundIdx = Math.Max(0, Array.IndexOf(rounds, team.MaxRounds));
        var form = new VerticalStackLayout { Spacing = 12 };
        void Build()
        {
            form.Children.Clear();
            form.Add(Row((Stack(2, Caption("Team"), H2("Einstellungen")), Star), (IconBtn("x", Close, "Schließen"), Auto)));
            form.Add(Stack(4, Caption("Name"), Input(name, "z. B. Dev-Team", v => name = v)));
            form.Add(Stack(4, Caption("Beschreibung"), Area(desc, "Wofür ist das Team da?", v => desc = v, 60)));
            form.Add(Row((Toggle(parallel, v => { parallel = v; }), Auto), (Stack(2, Text("Aufträge parallel ausführen", 12.5, "Text", true),
                Wrap("Schneller, aber alle arbeiten gleichzeitig im selben Ordner – der Leiter wird angewiesen, die Dateien aufzuteilen. Aus: nacheinander.", 11.5, "Muted")), Star)));
            form.Add(Stack(4, Caption("Runden ohne Rückmeldung von dir (danach hält das Team an)"),
                Pick(rounds.Select(r => r.ToString()).ToList(), roundIdx, i => roundIdx = i, 140)));
            form.Add(Row(
                (Ghost("Team löschen", async () =>
                {
                    if (!await Dialogs.Confirm("Team löschen?", $"„{team.Name}“ wird gelöscht. Bestehende Sessions bleiben erhalten.", "Löschen")) return;
                    _teams.Teams.Remove(team); _teams.Save(); _teamId = null; Close(); Render();
                }), Auto),
                (new BoxView(), Star), (Ghost("Abbrechen", Close), Auto),
                (Primary("Speichern", () =>
                {
                    team.Name = string.IsNullOrWhiteSpace(name) ? "Team" : name.Trim();
                    team.Description = desc.Trim();
                    team.Parallel = parallel;
                    team.MaxRounds = rounds[roundIdx];
                    _teams.Save(); Close(); Render();
                }), Auto)));
        }
        Build();
        ShowOverlay(form, 560);
    }

    private void AddMember(AgentTeam team)
    {
        var used = team.Members.Select(m => m.Role).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var preset = TeamRoles.All.Skip(1).FirstOrDefault(r => !used.Contains(r.Role)) ?? TeamRoles.All[2];
        var m = TeamRoles.Create(preset);
        m.Name = UniqueName(team, preset.Role);
        EditMember(team, m, isNew: true);
    }

    private static string UniqueName(AgentTeam team, string baseName)
    {
        var n = baseName;
        for (var i = 2; team.Members.Any(x => x.Name.Equals(n, StringComparison.OrdinalIgnoreCase)); i++) n = $"{baseName} {i}";
        return n;
    }

    private void EditMember(AgentTeam team, TeamMember member, bool isNew = false)
    {
        // Auf einer Kopie arbeiten – erst „Speichern“ übernimmt
        string name = member.Name, role = member.Role, instr = member.Instructions, model = member.Model, color = member.Color, icon = member.Icon;
        var provider = member.Provider;
        var mode = member.Mode;
        var shell = member.AllowShell;
        var isLead = member == team.Lead;
        var presets = TeamRoles.All.ToList();
        var form = new VerticalStackLayout { Spacing = 12 };
        void Build()
        {
            form.Children.Clear();
            form.Add(Row((Stack(2, Caption(team.Name), H2(isNew ? "Mitglied hinzufügen" : $"{name} bearbeiten")), Star), (IconBtn("x", Close, "Schließen"), Auto)));
            var idx = presets.FindIndex(p => p.Role.Equals(role, StringComparison.OrdinalIgnoreCase));
            form.Add(Row(
                (Stack(4, Caption("Name"), Input(name, "z. B. Ben", v => name = v)), Star),
                (Stack(4, Caption("Rollen-Vorlage"), Pick(["Eigene Rolle", .. presets.Select(p => p.Role)], idx + 1, i =>
                {
                    if (i == 0) return;
                    var p = presets[i - 1];
                    var oldPreset = TeamRoles.Find(role);
                    role = p.Role; icon = p.Icon; mode = p.Mode;
                    if (instr.Trim().Length == 0 || instr == oldPreset?.Instructions) instr = p.Instructions;
                    if (p == TeamRoles.Lead) isLead = true;
                    Build();
                }, 210)), Auto)));
            form.Add(Stack(4, Caption("Rolle"), Input(role, "z. B. Backend-Entwickler", v => role = v)));
            form.Add(Stack(4, Caption("Wie arbeitet dieses Mitglied?"), Area(instr, "Aufgaben, Grenzen, Stil – geht als Rollenbeschreibung an den Agent.", v => instr = v, 100)));
            form.Add(Row(
                (Stack(4, Caption("Anbieter"), Seg([("", "Standard"), ("Claude", "Claude"), ("Copilot", "Copilot")], provider?.ToString() ?? "",
                    k => { provider = k.Length == 0 ? null : Enum.Parse<AiProvider>(k); Build(); })), Auto),
                (Stack(4, Caption("Modell"), Input(model, "Standard", v => model = v)), Star)));
            form.Add(Stack(4, Caption("Modus"), Seg([("Ask", "Nur lesen"), ("Plan", "Planen"), ("Edit", "Ändern"), ("Auto", "Selbstständig")], mode.ToString(),
                k => { mode = Enum.Parse<AgentMode>(k); Build(); })));
            if (mode is AgentMode.Edit or AgentMode.Auto)
                form.Add(Row((Toggle(shell, v => { shell = v; }), Auto), (Stack(2, Text("Terminal-Befehle erlauben", 12.5, "Text", true),
                    Wrap("Bauen, testen, git usw. ohne Rückfrage – sonst werden solche Befehle im Chat und bei Aufträgen abgelehnt. Lesende git-Befehle (status, diff, log) sind immer erlaubt.", 11.5, "Muted")), Star)));
            var swatches = HStack(6);
            foreach (var hex in Palette.Prepend(""))
            {
                var sel = hex == color;
                var sw = new Border
                {
                    WidthRequest = 24, HeightRequest = 24, StrokeShape = new RoundRectangle { CornerRadius = 12 },
                    BackgroundColor = hex.Length == 0 ? ColorFor(name) : Hex(hex), Stroke = C(sel ? "Text" : "Line"), StrokeThickness = sel ? 2 : 1,
                };
                if (hex.Length == 0) sw.Content = new Label { Text = "A", FontSize = 10, TextColor = Colors.White, HorizontalOptions = LayoutOptions.Center, VerticalOptions = LayoutOptions.Center };
                swatches.Add(OnTap(sw, () => { color = hex; Build(); }));
            }
            form.Add(Stack(4, Caption("Farbe"), swatches));
            form.Add(Row((Toggle(isLead, v => { isLead = v; }), Auto),
                (Stack(2, Text("Teamleiter", 12.5, "Text", true), Wrap("Mit dem Leiter sprichst du; er verteilt die Aufträge. Es gibt genau einen.", 11.5, "Muted")), Star)));

            View delete = !isNew && team.Members.Count > 1
                ? Ghost("Entfernen", async () =>
                {
                    if (!await Dialogs.Confirm("Mitglied entfernen?", $"{member.Name} ({member.Role}) wird aus dem Team entfernt.", "Entfernen")) return;
                    var wasLead = member == team.Lead;
                    team.Members.Remove(member);
                    if (wasLead && team.Members.Count > 0) team.Members[0].IsLead = true;
                    _teams.Save(); Close(); Render();
                })
                : new BoxView();
            form.Add(Row((delete, Auto), (new BoxView(), Star), (Ghost("Abbrechen", Close), Auto), (Primary(isNew ? "Hinzufügen" : "Speichern", () =>
            {
                if (string.IsNullOrWhiteSpace(name)) { _toast.Show("Name fehlt", "", NoticeLevel.Warning); return; }
                if (team.Members.Any(x => x != member && x.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase)))
                { _toast.Show("Name schon vergeben", "Der Leiter spricht Mitglieder mit Namen an – jeder Name nur einmal.", NoticeLevel.Warning); return; }
                member.Name = name.Trim();
                member.Role = string.IsNullOrWhiteSpace(role) ? "Mitglied" : role.Trim();
                member.Instructions = instr.Trim();
                member.Provider = provider;
                member.Model = model.Trim();
                member.Mode = mode;
                member.AllowShell = shell;
                member.Color = color;
                member.Icon = icon;
                if (isNew) team.Members.Add(member);
                if (isLead) foreach (var x in team.Members) x.IsLead = x == member;
                else if (member.IsLead) { member.IsLead = false; if (team.Members.FirstOrDefault(x => x != member) is { } other) other.IsLead = true; }
                _teams.Save(); Close(); Render();
            }), Auto)));
        }
        Build();
        ShowOverlay(form, 640);
    }

    private void ShowOverlay(View form, double width)
    {
        _overlay.Children.Clear();
        _overlay.Add(new Border
        {
            Content = new ScrollView { Content = form }, WidthRequest = width, MaximumHeightRequest = 760, Padding = new Thickness(22, 18),
            BackgroundColor = C("Panel"), Stroke = C("Line"), StrokeShape = new Microsoft.Maui.Controls.Shapes.Rectangle(),
            HorizontalOptions = LayoutOptions.Center, VerticalOptions = LayoutOptions.Center,
        });
        _overlay.IsVisible = true;
    }

    private void Close() { _overlay.IsVisible = false; _chatPanel = null; }
}
