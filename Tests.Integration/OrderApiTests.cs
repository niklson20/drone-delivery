using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Domain;
using Xunit;

namespace Tests.Integration;

/// <summary>
/// Rute za sesiju i narudžbe preko HTTP-a (zadatak 4.5, tech.md 3). Client prima samo korisnike
/// user0–user10, pa test ne može koristiti <c>test-{guid}</c> korisnike (cjelina 3, „Kako se provjerava").
/// Narudžbe zato pravi user0: ima 100 centi, a svaka narudžba košta bar 330, pa je odbijena i sa seed-om
/// i bez njega. Saga tada ne uzima ni dron ni slotove i ne ometa ostale testove. Svaki test koristi
/// nove Idempotency-Key vrijednosti, pa se narudžbe testova ne miješaju.
/// Prije pokretanja: <c>.\skripte\deploy.ps1 -SlotSeconds 5 -TestMode</c>.
/// </summary>
[Trait("Zadatak", "4.5")]
public sealed class OrderApiTests
{
    private static readonly Uri BaseAddress = new("http://localhost:8080");

    /// <summary>Korisnik koji naručuje: narudžba mu je uvijek odbijena zbog nedovoljno sredstava.</summary>
    private const string Owner = "user0";

    /// <summary>Drugi korisnik, koji samo čita.</summary>
    private const string Other = "user1";

    private static readonly Sector Destination = new(4, 3);
    private static readonly Sector OtherDestination = new(5, 3);

    [Fact]
    public async Task WithoutCookieIs401AndUnknownUserIs400()
    {
        using var anonymous = NewClient();
        await AssertErrorAsync(HttpStatusCode.Unauthorized, "unauthorized", await anonymous.GetAsync("/api/session"));
        await AssertErrorAsync(HttpStatusCode.Unauthorized, "unauthorized", await anonymous.GetAsync("/api/orders"));
        await AssertErrorAsync(HttpStatusCode.Unauthorized, "unauthorized",
            await anonymous.GetAsync("/api/orders/" + Keys.OrderId(Owner, NewKey())));
        await AssertErrorAsync(HttpStatusCode.Unauthorized, "unauthorized",
            await PostOrderAsync(anonymous, NewKey(), Destination));

        // Kolačić sa nepoznatim korisnikom je isto što i bez kolačića.
        using var forged = NewClient();
        forged.DefaultRequestHeaders.Add("Cookie", "dd_user=user11");
        await AssertErrorAsync(HttpStatusCode.Unauthorized, "unauthorized", await forged.GetAsync("/api/session"));

        foreach (var body in new[] { """{ "userId": "user11" }""", """{ "userId": "" }""", "{}", "not json" })
        {
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            await AssertErrorAsync(HttpStatusCode.BadRequest, "invalid_user", await anonymous.PostAsync("/api/session", content));
        }

        await AssertErrorAsync(HttpStatusCode.Unauthorized, "unauthorized", await anonymous.GetAsync("/api/session"));
    }

    [Fact]
    public async Task SignInSetsCookieForSession()
    {
        using var client = await SignedInAsync(Owner);

        var response = await client.GetAsync("/api/session");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Owner, (await JsonOf(response)).GetProperty("userId").GetString());
    }

    /// <summary>Raspoloživo korisnika user0 se ne mijenja, jer mu je svaka narudžba odbijena bez blokade.</summary>
    [Fact]
    public async Task AccountGivesAvailableAmountOfSignedInUser()
    {
        using var anonymous = NewClient();
        await AssertErrorAsync(HttpStatusCode.Unauthorized, "unauthorized", await anonymous.GetAsync("/api/account"));

        var state = await JsonOf(await anonymous.GetAsync("/api/admin/state"));
        var expected = state.GetProperty("accounts").EnumerateArray()
            .Where(account => account.GetProperty("userId").GetString() == Owner)
            .Sum(account => account.GetProperty("balanceCents").GetInt64() - account.GetProperty("heldCents").GetInt64());

        using var client = await SignedInAsync(Owner);
        var response = await client.GetAsync("/api/account");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(expected, (await JsonOf(response)).GetProperty("availableCents").GetInt64());
    }

    [Fact]
    public async Task InvalidDestinationIs400WithoutSaga()
    {
        using var client = await SignedInAsync(Owner);
        using var admin = NewClient();

        var invalid = new[] { new Sector(World.GridSize, 0), new Sector(-1, 3), new Sector(3, World.GridSize), Zones.BaseOf(0) };
        foreach (var destination in invalid)
        {
            var key = NewKey();
            await AssertErrorAsync(HttpStatusCode.BadRequest, "invalid_destination", await PostOrderAsync(client, key, destination));
            await AssertNoSagaAsync(admin, Keys.OrderId(Owner, key));
        }

        foreach (var body in new[] { "{}", """{ "x": 4 }""", """{ "x": "a", "y": 3 }""", "not json" })
        {
            var key = NewKey();
            await AssertErrorAsync(HttpStatusCode.BadRequest, "invalid_destination", await PostOrderAsync(client, key, body));
            await AssertNoSagaAsync(admin, Keys.OrderId(Owner, key));
        }
    }

    [Fact]
    public async Task MissingOrInvalidKeyIs400()
    {
        using var client = await SignedInAsync(Owner);

        await AssertErrorAsync(HttpStatusCode.BadRequest, "invalid_key", await PostOrderAsync(client, null, Destination));
        foreach (var key in new[] { "", "a b", "a/b", "a.b", new string('k', Keys.IdempotencyKeyMaxLength + 1) })
            await AssertErrorAsync(HttpStatusCode.BadRequest, "invalid_key", await PostOrderAsync(client, key, Destination));
    }

    [Fact]
    public async Task SameKeyGivesSameOrderAndOtherDestinationKeyConflict()
    {
        using var client = await SignedInAsync(Owner);
        using var admin = NewClient();
        var key = NewKey();

        var first = await PostOrderAsync(client, key, Destination);
        var orderId = await AssertAcceptedAsync(first);
        Assert.Equal(Keys.OrderId(Owner, key), orderId);

        var repeated = await PostOrderAsync(client, key, Destination);
        Assert.Equal(orderId, await AssertAcceptedAsync(repeated));

        await AssertErrorAsync(HttpStatusCode.Conflict, "key_conflict", await PostOrderAsync(client, key, OtherDestination));

        // Saga ostaje sa prvim odredištem.
        var saga = await JsonOf(await admin.GetAsync("/api/admin/sagas/" + orderId));
        Assert.Equal(Destination.X, saga.GetProperty("destX").GetInt32());
        Assert.Equal(Destination.Y, saga.GetProperty("destY").GetInt32());
    }

    /// <summary>
    /// GET se čita u petlji dok POST traje. Narudžba korisnika user0 je odbijena već u koraku 1, često prije
    /// odgovora 202, pa se stanje „kreirana" iz sage (tech.md 3) vidi samo u tom kratkom razmaku. Zato se
    /// pravi više narudžbi, dok se bar jednom ne vidi, a najmanje 10. Svaka narudžba ima drugo odredište, pa
    /// odgovor sa odredištem druge narudžbe ili sa stalnim vrijednostima ne prolazi.
    /// </summary>
    [Fact]
    public async Task GetRightAfterAcceptedIsNever404()
    {
        const int MinOrdersRead = 10;
        const int MaxOrdersRead = 50;
        const int ReadsAfterAccepted = 5;

        // Ispravna odredišta, redom kroz mrežu; uz MaxOrdersRead ih ima dovoljno da se nijedno ne ponovi.
        var destinations = World.AllSectors.Where(sector => RoutePlanner.Plan(sector).IsOk).Take(MaxOrdersRead).ToArray();
        Assert.Equal(MaxOrdersRead, destinations.Length);

        using var client = await SignedInAsync(Owner);
        var sawPending = false;

        for (var i = 0; i < MaxOrdersRead && (i < MinOrdersRead || !sawPending); i++)
        {
            var key = NewKey();
            var orderId = Keys.OrderId(Owner, key);
            var destination = destinations[i];
            var post = PostOrderAsync(client, key, destination);

            // Prije 202 GET smije vratiti 404, jer saga možda još nije zapisana.
            while (!post.IsCompleted)
            {
                var early = await client.GetAsync("/api/orders/" + orderId);
                if (early.StatusCode == HttpStatusCode.OK)
                    sawPending |= IsPending(await JsonOf(early), orderId, destination);
            }

            Assert.Equal(orderId, await AssertAcceptedAsync(await post));

            // Poslije 202 svako čitanje vraća 200.
            for (var read = 0; read < ReadsAfterAccepted; read++)
            {
                var response = await client.GetAsync("/api/orders/" + orderId);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var order = await JsonOf(response);
                Assert.Equal(orderId, order.GetProperty("orderId").GetString());
                Assert.Equal(destination.X, order.GetProperty("x").GetInt32());
                Assert.Equal(destination.Y, order.GetProperty("y").GetInt32());
                Assert.False(string.IsNullOrEmpty(order.GetProperty("statusText").GetString()));
                sawPending |= IsPending(order, orderId, destination);
            }
        }

        Assert.True(sawPending, $"Ni u {MaxOrdersRead} narudžbi GET nije vratio stanje „kreirana\" iz sage.");
    }

    /// <summary>
    /// Odgovor iz sage (tech.md 3): bez iznosa, a onda „kreirana" sa odredištem narudžbe i vremenom pravljenja,
    /// bez razloga, s0 i očekivanog vremena isporuke. OrderService uvijek vraća iznos, pa se po njemu odgovori razlikuju.
    /// </summary>
    private static bool IsPending(JsonElement order, string orderId, Sector destination)
    {
        if (order.GetProperty("priceCents").ValueKind != JsonValueKind.Null)
            return false;

        Assert.Equal(orderId, order.GetProperty("orderId").GetString());
        Assert.Equal(nameof(OrderStatus.Created), order.GetProperty("status").GetString());
        Assert.Equal(Reasons.StatusText(OrderStatus.Created), order.GetProperty("statusText").GetString());
        Assert.Equal(destination.X, order.GetProperty("x").GetInt32());
        Assert.Equal(destination.Y, order.GetProperty("y").GetInt32());
        foreach (var name in new[] { "reason", "reasonText", "departureSlot", "expectedDeliveryAt" })
            Assert.Equal(JsonValueKind.Null, order.GetProperty(name).ValueKind);
        Assert.NotEqual(default, order.GetProperty("createdAt").GetDateTime());
        return true;
    }

    [Fact]
    public async Task OtherUsersOrderIs404()
    {
        using var owner = await SignedInAsync(Owner);
        using var other = await SignedInAsync(Other);

        var orderId = await AssertAcceptedAsync(await PostOrderAsync(owner, NewKey(), Destination));
        await AssertErrorAsync(HttpStatusCode.NotFound, "not_found", await other.GetAsync("/api/orders/" + orderId));

        // Poslije koraka 1 narudžba je u OrderService-u, pa ni tada nije vidljiva drugom korisniku.
        await Cluster.WaitUntilAsync(
            async () => Contains(await JsonOf(await owner.GetAsync("/api/orders")), orderId),
            $"narudžba {orderId} je u listi vlasnika");
        Assert.False(Contains(await JsonOf(await other.GetAsync("/api/orders")), orderId));
        await AssertErrorAsync(HttpStatusCode.NotFound, "not_found", await other.GetAsync("/api/orders/" + orderId));
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync("/api/orders/" + orderId)).StatusCode);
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

    private static Task<HttpResponseMessage> PostOrderAsync(HttpClient client, string? key, Sector destination) =>
        PostOrderAsync(client, key, JsonSerializer.Serialize(new { x = destination.X, y = destination.Y }));

    private static Task<HttpResponseMessage> PostOrderAsync(HttpClient client, string? key, string body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/orders")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (key is not null)
            request.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        return client.SendAsync(request);
    }

    private static async Task<string> AssertAcceptedAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var orderId = (await JsonOf(response)).GetProperty("orderId").GetString();
        Assert.True(Keys.IsValidOrderId(orderId));
        Assert.Equal("/api/orders/" + orderId, response.Headers.Location?.OriginalString);
        return orderId;
    }

    private static async Task AssertErrorAsync(HttpStatusCode status, string error, HttpResponseMessage response)
    {
        Assert.Equal(status, response.StatusCode);
        var body = await JsonOf(response);
        Assert.Equal(error, body.GetProperty("error").GetString());
        Assert.False(string.IsNullOrEmpty(body.GetProperty("message").GetString()));
    }

    private static async Task AssertNoSagaAsync(HttpClient admin, string orderId) =>
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/api/admin/sagas/" + orderId)).StatusCode);

    private static bool Contains(JsonElement orders, string orderId) =>
        orders.EnumerateArray().Any(o => o.GetProperty("orderId").GetString() == orderId);

    private static async Task<JsonElement> JsonOf(HttpResponseMessage response) =>
        JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
}
