using System.Net;
using System.Text.Json.Nodes;
using AssistantService;
using Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Tests;

/// <summary>Petlja asistenta nad lažnim LLM serverom (zadatak 8.2, tech.md 8.1).</summary>
[Trait("Zadatak", "8.2")]
public sealed class AssistantLoopTests
{
    // Poruka modela sa poljima koja kod ne poznaje, kao potpis razmišljanja iz Gemini-ja.
    private const string ToolCallMessage = """
        {
          "role": "assistant",
          "content": null,
          "unknown_field": { "a": [1, 2.50, null] },
          "tool_calls": [{
            "id": "call-1",
            "type": "function",
            "extra_content": { "google": { "thought_signature": "c2lnbmF0dXJl" } },
            "function": { "name": "get_order_status", "arguments": "{\"orderId\":null}" }
          }]
        }
        """;

    private const string FinalMessage = """{ "role": "assistant", "content": "Paket je u letu." }""";

    private static readonly CancelProposal Proposal = new() { OrderId = "o1", X = 4, Y = 3, PriceCents = 390 };

    private static readonly AskRequest Request = new()
    {
        UserId = "user1",
        Text = "Gdje mi je paket?",
        History =
        [
            new ChatMessage { Role = ChatRole.User, Text = "Zdravo" },
            new ChatMessage { Role = ChatRole.Assistant, Text = "Izvolite" },
        ],
    };

    // Rokovi koji ne smiju isteći u testu su dugi, da spor računar ne utiče na ishod.
    private static readonly AssistantOptions Options = new()
    {
        Model = "test-model",
        Deadline = TimeSpan.FromSeconds(30),
        CallTimeout = TimeSpan.FromSeconds(20),
        RetryDelay = TimeSpan.FromMilliseconds(1),
    };

    [Fact]
    public void DefaultLimitsMatchDocument()
    {
        var options = new AssistantOptions { Model = "m" };

        Assert.Equal(5, options.MaxCalls);
        Assert.Equal(TimeSpan.FromSeconds(30), options.Deadline);
        Assert.Equal(TimeSpan.FromSeconds(15), options.CallTimeout);
        Assert.Equal(TimeSpan.FromSeconds(2), options.RetryDelay);
    }

    [Fact]
    public async Task ToolCallAndAnswerTakeTwoCalls()
    {
        var server = new FakeLlmServer(ToolCall(), Final());
        var tools = new FakeTools { Result = new ToolResult("""{"found":true}""", Proposal) };

        var result = await Run(server, tools);

        Assert.True(result.Available);
        Assert.Equal("Paket je u letu.", result.Text);
        Assert.Equal(Proposal, result.Proposal);
        Assert.Equal(["get_order_status"], result.ToolCalls);
        Assert.Equal(2, result.LlmCalls);
        Assert.Null(result.UnavailableReason);

        Assert.Equal([("get_order_status", """{"orderId":null}""", "user1")], tools.Calls);
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public async Task RequestHasModelToolsAndTextWithoutUserId()
    {
        var server = new FakeLlmServer(Final());

        await Run(server);

        Assert.Equal("http://llm.test/v1/chat/completions", server.Addresses[0].ToString());
        var expected = JsonNode.Parse("""
            {
              "model": "test-model",
              "reasoning_effort": "low",
              "tools": [{ "type": "function" }],
              "messages": [
                { "role": "system", "content": "Pravila" },
                { "role": "user", "content": "Zdravo" },
                { "role": "assistant", "content": "Izvolite" },
                { "role": "user", "content": "Gdje mi je paket?" }
              ]
            }
            """);
        Assert.True(JsonNode.DeepEquals(expected, server.Requests[0]), server.Requests[0].ToJsonString());
        Assert.DoesNotContain("user1", server.Requests[0].ToJsonString());
    }

    [Fact]
    public async Task ModelMessageIsReturnedUnchanged()
    {
        var server = new FakeLlmServer(ToolCall(), Final());

        await Run(server);

        var messages = server.Requests[1]["messages"]!.AsArray();
        Assert.Equal(6, messages.Count);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(ToolCallMessage), messages[4]), messages[4]!.ToJsonString());
        Assert.True(JsonNode.DeepEquals(
            JsonNode.Parse("""{ "role": "tool", "tool_call_id": "call-1", "content": "{}" }"""), messages[5]));
    }

    [Fact]
    public async Task EveryToolCallGetsItsOwnResult()
    {
        const string twoCalls = """
            {
              "role": "assistant",
              "tool_calls": [
                { "id": "a", "function": { "name": "explain_delay", "arguments": "{}" } },
                { "id": "b", "function": { "name": "cancel_order", "arguments": "{}" } }
              ]
            }
            """;
        var server = new FakeLlmServer(FakeLlmServer.Message(twoCalls, "tool_calls"), Final());

        var result = await Run(server);

        Assert.Equal(["explain_delay", "cancel_order"], result.ToolCalls);
        Assert.Equal(["a", "b"], server.Requests[1]["messages"]!.AsArray()
            .Where(message => (string?)message!["role"] == "tool")
            .Select(message => (string)message!["tool_call_id"]!));
    }

    [Fact]
    public async Task SixthCallIsNeverSent()
    {
        var server = new FakeLlmServer(ToolCall());
        var tools = new FakeTools { Result = new ToolResult("{}", Proposal) };

        var result = await Run(server, tools);

        AssertUnavailable(result, UnavailableReason.Error, llmCalls: 5);
        Assert.Equal(5, server.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task TransientErrorIsRetriedOnce(HttpStatusCode status)
    {
        var server = new FakeLlmServer(FakeLlmServer.Status(status), Final());

        var result = await Run(server);

        Assert.True(result.Available);
        Assert.Equal(2, result.LlmCalls);
        Assert.Equal(2, server.Requests.Count);
        Assert.True(JsonNode.DeepEquals(server.Requests[0], server.Requests[1]));
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, UnavailableReason.Quota)]
    [InlineData(HttpStatusCode.ServiceUnavailable, UnavailableReason.Error)]
    public async Task SecondTransientErrorIsUnavailable(HttpStatusCode status, UnavailableReason reason)
    {
        var server = new FakeLlmServer(FakeLlmServer.Status(status));

        var result = await Run(server);

        AssertUnavailable(result, reason, llmCalls: 2);
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public async Task OnlyOneRetryPerMessage()
    {
        // Uspješan poziv između dvije greške ne vraća pravo na ponavljanje.
        var server = new FakeLlmServer(
            FakeLlmServer.Status(HttpStatusCode.ServiceUnavailable),
            ToolCall(),
            FakeLlmServer.Status(HttpStatusCode.ServiceUnavailable),
            Final());

        var result = await Run(server);

        AssertUnavailable(result, UnavailableReason.Error, llmCalls: 3);
        Assert.Equal(3, server.Requests.Count);
    }

    [Fact]
    public async Task RetryCountsTowardsFiveCalls()
    {
        var server = new FakeLlmServer(FakeLlmServer.Status(HttpStatusCode.ServiceUnavailable), ToolCall());

        var result = await Run(server);

        AssertUnavailable(result, UnavailableReason.Error, llmCalls: 5);
        Assert.Equal(5, server.Requests.Count);
        Assert.Equal(4, result.ToolCalls.Length);
    }

    [Fact]
    public async Task CallTimeoutIsRetriedLike503()
    {
        var server = new FakeLlmServer(FakeLlmServer.Hang(), Final());

        var result = await Run(server, options: Options with { CallTimeout = TimeSpan.FromMilliseconds(500) });

        Assert.True(result.Available);
        Assert.Equal(2, result.LlmCalls);
    }

    [Fact]
    public async Task SecondCallTimeoutIsUnavailable()
    {
        var server = new FakeLlmServer(FakeLlmServer.Hang());

        var result = await Run(server, options: Options with { CallTimeout = TimeSpan.FromMilliseconds(50) });

        AssertUnavailable(result, UnavailableReason.Timeout, llmCalls: 2);
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public async Task MessageDeadlineIsUnavailableWithoutRetry()
    {
        var server = new FakeLlmServer(FakeLlmServer.Hang());

        var result = await Run(server, options: Options with { Deadline = TimeSpan.FromMilliseconds(100) });

        AssertUnavailable(result, UnavailableReason.Timeout, llmCalls: 1);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task MessageDeadlineIncludesTools()
    {
        var server = new FakeLlmServer(ToolCall(), Final());
        var tools = new FakeTools { Delay = Timeout.InfiniteTimeSpan };

        var result = await Run(server, tools, Options with { Deadline = TimeSpan.FromSeconds(1) });

        AssertUnavailable(result, UnavailableReason.Timeout, llmCalls: 1);
        Assert.Equal(["get_order_status"], result.ToolCalls);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task CallerCancellationIsNotSwallowed()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Run(new FakeLlmServer(FakeLlmServer.Hang()), cancellationToken: cts.Token));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task PermanentErrorIsNotRetried(HttpStatusCode status)
    {
        var server = new FakeLlmServer(FakeLlmServer.Status(status), Final());

        var result = await Run(server);

        AssertUnavailable(result, UnavailableReason.Error, llmCalls: 1);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task NetworkErrorIsUnavailable()
    {
        var server = new FakeLlmServer(FakeLlmServer.NetworkError(), Final());

        var result = await Run(server);

        AssertUnavailable(result, UnavailableReason.Error, llmCalls: 1);
        Assert.Single(server.Requests);
    }

    [Theory]
    [InlineData(FinalMessage)]
    [InlineData(ToolCallMessage)]
    public async Task TruncatedAnswerIsUnavailable(string message)
    {
        var tools = new FakeTools();

        var result = await Run(new FakeLlmServer(FakeLlmServer.Message(message, "length")), tools);

        AssertUnavailable(result, UnavailableReason.Error, llmCalls: 1);
        Assert.Empty(tools.Calls);
    }

    [Theory]
    [InlineData("nije JSON")]
    [InlineData("[]")]
    [InlineData("""{ "choices": [] }""")]
    [InlineData("""{ "choices": [{ "finish_reason": "stop" }] }""")]
    [InlineData("""{ "choices": [{ "finish_reason": "stop", "message": { "content": null } }] }""")]
    [InlineData("""{ "a": 1, "a": 2, "choices": [{ "finish_reason": "stop", "message": { "content": "x" } }] }""")]
    [InlineData("""{ "choices": [{ "finish_reason": "stop", "message": { "content": "x", "content": "y" } }] }""")]
    [InlineData("""{ "choices": [{ "finish_reason": "stop", "message": { "content": "x" } }] }""", "nepostojeci")]
    [InlineData("""{ "choices": [{ "finish_reason": "stop", "message": { "content": "\ud800" } }] }""")]
    [InlineData("""{ "choices": [{ "finish_reason": "tool_calls", "message": { "tool_calls": [{ "id": "a", "function": { "name": "cancel_order", "arguments": "\ud800" } }] } }] }""")]
    public async Task MalformedAnswerIsUnavailable(string body, string charset = "utf-8")
    {
        var server = new FakeLlmServer(FakeLlmServer.Body(body, charset));

        var result = await Run(server);

        AssertUnavailable(result, UnavailableReason.Error, llmCalls: 1);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task LogHasNoMessageText()
    {
        var logger = new ListLogger();

        await Run(new FakeLlmServer(ToolCall(), Final()), logger: logger);

        Assert.Contains(logger.Lines, line => line.Contains("get_order_status"));
        Assert.All(logger.Lines, line =>
        {
            Assert.DoesNotContain(Request.Text, line);
            Assert.DoesNotContain("Paket je u letu.", line);
        });
    }

    private static Func<CancellationToken, Task<HttpResponseMessage>> ToolCall() =>
        FakeLlmServer.Message(ToolCallMessage, "tool_calls");

    private static Func<CancellationToken, Task<HttpResponseMessage>> Final() =>
        FakeLlmServer.Message(FinalMessage, "stop");

    private static async Task<AskResult> Run(
        FakeLlmServer server, FakeTools? tools = null, AssistantOptions? options = null,
        ILogger? logger = null, CancellationToken cancellationToken = default)
    {
        using var http = new HttpClient(server) { BaseAddress = new Uri("http://llm.test/v1/") };
        var schemas = new JsonArray { new JsonObject { ["type"] = "function" } };
        var loop = new AssistantLoop(
            http, options ?? Options, "Pravila", schemas, tools ?? new FakeTools(), logger ?? NullLogger.Instance);
        return await loop.RunAsync(Request, cancellationToken);
    }

    private static void AssertUnavailable(AskResult result, UnavailableReason reason, int llmCalls)
    {
        Assert.False(result.Available);
        Assert.Equal(AssistantLoop.UnavailableText, result.Text);
        Assert.Null(result.Proposal);
        Assert.Equal(reason, result.UnavailableReason);
        Assert.Equal(llmCalls, result.LlmCalls);
    }

    private sealed class FakeTools : IToolExecutor
    {
        public ToolResult Result { get; init; } = new("{}");

        public TimeSpan Delay { get; init; } = TimeSpan.Zero;

        public List<(string Name, string Arguments, string UserId)> Calls { get; } = new();

        public async Task<ToolResult> RunAsync(
            string name, string arguments, string userId, CancellationToken cancellationToken)
        {
            Calls.Add((name, arguments, userId));
            await Task.Delay(Delay, cancellationToken);
            return Result;
        }
    }

    private sealed class ListLogger : ILogger
    {
        public List<string> Lines { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Add(formatter(state, exception));
    }
}
