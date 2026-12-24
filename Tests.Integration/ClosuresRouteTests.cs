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
/// Zatvaranje sektora kroz Client (zadatak 6.6, tech.md 3): POST <c>/api/admin/closures</c>. Test koristi
/// sektor iz <see cref="Cluster.ClosureSectors"/>, kroz koji ne lete narudžbe drugih testova.
/// Prije pokretanja: <c>.\skripte\deploy.ps1 -SlotSeconds 5 -TestMode</c>.
/// </summary>
[Trait("Zadatak", "6.6")]
public sealed class ClosuresRouteTests
{
    private const string Route = "/api/admin/closures";

    /// <summary>Podrazumijevana vrijednost parametra DefaultClosureSlots (tech.md 9); <c>deploy.ps1</c> je ne mijenja.</summary>
    private const int DefaultClosureSlots = 10;

    private static readonly Sector ClosedSector = Sector.Parse(Cluster.ClosureSectors[0]);

    private readonly Proxies _proxies = new(Cluster.CallTimeout, Cluster.Endpoint);

    [Fact]
    public async Task ClosureReachesRightPartitionAndRepeatReturnsSameInterval()
    {
        const int slots = 2;
        using var client = NewClient();
        var closure = Guid.NewGuid();
        // Velika slova u zahtjevu: closureId se uvijek čuva malim slovima (db.md 3).
        var body = new { closureId = closure.ToString().ToUpperInvariant(), x = ClosedSector.X, y = ClosedSector.Y, slots };

        var before = Cluster.SlotClock().CurrentSlot;
        var first = await CloseAsync(client, body);
        var after = Cluster.SlotClock().CurrentSlot;

        Assert.Equal(nameof(CloseSectorOutcome.Closed), first.GetProperty("outcome").GetString());
        var from = first.GetProperty("fromSlot").GetInt64();
        Assert.InRange(from, before + 1, after + 1);
        Assert.Equal(from + slots - 1, first.GetProperty("toSlot").GetInt64());
        Assert.Equal(0, first.GetProperty("affectedOrders").GetInt32());

        var closures = await Cluster.RetryAsync(() =>
            _proxies.Airspace<IAirspaceQueries>(PartitionKeyHelper.ForSector(ClosedSector.Id))
                .GetClosuresAsync(ClosedSector.Id, CancellationToken.None));
        var stored = Assert.Single(closures, c => c.ClosureId == Keys.ClosureId(closure));
        Assert.Equal((from, from + slots - 1), (stored.FromSlot, stored.ToSlot));

        var repeated = await CloseAsync(client, body);
        Assert.Equal(nameof(CloseSectorOutcome.Existing), repeated.GetProperty("outcome").GetString());
        Assert.Equal(from, repeated.GetProperty("fromSlot").GetInt64());
        Assert.Equal(from + slots - 1, repeated.GetProperty("toSlot").GetInt64());
    }

    /// <summary>Bez polja slots, i kada je null, važi podrazumijevano trajanje sa servera (tech.md 3).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosureWithoutSlotsUsesDefaultDuration(bool explicitNull)
    {
        using var client = NewClient();
        var body = new Dictionary<string, object?>
        {
            ["closureId"] = Guid.NewGuid().ToString(), ["x"] = ClosedSector.X, ["y"] = ClosedSector.Y,
        };
        if (explicitNull)
            body["slots"] = null;

        var first = await CloseAsync(client, body);

        Assert.Equal(nameof(CloseSectorOutcome.Closed), first.GetProperty("outcome").GetString());
        var from = first.GetProperty("fromSlot").GetInt64();
        var to = first.GetProperty("toSlot").GetInt64();
        Assert.Equal(DefaultClosureSlots, to - from + 1);

        // Ponovljen closureId vraća upisani interval i kada je u zahtjevu drugo trajanje (db.md 6).
        body["slots"] = 1;
        var repeated = await CloseAsync(client, body);
        Assert.Equal(nameof(CloseSectorOutcome.Existing), repeated.GetProperty("outcome").GetString());
        Assert.Equal((from, to), (repeated.GetProperty("fromSlot").GetInt64(), repeated.GetProperty("toSlot").GetInt64()));
    }

    [Theory]
    [InlineData("""{ "closureId": "$ID", "x": 0, "y": 0, "slots": 0 }""")]
    [InlineData("""{ "closureId": "$ID", "x": 0, "y": 0, "slots": 101 }""")]
    [InlineData("""{ "closureId": "$ID", "x": 10, "y": 0, "slots": 1 }""")]
    [InlineData("""{ "closureId": "$ID", "x": 0, "y": -1, "slots": 1 }""")]
    [InlineData("""{ "closureId": "$ID", "y": 0, "slots": 1 }""")]
    [InlineData("""{ "closureId": "oluja", "x": 0, "y": 0, "slots": 1 }""")]
    [InlineData("""{ "x": 0, "y": 0, "slots": 1 }""")]
    [InlineData("nije json")]
    [InlineData("")]
    public async Task InvalidRequestIs400(string json)
    {
        using var client = NewClient();
        var content = new StringContent(json.Replace("$ID", Guid.NewGuid().ToString()), Encoding.UTF8, "application/json");

        var response = await client.PostAsync(Route, content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_destination", (await JsonOf(response)).GetProperty("error").GetString());
    }

    private static async Task<JsonElement> CloseAsync(HttpClient client, object body)
    {
        var response = await client.PostAsJsonAsync(Route, body);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await JsonOf(response);
    }

    private static HttpClient NewClient() => new() { BaseAddress = new Uri("http://localhost:8080") };

    private static async Task<JsonElement> JsonOf(HttpResponseMessage response) =>
        JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
}
