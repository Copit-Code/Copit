using Copit.Plugins.ServiceKit;

// Dienst des Plugins: Token-Prüfung, HTTPS, /copit/health, Windows-Dienst/systemd und „install“ bringt CopitService mit.
return CopitService.Run("mein-plugin", "Copit Mein Plugin", args, 7490, app =>
{
    app.MapGet("/time", () => Results.Json(new { machine = Environment.MachineName, time = DateTime.Now }));
});
