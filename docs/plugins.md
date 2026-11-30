# Copit-Plugins

Plugins erweitern Copit um eigene Seiten in der Navigation, etwa um appsettings auf Servern zu bearbeiten, IIS-App-Pools zu steuern oder nginx zu verwalten. Viele Plugins bringen einen eigenen **Server-Dienst** mit. Er läuft auf dem Zielserver, und Copit spricht mit ihm über HTTPS mit Token.

```
Copit (Windows)                                   Zielserver
┌──────────────────────────────┐                 ┌──────────────────────────────┐
│ Navigation → Plugin-Seite    │                 │ copit-<plugin> (Dienst)      │
│  WebView: wwwroot/index.html │  HTTPS + Token  │  ASP.NET Core + ServiceKit   │
│  copit.invoke ─► Plugin-DLL  │ ──────────────► │  /copit/health, eigene API   │
│  copit.host.service ─────────┼─────────────────┤  Backups, Pfadschutz         │
└──────────────────────────────┘                 └──────────────────────────────┘
```

- [Plugins installieren](#plugins-installieren)
- [Aufbau eines Plugins](#aufbau-eines-plugins)
- [Oberfläche (wwwroot)](#oberfläche-wwwroot)
- [Logik (DLL)](#logik-dll)
- [Server-Dienst](#server-dienst)
- [Veröffentlichen und Marktplatz](#veröffentlichen-und-marktplatz)
- [Sicherheit](#sicherheit)

## Plugins installieren

In Copit unter **Plugins** gibt es drei Wege:
- **Marktplatz:** „Installieren“ lädt das Plugin von GitHub und installiert es. Liegt der Index oder das Plugin in einem privaten Repo, braucht Copit den GitHub-Token aus den Einstellungen (derselbe wie für Updates).
- **Aus ZIP…** oder **Aus Ordner…:** installiert ein Plugin, das du schon auf der Platte hast.
- **Von Hand:** Den Plugin-Ordner (mit `plugin.json`) nach `%LOCALAPPDATA%\Copit\plugins\<id>\` legen und Copit neu starten.

Ein installiertes Plugin erscheint links in der Navigation.
- **Updates:** werden im Marktplatz angezeigt.
- **Neustart:** Ist die DLL eines Plugins schon geladen, werden Update und Entfernen erst beim nächsten Start von Copit aktiv.
- **Daten:** Einstellungen und Server-Einträge liegen unter `%LOCALAPPDATA%\Copit\plugin-data\<id>\` und bleiben bei Updates erhalten.

Hat das Plugin einen Dienst:
1. Dienst-Archiv auf dem Server entpacken (Download-Link steht im Marktplatz).
2. Als Administrator bzw. root `copit-<id> install` ausführen. Das richtet den Windows-Dienst bzw. systemd ein und zeigt **Adresse und Token** an.
3. In Copit auf der Plugin-Seite „+ Server“ wählen, Adresse und Token eintragen. Copit merkt sich das Zertifikat des Dienstes beim ersten Verbinden.

## Aufbau eines Plugins

```
mein-plugin/
  plugin.json                 Beschreibung (Pflicht)
  Copit.Plugin.Mein.dll       Logik (optional)
  wwwroot/index.html          Oberfläche
```

### plugin.json

```json
{
  "id": "mein-plugin",
  "name": "Mein Plugin",
  "version": "1.0.0",
  "description": "Was es tut",
  "author": "Team",
  "icon": "package",
  "assembly": "Copit.Plugin.Mein.dll",
  "ui": "wwwroot/index.html",
  "minCopit": "0.7.0",
  "service": { "name": "copit-mein-plugin", "description": "…", "defaultPort": 7490, "platforms": ["windows", "linux"], "install": "…" }
}
```

| Feld | Bedeutung |
|---|---|
| `id` | eindeutig, `a-z 0-9 - .`; Ordnername und Teil der URLs |
| `icon` | Icon aus Copits Satz: `package`, `sliders`, `grid`, `zap`, `refresh`, `terminal`, `code`, `link`, `lock`, `flow` … |
| `assembly` | DLL mit der Logik. Weglassen bei reinen HTML/JS-Plugins: Diese können den Dienst trotzdem über `copit.host.service` ansprechen (Beispiel: `plugins/iis-manager`). |
| `entryType` | optional: Klasse mit `ICopitPlugin` (sonst die erste gefundene) |
| `minCopit` | Mindestversion von Copit |
| `service` | optional: Angaben zum Server-Dienst |

Eine Vorlage zum Kopieren liegt in [`plugins/template`](../plugins/template). Die drei mitgelieferten Plugins sind vollständige Beispiele:

| Plugin | DLL | Dienst | Zeigt |
|---|---|---|---|
| [`aspnet-configurator`](../plugins/aspnet-configurator) | ja | Windows, Linux | Dateien auf dem Server, grafischer JSON-Editor + Code-Editor, Logik in der DLL (Zusammenführen, Diff) |
| [`iis-manager`](../plugins/iis-manager) | nein | Windows | reines HTML/JS-Plugin, Tabelle mit Aktionen, Formular + XML-Editor |
| [`nginx-manager`](../plugins/nginx-manager) | ja | Linux, Windows | Parser in der DLL, grafischer Block-Editor, Test mit automatischem Zurückrollen |

## Oberfläche (wwwroot)

Copit zeigt die Startseite in einem WebView. Zwei Dateien liefert Copit selbst:

```html
<link rel="stylesheet" href="/copit/ui.css">   <!-- Farben und Bausteine wie in Copit -->
<script src="/copit/sdk.js"></script>           <!-- window.copit -->
```

| Aufruf | Zweck |
|---|---|
| `copit.invoke(method, args)` | Methode der Plugin-DLL aufrufen |
| `copit.host.call(serverId, method, path, body)` | Anfrage an den Dienst; wirft bei Fehlern und liefert das JSON. Token und Zertifikat macht Copit. |
| `copit.host.service(…)` | wie `call`, liefert aber `{ status, ok, json, text }` ohne zu werfen |
| `copit.host.servers()` / `saveServer` / `removeServer` / `testServer` | Server dieses Plugins |
| `copit.host.get(key)` / `copit.host.set(key, value)` | Einstellungen (JSON, bleiben bei Updates erhalten) |
| `copit.host.notify(title, message, level)` | Hinweis in Copit (`info`, `success`, `warning`, `error`) |
| `copit.ui.serverBar(el, onChange, { port })` | fertige Server-Auswahl mit Hinzufügen, Testen, Bearbeiten |
| `copit.ui.jsonEditor(el, value, onChange)` | grafischer JSON-Editor (Typen, Umbenennen, Hinzufügen, Entfernen) |
| `copit.ui.codeEditor(el, text, { validate, onChange, onSave })` | Code-Editor mit Zeilennummern, Tab, Strg+S |
| `copit.ui.parseJsonc(text)` | JSON mit Kommentaren und Trailing Commas lesen |
| `copit.ui.modal` / `confirm` / `prompt` / `toast` / `tabs` / `el` | Dialoge, Hinweise, Tabs, DOM-Helfer |

Die Oberfläche darf beliebige eigene Skripte und Styles mitbringen (alles unter `wwwroot/`).

## Logik (DLL)

Eine normale .NET-9-Klassenbibliothek, die `Copit.Plugins.Abstractions` referenziert. MAUI wird nicht gebraucht.

```csharp
public sealed class MeinPlugin : CopitPlugin
{
    [PluginMethod("hello")]
    public object Hello(string name) => new { text = $"Hallo {name}!" };

    [PluginMethod("serverTime")]
    public async Task<string> ServerTime(string serverId, CancellationToken ct)
    {
        var server = Host.Servers.First(s => s.Id == serverId);
        using var http = Host.CreateServiceClient(server);   // Token + Zertifikatsprüfung
        return await http.GetStringAsync("time", ct);
    }
}
```

- **Parameter:** werden aus dem JSON-Objekt nach Namen gebunden. `CancellationToken` und `IPluginHost` werden eingesetzt.
- **Rückgaben:** als JSON. Ausnahmen kommen in der Oberfläche als Fehlermeldung an.
- **`IPluginHost`:** bietet `Servers`, `CreateServiceClient`, `GetSetting`/`SetSettingAsync`, `Notify`, `Log`, `DataDirectory` und `CopitVersion`.
- **Abhängigkeiten** (NuGet-Pakete) kommen mit in den Plugin-Ordner. Jedes Plugin wird in einen eigenen Load-Context geladen. **`Copit.Plugins.Abstractions.dll` nicht mitliefern**, die stellt Copit.

```xml
<ItemGroup>
  <Reference Include="Copit.Plugins.Abstractions"><HintPath>…\Copit.Plugins.Abstractions.dll</HintPath><Private>false</Private></Reference>
  <None Include="plugin.json" CopyToOutputDirectory="PreserveNewest" />
  <None Include="wwwroot\**\*" CopyToOutputDirectory="PreserveNewest" />
</ItemGroup>
```

## Server-Dienst

Eine kleine ASP.NET-Core-App mit `Copit.Plugins.ServiceKit`:

```csharp
using Copit.Plugins.ServiceKit;

return CopitService.Run("mein-plugin", "Copit Mein Plugin", args, 7490, app =>
{
    app.MapGet("/time", () => Results.Json(new { time = DateTime.Now }));
});
```

**Was ServiceKit mitbringt:**
- **Token:** Wird beim ersten Start erzeugt. Jede Anfrage braucht `Authorization: Bearer <token>`, nur `/copit/health` ist offen.
- **HTTPS:** mit selbstsigniertem Zertifikat (10 Jahre gültig). Copit merkt sich den Fingerabdruck beim ersten Verbinden und verweigert danach jedes andere Zertifikat.
- **Konfiguration:** `copit-service.json` im Datenordner. Windows: `C:\ProgramData\copit-plugins\<id>\`, Linux als root: `/var/lib/copit-plugins/<id>/`. Darin stehen `token`, `port`, `https`, `allowedRoots` und `settings`.
- **`PathGuard`:** Zugriffe nur innerhalb von `allowedRoots`.
- **`BackupStore`:** Backups vor jeder Änderung, mit Liste und Wiederherstellen.
- **Fehler** als JSON `{ "error": "…" }`, mit passendem Status (400, 403, 404).
- **Kommandozeile:**
  - `install` / `uninstall`: Windows-Dienst bzw. systemd, Firewall-Regel unter Windows
  - `token`, `new-token`, `info`
  - `--port`

## Veröffentlichen und Marktplatz

Plugins im Copit-Repo werden über den Workflow **Plugin-Release** gebaut. Auslöser ist ein Tag:

```bash
git tag plugin-nginx-manager-v1.1.0 && git push origin plugin-nginx-manager-v1.1.0
```

**Was der Workflow tut:**
- Er führt die Plugin-Tests aus.
- Er baut `<id>-<version>.zip` (plugin.json, DLLs, wwwroot) und den Dienst als eigenständige Einzeldatei: `copit-<id>-<version>-win-x64.zip` bzw. `-linux-x64.tar.gz`.
- Er hängt alles an ein GitHub-Release. Dieses Release wird nicht „latest“, damit der Auto-Updater von Copit es nicht für ein App-Update hält.

**Marktplatz-Index:** `plugins/index.json` (umstellbar in Copit unter Plugins → Index). Pro Plugin: `id`, `name`, `description`, `version`, `download` (ZIP-URL), `icon`, `author`, `minCopit` und optional `service.downloads` je Plattform. Eigene Plugins kannst du aus jedem GitHub-Repo veröffentlichen. Trag sie in einen eigenen Index ein oder installiere sie per ZIP.

## Sicherheit

- Plugin-DLLs laufen mit deinen Rechten in Copit. Installiere nur Plugins aus Quellen, denen du vertraust.
- Die Oberfläche spricht Copit über einen lokalen Server an: nur `127.0.0.1`, zufälliger Port, Sitzungs-Token. Tokens für die Dienste speichert Copit verschlüsselt (Windows DPAPI), die Oberfläche sieht sie nie.
- Dienste prüfen Token und erlaubte Ordner und legen vor Änderungen Backups an. Der nginx-Dienst rollt Änderungen zurück, wenn `nginx -t` fehlschlägt.
