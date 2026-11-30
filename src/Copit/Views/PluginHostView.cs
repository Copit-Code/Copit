using Copit.Core.Plugins;
using Copit.Services;
using static Copit.Views.Ui;

namespace Copit.Views;

/// <summary>Oberfläche eines Plugins: WebView auf die lokale Plugin-Brücke (wwwroot des Plugins + sdk.js).</summary>
public class PluginHostView : ContentView, IActivatable
{
    private readonly PluginManager _plugins;
    private readonly PluginBridge _bridge;
    private readonly string _id;
    private WebView? _web;

    public PluginHostView(PluginManager plugins, PluginBridge bridge, string id)
    {
        _plugins = plugins; _bridge = bridge; _id = id;
        BackgroundColor = C("Bg");
    }

    public void OnActivated(object? parameter)
    {
        var p = _plugins.Get(_id);
        if (p == null || p.Disabled || p.Error != null || !p.HasUi)
        {
            _web = null;
            Content = new VerticalStackLayout
            {
                Padding = new Thickness(26, 22), Spacing = 8,
                Children =
                {
                    Caption("Plugin"), H1(p?.Manifest.Name ?? _id),
                    Wrap(p == null ? "Das Plugin ist nicht (mehr) installiert." : p.Disabled ? "Das Plugin ist deaktiviert (Plugins → Aktivieren)."
                        : p.Error != null ? "Fehler beim Laden: " + p.Error : "Das Plugin hat keine Oberfläche.", 13, p?.Error != null ? "Red" : "Text2"),
                },
            };
            return;
        }
        if (_web != null) return;   // Zustand der Oberfläche behalten
        _web = new WebView { Source = _bridge.UrlFor(p), BackgroundColor = C("Bg") };
        Content = _web;
    }
}
