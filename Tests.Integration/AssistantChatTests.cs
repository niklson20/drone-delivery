using System.Fabric;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Contracts;
using Domain;
using Infrastructure;
using Xunit;

namespace Tests.Integration;

/// <summary>
/// Chat i potvrda otkazivanja (zadatak 8.5, tech.md 8.3): POST <c>/api/assistant/messages</c> kroz Client i
/// AssistantService, sa lažnim LLM serverom koji pokreće test. Prije pokretanja:
/// <c>.\skripte\deploy.ps1 -SlotSeconds 5 -TestMode -LlmBaseUrl http://localhost:5099/</c>.
/// Neispravan zahtjev ne stiže do LLM-a, pa taj test radi nad svakom instalacijom.
/// </summary>
[Trait("Zadatak", "8.5")]
public sealed class AssistantChatTests
{
    private const string FakeLlm = "FakeLlm";
    private const string CancelOrderTool = "cancel_order";

    private static readonly Uri BaseAddress = new("http://localhost:8080");
    private static readonly Sector Destination = new(4, 3);
    private static readonly TimeSpan FinalTimeout = TimeSpan.FromSeconds(90);

    private readonly Proxies _proxies = new(Cluster.CallTimeout, Cluster.Endpoint);

    [Fact]
    [Trait("Category", FakeLlm)]
    public async Task ProposalChangesNothingAndRepeatedClickCancelsOnce()
    {
        const string userId = "user8";
        await AssertFakeLlmInstalledAsync();
        await SeedAsync();
        using var client = await SignedInAsync(userId);
        var initial = await UserStateAsync(userId);

        // Polazak je 6 slotova (30 s) kasnije, pa se stanje samo od sebe ne mijenja dok asistent odgovara.
        var orderId = await OrderAsync(client, departureDelaySlots: 6);
        await Cluster.WaitUntilAsync(async () => (await SagaAsync(orderId))?.State == SagaState.WaitingTakeoff,
            "saga čeka polijetanje", FinalTimeout);
        var before = await UserStateAsync(userId);

        await using var llm = new FakeLlmHttpServer(
            FakeLlmHttpServer.ToolCall(CancelOrderTool), FakeLlmHttpServer.Text("Potvrdite dugmetom."));
        var answer = await AskAsync(client, "Otkaži narudžbu.");

        Assert.True(answer.GetProperty("available").GetBoolean());
        Assert.Equal("Potvrdite dugmetom.", answer.GetProperty("text").GetString());
        Assert.Equal(CancelOrderTool, Assert.Single(answer.GetProperty("toolCalls").EnumerateArray()).GetString());
        Assert.Equal(2, answer.GetProperty("llmCalls").GetInt32());
        var proposal = answer.GetProperty("proposal");
        Assert.Equal(orderId, proposal.GetProperty("orderId").GetString());
        Assert.Equal(Destination.X, proposal.GetProperty("x").GetInt32());
        Assert.Equal(Destination.Y, proposal.GetProperty("y").GetInt32());
        Assert.Equal(RoutePlanner.Plan(Destination).Plan!.PriceCents, proposal.GetProperty("priceCents").GetInt64());

        // Alat je pročitao pravu sagu, a LLM ne dobija korisničko ime.
        Assert.Contains(orderId, ToolResultOf(llm.Requests.Last()));
        Assert.All(llm.Requests, request => Assert.DoesNotContain(userId, request.ToJsonString()));

        // Prije klika: isti račun, narudžbe, knjiženja i saga, bez signala otkazivanja.
        Assert.Equal(before, await UserStateAsync(userId));
        Assert.Equal(0, await CancelSignalCountAsync(orderId));

        var key = NewKey();
        Assert.Equal(HttpStatusCode.Accepted, (await CancelAsync(client, orderId, key)).StatusCode);
        await Cluster.WaitUntilAsync(async () => (await SagaAsync(orderId))?.State == SagaState.Done,
            "saga je završena", FinalTimeout);

        var snapshot = await SnapshotAsync();
        var order = Assert.Single(snapshot.Orders, o => o.OrderId == orderId);
        Assert.Equal((OrderStatus.Cancelled, StopReason.UserCancelled), (order.Status, order.Reason));
        var refund = Assert.Single(snapshot.Ledger, e => e.OrderId == orderId && e.Type == LedgerType.Refund);
        Assert.Equal(proposal.GetProperty("priceCents").GetInt64(), refund.AmountCents);
        var cancelled = await UserStateAsync(userId);
        Assert.Equal(initial.Account, cancelled.Account);

        // Ponovljen klik sa istim ključem: narudžba je već završena i ništa se ne mijenja.
        var repeated = await CancelAsync(client, orderId, key);
        Assert.Equal(HttpStatusCode.Conflict, repeated.StatusCode);
        Assert.Equal("already_finished", (await JsonOf(repeated)).GetProperty("error").GetString());
        Assert.Equal(cancelled, await UserStateAsync(userId));
    }

    /// <summary>
    /// Granične vrijednosti su ispravne, a istorija stiže do LLM-a istim redom. LLM odgovara poslije 6 s, duže
    /// od <c>CallTimeoutMs</c>, pa se provjerava i poseban rok za asistenta (tech.md 4).
    /// </summary>
    [Fact]
    [Trait("Category", FakeLlm)]
    public async Task FullHistoryReachesLlmAndSlowAnswerIsReturned()
    {
        await AssertFakeLlmInstalledAsync();
        using var client = await SignedInAsync("user9");
        var history = Enumerable.Range(0, AskRequest.MaxHistory)
            .Select(i => (Role: i % 2 == 0 ? "user" : "assistant", Text: $"poruka {i}"))
            .ToArray();
        history[1].Text = new string('b', AskRequest.MaxTextLength);
        var text = new string('a', AskRequest.MaxTextLength);

        await using var llm = new FakeLlmHttpServer(FakeLlmHttpServer.Text("Odgovor.", TimeSpan.FromSeconds(6)));
        var answer = await AskAsync(client, text, history);

        Assert.True(answer.GetProperty("available").GetBoolean());
        Assert.Equal("Odgovor.", answer.GetProperty("text").GetString());
        Assert.False(answer.TryGetProperty("proposal", out _));
        var sent = Assert.Single(llm.Requests)["messages"]!.AsArray()
            .Select(m => (Role: (string)m!["role"]!, Text: (string)m["content"]!))
            .ToArray();
        Assert.Equal("system", sent[0].Role);
        Assert.Equal(history.Append(("user", text)), sent.Skip(1));
    }

    [Fact]
    [Trait("Category", FakeLlm)]
    public async Task RejectedLlmCallIsUnavailableAndOrderingStillWorks()
    {
        await AssertFakeLlmInstalledAsync();
        // user0 nema dovoljno novca, pa njegova narudžba ne zauzima dron ni slotove.
        using var client = await SignedInAsync("user0");

        await using var llm = new FakeLlmHttpServer(FakeLlmHttpServer.Error(HttpStatusCode.Unauthorized));
        var answer = await AskAsync(client, "Gdje mi je paket?");

        Assert.False(answer.GetProperty("available").GetBoolean());
        Assert.False(string.IsNullOrEmpty(answer.GetProperty("text").GetString()));
        Assert.Equal(nameof(UnavailableReason.Error), answer.GetProperty("unavailableReason").GetString());
        Assert.Equal(1, answer.GetProperty("llmCalls").GetInt32());
        Assert.Single(llm.Requests);

        await OrderAsync(client);
    }

    [Fact]
    public async Task InvalidMessageIs400AndMissingSessionIs401()
    {
        using var client = await SignedInAsync("user9");
        var valid = new { role = "user", text = "a" };
        var tooLong = new string('a', AskRequest.MaxTextLength + 1);
        var bodies = new[]
        {
            Json(new { text = "", history = Array.Empty<object>() }),
            Json(new { text = "  ", history = Array.Empty<object>() }),
            Json(new { text = tooLong, history = Array.Empty<object>() }),
            Json(new { text = "a", history = Enumerable.Repeat(valid, AskRequest.MaxHistory + 1) }),
            Json(new { text = "a", history = new[] { new { role = "system", text = "a" } } }),
            Json(new { text = "a", history = new[] { new { role = "user", text = "" } } }),
            Json(new { text = "a", history = new[] { new { role = "assistant", text = tooLong } } }),
            """{ "text": "a", "history": [null] }""",
            """{ "text": "a" }""",
            """{ "history": [] }""",
            "null",
            "not json",
        };

        foreach (var body in bodies)
        {
            var response = await PostMessageAsync(client, body);
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest,
                $"{(int)response.StatusCode} za {body[..Math.Min(body.Length, 80)]}");
            Assert.Equal("invalid_message", (await JsonOf(response)).GetProperty("error").GetString());
        }

        using var anonymous = NewClient();
        var unauthorized = await PostMessageAsync(anonymous, Json(new { text = "a", history = Array.Empty<object>() }));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
    }

    /// <summary>Sprečava da test pošalje poruku pravom LLM-u i potroši kvotu.</summary>
    private static async Task AssertFakeLlmInstalledAsync()
    {
        using var fabric = Cluster.Connect();
        var application = Assert.Single(await fabric.QueryManager.GetApplicationListAsync(new Uri("fabric:/DroneDelivery")));
        var address = application.ApplicationParameters
            .SingleOrDefault(p => p.Name == nameof(AppSettings.LlmBaseUrl))?.Value;
        Assert.True(address == FakeLlmHttpServer.Address,
            $"Test traži lažni LLM server: .\\skripte\\deploy.ps1 -SlotSeconds 5 -TestMode -LlmBaseUrl {FakeLlmHttpServer.Address}");
    }

    /// <summary>Račun korisnika, a ostalo kao JSON, da se dva stanja porede po vrijednosti.</summary>
    private sealed record UserState(Account Account, string Orders, string Ledger, string Sagas);

    private async Task<UserState> UserStateAsync(string userId)
    {
        var snapshot = await SnapshotAsync();
        return new UserState(
            Assert.Single(snapshot.Accounts, a => a.UserId == userId),
            Json(snapshot.Orders.Where(o => o.UserId == userId).OrderBy(o => o.OrderId, StringComparer.Ordinal)),
            Json(snapshot.Ledger.Where(e => e.UserId == userId).OrderBy(e => e.TxId, StringComparer.Ordinal)),
            Json(snapshot.Sagas.Where(s => s.UserId == userId).OrderBy(s => s.OrderId, StringComparer.Ordinal)));
    }

    private Task<SystemSnapshot> SnapshotAsync() =>
        Cluster.RetryAsync(() => new SnapshotCollector(_proxies, Cluster.SlotClock()).CollectAsync(CancellationToken.None));

    private async Task<int> CancelSignalCountAsync(string orderId)
    {
        var snapshot = await Cluster.RetryAsync(() => Orchestrator(orderId).GetSnapshotAsync(CancellationToken.None));
        return snapshot.Signals.Count(s => s.Key == Keys.CancelSignalKey(orderId));
    }

    private Task<SagaView?> SagaAsync(string orderId) =>
        Orchestrator(orderId).GetSagaForAdminAsync(orderId, CancellationToken.None);

    private IDeliveryOrchestrator Orchestrator(string orderId) =>
        _proxies.Orchestrator<IDeliveryOrchestrator>(PartitionKeyHelper.ForOrder(orderId));

    private static string ToolResultOf(JsonObject request) =>
        (string)request["messages"]!.AsArray().Single(m => (string?)m!["role"] == "tool")!["content"]!;

    private static async Task<JsonElement> AskAsync(HttpClient client, string text, params (string Role, string Text)[] history)
    {
        var response = await PostMessageAsync(client,
            Json(new { text, history = history.Select(m => new { role = m.Role, text = m.Text }) }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await JsonOf(response);
    }

    private static Task<HttpResponseMessage> PostMessageAsync(HttpClient client, string body) =>
        client.PostAsync("/api/assistant/messages", new StringContent(body, Encoding.UTF8, "application/json"));

    /// <summary>Narudžba kroz Client, kao iz forme; vraća orderId.</summary>
    private static async Task<string> OrderAsync(HttpClient client, int departureDelaySlots = 0)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/orders")
        {
            Content = JsonContent.Create(new { x = Destination.X, y = Destination.Y }),
        };
        request.Headers.Add("Idempotency-Key", NewKey());
        request.Headers.Add("X-Departure-Delay-Slots", departureDelaySlots.ToString());
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await JsonOf(response)).GetProperty("orderId").GetString()!;
    }

    private static Task<HttpResponseMessage> CancelAsync(HttpClient client, string orderId, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/orders/{orderId}/cancel");
        request.Headers.Add("Idempotency-Key", key);
        return client.SendAsync(request);
    }

    /// <summary>Početno stanje; ponovljen seed ništa ne mijenja (db.md 12).</summary>
    private static async Task SeedAsync()
    {
        using var admin = NewClient();
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync("/api/admin/seed", null)).StatusCode);
    }

    private static HttpClient NewClient() =>
        new(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = BaseAddress };

    private static async Task<HttpClient> SignedInAsync(string userId)
    {
        var client = NewClient();
        var response = await client.PostAsJsonAsync("/api/session", new { userId });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        return client;
    }

    private static string NewKey() => Guid.NewGuid().ToString("N");

    private static string Json(object value) => JsonSerializer.Serialize(value);

    private static async Task<JsonElement> JsonOf(HttpResponseMessage response) =>
        JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
}
