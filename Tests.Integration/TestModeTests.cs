using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Contracts;
using Domain;
using Infrastructure;
using Xunit;

namespace Tests.Integration;

/// <summary>
/// Testni režim (zadatak 5.4, tech.md 9): zaglavlja <c>X-Fail-Step</c>, <c>X-Reserve-Delay-Ms</c> i
/// <c>X-Departure-Delay-Slots</c> u Client-u i ruta POST <c>/api/admin/storm-outbox</c>. Client prima samo
/// korisnike user0–user10, pa testovi koriste njih i prvo pozivaju idempotentan seed (db.md 12): user0 za
/// neispravna zaglavlja (narudžba mu je uvijek odbijena), user8 za pauzu rezervacije i user9 za test bez
/// testnog režima. Svaki test čeka kraj svoje sage, pa ne ometa ostale testove.
/// Prije pokretanja: <c>.\skripte\deploy.ps1 -SlotSeconds 5 -TestMode</c>, a za test sa oznakom
/// <c>TestModeOff</c> <c>.\skripte\deploy.ps1 -SlotSeconds 5</c> (cjelina 5, „Kako se provjerava").
/// </summary>
[Trait("Zadatak", "5.4")]
public sealed class TestModeTests
{
    private static readonly Uri BaseAddress = new("http://localhost:8080");

    // Odredište iz primjera u db.md 10: zona 0, d = 3, pa pauza važi prije drugog i trećeg para.
    private static readonly Sector Destination = new(4, 3);
    private const int DestinationZone = 0;

    private const int ReserveDelayMs = 1000;
    private static readonly TimeSpan MinReservation = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan FinalTimeout = TimeSpan.FromSeconds(90);

    private static readonly OrderStatus[] FinalStatuses =
        [OrderStatus.Delivered, OrderStatus.Rejected, OrderStatus.Cancelled, OrderStatus.Refunded];

    private readonly Proxies _proxies = new(Cluster.CallTimeout, Cluster.Endpoint);

    [Fact]
    public async Task InvalidTestHeaderIs400WithoutSaga()
    {
        const string userId = "user0";
        await SeedAsync();
        using var client = await SignedInAsync(userId);
        await AssertTestModeAsync(client, expected: true);

        var invalid = new (string Name, string Value)[]
        {
            ("X-Fail-Step", "5"), ("X-Fail-Step", "0"), ("X-Fail-Step", "dva"), ("X-Fail-Step", ""),
            ("X-Reserve-Delay-Ms", "-1"), ("X-Reserve-Delay-Ms", "10001"),
            ("X-Departure-Delay-Slots", "11"),
        };
        foreach (var (name, value) in invalid)
        {
            var key = NewKey();
            var response = await PostOrderAsync(client, key, (name, value));
            await AssertErrorAsync(HttpStatusCode.BadRequest, "invalid_test_header", response, $"{name}: {value}");
            Assert.Null(await SagaAsync(Keys.OrderId(userId, key)));
        }
    }

    /// <summary>
    /// Bez pauze rezervacija tri para traje desetine milisekundi. Uz 1000 ms prije drugog i trećeg para traje
    /// bar 2 s. Saga se čita u petlji, bez razmaka: donja granica trajanja je od kraja prvog čitanja u kojem je
    /// prvi par Reserved do početka posljednjeg čitanja u kojem treći par još nije Reserved. Pokušaj koji
    /// propadne jer je s0 počeo (SlotStarted) se ne mjeri; mjeri se pokušaj u kojem su svi parovi Reserved.
    /// </summary>
    [Fact]
    public async Task ReserveDelayExtendsReservationByAtLeastTwoSeconds()
    {
        const string userId = "user8";
        await SeedAsync();
        using var client = await SignedInAsync(userId);
        await AssertTestModeAsync(client, expected: true);
        await WaitForFreeDroneAsync(DestinationZone);

        var orderId = await OrderAsync(client, ("X-Reserve-Delay-Ms", ReserveDelayMs.ToString()));

        var elapsed = Stopwatch.StartNew();
        var attempt = 0;
        TimeSpan? firstReservedEnd = null;
        TimeSpan? lastPendingStart = null;
        TimeSpan? reservation = null;
        var allReserved = false;
        while (!allReserved && elapsed.Elapsed < FinalTimeout)
        {
            var start = elapsed.Elapsed;
            var saga = await SagaAsync(orderId);
            var end = elapsed.Elapsed;
            if (saga is null)
                continue;
            if (saga.State is SagaState.Compensating or SagaState.Done)
                Assert.Fail($"Saga {orderId} je u {saga.State} sa {saga.StopStatus} i {saga.StopReason} prije kraja rezervacije.");
            if (saga.Attempt != attempt)
                (attempt, firstReservedEnd, lastPendingStart) = (saga.Attempt, null, null);
            if (saga.Pairs.Length == 0)
                continue;

            if (saga.Pairs[^1].State == PairState.Reserved)
                (allReserved, reservation) = (true, lastPendingStart - firstReservedEnd);
            else if (firstReservedEnd is not null)
                lastPendingStart = start;
            else if (saga.Pairs[0].State == PairState.Reserved)
                firstReservedEnd = end;
        }

        Assert.True(reservation is not null, $"Rezervacija narudžbe {orderId} nije viđena od prvog do posljednjeg para.");
        Assert.True(reservation >= MinReservation,
            $"Rezervacija je trajala {reservation.Value.TotalMilliseconds:F0} ms, a očekuje se bar {MinReservation.TotalMilliseconds} ms.");

        var order = await WaitForFinalOrderAsync(client, orderId);
        Assert.Equal(nameof(OrderStatus.Delivered), order.GetProperty("status").GetString());
    }

    /// <summary>
    /// Bez testnog režima Client zanemaruje zaglavlja, a orkestrator testna polja (tech.md 9): narudžba sa
    /// <c>X-Fail-Step: 2</c> je isporučena. Pauza slanja iz <c>stormOutbox</c> daje 409.
    /// </summary>
    [Fact]
    [Trait("Category", "TestModeOff")]
    public async Task WithoutTestModeFailStepIsIgnoredAndStormOutboxIs409()
    {
        const string userId = "user9";
        await SeedAsync();
        using var client = await SignedInAsync(userId);
        await AssertTestModeAsync(client, expected: false);
        await WaitForFreeDroneAsync(DestinationZone);

        var orderId = await OrderAsync(client, ("X-Fail-Step", "2"));
        var order = await WaitForFinalOrderAsync(client, orderId);
        Assert.Equal(nameof(OrderStatus.Delivered), order.GetProperty("status").GetString());

        foreach (var paused in new[] { true, false })
        {
            var response = await client.PostAsJsonAsync("/api/admin/storm-outbox", new { paused });
            await AssertErrorAsync(HttpStatusCode.Conflict, "not_test_mode", response, $"paused = {paused}");
        }
    }

    /// <summary>Test traži instalaciju sa testnim režimom ili bez njega; inače pada sa uputstvom.</summary>
    private static async Task AssertTestModeAsync(HttpClient client, bool expected)
    {
        var state = await JsonOf(await client.GetAsync("/api/admin/state"));
        Assert.True(state.GetProperty("testMode").GetBoolean() == expected,
            expected
                ? "Test traži testni režim: .\\skripte\\deploy.ps1 -SlotSeconds 5 -TestMode."
                : "Test traži aplikaciju bez testnog režima: .\\skripte\\deploy.ps1 -SlotSeconds 5.");
    }

    /// <summary>Čeka da narudžba bude u konačnom stanju, čitajući je kroz Client, i vraća je.</summary>
    private static async Task<JsonElement> WaitForFinalOrderAsync(HttpClient client, string orderId)
    {
        JsonElement order = default;
        await Cluster.WaitUntilAsync(async () =>
        {
            var response = await client.GetAsync($"/api/orders/{orderId}");
            if (response.StatusCode != HttpStatusCode.OK)
                return false;
            order = await JsonOf(response);
            return Enum.TryParse<OrderStatus>(order.GetProperty("status").GetString(), out var status)
                   && FinalStatuses.Contains(status);
        }, $"narudžba {orderId} je u konačnom stanju", FinalTimeout);
        return order;
    }

    private Task<SagaView?> SagaAsync(string orderId) =>
        Cluster.RetryAsync(() => _proxies.Orchestrator<IDeliveryOrchestrator>(PartitionKeyHelper.ForOrder(orderId))
            .GetSagaForAdminAsync(orderId, CancellationToken.None));

    private Task WaitForFreeDroneAsync(int zone) =>
        Cluster.WaitUntilAsync(async () =>
            {
                var snapshot = await Cluster.RetryAsync(() =>
                    _proxies.DroneZone<IDroneService>(Keys.ZoneId(zone)).GetSnapshotAsync(CancellationToken.None));
                return snapshot.Drones.Any(d => d.Status == DroneStatus.Free);
            },
            $"zona {zone} ima slobodan dron", FinalTimeout);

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

    /// <summary>Narudžba kroz Client, sa testnim zaglavljem; vraća orderId iz odgovora 202.</summary>
    private static async Task<string> OrderAsync(HttpClient client, (string Name, string Value) header)
    {
        var response = await PostOrderAsync(client, NewKey(), header);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await JsonOf(response)).GetProperty("orderId").GetString()!;
    }

    private static Task<HttpResponseMessage> PostOrderAsync(HttpClient client, string key, (string Name, string Value) header)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/orders")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { x = Destination.X, y = Destination.Y }), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Idempotency-Key", key);
        request.Headers.TryAddWithoutValidation(header.Name, header.Value);
        return client.SendAsync(request);
    }

    private static async Task AssertErrorAsync(HttpStatusCode status, string error, HttpResponseMessage response, string what)
    {
        Assert.True(response.StatusCode == status, $"{what}: očekuje se {(int)status}, a odgovor je {(int)response.StatusCode}.");
        var body = await JsonOf(response);
        Assert.Equal(error, body.GetProperty("error").GetString());
        Assert.False(string.IsNullOrEmpty(body.GetProperty("message").GetString()));
    }

    private static async Task<JsonElement> JsonOf(HttpResponseMessage response) =>
        JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
}
