using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Contracts;
using Microsoft.Extensions.Logging;

namespace AssistantService;

/// <summary>
/// Ručna petlja nad LLM-om u OpenAI formatu (tech.md 8.1). Ne zavisi od Service Fabric-a (T15).
/// <c>HttpClient</c> već ima osnovnu adresu i zaglavlje sa ključem.
/// </summary>
public sealed class AssistantLoop
{
    public const string UnavailableText =
        "Asistent trenutno nije dostupan. Naručivanje preko forme radi normalno.";

    private readonly HttpClient _http;
    private readonly AssistantOptions _options;
    private readonly string _systemPrompt;
    private readonly JsonArray _tools;
    private readonly IToolExecutor _executor;
    private readonly ILogger _logger;

    public AssistantLoop(
        HttpClient http, AssistantOptions options, string systemPrompt, JsonArray tools,
        IToolExecutor executor, ILogger logger)
    {
        _http = http;
        _options = options;
        _systemPrompt = systemPrompt;
        _tools = tools;
        _executor = executor;
        _logger = logger;
    }

    /// <summary>
    /// Odgovor na jednu poruku. Kada LLM nije dostupan, istekne rok ili se potroše pozivi, vraća
    /// <c>Available = false</c>; izuzetak se baca samo kada je otkazan <paramref name="cancellationToken"/>.
    /// </summary>
    public async Task<AskResult> RunAsync(AskRequest request, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(_options.Deadline);

        var progress = new Progress();
        var stopwatch = Stopwatch.StartNew();
        AskResult result;
        try
        {
            result = await RunLoopAsync(request, progress, cts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            result = Unavailable(progress, UnavailableReason.Timeout);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Asistent: prekid mreže u pozivu {Call}", progress.LlmCalls);
            result = Unavailable(progress, UnavailableReason.Error);
        }

        _logger.LogInformation(
            "Asistent: dostupan {Available}, razlog {UnavailableReason}, poziva {LlmCalls}, alati {ToolCalls}, trajanje {ElapsedMs} ms",
            result.Available, result.UnavailableReason, result.LlmCalls,
            string.Join(", ", result.ToolCalls.Select(AssistantTools.LogName)),
            stopwatch.ElapsedMilliseconds);
        return result;
    }

    private async Task<AskResult> RunLoopAsync(
        AskRequest request, Progress progress, CancellationToken cancellationToken)
    {
        var messages = CreateMessages(request);
        CancelProposal? proposal = null;
        bool retried = false;

        for (int call = 1; call <= _options.MaxCalls; call++)
        {
            progress.LlmCalls = call;
            var stopwatch = Stopwatch.StartNew();
            var (status, body) = await SendAsync(messages, cancellationToken);

            if (status != HttpStatusCode.OK)
            {
                // Tijelo greške se ne upisuje, jer može ponoviti tekst poruke.
                bool transient = status is null or HttpStatusCode.TooManyRequests || (int)status >= 500;
                _logger.Log(transient ? LogLevel.Warning : LogLevel.Error,
                    "Asistent: poziv {Call} nije uspio, status {Status}, trajanje {ElapsedMs} ms",
                    call, status is null ? "istek roka" : (int)status, stopwatch.ElapsedMilliseconds);

                // Jedno ponavljanje, u okviru istog broja poziva i istog roka.
                if (!transient || retried || call == _options.MaxCalls)
                    return Unavailable(progress, ReasonOf(status));

                retried = true;
                await Task.Delay(_options.RetryDelay, cancellationToken);
                continue;
            }

            var choice = FirstChoice(body);
            var finishReason = AsText(choice?["finish_reason"]);
            _logger.LogInformation(
                "Asistent: poziv {Call}, finish_reason {FinishReason}, tokeni {PromptTokens} + {CompletionTokens}, trajanje {ElapsedMs} ms",
                call, finishReason, TokenCount(body, "prompt_tokens"), TokenCount(body, "completion_tokens"),
                stopwatch.ElapsedMilliseconds);

            // Razlog zaustavljanja se provjerava prije sadržaja.
            if (finishReason is not ("stop" or "tool_calls") || choice?["message"] is not JsonObject message)
                return Unavailable(progress, UnavailableReason.Error);

            if (message["tool_calls"] is not JsonArray { Count: > 0 } toolCalls)
            {
                var text = AsText(message["content"]);
                return string.IsNullOrWhiteSpace(text)
                    ? Unavailable(progress, UnavailableReason.Error)
                    : new AskResult
                    {
                        Available = true,
                        Text = text,
                        Proposal = proposal,
                        ToolCalls = progress.ToolCalls.ToArray(),
                        LlmCalls = progress.LlmCalls,
                    };
            }

            // Poruka modela se vraća nepromijenjena, sa poljima koja ne poznajemo (potpis razmišljanja).
            messages.Add(message.DeepClone());
            foreach (var toolCall in toolCalls)
            {
                var function = (toolCall as JsonObject)?["function"] as JsonObject;
                var name = AsText(function?["name"]) ?? "";
                progress.ToolCalls.Add(name);

                var result = await _executor.RunAsync(
                    name, AsText(function?["arguments"]) ?? "", request.UserId, cancellationToken);
                proposal = result.Proposal ?? proposal;

                messages.Add(new JsonObject
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = AsText((toolCall as JsonObject)?["id"]),
                    ["content"] = result.Content,
                });
            }
        }

        _logger.LogWarning("Asistent: potrošeno je svih {MaxCalls} poziva", _options.MaxCalls);
        return Unavailable(progress, UnavailableReason.Error);
    }

    /// <summary>Jedan poziv LLM-a. Status je null kada istekne rok tog poziva, a rok cijele poruke još traje.</summary>
    private async Task<(HttpStatusCode? Status, JsonObject? Body)> SendAsync(
        JsonArray messages, CancellationToken cancellationToken)
    {
        using var callCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        callCts.CancelAfter(_options.CallTimeout);
        try
        {
            using var response = await _http.PostAsJsonAsync("chat/completions", new JsonObject
            {
                ["model"] = _options.Model,
                ["reasoning_effort"] = "low",
                ["tools"] = _tools.DeepClone(),
                ["messages"] = messages.DeepClone(),
            }, callCts.Token);

            if (!response.IsSuccessStatusCode)
                return (response.StatusCode, null);

            return (HttpStatusCode.OK, await ReadObjectAsync(response.Content, callCts.Token));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, null);
        }
    }

    /// <summary>Modelu se šalje samo tekst; userId nije u porukama (tech.md 8.1).</summary>
    private JsonArray CreateMessages(AskRequest request)
    {
        var messages = new JsonArray { CreateMessage("system", _systemPrompt) };
        foreach (var message in request.History)
            messages.Add(CreateMessage(message.Role == ChatRole.User ? "user" : "assistant", message.Text));
        messages.Add(CreateMessage("user", request.Text));
        return messages;
    }

    private static JsonNode CreateMessage(string role, string text) =>
        new JsonObject { ["role"] = role, ["content"] = text };

    private static AskResult Unavailable(Progress progress, UnavailableReason reason) => new()
    {
        Available = false,
        Text = UnavailableText,
        ToolCalls = progress.ToolCalls.ToArray(),
        LlmCalls = progress.LlmCalls,
        UnavailableReason = reason,
    };

    private static UnavailableReason ReasonOf(HttpStatusCode? status) => status switch
    {
        null => UnavailableReason.Timeout,
        HttpStatusCode.TooManyRequests => UnavailableReason.Quota,
        _ => UnavailableReason.Error,
    };

    // Odgovor neočekivanog oblika daje null, pa petlja vraća da asistent nije dostupan.

    private static async Task<JsonObject?> ReadObjectAsync(HttpContent content, CancellationToken cancellationToken)
    {
        try
        {
            var body = JsonNode.Parse(await content.ReadAsStringAsync(cancellationToken)) as JsonObject;
            ReadAllProperties(body);
            return body;
        }
        // Redom: nije JSON; dupli ključ u objektu; nepoznat charset u zaglavlju ili neispravan Unicode u tekstu.
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Dupli ključ i neispravan Unicode se prijavljuju tek pri prvom čitanju, pa se cijelo stablo čita odmah.</summary>
    private static void ReadAllProperties(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            foreach (var property in obj)
                ReadAllProperties(property.Value);
        }
        else if (node is JsonArray array)
        {
            foreach (var item in array)
                ReadAllProperties(item);
        }
        else
        {
            AsText(node);
        }
    }

    private static JsonObject? FirstChoice(JsonObject? body) =>
        body?["choices"] is JsonArray { Count: > 0 } choices ? choices[0] as JsonObject : null;

    private static string? AsText(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static int? TokenCount(JsonObject? body, string name) =>
        (body?["usage"] as JsonObject)?[name] is JsonValue value && value.TryGetValue<int>(out var count) ? count : null;

    /// <summary>Potrošeni pozivi i alati, da budu u rezultatu i kada petlju prekine izuzetak.</summary>
    private sealed class Progress
    {
        public int LlmCalls { get; set; }

        public List<string> ToolCalls { get; } = new();
    }
}
