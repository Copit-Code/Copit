using Copit.Core.Models;
using Copit.Core.Plugins;
using Copit.Core.Services;
using Copit.Services;
using static Copit.Views.Ui;

namespace Copit.Views;

/// <summary>Plugins: installierte Plugins verwalten und neue aus dem Marktplatz (GitHub) installieren.</summary>
public class PluginsView : ContentView, IActivatable
{
    private readonly PluginManager _plugins;
    private readonly SettingsService _settings;
    private readonly NavigationService _nav;
    private readonly ToastService _toast;
    private readonly VerticalStackLayout _page = new() { Spacing = 18, Padding = new Thickness(26, 22, 26, 30) };
    private MarketIndex? _index;
    private string? _indexError;
    private bool _loadingIndex;
    private string? _busy;
    private bool _restartNeeded;

    public PluginsView(PluginManager plugins, SettingsService settings, NavigationService nav, ToastService toast)
    {
        _plugins = plugins; _settings = settings; _nav = nav; _toast = toast;
        BackgroundColor = C("Bg");
        Content = new ScrollView { Content = _page };
        _plugins.Changed += () => MainThread.BeginInvokeOnMainThread(Render);
    }

    public void OnActivated(object? parameter)
    {
        Render();
        if (_index == null && !_loadingIndex) _ = LoadIndexAsync();
    }

    private async Task LoadIndexAsync()
    {
        _loadingIndex = true; _indexError = null; Render();
        try { _index = await _plugins.FetchIndexAsync(); }
        catch (Exception e) { _indexError = e.Message; }
        finally { _loadingIndex = false; Render(); }
    }

    private void Render()
    {
        _page.Children.Clear();
        _page.Add(Row(
            (Stack(3, Caption("Erweitern"), H1("Plugins"),
                Wrap("Plugins bringen eigene Seiten mit – z. B. zum Bearbeiten von appsettings auf Servern, für IIS-App-Pools oder nginx. " +
                     "Viele haben einen eigenen Dienst, den du auf dem Zielserver installierst; in Copit trägst du dann Adresse und Token ein.", 12.5, "Muted")), Star),
            (HStack(8, Btn("Aus ZIP…", () => _ = InstallZipAsync()), Btn("Aus Ordner…", () => _ = InstallFolderAsync()), Ghost("Plugin-Ordner", () => Dialogs.OpenFolder(_plugins.Root))), Auto)));
        if (_restartNeeded) _page.Add(Card(Row((Wrap("Einige Änderungen werden erst nach einem Neustart von Copit aktiv (geladene Plugin-DLLs lassen sich nicht im laufenden Betrieb tauschen).", 12.5, "Amber"), Star))));
        if (_busy != null) _page.Add(Row((new ActivityIndicator { IsRunning = true, Color = C("Accent"), WidthRequest = 16, HeightRequest = 16 }, Auto), (Text(_busy, 12.5, "Text2"), Star)));
        _page.Add(Installed());
        _page.Add(Market());
    }

    // ---------------------------------------------------------------- Installiert

    private View Installed()
    {
        var list = _plugins.Plugins.OrderBy(p => p.Manifest.Name).ToList();
        var body = new VerticalStackLayout { Spacing = 8 };
        body.Add(Caption($"INSTALLIERT ({list.Count})"));
        if (list.Count == 0) body.Add(Wrap("Noch keine Plugins. Unten im Marktplatz installieren – oder DLLs samt plugin.json in den Plugin-Ordner legen.", 12.5, "Muted"));
        foreach (var p in list)
        {
            var m = p.Manifest;
            var state = p.Pending ?? (p.Disabled ? "deaktiviert" : p.Error != null ? "Fehler: " + p.Error : p.Instance != null ? "geladen" : m.Assembly == null ? "bereit (nur Oberfläche)" : "bereit");
            var stateColor = p.Pending != null ? "Amber" : p.Error != null ? "Red" : p.Disabled ? "Muted" : "Green";
            var market = _index?.Plugins.FirstOrDefault(x => x.Id.Equals(p.Id, StringComparison.OrdinalIgnoreCase));
            var actions = HStack(6);
            if (p.HasUi && !p.Disabled && p.Error == null) actions.Add(Primary("Öffnen", () => _nav.Go("plugin:" + p.Id)));
            if (market != null && PluginManager.IsNewer(market.Version, m.Version) && p.Pending == null)
                actions.Add(Btn($"Update {market.Version}", () => _ = InstallAsync(market)));
            actions.Add(Ghost(p.Disabled ? "Aktivieren" : "Deaktivieren", () => _ = ToggleAsync(p)));
            actions.Add(IconBtn("folder", () => Dialogs.OpenFolder(p.Directory), "Ordner öffnen", 13));
            if (p.Pending == null) actions.Add(IconBtn("trash", () => _ = UninstallAsync(p), "Entfernen", 13));
            body.Add(Box(Row(
                (Glyph(string.IsNullOrWhiteSpace(m.Icon) ? "package" : m.Icon, 18, "Accent"), Px(30)),
                (Stack(2,
                    HStack(8, Text(m.Name, 14, "Text", bold: true), Mono("v" + m.Version, 11, "Muted"), Mono(state, 11, stateColor)),
                    Wrap(m.Description, 12, "Text2"),
                    Mono(string.Join(" · ", new[] { m.Author, m.Service != null ? "Dienst: " + m.Service.Name : null }.Where(x => !string.IsNullOrWhiteSpace(x))), 10.5, "Muted")), Star),
                (actions, Auto)), C("Panel"), new Thickness(12, 10)));
        }
        return Card(body);
    }

    // ---------------------------------------------------------------- Marktplatz

    private View Market()
    {
        var body = new VerticalStackLayout { Spacing = 8 };
        body.Add(Row((Caption("MARKTPLATZ"), Star), (IconBtn("refresh", () => _ = LoadIndexAsync(), "Neu laden", 13), Auto)));
        if (_loadingIndex) body.Add(Text("Lade Marktplatz…", 12.5, "Muted"));
        else if (_indexError != null) body.Add(Wrap("Marktplatz nicht erreichbar: " + _indexError, 12.5, "Red"));
        else if (_index != null)
        {
            if (_index.Plugins.Count == 0) body.Add(Text("Keine Plugins im Index.", 12.5, "Muted"));
            foreach (var e in _index.Plugins.OrderBy(x => x.Name))
            {
                var installed = _plugins.Get(e.Id);
                var action = installed == null ? (View)Primary("Installieren", () => _ = InstallAsync(e))
                    : PluginManager.IsNewer(e.Version, installed.Manifest.Version) ? Btn($"Update {e.Version}", () => _ = InstallAsync(e))
                    : Mono("installiert", 11, "Green");
                var service = new VerticalStackLayout { Spacing = 2 };
                if (e.Service != null)
                {
                    service.Add(Wrap($"Dienst „{e.Service.Name}“ ({string.Join(", ", e.Service.Platforms)}): {e.Service.Description}", 11.5, "Muted"));
                    var links = HStack(8);
                    foreach (var (platform, link) in e.Service.Downloads) links.Add(Ghost($"Dienst für {platform} laden", () => _ = Dialogs.OpenUrl(link)));
                    if (links.Children.Count > 0) service.Add(links);
                }
                body.Add(Box(Row(
                    (Glyph(string.IsNullOrWhiteSpace(e.Icon) ? "package" : e.Icon, 18, "Accent"), Px(30)),
                    (Stack(2, HStack(8, Text(e.Name, 14, "Text", bold: true), Mono("v" + e.Version, 11, "Muted"), Mono(e.Author, 11, "Muted")), Wrap(e.Description, 12, "Text2"), service), Star),
                    (action, Auto)), C("Panel"), new Thickness(12, 10)));
            }
        }
        var url = _settings.Settings.Plugins.IndexUrl;
        body.Add(Row((Text("Index", 12, "Text2"), Px(60)),
            (Input(url, PluginDefaults.IndexUrl, v => { _settings.Settings.Plugins.IndexUrl = string.IsNullOrWhiteSpace(v) ? PluginDefaults.IndexUrl : v.Trim(); _ = _settings.SaveAsync(); }), Star),
            (Ghost("Standard", () => { _settings.Settings.Plugins.IndexUrl = PluginDefaults.IndexUrl; _ = _settings.SaveAsync(); _ = LoadIndexAsync(); }), Auto)));
        body.Add(Wrap("Private Repositories: GitHub-Token unter Customize → Updates hinterlegen. Plugins laufen mit deinen Rechten – nur Plugins aus vertrauenswürdigen Quellen installieren.", 11.5, "Muted"));
        return Card(body);
    }

    // ---------------------------------------------------------------- Aktionen

    private async Task InstallAsync(MarketEntry e)
    {
        if (string.IsNullOrWhiteSpace(e.Download)) { _toast.Show("Kein Download", e.Name, NoticeLevel.Warning); return; }
        if (!await Dialogs.Confirm($"{e.Name} installieren?", $"Version {e.Version} von {e.Author}\n{e.Download}\n\nPlugins laufen mit deinen Rechten. Nur installieren, wenn du der Quelle vertraust.", "Installieren")) return;
        await RunAsync($"Installiere {e.Name}…", async () =>
        {
            var (m, restart) = await _plugins.InstallFromUrlAsync(e.Download);
            Done(m.Name, m.Version, restart);
        });
    }

    private async Task InstallZipAsync()
    {
        var file = await FilePicker.Default.PickAsync(new PickOptions { PickerTitle = "Plugin-ZIP wählen" });
        if (file == null) return;
        await RunAsync("Installiere…", () => { var (m, r) = _plugins.InstallFromZip(file.FullPath); Done(m.Name, m.Version, r); return Task.CompletedTask; });
    }

    private async Task InstallFolderAsync()
    {
        var dir = await Dialogs.PickFolderAsync();
        if (string.IsNullOrWhiteSpace(dir)) return;
        await RunAsync("Installiere…", () => { var (m, r) = _plugins.InstallFromFolder(dir); Done(m.Name, m.Version, r); return Task.CompletedTask; });
    }

    private void Done(string name, string version, bool restart)
    {
        _restartNeeded |= restart;
        _toast.Success(restart ? $"{name} {version} wird nach dem Neustart aktiv" : $"{name} {version} installiert", restart ? "Copit neu starten, um das Update zu laden." : "Der Eintrag erscheint links in der Navigation.");
    }

    private async Task UninstallAsync(LoadedPlugin p)
    {
        if (!await Dialogs.Confirm($"{p.Manifest.Name} entfernen?", "Einstellungen und Server-Einträge des Plugins bleiben erhalten.", "Entfernen")) return;
        await RunAsync("Entferne…", () => { _restartNeeded |= _plugins.Uninstall(p.Id); return Task.CompletedTask; });
    }

    private async Task ToggleAsync(LoadedPlugin p)
    {
        await _plugins.SetDisabledAsync(p.Id, !p.Disabled);
        _restartNeeded |= p.Instance != null || !p.Disabled;
    }

    private async Task RunAsync(string label, Func<Task> work)
    {
        _busy = label; Render();
        try { await work(); }
        catch (Exception e) { _toast.Show("Fehlgeschlagen", e.Message, NoticeLevel.Error); }
        finally { _busy = null; Render(); }
    }
}
