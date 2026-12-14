using Copit.Core.Models;
using Copit.Core.Services;
using Copit.Services;
using static Copit.Views.Ui;

namespace Copit.Views;

/// <summary>
/// „Was ist zu tun“: pro Projekt nur das, was gerade Aufmerksamkeit braucht – rote Pipelines, wartende Agents,
/// nicht committete/gepushte Änderungen, MRs, Tickets deren Jira-Status nicht zum Git-Stand passt.
/// Projekte mit Handlungsbedarf oben (dringendste zuerst), ruhige Projekte eingeklappt unten.
/// </summary>
public class TodoView : ContentView, IActivatable
{
    private readonly AttentionService _attention;
    private readonly NavigationService _nav;
    private readonly SessionManager _mgr;
    private readonly SessionStore _sessions;
    private readonly VerticalStackLayout _list = new() { Spacing = 12 };
    private readonly Label _status = Text("", 12, "Muted");
    private readonly Dictionary<string, ProjectAttention> _results = [];
    private bool _showQuiet;
    private bool _loading;
    private DateTime _loadedAt;
    private CancellationTokenSource? _cts;

    public TodoView(AttentionService attention, NavigationService nav, SessionManager mgr, SessionStore sessions)
    {
        _attention = attention; _nav = nav; _mgr = mgr; _sessions = sessions;
        BackgroundColor = C("Bg");
        var page = new VerticalStackLayout { Spacing = 16, Padding = new Thickness(26, 22, 26, 30) };
        page.Add(Row(
            (Stack(3, Caption("Überblick"), H1("Zu tun"),
                Wrap("Pro Projekt nur, was gerade deine Aufmerksamkeit braucht. Antippen öffnet Projekt, Ticket, Agent oder MR.", 12.5, "Muted")), Star),
            (HStack(10, _status, IconBtn("refresh", () => _ = LoadAsync(), "Neu laden")), Auto)));
        page.Add(_list);
        Content = new ScrollView { Content = page };
    }

    public void OnActivated(object? parameter)
    {
        // Beim Wechsel auf die Seite höchstens alle 2 Minuten neu laden – sonst den letzten Stand zeigen.
        if (!_loading && DateTime.Now - _loadedAt > TimeSpan.FromMinutes(2)) _ = LoadAsync();
        else Render();
    }

    private async Task LoadAsync()
    {
        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        _loading = true;
        _status.Text = "lädt…";
        _results.Clear();
        Render();
        try
        {
            await _attention.LoadAllAsync(r => MainThread.BeginInvokeOnMainThread(() =>
            {
                if (cts.IsCancellationRequested) return;
                _results[r.Project.Id] = r;
                Render();
            }), cts.Token);
            _loadedAt = DateTime.Now;
            if (!cts.IsCancellationRequested) _status.Text = $"Stand {DateTime.Now:HH:mm}";
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { _status.Text = "Fehler: " + e.Message; }
        finally { if (_cts == cts) _loading = false; }
    }

    private void Render()
    {
        _list.Children.Clear();
        var all = _results.Values.ToList();
        var busy = all.Where(r => !r.Quiet).OrderByDescending(r => r.Top).ThenByDescending(r => r.Score).ThenByDescending(r => r.LastActivity).ToList();
        var quiet = all.Where(r => r.Quiet).OrderByDescending(r => r.LastActivity).ToList();

        if (all.Count == 0)
        {
            _list.Add(Card(Wrap(_loading ? "Sammle Git-Stand, Pipelines, Agents, Tickets und MRs…" : "Noch keine Projekte angelegt.", 13, "Muted"), new Thickness(18)));
            return;
        }

        var urgent = all.Sum(r => r.Items.Count(i => i.Level == AttentionLevel.Urgent));
        var todo = all.Sum(r => r.Items.Count(i => i.Level == AttentionLevel.Todo));
        _list.Add(HStack(10,
            Stat("Dringend", urgent.ToString(), null, urgent > 0 ? "Red" : "Text"),
            Stat("Zu erledigen", todo.ToString(), null, todo > 0 ? "Amber" : "Text"),
            Stat("Projekte mit Handlungsbedarf", $"{busy.Count} / {all.Count}"),
            Stat("Ruhig", quiet.Count.ToString(), null, "Green")));

        if (busy.Count == 0)
            _list.Add(Card(HStack(10, Glyph("check", 16, "Green"), Wrap("Alles ruhig – nirgends etwas Dringendes oder Offenes.", 13, "Text")), new Thickness(18)));
        foreach (var r in busy) _list.Add(ProjectCard(r));

        if (quiet.Count > 0)
        {
            var head = OnTap(Hover(HStack(8,
                Glyph(_showQuiet ? "chevron-down" : "chevron-right", 12, "Muted"),
                Text($"Alles ruhig · {quiet.Count} Projekt{(quiet.Count == 1 ? "" : "e")}", 12.5, "Muted", true))),
                () => { _showQuiet = !_showQuiet; Render(); });
            _list.Add(head);
            if (_showQuiet) foreach (var r in quiet) _list.Add(ProjectCard(r));
        }
    }

    private View ProjectCard(ProjectAttention r)
    {
        var p = r.Project;
        var top = r.Top switch { AttentionLevel.Urgent => "Red", AttentionLevel.Todo => "Amber", _ => "Green" };
        var meta = new List<string>();
        if (r.Branch.Length > 0) meta.Add(r.Branch);
        if (r.MyOpenTickets > 0) meta.Add($"{r.MyOpenTickets} offene Ticket{(r.MyOpenTickets == 1 ? "" : "s")} bei dir");
        if (r.LastActivity is { } la) meta.Add("aktiv " + Ago(la));

        var header = OnTap(Row(
            (Square(C(top), 10), Px(18)),
            (Stack(2, Text(p.Name, 14.5, "Text", true), Text(string.Join(" · ", meta), 11.5, "Muted")), Star),
            (r.Items.Count(i => i.Level > AttentionLevel.Info) is var n and > 0 ? Badge(n.ToString(), C(top)) : (View)new BoxView { WidthRequest = 0 }, Auto),
            (Glyph("chevron-right", 12, "Muted"), Px(20))), () => _nav.Go(Routes.Project, p));

        var body = new VerticalStackLayout { Spacing = 2 };
        body.Add(header);
        if (r.Items.Count > 0) body.Add(new BoxView { HeightRequest = 6, Color = Colors.Transparent });
        foreach (var i in r.Items.Take(12)) body.Add(ItemRow(p, i));
        if (r.Items.Count > 12) body.Add(Text($"… und {r.Items.Count - 12} weitere", 11.5, "Muted"));
        if (r.Error != null) body.Add(Wrap("Nicht alles geladen: " + r.Error, 11, "Muted"));
        return Card(body, new Thickness(16, 14));
    }

    private View ItemRow(CopitProject p, AttentionItem i)
    {
        var row = Row(
            (Glyph(i.Icon, 13, i.ColorKey), Px(22)),
            (Text(i.Text, 12.5, i.Level == AttentionLevel.Info ? "Text2" : "Text"), Star));
        row.Padding = new Thickness(6, 5);
        if (Target(p, i) is not { } go) return row;
        return OnTap(Hover(row), go);
    }

    private Action? Target(CopitProject p, AttentionItem i)
    {
        if (i.AgentId != null && _sessions.ForProject(p.Id).FirstOrDefault(s => s.Id == i.AgentId) is { } s)
            return () => _nav.Go(Routes.Session, _mgr.Host(s));
        if (i.Url is { Length: > 0 } url) return () => _ = Dialogs.OpenUrl(url);
        return () => _nav.Go(Routes.Project, p);
    }

    private static string Ago(DateTime t)
    {
        var d = DateTime.Now - t;
        return d.TotalMinutes < 60 ? $"vor {Math.Max(1, (int)d.TotalMinutes)} min"
            : d.TotalHours < 24 ? $"vor {(int)d.TotalHours} h"
            : d.TotalDays < 60 ? $"vor {(int)d.TotalDays} Tag{((int)d.TotalDays == 1 ? "" : "en")}"
            : t.ToString("dd.MM.yyyy");
    }
}
