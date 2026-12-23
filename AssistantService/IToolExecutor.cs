using Contracts;

namespace AssistantService;

/// <summary>Izvršava alat koji je model tražio (tech.md 8.2).</summary>
public interface IToolExecutor
{
    /// <summary>
    /// <paramref name="name"/> i <paramref name="arguments"/> (JSON tekst) dolaze od modela i nisu provjereni,
    /// a <paramref name="userId"/> iz sesije. Greška alata je rezultat sa opisom greške, a ne izuzetak.
    /// </summary>
    Task<ToolResult> RunAsync(string name, string arguments, string userId, CancellationToken cancellationToken);
}

/// <summary>Rezultat alata: JSON tekst za model i prijedlog otkazivanja, koji model ne može promijeniti.</summary>
public sealed record ToolResult(string Content, CancelProposal? Proposal = null);
