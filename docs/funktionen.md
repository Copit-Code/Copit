# Funktionen

Übersicht über die Seiten der Windows-App. Die VSCodium-Extension bietet Board, Agent-Tab, Activity, Budgets, Customize, Automationen und Zeitbuchung in derselben Logik.

- [Cockpit](#cockpit)
- [Agents und Session](#agents-und-session)
- [Änderungen pro Ticket](#änderungen-pro-ticket)
- [Activity und Budgets](#activity-und-budgets)
- [Zeitbuchung](#zeitbuchung)
- [Projekte](#projekte)
- [Automationen](#automationen)
- [Plugins](#plugins)
- [Obsidian](#obsidian)
- [Doku](#doku)
- [Customize und Einstellungen](#customize-und-einstellungen)
- [Extensions und Tools](#extensions-und-tools)

## Cockpit

Copit startet immer im Cockpit. Es zeigt:
- die Stunden des Tages und den Buchungsstand,
- zuletzt genutzte Projekte,
- laufende Agents,
- Pipelines und Reviews.

Ohne Jira- und GitLab-Verbindung erscheint ein Hinweis mit Link zu den Einstellungen.

## Agents und Session

- **Board:** Inbox → In Progress → Review → Done. Karten lassen sich per Drag & Drop verschieben. Das Menü einer Karte bietet: Öffnen, Stoppen, Status setzen, Code-Änderungen des Tickets, Archivieren und Löschen.
- **Neuer Agent:** Projekt, Titel, Ticket, Branch, Auftrag, Anbieter (Claude/Copilot), Modus (Fragen, Plan, Edit, Auto) und Modell. Optional gibt es einen eigenen git worktree pro Agent. Vorlagen aus Extensions füllen das Formular vor.
- **Session:**
  - Verlauf mit Text, Tool-Aufrufen und Sub-Agents.
  - Rückfragen des Agents erscheinen als Auswahl. Mehrere Fragen beantwortest du gesammelt und sendest sie mit **Antworten senden**. Offene Fragen entscheidet der Agent selbst.
  - Fehlende Berechtigungen lassen sich einmalig oder dauerhaft freigeben.
  - Pro Lauf werden erfasst: Agent-Zeit (Wanduhr), KI-Zeit, Tool-Zeit, Tokens, Kosten und geänderte Zeilen.
- **Kontext:** Das Kontextfenster ist wählbar. Die Prompt-Bibliothek liefert wiederkehrende Aufträge.

## Änderungen pro Ticket

Seite **Änderungen**, auch erreichbar über das Ticket-Menü im Projekt oder die Agent-Karte.

- **Übersicht:** alle Tickets mit Commits im gewählten Zeitraum, mit Titel aus Jira, Commits, Dateien, ±-Zeilen und Autoren. Zu einem Ticket gehören:
  - Commits mit dem Key in der Message,
  - Commits auf einem Branch mit dem Key im Namen, über alle Branches, auch remote.
- **Ticket-Ansicht:**
  - **Gesamtänderung** fasst alle Ticket-Commits pro Datei zusammen.
  - Alternativ ein **einzelner Commit** oder die noch **nicht committete Arbeit** eines Agents (auch im Worktree).
  - Dateibaum mit Status (neu, geändert, umbenannt, gelöscht) und ±-Balken.
  - Diff mit Zeilennummern alt und neu, Funktions- und Klassenkontext im Hunk-Kopf und hervorgehobenen geänderten Wörtern.
  - Ein Klick auf eine Zeilennummer öffnet die Datei an dieser Stelle in VS Code bzw. VSCodium.

Der Key wird exakt abgeglichen: `SHOP-1` trifft nicht `SHOP-12`.

## Lieferstatus pro Ticket

Copit zeigt zu jedem Agent, wie weit das Ticket geliefert ist: **Commit → Push → Merge Request → Pipeline → Jira**.
- **Board-Karte:** Symbole je Schritt und ein Satz als Urteil, z. B. „Gepusht · Pipeline grün“ oder „Pipeline fehlgeschlagen“.
- **Session:** Panel mit allen Schritten, Links nach GitLab und Jira, Pipeline-Jobs mit Status, Dauer und Log. Eine rote Pipeline lässt sich erneut starten.
- **Aktualisierung:** nach jedem Lauf, nach dem Verschieben einer Karte und im Hintergrund. Solange eine Pipeline läuft, alle 30 Sekunden. Wird sie grün oder rot, kommt eine Meldung.

## Activity und Budgets

- **Activity:**
  - Tag- und Wochenansicht mit Zeitleisten pro Agent und Projekt.
  - Getrennt nach KI-Zeit, Agent-Zeit und Tool-Zeit.
  - Mit Tokens und Kosten in Dollar.
  - Echte Claude-Code- und Copilot-CLI-Sessions außerhalb von Copit werden einbezogen (`~/.claude/projects`, `~/.copilot/session-state`).
- **Budgets:**
  - Als Kosten oder Stunden, pro Woche, Monat oder gesamt.
  - Begrenzt auf bestimmte Projektordner oder für alles.
  - Warnschwellen (z. B. 80 % und 100 %) werden als Hinweis gemeldet.
  - Optional ein Hard-Stop: neue Läufe werden dann blockiert.
- **Tageslimits:** je Anbieter, für Claude in Dollar, für Copilot in Stunden oder Läufen.

## Zeitbuchung

- **Vorschläge:** Die KI erstellt Buchungsvorschläge aus:
  - Agent-Läufen,
  - Commits,
  - GitLab-Aktivität (Pushes, MRs, Kommentare),
  - Notizen.

  Gebucht wird der geschätzte Aufwand einer Person, nicht die reine KI-Zeit.
- **Rückfragen mit Gedächtnis:** Antworten wie „Thema X gehört zu Ticket Y“ merkt sich Copit für die nächsten Tage.
- **Tempo-Accounts:** Copit bucht nur mit gültigem Account. Accounts kommen aus dem Ticket, aus dem Gedächtnis oder aus der Projektzuordnung.
- **Account-Status im Kalender:**
  - Der Tagesbalken ist aufgeteilt: grün mit Account, orange ohne, grau unbekannt. Darüber stehen die Stunden.
  - Das gilt auch für Buchungen von außerhalb Copit, die Accounts liest Copit über Tempo.
  - In der Tagesansicht lässt sich ein fehlender Account an der bestehenden Buchung nachtragen.
- **Tasks im Epic:** Fehlt ein passendes Ticket, legt Copit es im Epic an, mit Account.
- **Eigene Buchungen:** „+ Eigene Buchung“ legt Buchungen selbst an. Sie bleiben beim Vorschlagen erhalten; die KI verteilt nur den Rest.
- **Ganze Woche:** „Woche vorschlagen“ erzeugt Vorschläge für alle offenen Arbeitstage der Woche, „Woche buchen“ bucht sie gesammelt.
- **Wissen:** Auf der eigenen Seite **Wissen** (Navigation links) oder unter „Regeln & Wissen“ lassen sich gemerkte Accounts (pro Ticket und Jira-Projekt), Ticket→Projekt-Zuordnungen, Themen-Zuordnungen und Antworten auf Rückfragen ansehen und bearbeiten.
- **Ohne Jira:** Gebucht wird intern, auch ohne Ticket.

## Projekte

- Ein Projekt verbindet Jira-Epic, Quellordner, GitLab-Projekt, Farbe und KI-Anweisungen.
- **Ordner:**
  - Projekte lassen sich in Ordner und Unterordner gruppieren (`Kunde A/Backend`).
  - Ordner lassen sich auf- und zuklappen, der Zustand wird gespeichert.
  - Ordner lassen sich umbenennen, verschieben und löschen. Beim Löschen rücken die Projekte eine Ebene nach oben.
  - Projekte verschiebst du per Drag & Drop, über „In Ordner…“ oder im Editor.
  - Die Seitenleiste ist gruppiert, sobald Ordner existieren.
- **Mehrere Projekte in einem Epic:** Im Projekt-Editor unter „Ticket-Filter“ eine Jira-Component, ein Label oder JQL eintragen. Das Projekt zeigt dann nur passende Tickets, neue Tickets bekommen Component und Label automatisch. Ohne Filter ordnet Copit über Commits und Branches im Repo zu, manuell über Ticket → „Projekt zuordnen…“. Nicht zugeordnete Tickets sind markiert und lassen sich ausblenden.
- **Team** (Menüpunkt unter „Agents“):
  - Eigene Agents als Team mit Rollen zusammenstellen: Leiter plus Mitglieder, je mit Rolle, Rollenbeschreibung, Anbieter, Modell, Modus und Farbe. Rollen-Vorlagen: Architekt, Entwickler, Frontend, Tester, Reviewer, Doku, DevOps.
  - Organigramm mit Live-Status pro Mitglied (bereit, arbeitet, fertig, braucht dich, Fehler) und dem aktuellen Auftrag.
  - „Mit dem Leiter sprechen“ startet ein Gespräch in einem Projekt. Der Leiter vergibt Aufträge als `<auftrag an="Name">…</auftrag>`. Copit führt sie mit den Mitgliedern aus, nacheinander oder parallel, und gibt die Ergebnisse als `<ergebnis von="Name">…</ergebnis>` zurück, bis der Leiter dir antwortet. Funktioniert mit Claude und Copilot.
  - **Team-Chat** (Tab neben dem Organigramm): lockerer Gruppenchat mit dem Team für Ideen, Fixes und kurze Fragen. `@Name` spricht ein Mitglied an. Ohne `@` antwortet der Leiter und gibt an die zuständige Person weiter, damit nur die Betroffenen schreiben. Antworten sind kurz (1–2 Sätze), Details gibt es auf Nachfrage. Mitglieder können eine Person per `@Name` dazuholen (höchstens 2 Mal pro Nachricht). Jedes Mitglied hat pro Projekt eine eigene Chat-Session und sieht dort den Code. Es antwortet im Rahmen seines Modus und kann also auch direkt fixen. Ein Klick auf den Namen öffnet die Session des Mitglieds.
  - Jedes Mitglied hat pro Gespräch eine eigene Session (sichtbar auch auf dem Agents-Board) und arbeitet im Ordner des Projekts. Nach einer einstellbaren Zahl von Runden ohne deine Rückmeldung hält das Team an.
- **Zu tun** (Menüpunkt unter dem Cockpit): pro Projekt nur, was gerade Aufmerksamkeit braucht – rote Pipelines (eigener Branch, main, eigene MRs), Agents, die auf dich warten, nicht committete oder nicht gepushte Änderungen, Review-Anfragen, mergebare MRs, Tickets deren Jira-Status nicht zum Git-Stand passt (erledigt, aber nicht gemergt bzw. gemergt, aber noch offen). Projekte mit Handlungsbedarf stehen oben, ruhige eingeklappt unten. Ein Klick öffnet Agent, MR, Ticket oder Projekt.
- **Projektseite:**
  - Ticket-Board des Epics, Notizen und Sessions.
  - **Git-Stand pro Ticket** auf jeder Karte (Tooltip zeigt die Branches):
    - Branch-Symbol, cyan: Branch mit Commits, die noch nicht im Hauptbranch sind
    - Branch-Symbol, grau: Branch angelegt, noch ohne Commits
    - Merge-Symbol, grün: im Hauptbranch (Merge, Squash oder Commit mit Ticket-Key), kein offener Branch mehr
    - Merge-Symbol, gelb: schon im Hauptbranch, aber der Branch hat neue Commits
  - Neues Ticket mit KI-Ausarbeitung und Schätzung.
  - Aus einem Ticket heraus eine Session starten, mit oder ohne Branch.

## Automationen

WENN Trigger [UND Bedingungen] DANN Aktionen, mit **Testlauf**.

- **Trigger:**
  - Agent startet, ist fertig, braucht Input, ist fehlgeschlagen oder gestoppt
  - Karte verschoben, mit Von- und Nach-Spalte (z. B. Review → Done)
  - Neuer Commit, Push, neuer Branch
  - Pipeline fehlgeschlagen oder erfolgreich
  - Ticket-Status geändert, Ticket zugewiesen (per JQL eingrenzbar)
  - Zeitplan (Uhrzeit, Wochentage)
- **Aktionen:**
  - Status setzen, neuen Agent starten, Agent fortsetzen, benachrichtigen
  - Jira-Kommentar, Jira-Status ändern, Zeit buchen, Stunden-Check
  - Commit, Push (auch gezielt den Branch der Karte), Branch anlegen, Merge Request
  - Doku aktualisieren, KI fragen, Befehl ausführen
  - Aktionen aus Extensions (`ext:<id>/<aktion>`)

Platzhalter wie `{{ticket}}`, `{{title}}`, `{{summary}}`, `{{branch}}`, `{{from}}` und `{{to}}` übernehmen Werte aus dem Ereignis.

Beispiel: WENN *Karte verschoben* von **Review** nach **Done**, DANN *Push* mit Branch `{{branch}}`.

Mitgelieferte Rezepte, zum Teil ausgeschaltet:
- Fertig → Jira-Kommentar
- Pipeline rot → Fix-Agent
- Feierabend-Check
- Ticket „In Arbeit“ → Plan-Agent

## Plugins

Seite **Plugins** (unten in der Navigation): native Plugins mit eigenem Menüpunkt installieren – aus dem Marktplatz (GitHub), aus einer ZIP-Datei oder einem Ordner.
- Plugins können einen **eigenen Server-Dienst** mitbringen; auf der Plugin-Seite trägst du Adresse und Token ein, Copit merkt sich das Zertifikat (Pinning).
- Mitgeliefert: **ASP.NET Configurator** (appsettings auf Servern grafisch oder als Code), **IIS App-Pools** (Status, Start/Stop/Recyceln, Einstellungen), **nginx** (Sites, Block-Editor, Test und Reload mit Zurückrollen).
- Eigene Plugins bauen: [plugins.md](plugins.md).

## Obsidian

Eigene Seite **Obsidian**: ein ganzes Projekt als verlinkten Wissensgraphen in einen Obsidian-Vault dokumentieren.
- **Vault:** Ordner wählen oder einen der Vaults der Obsidian-App; ohne Auswahl der zuletzt geöffnete. Notizen landen im Unterordner `Copit/`.
- **Inhalt:** Projekt-Übersicht, Tickets mit Umsetzung (Commits, Merge Requests, Agents, betroffene Services), Architektur (Applikationen, Services, Endpunkte, API-Aufrufe mit Ziel, externe Systeme, Werkzeuge, Mermaid), Probleme (offene Bugs, rote Pipelines, fehlgeschlagene Agents) und Projektnotizen.
- **Links:** eindeutige Wikilinks mit Anzeigetext; nach jedem Lauf werden alle Links geprüft und defekte gemeldet.
- **Automatik:** Ticket-Umsetzung nach „Agent fertig“, Projekt nach jedem Push.
- Eigene Texte und Properties in den Notizen bleiben erhalten; nicht mehr gefundene Architektur wird als `veraltet` markiert.

## Doku

**Doku** erzeugt pro Projekt verlinktes Markdown unter `/docs` im Repo. GitHub und GitLab zeigen es direkt an.
- **Code & Architektur:** Module, Abhängigkeiten (Mermaid), Dateien und Typen.
- **Arbeit & Verlauf:** Tickets ↔ Commits ↔ MRs ↔ Agent-Sessions ↔ Zeitbuchungen.
- **Projektwissen:** Konventionen, Zuordnungen, Notizen und Entscheidungen.

Generierte Blöcke stehen zwischen Markern, alles andere bleibt erhalten. Ein Doku-Agent ergänzt Beschreibungen und darf nur unter `docs/` schreiben.

## Customize und Einstellungen

- **Permission-Regeln:**
  - Allow, Ask oder Deny für Tools und Befehle, als Matrix auch für Git-Operationen.
  - Copit gibt sie den CLIs als `--allowedTools`/`--disallowedTools` mit.
  - Die Claude-`settings.json` wird einbezogen.
- **Integrationen:** Jira, GitLab und Auto-Update.
- **Token sparen mit der Skript-Bibliothek** (Einstellungen → KI):
  - Agents legen für wiederkehrende, mechanische Aufgaben kleine Skripte an, etwa für Suchen in Dateien, Logs filtern oder Testergebnisse zusammenfassen.
  - Statt vieler einzelner Tool-Aufrufe ruft der Agent das Skript auf.
  - Copit gibt die vorhandenen Skripte als kompakten Index im Systemprompt mit.
  - Ausführen ist nur aus der Bibliothek erlaubt, die Nutzung wird gezählt.
  - Die Bibliothek liegt global (`%LOCALAPPDATA%\Copit\scripts`) oder pro Projekt (`.copit/scripts` im Repo, kann mit eingecheckt werden).
  - Startskripte: `suche.ps1`, `dateien.ps1`.

## Extensions und Tools

Extensions kommen aus GitHub oder einem lokalen Ordner und bringen mit:
- Agent-Vorlagen,
- Automations-Aktionen,
- Rezepte,
- Permission-Regeln,
- **eigene Tools** mit Navigationseintrag.

Installation, Aufbau und Veröffentlichung beschreibt [extensions.md](extensions.md).

| Extension | Inhalt |
|---|---|
| [copit-obsidian](../extensions/copit-obsidian/README.md) | **Ersetzt durch die eingebaute Seite „Obsidian“.** Wissensgraph im Obsidian-Vault: Agents, Tickets, Projekte und Architektur (Applikationen, Services, API-Aufrufe, Endpunkte, Systeme, Werkzeuge). Dazu Tagesbericht und Vault-Kontext für Agents. |
| [copit-mcp](../extensions/copit-mcp/README.md) | Tool „MCP-Auswertung“: MCP-Server bewusst auswählen, nur diese werden verwendet. Auswertung prompten, Verlauf und Export. |
| [copit-dotnet](../extensions/copit-dotnet) | Agent-Vorlagen (Tests, Review) und `dotnet test` als Aktion. |
