using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Copit.Plugins;

/// <summary>
/// Beschreibung eines Plugins (<c>plugin.json</c> im Plugin-Ordner).
/// Ein Plugin ist ein Ordner mit plugin.json, optional einer DLL (Logik) und <c>wwwroot/</c> (Oberfläche).
/// </summary>
public sealed class PluginManifest
{
    /// <summary>Eindeutige ID, nur a-z 0-9 - . (z. B. "aspnet-configurator").</summary>
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "1.0.0";
    public string Description { get; set; } = "";
    public string Author { get; set; } = "";
    public string Homepage { get; set; } = "";
    /// <summary>Icon-Name aus Copits Icon-Satz für den Navigationseintrag (z. B. "sliders", "grid", "zap").</summary>
    public string Icon { get; set; } = "package";
    /// <summary>DLL mit der Plugin-Logik (relativ zum Plugin-Ordner). Leer = reines HTML/JS-Plugin.</summary>
    public string? Assembly { get; set; }
    /// <summary>Vollständiger Typname der Klasse, die <see cref="ICopitPlugin"/> implementiert. Leer = erste gefundene.</summary>
    public string? EntryType { get; set; }
    /// <summary>Startseite der Oberfläche (relativ zum Plugin-Ordner).</summary>
    public string Ui { get; set; } = "wwwroot/index.html";
    /// <summary>Mindestversion von Copit (z. B. "0.7.0").</summary>
    public string MinCopit { get; set; } = "";
    /// <summary>Server-Dienst, den das Plugin braucht (optional).</summary>
    public PluginServiceInfo? Service { get; set; }

    public static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static PluginManifest Load(string file)
    {
        var m = JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(file), Json) ?? throw new InvalidDataException("plugin.json ist leer.");
        m.Validate();
        return m;
    }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Id) || !System.Text.RegularExpressions.Regex.IsMatch(Id, "^[a-z0-9][a-z0-9.\\-]*$"))
            throw new InvalidDataException($"Ungültige Plugin-ID „{Id}“ – erlaubt sind a-z, 0-9, - und .");
        if (string.IsNullOrWhiteSpace(Name)) Name = Id;
        if (Assembly != null && (Assembly.Contains("..") || Path.IsPathRooted(Assembly))) throw new InvalidDataException("Assembly muss relativ im Plugin-Ordner liegen.");
        if (Ui.Contains("..") || Path.IsPathRooted(Ui)) throw new InvalidDataException("Ui muss relativ im Plugin-Ordner liegen.");
    }
}

/// <summary>Server-Dienst eines Plugins (wird auf den Zielservern installiert).</summary>
public sealed class PluginServiceInfo
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public int DefaultPort { get; set; } = 7480;
    /// <summary>"windows", "linux".</summary>
    public List<string> Platforms { get; set; } = [];
    /// <summary>Kurzanleitung zur Installation (Markdown).</summary>
    public string Install { get; set; } = "";
}

/// <summary>Ein Zielserver mit installiertem Plugin-Dienst. Das Token speichert Copit verschlüsselt separat.</summary>
public sealed class PluginServer
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Name { get; set; } = "";
    /// <summary>Basis-URL des Dienstes, z. B. https://srv01:7480</summary>
    public string Url { get; set; } = "";
    /// <summary>Zertifikat des Dienstes (SHA-256), beim ersten Verbinden gemerkt.</summary>
    public string? CertThumbprint { get; set; }
    public string Notes { get; set; } = "";
}

/// <summary>Logik eines Plugins. Die Oberfläche ruft Methoden über <c>copit.invoke("name", args)</c> auf.</summary>
public interface ICopitPlugin
{
    /// <summary>Einmal nach dem Laden.</summary>
    Task InitializeAsync(IPluginHost host);
    /// <summary>Aufruf aus der Oberfläche. Rückgabe wird als JSON an die Oberfläche geschickt.</summary>
    Task<object?> InvokeAsync(string method, JsonElement args, CancellationToken ct);
}

/// <summary>Was Copit einem Plugin bereitstellt.</summary>
public interface IPluginHost
{
    PluginManifest Manifest { get; }
    /// <summary>Ordner des Plugins (DLLs, wwwroot).</summary>
    string PluginDirectory { get; }
    /// <summary>Ordner für Daten des Plugins (bleibt bei Updates erhalten).</summary>
    string DataDirectory { get; }
    /// <summary>Copit-Version, z. B. "0.7.0".</summary>
    string CopitVersion { get; }

    /// <summary>Einstellungen des Plugins (JSON, bleibt bei Updates erhalten).</summary>
    T? GetSetting<T>(string key);
    Task SetSettingAsync<T>(string key, T value);

    /// <summary>Zielserver dieses Plugins.</summary>
    IReadOnlyList<PluginServer> Servers { get; }
    /// <summary>HTTP-Client für den Dienst auf dem Server – mit Token und Zertifikatsprüfung (Pinning).</summary>
    HttpClient CreateServiceClient(PluginServer server);

    /// <summary>Hinweis in Copit anzeigen. level: info | success | warning | error.</summary>
    void Notify(string title, string message = "", string level = "info");
    void Log(string message);
}

/// <summary>Methode, die die Oberfläche über <c>copit.invoke</c> aufrufen darf.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class PluginMethodAttribute(string? name = null) : Attribute
{
    public string? Name { get; } = name;
}

/// <summary>
/// Bequeme Basis: Methoden mit <see cref="PluginMethodAttribute"/> werden per Name aufgerufen,
/// Parameter aus dem JSON-Objekt nach Namen gebunden (CancellationToken und IPluginHost werden injiziert).
/// </summary>
public abstract class CopitPlugin : ICopitPlugin
{
    private Dictionary<string, MethodInfo>? _methods;
    protected IPluginHost Host { get; private set; } = null!;

    public virtual Task InitializeAsync(IPluginHost host) { Host = host; return Task.CompletedTask; }

    public async Task<object?> InvokeAsync(string method, JsonElement args, CancellationToken ct)
    {
        _methods ??= GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .Select(m => (m, a: m.GetCustomAttribute<PluginMethodAttribute>())).Where(x => x.a != null)
            .ToDictionary(x => x.a!.Name ?? x.m.Name, x => x.m, StringComparer.OrdinalIgnoreCase);
        if (!_methods.TryGetValue(method, out var mi)) throw new InvalidOperationException($"Unbekannte Methode „{method}“.");
        var ps = mi.GetParameters();
        var values = new object?[ps.Length];
        for (var i = 0; i < ps.Length; i++)
        {
            var p = ps[i];
            if (p.ParameterType == typeof(CancellationToken)) { values[i] = ct; continue; }
            if (p.ParameterType == typeof(IPluginHost)) { values[i] = Host; continue; }
            if (args.ValueKind == JsonValueKind.Object && TryGet(args, p.Name!, out var v))
                values[i] = v.Deserialize(p.ParameterType, PluginManifest.Json);
            else if (ps.Length == 1 || (ps.Length == 2 && ps[1].ParameterType == typeof(CancellationToken)))
                values[i] = args.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? (p.HasDefaultValue ? p.DefaultValue : null) : args.Deserialize(p.ParameterType, PluginManifest.Json);
            else values[i] = p.HasDefaultValue ? p.DefaultValue : p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null;
        }
        object? result;
        try { result = mi.Invoke(this, values); }
        catch (TargetInvocationException e) when (e.InnerException != null) { throw e.InnerException; }
        if (result is Task t)
        {
            await t.ConfigureAwait(false);
            // Nach dem deklarierten Typ gehen: async Task liefert intern ein Task<VoidTaskResult>
            return mi.ReturnType.IsGenericType && mi.ReturnType.GetGenericTypeDefinition() == typeof(Task<>)
                ? mi.ReturnType.GetProperty("Result")!.GetValue(t) : null;
        }
        return result;
    }

    private static bool TryGet(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var p in obj.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) { value = p.Value; return true; }
        value = default;
        return false;
    }
}
