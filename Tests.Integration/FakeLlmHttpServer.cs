using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Tests.Integration;

/// <summary>
/// Lažni LLM server na pravom HTTP portu (tech.md 11.2), jer ga poziva AssistantService sa klastera. Vraća
/// zadate odgovore redom i pamti tijela zahtjeva. Zaglavlja se ne čuvaju, jer sadrže pravi ključ.
/// </summary>
internal sealed class FakeLlmHttpServer : IAsyncDisposable
{
    /// <summary>Adresa za <c>deploy.ps1 -LlmBaseUrl</c>.</summary>
    public const string Address = "http://localhost:5099/";

    private readonly HttpListener _listener = new();
    private readonly LlmReply[] _replies;
    private readonly Task _loop;

    public FakeLlmHttpServer(params LlmReply[] replies)
    {
        _replies = replies;
        _listener.Prefixes.Add(Address);
        _listener.Start();
        _loop = ServeAsync();
    }

    /// <summary>Tijela primljenih zahtjeva, redom.</summary>
    public ConcurrentQueue<JsonObject> Requests { get; } = new();

    public static LlmReply Text(string text, TimeSpan delay = default) =>
        Message(new JsonObject { ["role"] = "assistant", ["content"] = text }, "stop") with { Delay = delay };

    public static LlmReply ToolCall(string name) => Message(new JsonObject
    {
        ["role"] = "assistant",
        ["tool_calls"] = new JsonArray(new JsonObject
        {
            ["id"] = "call-1",
            ["type"] = "function",
            ["function"] = new JsonObject { ["name"] = name, ["arguments"] = "{}" },
        }),
    }, "tool_calls");

    public static LlmReply Error(HttpStatusCode status) => new(status, "{}");

    private static LlmReply Message(JsonObject message, string finishReason) => new(HttpStatusCode.OK, new JsonObject
    {
        ["choices"] = new JsonArray(new JsonObject
        {
            ["index"] = 0,
            ["finish_reason"] = finishReason,
            ["message"] = message,
        }),
    }.ToJsonString());

    private async Task ServeAsync()
    {
        while (true)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
            {
                return;
            }

            using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
            Requests.Enqueue(JsonNode.Parse(await reader.ReadToEndAsync())!.AsObject());

            // Zahtjev bez pripremljenog odgovora dobija 400, koji petlja ne ponavlja, pa test pada.
            var reply = Requests.Count <= _replies.Length ? _replies[Requests.Count - 1] : Error(HttpStatusCode.BadRequest);
            await Task.Delay(reply.Delay);

            context.Response.StatusCode = (int)reply.Status;
            context.Response.ContentType = "application/json";
            await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(reply.Body));
            context.Response.Close();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _listener.Close();
        await _loop;
    }
}

internal sealed record LlmReply(HttpStatusCode Status, string Body)
{
    public TimeSpan Delay { get; init; }
}
