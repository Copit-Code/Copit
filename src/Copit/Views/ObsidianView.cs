using Copit.Core.Models;
using Copit.Core.Obsidian;
using Copit.Core.Services;
using Copit.Services;
using static Copit.Views.Ui;

namespace Copit.Views;

/// <summary>
/// Obsidian: ganzes Projekt als verlinkten Wissensgraphen in einen Vault dokumentieren –
/// Tickets mit Umsetzung, Architektur (Services, Zugriffe auf externe Systeme), Probleme und Projektwissen.
/// </summary>
public class ObsidianView : ContentView, IActivatable
{
    private readonly ObsidianService _obs;
    private readonly DataService _data;
    private readonly SettingsService _settings;
    private readonly ToastService _toast;
    private readonly VerticalStackLayout _page = new() { Spacing = 18, Padding = new Thickness(26, 22, 26, 30) };
    private CopitProject? _project;
    private bool _running;
    private string _step = "";
    private CancellationTokenSource? _cts;
    private ObsidianResult? _last;
    private string? _error;

    public ObsidianView(ObsidianService obs, DataService data, SettingsService settings, ToastService toast)
    {
        _obs = obs; _data = data; _settings = settings; _toast = toast;
        BackgroundColor = C("Bg");
        Content = new ScrollView { Content = _page };
    }

    public void OnActivated(object? parameter)
    {
        if (parameter is CopitProject p) _project = p;
        _project ??= _data.Projects.Value.Projects.OrderByDescending(p => p.LastOpened).FirstOrDefault();
        Render();
    }

    private ObsidianSettings S => _settings.Settings.Obsidian;

    private void Render()
    {
        _page.Children.Clear();
        _page.Add(Stack(3, Caption("Dokumentation"), H1("Obsidian"),
            Wrap("Copit dokumentiert ein ganzes Projekt als verlinkten Wissensgraphen: Tickets mit ihrer Umsetzung (Commits, Merge Requests, Agents, betroffene Services), " +
                 "die Architektur mit allen Zugriffen auf Services und externe Systeme, offene Probleme und das Projektwissen. Eigene Texte in den Notizen bleiben erhalten.", 12.5, "Muted")));
        _page.Add(VaultCard());
        _page.Add(ProjectCard());
        _page.Add(AutoCard());
    }

    // ---------------------------------------------------------------- Vault

    private View VaultCard()
    {
        var path = _obs.VaultPath();
        var fromSettings = !string.IsNullOrWhiteSpace(S.Vault);
        var status = path == null ? ("Kein Vault gefunden – bitte einen Ordner wählen.", "Red")
            : !Directory.Exists(path) ? ("Ordner existiert nicht.", "Red")
            : !ObsidianVault.IsVault(path) ? ("Ordner ist (noch) kein Obsidian-Vault – kein .obsidian-Ordner. Notizen werden trotzdem geschrieben; in Obsidian „Ordner als Vault öffnen“.", "Amber")
            : (fromSettings ? "Festgelegt." : "Automatisch: zuletzt geöffneter Vault der Obsidian-App.", "Green");
        var buttons = HStack(8,
            Btn("Ordner wählen…", () => _ = PickFolderAsync()),
            Btn("Aus Obsidian…", () => _ = PickKnownAsync(), tooltip: "Vaults, die die Obsidian-App kennt"));
        if (path != null && Directory.Exists(path)) buttons.Add(Ghost("Ordner öffnen", () => Dialogs.OpenFolder(path)));
        if (fromSettings) buttons.Add(Ghost("Automatisch", () => { S.Vault = ""; _ = SaveAndRender(); }));

        return Card(Stack(10,
            Caption("VAULT"),
            Row((Stack(2, Text(path ?? "–", 14, "Text", bold: true), Wrap(status.Item1, 11.5, status.Item2)), Star)),
            buttons,
            Row((Text("Ordner im Vault", 12.5, "Text2"), Px(130)),
                (Input(S.Folder, "Copit", v => { S.Folder = string.IsNullOrWhiteSpace(v) ? "Copit" : v.Trim(); _ = _settings.SaveAsync(); }, 220), Auto))));
    }

    private async Task PickFolderAsync()
    {
        var f = await Dialogs.PickFolderAsync();
        if (string.IsNullOrWhiteSpace(f)) return;
        S.Vault = f;
        await SaveAndRender();
    }

    private async Task PickKnownAsync()
    {
        var known = ObsidianVault.KnownVaults();
        if (known.Count == 0) { _toast.Show("Keine Vaults gefunden", "Die Obsidian-App hat noch keinen Vault geöffnet – bitte „Ordner wählen…“.", NoticeLevel.Warning); return; }
        var pick = await Dialogs.Choose("Vault wählen", [.. known]);
        if (pick == null || pick == "Abbrechen") return;
        S.Vault = pick;
        await SaveAndRender();
    }

    private async Task SaveAndRender() { await _settings.SaveAsync(); Render(); }

    // ---------------------------------------------------------------- Projekt

    private View ProjectCard()
    {
        var projects = _data.Projects.Value.Projects.OrderBy(p => p.Name).ToList();
        var body = new VerticalStackLayout { Spacing = 12 };
        body.Add(Caption("PROJEKT DOKUMENTIEREN"));
        if (projects.Count == 0) { body.Add(Wrap("Noch keine Projekte angelegt.", 12.5, "Muted")); return Card(body); }
        _project = projects.FirstOrDefault(p => p.Id == _project?.Id) ?? projects[0];
        var last = S.LastRun.TryGetValue(_project.Id, out var lr) ? $"Zuletzt dokumentiert: {lr:dd.MM.yyyy HH:mm}" : "Noch nie dokumentiert.";
        body.Add(Row(
            (Pick(projects.Select(p => p.Name).ToList(), projects.IndexOf(_project), i => { _project = projects[i]; _last = null; _error = null; Render(); }, 320), Auto),
            (Text(last, 12, "Muted"), Star)));
        body.Add(Wrap($"Epic {(_project.EpicKey.Length > 0 ? _project.EpicKey : "–")} · Repo {(_project.SourceFolder.Length > 0 ? _project.SourceFolder : "–")}" +
                      (_project.GitLabProject.Length > 0 ? $" · GitLab {_project.GitLabProject}" : ""), 11.5, "Muted"));

        if (_running)
        {
            body.Add(Row((new ActivityIndicator { IsRunning = true, Color = C("Accent"), WidthRequest = 18, HeightRequest = 18 }, Auto), (Text(_step, 13, "Text2"), Star),
                (Ghost("Abbrechen", () => _cts?.Cancel()), Auto)));
        }
        else
        {
            body.Add(HStack(8,
                Primary("Ganzes Projekt dokumentieren", () => _ = RunAsync(_project)),
                Btn("Alle Projekte", () => _ = RunAllAsync(projects), tooltip: "Alle Projekte nacheinander dokumentieren")));
        }
        if (_error != null) body.Add(Wrap(_error, 12.5, "Red"));
        if (_last != null) body.Add(ResultView(_last));
        return Card(body);
    }

    private View ResultView(ObsidianResult r)
    {
        var s = new VerticalStackLayout { Spacing = 8 };
        s.Add(Line());
        s.Add(Text($"Fertig in {r.Duration.TotalSeconds:0} s · {r.Created} Notizen neu, {r.Updated} aktualisiert", 13.5, "Green", bold: true));
        var stats = new Grid { ColumnSpacing = 10, ColumnDefinitions = [new(Star), new(Star), new(Star), new(Star), new(Star), new(Star)] };
        stats.Add(Stat("Tickets", r.Tickets.ToString()), 0);
        stats.Add(Stat("Applikationen", r.Apps.ToString()), 1);
        stats.Add(Stat("Services", r.Services.ToString()), 2);
        stats.Add(Stat("Systeme", r.Systems.ToString()), 3);
        stats.Add(Stat("Agents", r.Agents.ToString()), 4);
        stats.Add(Stat("Probleme", r.Problems.ToString(), null, r.Problems > 0 ? "Amber" : "Text"), 5);
        s.Add(stats);
        s.Add(r.BrokenLinks.Count == 0
            ? Text("✓ Alle Links geprüft – keine defekten Verweise.", 12.5, "Green")
            : Stack(4, Text($"{r.BrokenLinks.Count} defekte Links:", 12.5, "Amber", bold: true),
                Stack(2, [.. r.BrokenLinks.Take(15).Select(b => (View)Mono($"{b.Note} → {b.Target}", 11, "Text2"))])));
        if (r.Stale > 0) s.Add(Text($"{r.Stale} Architektur-Notizen als veraltet markiert (im Code nicht mehr gefunden).", 12, "Muted"));
        foreach (var w in r.Warnings) s.Add(Wrap("Hinweis: " + w, 12, "Amber"));
        s.Add(HStack(8,
            Btn("In Obsidian öffnen", () => _ = Dialogs.OpenUrl(ObsidianUri(r.Vault, r.ProjectNote))),
            Ghost("Ordner öffnen", () => Dialogs.OpenFolder(Path.Combine(r.Vault, S.Folder)))));
        return s;
    }

    private static string ObsidianUri(string vault, string noteId) =>
        "obsidian://open?path=" + Uri.EscapeDataString(Path.Combine(vault, noteId.Replace('/', Path.DirectorySeparatorChar) + ".md"));

    private async Task RunAsync(CopitProject p)
    {
        if (_running) return;
        _running = true; _error = null; _last = null; _step = "Starte…";
        _cts = new CancellationTokenSource();
        Render();
        try
        {
            _last = await _obs.DocumentProjectAsync(p, step => MainThread.BeginInvokeOnMainThread(() => { _step = step; Render(); }), _cts.Token);
            _toast.Success("Projekt dokumentiert", $"{p.Name}: {_last.Created} neu, {_last.Updated} aktualisiert" + (_last.BrokenLinks.Count > 0 ? $", {_last.BrokenLinks.Count} defekte Links" : ""));
        }
        catch (OperationCanceledException) { _error = "Abgebrochen."; }
        catch (Exception e) { _error = e.Message; App.LogCrash(e); }
        finally { _running = false; Render(); }
    }

    private async Task RunAllAsync(List<CopitProject> projects)
    {
        if (_running) return;
        _running = true; _error = null; _last = null;
        _cts = new CancellationTokenSource();
        var ok = 0; var errors = new List<string>();
        try
        {
            foreach (var p in projects)
            {
                _step = $"{p.Name} …"; MainThread.BeginInvokeOnMainThread(Render);
                try { _last = await _obs.DocumentProjectAsync(p, step => MainThread.BeginInvokeOnMainThread(() => { _step = $"{p.Name}: {step}"; Render(); }), _cts.Token); ok++; }
                catch (OperationCanceledException) { throw; }
                catch (Exception e) { errors.Add($"{p.Name}: {e.Message}"); }
            }
            _toast.Success($"{ok} Projekt(e) dokumentiert", errors.Count > 0 ? $"{errors.Count} mit Fehler" : "");
            if (errors.Count > 0) _error = string.Join("\n", errors);
        }
        catch (OperationCanceledException) { _error = $"Abgebrochen nach {ok} Projekt(en)."; }
        finally { _running = false; Render(); }
    }

    // ---------------------------------------------------------------- Automatik

    private View AutoCard() => Card(Stack(10,
        Caption("AUTOMATIK"),
        Row((Stack(2, Text("Ticket-Umsetzung dokumentieren, wenn ein Agent fertig ist", 13, "Text"),
                Wrap("Agent-Notiz (Auftrag, Ergebnis, Kosten, geänderte Dateien → Services) und Umsetzung im Ticket aktualisieren.", 11.5, "Muted")), Star),
            (Toggle(S.OnAgentFinished, v => { S.OnAgentFinished = v; _ = _settings.SaveAsync(); }), Auto)),
        Row((Stack(2, Text("Projekt nach jedem Push neu dokumentieren", 13, "Text"),
                Wrap("Architektur, Tickets und Probleme des Repos aktualisieren, sobald gepusht wurde.", 11.5, "Muted")), Star),
            (Toggle(S.OnPush, v => { S.OnPush = v; _ = _settings.SaveAsync(); }), Auto)),
        Row((Text("Git-Historie (Tage)", 12.5, "Text2"), Px(160)),
            (Input(S.HistoryDays.ToString(), "180", v => { if (int.TryParse(v, out var d) && d > 0) { S.HistoryDays = d; _ = _settings.SaveAsync(); } }, 100), Auto)),
        Wrap("Die frühere Extension „copit-obsidian“ (PowerShell) wird nicht mehr benötigt – Copit schreibt in dieselbe Ordnerstruktur, vorhandene Notizen werden weiterverwendet.", 11.5, "Muted")));
}
