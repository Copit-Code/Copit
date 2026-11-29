# Copit-Plugins

Mitgelieferte Plugins und der Marktplatz-Index ([`index.json`](index.json)).

| Plugin | Inhalt |
|---|---|
| [aspnet-configurator](aspnet-configurator) | appsettings von ASP.NET-Core-Applikationen auf Servern bearbeiten. Grafisch oder als Code, mit wirksamer Konfiguration, Backups, Übernahme aus dem IIS. Dienst für Windows und Linux. |
| [iis-manager](iis-manager) | IIS-App-Pools und Sites: Status, Start/Stop/Recyceln, Worker-Prozesse, Einstellungen als Formular oder XML. Dienst für Windows. |
| [nginx-manager](nginx-manager) | nginx-Konfiguration: Sites (de)aktivieren, Blöcke grafisch oder als Code, Vorlagen, Test und Reload mit automatischem Zurückrollen. Dienst für Linux (und Windows). |
| [template](template) | Vorlage für eigene Plugins (DLL + Oberfläche + Dienst) |

Jedes Plugin hat `client/` (plugin.json, wwwroot, optional DLL) und optional `service/` (Server-Dienst).

```bash
dotnet build plugins/nginx-manager/client                     # Plugin-Ordner: client/bin/Debug/net9.0
dotnet publish plugins/nginx-manager/service -r linux-x64 --self-contained -p:PublishSingleFile=true
dotnet test tests/Copit.Plugins.Tests
```

Veröffentlichen per Tag `plugin-<id>-v<version>`, siehe [docs/plugins.md](../docs/plugins.md).
