using System.Text.Json;
using Contracts;
using Infrastructure;
using Microsoft.AspNetCore.Mvc;

namespace Client.Controllers;

/// <summary>
/// Chat sa asistentom (tech.md 8.3). Korisnik se uzima iz kolačića, a asistent ništa ne mijenja: potvrda
/// otkazivanja ide na <see cref="OrdersController.Cancel"/>, mimo modela.
/// </summary>
[ApiController]
[Route("api/assistant")]
public sealed class AssistantController : ControllerBase
{
    private readonly Proxies _proxies;
    private readonly AppSettings _settings;
    private readonly ILogger<AssistantController> _logger;

    public AssistantController(Proxies proxies, AppSettings settings, ILogger<AssistantController> logger)
    {
        _proxies = proxies;
        _settings = settings;
        _logger = logger;
    }

    /// <summary>
    /// Jedna poruka sa istorijom iz pregledača. Nedostupan LLM je i dalje 200, sa <c>available: false</c>;
    /// 503 znači da AssistantService nije odgovorio.
    /// </summary>
    [HttpPost("messages")]
    public async Task<IActionResult> Ask(CancellationToken cancellationToken)
    {
        var userId = Session.UserOf(Request);
        if (userId is null)
            return ApiErrors.Unauthorized();

        var request = ToAskRequest(await ReadMessageAsync(cancellationToken), userId);
        if (request is null)
            return ApiErrors.InvalidMessage();

        AskResult result;
        try
        {
            result = await _proxies.Assistant<IAssistantService>().AskAsync(request, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Poziv asistenta nije uspio");
            return ApiErrors.Unavailable();
        }

        // Tekst poruka se ne upisuje u log (tech.md 10).
        _logger.LogInformation("Asistent: dostupan {Available}, prijedlog za {OrderId}",
            result.Available, result.Proposal?.OrderId);

        var response = new AssistantMessageResponse
        {
            Available = result.Available,
            Text = result.Text,
            Proposal = result.Proposal,
        };
        if (_settings.TestMode)
        {
            response = response with
            {
                ToolCalls = result.ToolCalls,
                LlmCalls = result.LlmCalls,
                UnavailableReason = result.UnavailableReason,
            };
        }

        return Ok(response);
    }

    /// <summary>Zahtjev za servis, ili null ako tekst, istorija ili uloga nisu ispravni.</summary>
    private static AskRequest? ToAskRequest(AssistantMessageRequest? body, string userId)
    {
        if (body?.History is not { Length: <= AskRequest.MaxHistory } history || !IsValidText(body.Text))
            return null;

        var messages = new List<ChatMessage>();
        foreach (var message in history)
        {
            ChatRole? role = message?.Role switch
            {
                "user" => ChatRole.User,
                "assistant" => ChatRole.Assistant,
                _ => null,
            };
            if (role is null || !IsValidText(message!.Text))
                return null;
            messages.Add(new ChatMessage { Role = role.Value, Text = message.Text! });
        }

        return new AskRequest { UserId = userId, Text = body.Text!, History = messages.ToArray() };
    }

    private static bool IsValidText(string? text) =>
        !string.IsNullOrWhiteSpace(text) && text.Length <= AskRequest.MaxTextLength;

    /// <summary>Tijelo zahtjeva, ili null kada nedostaje ili nije ispravan JSON.</summary>
    private async Task<AssistantMessageRequest?> ReadMessageAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await Request.ReadFromJsonAsync<AssistantMessageRequest>(cancellationToken);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
