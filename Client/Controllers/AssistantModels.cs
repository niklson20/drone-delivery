using System.Text.Json.Serialization;
using Contracts;

namespace Client.Controllers;

/// <summary>Tijelo POST <c>/api/assistant/messages</c>; polje koje nedostaje daje 400 <c>invalid_message</c>.</summary>
public sealed record AssistantMessageRequest(string? Text, AssistantHistoryMessage?[]? History);

/// <summary>Poruka iz istorije; <c>role</c> je „user" ili „assistant".</summary>
public sealed record AssistantHistoryMessage(string? Role, string? Text);

/// <summary>Odgovor asistenta (tech.md 8.3). Posljednja tri polja postoje samo u testnom režimu.</summary>
public sealed record AssistantMessageResponse
{
    public bool Available { get; init; }

    public required string Text { get; init; }

    /// <summary>Iz ovoga stranica crta dugme „Potvrdi".</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CancelProposal? Proposal { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? ToolCalls { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LlmCalls { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public UnavailableReason? UnavailableReason { get; init; }
}
