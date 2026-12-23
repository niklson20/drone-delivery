using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Xunit;

namespace Tests.Integration;

/// <summary>
/// Interval rute GET <c>/api/admin/metrics</c> (zadatak 7.1, tech.md 10). Metrike nad stvarnim narudžbama
/// provjerava <see cref="FinalStatesTests"/>.
/// Prije pokretanja: <c>.\skripte\deploy.ps1 -SlotSeconds 5 -TestMode</c>.
/// </summary>
[Trait("Zadatak", "7.1")]
public sealed class MetricsRouteTests
{
    private const string Route = "/api/admin/metrics";

    private static readonly Uri BaseAddress = new("http://localhost:8080");

    [Theory]
    [InlineData("?from=juce")]
    [InlineData("?to=2026-13-01T00:00:00Z")]
    [InlineData("?from=2026-12-23")]
    [InlineData("?from=2026-12-23T14:00:00Z&to=2026-12-23T14:00:00Z")]
    [InlineData("?from=2026-12-23T14:00:01Z&to=2026-12-23T14:00:00Z")]
    // Isti trenutak u dvije zone: granice se porede u UTC-u.
    [InlineData("?from=2026-12-23T15:00:00%2B01:00&to=2026-12-23T14:00:00Z")]
    public async Task InvalidIntervalIs400(string query)
    {
        using var client = new HttpClient { BaseAddress = BaseAddress };

        var response = await client.GetAsync(Route + query);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_interval", (await JsonOf(response)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task IntervalWithoutSagasHasZeroCountsAndNullMeasures()
    {
        using var client = new HttpClient { BaseAddress = BaseAddress };

        // from je bez vremenske zone, pa se tumači kao UTC.
        var metrics = await JsonOf(await GetAsync(client, "?from=2000-01-01T00:00:00&to=2000-01-02T01:00:00%2B01:00"));

        Assert.Equal(new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc), metrics.GetProperty("from").GetDateTime());
        Assert.Equal(new DateTime(2000, 1, 2, 0, 0, 0, DateTimeKind.Utc), metrics.GetProperty("to").GetDateTime());
        foreach (var name in new[] { "total", "decided", "delivered", "cancelled", "refunded", "active" })
            Assert.Equal(0, metrics.GetProperty(name).GetInt32());
        Assert.Empty(metrics.GetProperty("rejectedByReason").EnumerateObject());
        Assert.Equal(JsonValueKind.Null, metrics.GetProperty("p95Ms").ValueKind);
        Assert.Equal(JsonValueKind.Null, metrics.GetProperty("throughputPerMinute").ValueKind);
    }

    [Fact]
    public async Task WithoutParametersIntervalIsOpen()
    {
        using var client = new HttpClient { BaseAddress = BaseAddress };

        var metrics = await JsonOf(await GetAsync(client, ""));

        Assert.Equal(JsonValueKind.Null, metrics.GetProperty("from").ValueKind);
        Assert.Equal(JsonValueKind.Null, metrics.GetProperty("to").ValueKind);
        Assert.Equal(Cluster.SlotSeconds, metrics.GetProperty("slotSeconds").GetInt32());
    }

    /// <summary>Poslije 503 ponavlja zahtjev: prvi pozivi poslije instalacije mogu trajati duže od <c>CallTimeoutMs</c>.</summary>
    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, string query)
    {
        var elapsed = Stopwatch.StartNew();
        var response = await client.GetAsync(Route + query);
        while (response.StatusCode == HttpStatusCode.ServiceUnavailable && elapsed.Elapsed < Cluster.RecoveryTimeout)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            response = await client.GetAsync(Route + query);
        }

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return response;
    }

    private static async Task<JsonElement> JsonOf(HttpResponseMessage response) =>
        JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
}
