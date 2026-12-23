namespace AssistantService;

/// <summary>
/// System prompt iz <c>Prompts/system.txt</c> (tech.md 8.5), ugrađen u DLL. Pravila koja moraju uvijek
/// važiti (userId, potvrda, broj poziva) su u kodu, a ne ovdje.
/// </summary>
public static class SystemPrompt
{
    private const string ResourceName = "system.txt";

    public static string Text { get; } = Load();

    private static string Load()
    {
        using var stream = typeof(SystemPrompt).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Nedostaje ugrađena datoteka {ResourceName}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Trim();
    }
}
