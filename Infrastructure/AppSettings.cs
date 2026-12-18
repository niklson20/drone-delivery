using System.Fabric;
using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Infrastructure;

/// <summary>
/// Tipizovano čitanje sekcije <c>App</c> iz konfiguracionog paketa <c>Config</c> (tech.md 9).
/// Svaki servis u svom Settings.xml navodi samo parametre koje koristi. Svaki navedeni parametar
/// mora imati ispravnu vrijednost, inače servis ne počinje sa radom. Svojstvo parametra koji servis
/// nema baca izuzetak, jer je to greška u konfiguraciji, a ne podrazumijevana vrijednost.
/// </summary>
public sealed class AppSettings
{
    public const string ConfigPackageName = "Config";
    public const string SectionName = "App";

    /// <summary>Promjenljiva okruženja sa ključem za LLM; postavlja je manifest (tech.md 8.6).</summary>
    public const string LlmApiKeyVariable = "LLM_API_KEY";

    private static readonly string[] KnownNames =
    {
        nameof(SlotSeconds), nameof(TakeoffWindowPercent), nameof(DefaultClosureSlots),
        nameof(SagaTickMs), nameof(DroneTickMs), nameof(OutboxTickMs), nameof(CallTimeoutMs),
        nameof(AssistantMaxCalls), nameof(AssistantDeadlineSeconds),
        nameof(LlmBaseUrl), nameof(LlmModel), nameof(TestMode),
    };

    // Vrijednosti su sačuvane kao objekti već provjerenog tipa, redom iz Settings.xml.
    private readonly IReadOnlyDictionary<string, object> _values;

    private AppSettings(IReadOnlyDictionary<string, object> values, string llmApiKey)
    {
        _values = values;
        LlmApiKey = llmApiKey;
    }

    public int SlotSeconds => Get<int>(nameof(SlotSeconds));
    public int TakeoffWindowPercent => Get<int>(nameof(TakeoffWindowPercent));
    public int DefaultClosureSlots => Get<int>(nameof(DefaultClosureSlots));
    public int SagaTickMs => Get<int>(nameof(SagaTickMs));
    public int DroneTickMs => Get<int>(nameof(DroneTickMs));
    public int OutboxTickMs => Get<int>(nameof(OutboxTickMs));
    public int CallTimeoutMs => Get<int>(nameof(CallTimeoutMs));
    public int AssistantMaxCalls => Get<int>(nameof(AssistantMaxCalls));
    public int AssistantDeadlineSeconds => Get<int>(nameof(AssistantDeadlineSeconds));
    public Uri LlmBaseUrl => Get<Uri>(nameof(LlmBaseUrl));
    public string LlmModel => Get<string>(nameof(LlmModel));
    public bool TestMode => Get<bool>(nameof(TestMode));

    /// <summary>Ključ za LLM; jedina vrijednost koja smije biti prazna. Nikad se ne upisuje u log.</summary>
    public string LlmApiKey { get; }

    public bool HasLlmApiKey => LlmApiKey.Length > 0;

    /// <summary>
    /// Čita sekciju App i upisuje u log pročitane vrijednosti, bez ključa. Neispravna konfiguracija
    /// se upisuje u log i baca izuzetak, pa servis ne počinje sa radom.
    /// </summary>
    public static AppSettings Load(ICodePackageActivationContext context, ILogger logger)
    {
        try
        {
            var section = context.GetConfigurationPackageObject(ConfigPackageName).Settings.Sections[SectionName];
            var raw = section.Parameters.ToDictionary(p => p.Name, p => p.Value);
            var settings = Parse(raw, Environment.GetEnvironmentVariable(LlmApiKeyVariable));

            logger.LogInformation("Konfiguracija učitana: {Settings}", settings.Describe());
            return settings;
        }
        catch (Exception ex)
        {
            logger.LogCritical(ex, "Neispravna konfiguracija u sekciji {Section}; servis se zaustavlja", SectionName);
            throw;
        }
    }

    /// <summary>Provjerava i pretvara vrijednosti iz sekcije App.</summary>
    public static AppSettings Parse(IReadOnlyDictionary<string, string> raw, string? llmApiKey)
    {
        var errors = new List<string>();
        var values = new Dictionary<string, object>();

        foreach (var (name, text) in raw)
        {
            if (!KnownNames.Contains(name))
            {
                errors.Add($"{name}: nepoznat parametar");
                continue;
            }

            var value = text.Trim();
            if (value.Length == 0)
            {
                errors.Add($"{name}: vrijednost nedostaje");
                continue;
            }

            var parsed = ParseValue(name, value);
            if (parsed is null)
                errors.Add($"{name}: neispravna vrijednost '{value}'");
            else
                values[name] = parsed;
        }

        if (errors.Count > 0)
            throw new InvalidOperationException(
                $"Neispravna konfiguracija u sekciji {SectionName}: {string.Join("; ", errors)}");

        return new AppSettings(values, (llmApiKey ?? "").Trim());
    }

    /// <summary>Vrijednosti svih parametara servisa, za log. Ključ za LLM nije među njima.</summary>
    public string Describe() => string.Join(", ", _values.Select(kv => $"{kv.Key}={Format(kv.Value)}"));

    private static object? ParseValue(string name, string value) => name switch
    {
        nameof(TakeoffWindowPercent) => ParseInt(value, 1, 100),
        nameof(LlmBaseUrl) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
                              && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri
            : null,
        nameof(LlmModel) => value,
        nameof(TestMode) => bool.TryParse(value, out var flag) ? flag : null,
        _ => ParseInt(value, 1, int.MaxValue),
    };

    private static object? ParseInt(string value, int min, int max) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
        && number >= min && number <= max
            ? number
            : null;

    private static string Format(object value) => value switch
    {
        bool flag => flag ? "true" : "false",
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    private T Get<T>(string name) =>
        _values.TryGetValue(name, out var value)
            ? (T)value
            : throw new InvalidOperationException(
                $"Parametar {name} nije u sekciji {SectionName} ovog servisa (tech.md 9).");
}
