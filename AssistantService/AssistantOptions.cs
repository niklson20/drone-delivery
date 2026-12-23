namespace AssistantService;

/// <summary>Model, ograničenja i rokovi petlje (tech.md 8.1 i 9). Testovi zadaju kraće rokove.</summary>
public sealed record AssistantOptions
{
    public required string Model { get; init; }

    /// <summary>Najviše poziva LLM-a po poruci; ponovljen poziv se takođe broji.</summary>
    public int MaxCalls { get; init; } = 5;

    /// <summary>Rok za cijelu poruku, zajedno sa alatima i ponavljanjem.</summary>
    public TimeSpan Deadline { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Rok za jedan poziv LLM-a; istek se tretira kao 503.</summary>
    public TimeSpan CallTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Pauza prije jedinog ponavljanja.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(2);
}
