using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Tests;

/// <summary>
/// Lažni LLM server (tech.md 8.2, T15): pamti zahtjeve i vraća zadate odgovore redom. Zahtjev bez
/// pripremljenog odgovora dobija posljednji, pa se vidi i poziv koji petlja nije smjela poslati.
/// </summary>
public sealed class FakeLlmServer : HttpMessageHandler
{
    private readonly Func<CancellationToken, Task<HttpResponseMessage>>[] _responses;

    public FakeLlmServer(params Func<CancellationToken, Task<HttpResponseMessage>>[] responses)
    {
        _responses = responses;
    }

    public List<JsonObject> Requests { get; } = new();

    public List<Uri> Addresses { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Addresses.Add(request.RequestUri!);
        Requests.Add(JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject());
        return await _responses[Math.Min(Requests.Count, _responses.Length) - 1](cancellationToken);
    }

    public static Func<CancellationToken, Task<HttpResponseMessage>> Status(HttpStatusCode status) =>
        _ => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("{}") });

    public static Func<CancellationToken, Task<HttpResponseMessage>> Body(
        string json, string charset = "utf-8") =>
        _ =>
        {
            var content = new StringContent(json, Encoding.UTF8, "application/json");
            content.Headers.ContentType!.CharSet = charset;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        };

    /// <summary>Odgovor sa porukom modela, u OpenAI formatu.</summary>
    public static Func<CancellationToken, Task<HttpResponseMessage>> Message(string messageJson, string finishReason) =>
        Body($$"""
            {
              "choices": [{ "index": 0, "finish_reason": "{{finishReason}}", "message": {{messageJson}} }],
              "usage": { "prompt_tokens": 10, "completion_tokens": 5 }
            }
            """);

    /// <summary>Server koji nikad ne odgovori; čeka dok ga petlja ne prekine.</summary>
    public static Func<CancellationToken, Task<HttpResponseMessage>> Hang() => async cancellationToken =>
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        throw new InvalidOperationException("nedostižno");
    };

    public static Func<CancellationToken, Task<HttpResponseMessage>> NetworkError() =>
        _ => throw new HttpRequestException("veza je prekinuta");
}
