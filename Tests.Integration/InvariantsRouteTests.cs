using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Domain;
using Xunit;

namespace Tests.Integration;

/// <summary>
/// Checker kao ruta (zadatak 5.5, tech.md 3 i 10): GET <c>/api/admin/invariants</c> dok je saga u toku i
/// poslije njenog kraja. Client prima samo user0–user10, pa test koristi user7 i prvo poziva idempotentan
/// seed (db.md 12). Svako pokretanje naplati jednu narudžbu od 3,90 €.
/// Prije pokretanja: <c>.\skripte\deploy.ps1 -SlotSeconds 5 -TestMode</c>.
/// </summary>
[Trait("Zadatak", "5.5")]
public sealed class InvariantsRouteTests
{
    private const string UserId = "user7";

    private static readonly Uri BaseAddress = new("http://localhost:8080");

    // Odredište iz primjera u db.md 10: zona 0, d = 3, pa saga traje bar 3 slota.
    private static readonly Sector Destination = new(4, 3);
    private const int Zone = 0;

    private static readonly TimeSpan FinalTimeout = TimeSpan.FromSeconds(90);

    [Fact]
    public async Task ResultIsNotFinalDuringSagaAndIsFinalWithoutViolationsAfterIt()
    {
        using var client = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = BaseAddress };
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(() => client.PostAsync("/api/admin/seed", null))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync("/api/session", new { userId = UserId })).StatusCode);
        await Cluster.WaitUntilAsync(async () =>
        {
            var drones = (await JsonOf(await client.GetAsync("/api/admin/state"))).GetProperty("drones").EnumerateArray();
            return drones.Any(d => Zones.DroneIdsOf(Zone).Contains(d.GetProperty("droneId").GetString())
                                   && d.GetProperty("status").GetString() == nameof(DroneStatus.Free));
        }, $"zona {Zone} ima slobodan dron", FinalTimeout);

        // 202 znači da je saga trajno zapisana (tech.md 3), pa je aktivna i prije i poslije snimka.
        var orderId = await OrderAsync(client);
        var during = await InvariantsAsync(client);
        Assert.False(during.GetProperty("final").GetBoolean());
        Assert.True(during.GetProperty("activeSagasBefore").GetInt32() >= 1);
        Assert.True(during.GetProperty("activeSagasAfter").GetInt32() >= 1);

        JsonElement after = default;
        await Cluster.WaitUntilAsync(async () =>
        {
            after = await InvariantsAsync(client);
            return after.GetProperty("final").GetBoolean();
        }, "rezultat checker-a je konačan", FinalTimeout);

        Assert.Equal(0, after.GetProperty("activeSagasBefore").GetInt32());
        Assert.Equal(0, after.GetProperty("activeSagasAfter").GetInt32());
        Assert.True(after.GetProperty("currentSlot").GetInt64() > during.GetProperty("currentSlot").GetInt64());
        Assert.True(after.GetProperty("checkedAt").GetDateTime() > during.GetProperty("checkedAt").GetDateTime());

        var order = await JsonOf(await client.GetAsync($"/api/orders/{orderId}"));
        Assert.Equal(nameof(OrderStatus.Delivered), order.GetProperty("status").GetString());

        var violations = ViolationsOfTest(after, orderId);
        Assert.True(violations.Length == 0, "Checker je prijavio kršenja:\n" + string.Join("\n", violations));
    }

    /// <summary>
    /// Kršenja koja se odnose na podatke ovog testa: njegovu narudžbu, korisnika i sve dronove. Ruta provjerava
    /// cijeli snimak, a testovi iz cjeline 3 na istoj instalaciji ostavljaju rezervacije bez sage, kao i u 5.2
    /// i 5.3. Kršenje slota ima slotKey u subject, a orderId u details.
    /// </summary>
    private static string[] ViolationsOfTest(JsonElement result, string orderId)
    {
        var subjects = Enumerable.Range(0, World.ZoneCount).SelectMany(Zones.DroneIdsOf)
            .Append(orderId).Append(UserId).ToHashSet(StringComparer.Ordinal);

        return result.GetProperty("violations").EnumerateArray()
            .Select(v => (
                Rule: Enum.Parse<ViolationRule>(v.GetProperty("rule").GetString()!),
                Subject: v.GetProperty("subject").GetString()!,
                Details: v.GetProperty("details").GetString()!))
            .Where(v => subjects.Contains(v.Subject) || v.Details.Contains(orderId, StringComparison.Ordinal))
            .Select(v => $"{v.Rule} {v.Subject}: {v.Details}")
            .ToArray();
    }

    private static async Task<JsonElement> InvariantsAsync(HttpClient client)
    {
        var response = await SendAsync(() => client.GetAsync("/api/admin/invariants"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await JsonOf(response);
    }

    /// <summary>Narudžba kroz Client sa novim ključem; vraća orderId.</summary>
    private static async Task<string> OrderAsync(HttpClient client)
    {
        var key = Guid.NewGuid().ToString("N");
        var response = await SendAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/api/orders")
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { x = Destination.X, y = Destination.Y }), Encoding.UTF8, "application/json"),
            };
            request.Headers.Add("Idempotency-Key", key);
            return client.SendAsync(request);
        });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await JsonOf(response)).GetProperty("orderId").GetString()!;
    }

    /// <summary>
    /// Poslije 503 šalje isti zahtjev ponovo, kao korisnik (tech.md 3): prvi pozivi poslije instalacije mogu
    /// trajati duže od <c>CallTimeoutMs</c>. Posljednji odgovor se vraća i kada je 503.
    /// </summary>
    private static async Task<HttpResponseMessage> SendAsync(Func<Task<HttpResponseMessage>> send)
    {
        var elapsed = Stopwatch.StartNew();
        var response = await send();
        while (response.StatusCode == HttpStatusCode.ServiceUnavailable && elapsed.Elapsed < Cluster.RecoveryTimeout)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            response = await send();
        }

        return response;
    }

    private static async Task<JsonElement> JsonOf(HttpResponseMessage response) =>
        JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
}
