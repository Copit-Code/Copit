using System.Diagnostics;
using Copit.Core.Models;
using Copit.Core.Obsidian;
using Copit.Core.Services;
using Copit.Core.Storage;

namespace Copit.Core.Tests;

public class ObsidianVaultTests
{
    [Fact]
    public void KeepsOwnTextAndPropertiesWhenRewriting()
    {
        var dir = Directory.CreateTempSubdirectory("vault").FullName;
        var v = new ObsidianVault(dir);
        var id = v.TicketId("ab-1");
        Assert.Equal("Copit/Tickets/AB-1", id);
        v.Write(id, [("type", "ticket"), ("tags", new List<string> { "copit" })], [("ticket", "erste Fassung")], "AB-1 Titel");

        // Nutzer ergänzt eigene Notiz, eigene Property und einen Tag
        var file = v.File(id);
        var text = File.ReadAllText(file).Replace("tags:\n  - \"copit\"", "tags:\n  - \"copit\"\n  - \"wichtig\"\nmeins: \"ja\"") + "Meine eigene Notiz.\n";
        File.WriteAllText(file, text);

        Assert.True(v.Write(id, [("type", "ticket"), ("tags", new List<string> { "copit" })], [("ticket", "zweite Fassung")]));
        var after = File.ReadAllText(file);
        Assert.Contains("zweite Fassung", after);
        Assert.DoesNotContain("erste Fassung", after);
        Assert.Contains("Meine eigene Notiz.", after);
        Assert.Contains("meins: \"ja\"", after);
        Assert.Contains("\"wichtig\"", after);
        Assert.False(v.Write(id, [("type", "ticket"), ("tags", new List<string> { "copit" })], [("ticket", "zweite Fassung")]));   // unverändert → nicht schreiben
    }

    [Fact]
    public void FindsBrokenLinksButIgnoresCodeBlocks()
    {
        var dir = Directory.CreateTempSubdirectory("vault").FullName;
        var v = new ObsidianVault(dir);
        v.Write(v.ProjectId("Shop"), [], [("x", $"{ObsidianVault.Link(v.TicketId("AB-1"), "AB-1")} und [[Copit/Fehlt|weg]]\n```mermaid\n[[nicht prüfen]]\n```")]);
        v.Write(v.TicketId("AB-1"), [], [("x", "ok")]);
        var broken = v.CheckLinks();
        Assert.Equal([("Copit/Projekte/Shop", "Copit/Fehlt")], broken);
    }

    [Fact]
    public void SafeNamesAndLinks()
    {
        Assert.Equal("GET -api-orders-{id}", ObsidianVault.SafeName("GET /api/orders/{id}"));
        Assert.Equal("[[Copit/Tickets/AB-1|AB-1 a/b]]", ObsidianVault.Link("Copit/Tickets/AB-1", "AB-1 a|b"));
    }
}

/// <summary>Ganzes Projekt dokumentieren: Beispiel-Repo mit zwei Apps, Git-Commits mit Ticket-Keys, ohne Jira/GitLab.</summary>
public class ObsidianProjectTests
{
    private static void Git(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["GIT_AUTHOR_NAME"] = psi.Environment["GIT_COMMITTER_NAME"] = "Test";
        psi.Environment["GIT_AUTHOR_EMAIL"] = psi.Environment["GIT_COMMITTER_EMAIL"] = "t@example.invalid";
        using var p = Process.Start(psi)!;
        p.WaitForExit();
    }

    private static string CreateRepo()
    {
        var repo = Directory.CreateTempSubdirectory("shop-repo").FullName;
        Directory.CreateDirectory(Path.Combine(repo, "Shop.Api", "Controllers"));
        Directory.CreateDirectory(Path.Combine(repo, "Shop.Worker"));
        File.WriteAllText(Path.Combine(repo, "Shop.Api", "Shop.Api.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk.Web\"></Project>");
        File.WriteAllText(Path.Combine(repo, "Shop.Api", "appsettings.json"), """{ "Payment": { "BaseUrl": "https://api.stripe.com/v1" } }""");
        File.WriteAllText(Path.Combine(repo, "Shop.Api", "Controllers", "OrdersController.cs"), """
            [ApiController]
            [Route("api/orders")]
            public class OrdersController(OrderService orders) : ControllerBase
            {
                [HttpGet("{id}")] public object Get(int id) => orders.Load(id);
                [HttpPost] public object Create() => orders.Create();
            }
            """);
        File.WriteAllText(Path.Combine(repo, "Shop.Api", "OrderService.cs"), """
            public class OrderService(IPaymentClient payments)
            {
                public object Load(int id) => null;
                public object Create() { payments.Charge(); return null; }
            }
            public interface IPaymentClient { void Charge(); }
            public class PaymentClient : IPaymentClient
            {
                public async void Charge() { await _http.PostAsync("https://api.stripe.com/v1/charges", null); }
            }
            """);
        File.WriteAllText(Path.Combine(repo, "Shop.Worker", "Shop.Worker.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk.Worker\"></Project>");
        File.WriteAllText(Path.Combine(repo, "Shop.Worker", "SyncWorker.cs"), """
            public class SyncWorker
            {
                async Task Run() { var o = await _http.GetFromJsonAsync<object>($"api/orders/{order.Id}"); Process.Start("git", "pull"); }
            }
            """);
        Git(repo, "init", "-q");
        Git(repo, "add", ".");
        Git(repo, "commit", "-q", "-m", "SHOP-12: Bestellungen und Zahlung");
        File.AppendAllText(Path.Combine(repo, "Shop.Worker", "SyncWorker.cs"), "\n// sync\n");
        Git(repo, "add", ".");
        Git(repo, "commit", "-q", "-m", "SHOP-13 Worker synchronisiert Bestellungen");
        return repo;
    }

    [Fact]
    public async Task DocumentsWholeProjectWithValidLinks()
    {
        AppPaths.Root = Directory.CreateTempSubdirectory("copit-obsidian-home").FullName;
        var repo = CreateRepo();
        var vaultDir = Directory.CreateTempSubdirectory("vault").FullName;
        Directory.CreateDirectory(Path.Combine(vaultDir, ".obsidian"));

        var settings = new SettingsService(new PlainProtector());
        settings.Settings.Obsidian.Vault = vaultDir;
        var data = new DataService();
        var store = new SessionStore();
        var hub = new ConnectionHub(settings);
        var gitSvc = new GitService();
        var project = new CopitProject { Name = "Shop", SourceFolder = repo, EpicKey = "" };
        data.Projects.Value.Projects.Add(project);
        var svc = new ObsidianService(settings, data, store, hub, gitSvc, new TicketScopeService(hub, data, store, new TicketChangesService(gitSvc)));

        var r = await svc.DocumentProjectAsync(project);

        Assert.Empty(r.BrokenLinks);
        Assert.Equal(2, r.Apps);
        Assert.Equal(2, r.Tickets);                         // SHOP-12, SHOP-13 aus den Commits
        string Read(string id) => File.ReadAllText(Path.Combine(vaultDir, id.Replace('/', Path.DirectorySeparatorChar) + ".md"));

        var project_ = Read("Copit/Projekte/Shop");
        Assert.Contains("[[Copit/Tickets/SHOP-12", project_);
        Assert.Contains("[[Copit/Systeme/api.stripe.com", project_);

        var orderSvc = Read("Copit/Architektur/Shop/Services/Shop.Api.OrderService");
        Assert.Contains("PaymentClient", orderSvc);         // Nutzt (über Interface)
        var payment = Read("Copit/Architektur/Shop/Services/Shop.Api.PaymentClient");
        Assert.Contains("/charges", payment);
        Assert.Contains("[[Copit/Systeme/api.stripe.com", payment);

        var worker = Read("Copit/Architektur/Shop/Services/Shop.Worker.SyncWorker");
        Assert.Contains("Shop.Api.OrdersController", worker);   // relativer Aufruf → Endpunkt der anderen App
        Assert.Contains("[[Copit/Werkzeuge/git", worker);

        var stripe = Read("Copit/Systeme/api.stripe.com");
        Assert.Contains("POST", stripe);
        Assert.Contains("BaseUrl", stripe);                // aus der Konfiguration

        var t13 = Read("Copit/Tickets/SHOP-13");
        Assert.Contains("Worker synchronisiert", t13);
        Assert.Contains("Shop.Worker.SyncWorker", t13);    // geänderte Datei → Service

        // Zweiter Lauf: eigene Notiz bleibt, entfernter Service wird als veraltet markiert
        var t13File = Path.Combine(vaultDir, "Copit", "Tickets", "SHOP-13.md");
        File.AppendAllText(t13File, "Eigene Erkenntnis.\n");
        File.Delete(Path.Combine(repo, "Shop.Worker", "SyncWorker.cs"));
        var r2 = await svc.DocumentProjectAsync(project);
        Assert.Contains("Eigene Erkenntnis.", File.ReadAllText(t13File));
        Assert.Contains("veraltet: true", Read("Copit/Architektur/Shop/Services/Shop.Worker.SyncWorker"));
        Assert.True(r2.Stale >= 1);
    }
}
