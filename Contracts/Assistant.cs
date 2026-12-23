using System.Runtime.Serialization;
using Microsoft.ServiceFabric.Services.Remoting;

namespace Contracts;

// AssistantService (tech.md 4 i 8): stateless, bez particije.

/// <summary>AI asistent; nema poziv koji mijenja stanje.</summary>
public interface IAssistantService : IService
{
    /// <summary>Jedna poruka korisnika, sa istorijom iz pregledača (tech.md 8.4).</summary>
    Task<AskResult> AskAsync(AskRequest request, CancellationToken cancellationToken);
}

/// <summary>Ko je napisao poruku u istoriji razgovora.</summary>
public enum ChatRole
{
    User,
    Assistant,
}

/// <summary>Zašto asistent nije dostupan; vraća se u testnom režimu (tech.md 8.3).</summary>
public enum UnavailableReason
{
    /// <summary>Kvota besplatnog plana je potrošena.</summary>
    Quota,

    /// <summary>Istekao je rok za poruku.</summary>
    Timeout,

    Error,
}

/// <summary>Poruka iz istorije razgovora, samo tekst.</summary>
[DataContract]
public sealed record ChatMessage
{
    [DataMember] public ChatRole Role { get; init; }

    [DataMember] public required string Text { get; init; }
}

[DataContract]
public sealed record AskRequest
{
    /// <summary>Najviše znakova u jednoj poruci, i novoj i iz istorije (tech.md 8.3).</summary>
    public const int MaxTextLength = 2000;

    /// <summary>Najviše poruka u istoriji (tech.md 8.4).</summary>
    public const int MaxHistory = 10;

    /// <summary>Iz sesije, nikad od modela.</summary>
    [DataMember] public required string UserId { get; init; }

    [DataMember] public required string Text { get; init; }

    /// <summary>Najviše 10 posljednjih poruka.</summary>
    [DataMember] public required ChatMessage[] History { get; init; }
}

/// <summary>Prijedlog otkazivanja iz alata cancel_order; model ga ne može izmisliti ni promijeniti (tech.md 8.3).</summary>
[DataContract]
public sealed record CancelProposal
{
    [DataMember] public required string OrderId { get; init; }

    [DataMember] public int X { get; init; }

    [DataMember] public int Y { get; init; }

    [DataMember] public long PriceCents { get; init; }
}

[DataContract]
public sealed record AskResult
{
    [DataMember] public bool Available { get; init; }

    /// <summary>Odgovor asistenta, ili poruka o nedostupnosti.</summary>
    [DataMember] public required string Text { get; init; }

    [DataMember] public CancelProposal? Proposal { get; init; }

    /// <summary>Nazivi pozvanih alata, redom.</summary>
    [DataMember] public required string[] ToolCalls { get; init; }

    /// <summary>Broj poziva LLM-a, najviše 5.</summary>
    [DataMember] public int LlmCalls { get; init; }

    /// <summary>Samo kada Available nije true.</summary>
    [DataMember] public UnavailableReason? UnavailableReason { get; init; }
}
