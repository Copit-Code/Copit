using Copit.Plugins;

namespace Copit.Plugin.Template;

/// <summary>Logik des Plugins. Methoden mit [PluginMethod] ruft die Oberfläche über copit.invoke("name", { … }) auf.</summary>
public sealed class TemplatePlugin : CopitPlugin
{
    [PluginMethod("hello")]
    public object Hello(string name) => new { text = $"Hallo {name}!", copit = Host.CopitVersion, servers = Host.Servers.Count };

    /// <summary>Beispiel: Dienst direkt aus der DLL aufrufen (Token und Zertifikat prüft Copit).</summary>
    [PluginMethod("serverTime")]
    public async Task<string> ServerTime(string serverId, CancellationToken ct)
    {
        var server = Host.Servers.FirstOrDefault(s => s.Id == serverId) ?? throw new InvalidOperationException("Server nicht gefunden.");
        using var http = Host.CreateServiceClient(server);
        return await http.GetStringAsync("time", ct);
    }
}
