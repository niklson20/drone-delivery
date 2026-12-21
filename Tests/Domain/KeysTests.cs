using Domain;
using Xunit;

namespace Tests;

/// <summary>Ključevi i heš particija (zadatak 2.4, db.md 2 i 3).</summary>
[Trait("Zadatak", "2.4")]
public sealed class KeysTests
{
    private const int Partitions = 4;

    private static int PartitionOf(Sector sector) =>
        PartitionKeyHelper.PartitionIndex(PartitionKeyHelper.ForSector(sector.Id), Partitions);

    [Fact]
    public void SectorHashMatchesDbMd()
    {
        Assert.Equal(-535634175959103844L, PartitionKeyHelper.ForSector("4-3"));
    }

    [Fact]
    public void PartitionIndexCoversWholeInt64Range()
    {
        Assert.Equal(0, PartitionKeyHelper.PartitionIndex(long.MinValue, Partitions));
        Assert.Equal(0, PartitionKeyHelper.PartitionIndex(long.MinValue / 2 - 1, Partitions));
        Assert.Equal(1, PartitionKeyHelper.PartitionIndex(long.MinValue / 2, Partitions));
        Assert.Equal(1, PartitionKeyHelper.PartitionIndex(-1, Partitions));
        Assert.Equal(2, PartitionKeyHelper.PartitionIndex(0, Partitions));
        Assert.Equal(2, PartitionKeyHelper.PartitionIndex(long.MaxValue / 2, Partitions));
        Assert.Equal(3, PartitionKeyHelper.PartitionIndex(long.MaxValue / 2 + 1, Partitions));
        Assert.Equal(3, PartitionKeyHelper.PartitionIndex(long.MaxValue, Partitions));
        Assert.Equal(0, PartitionKeyHelper.PartitionIndex(long.MaxValue, 1));
    }

    [Fact]
    public void SectorsAndRoutesAreSpreadLikeDbMd()
    {
        var perPartition = World.AllSectors
            .GroupBy(PartitionOf)
            .Select(g => g.Count())
            .OrderByDescending(n => n)
            .ToArray();
        Assert.Equal(new[] { 33, 25, 24, 18 }, perPartition);

        var longRoutes = World.AllSectors
            .Select(RoutePlanner.Plan)
            .Where(result => result.IsOk && result.Plan!.Distance > 1)
            .Select(result => result.Plan!.Route)
            .ToArray();
        Assert.Equal(80, longRoutes.Length);
        Assert.Equal(71, longRoutes.Count(route => route.Select(PartitionOf).Distinct().Count() > 1));
    }

    [Fact]
    public void RouteToHotSpotUsesTwoPartitions()
    {
        Assert.Equal(PartitionOf(new Sector(3, 2)), PartitionOf(new Sector(4, 2)));
        Assert.NotEqual(PartitionOf(new Sector(4, 2)), PartitionOf(new Sector(4, 3)));
    }

    [Fact]
    public void OrderIdIsDerivedFromUserAndKey()
    {
        var orderId = Keys.OrderId("user1", "3f1b2c4d-0000-4000-8000-000000000001");

        Assert.Equal(32, orderId.Length);
        Assert.Matches("^[0-9a-f]{32}$", orderId);
        Assert.True(Keys.IsValidOrderId(orderId));
        Assert.Equal(orderId, Keys.OrderId("user1", "3f1b2c4d-0000-4000-8000-000000000001"));
        Assert.NotEqual(orderId, Keys.OrderId("user2", "3f1b2c4d-0000-4000-8000-000000000001"));
    }

    [Fact]
    public void OrderIdIsFirst16BytesOfSha256()
    {
        // Prvih 16 bajtova SHA-256 od "user1\nabc", izračunato nezavisno (sha256sum).
        Assert.Equal("308ce5b53c5c7387d5e3076f7c2c3d1b", Keys.OrderId("user1", "abc"));
    }

    [Fact]
    public void SlotKeyIsPaddedTo12Digits()
    {
        Assert.Equal("4-3|000029957043", Keys.SlotKey("4-3", 29957043));
        Assert.Equal("4-3|000029957043", Keys.SlotKey(Keys.SectorId(new Sector(4, 3)), 29957043));
    }

    [Theory]
    [InlineData("a")]
    [InlineData("3f1b2c4d-0000-4000-8000-000000000001")]
    [InlineData("A_z-09")]
    public void ValidIdempotencyKeyIsAccepted(string key)
    {
        Assert.True(Keys.IsValidIdempotencyKey(key));
    }

    [Fact]
    public void IdempotencyKeyOf64CharactersIsAccepted()
    {
        Assert.True(Keys.IsValidIdempotencyKey(new string('k', 64)));
    }

    public static TheoryData<string?> InvalidIdempotencyKeys() => new()
    {
        new string('k', 65),
        "abc def",
        "",
        null,
        "abc\u00e9",
        "abc|def",
    };

    [Theory]
    [MemberData(nameof(InvalidIdempotencyKeys))]
    public void InvalidIdempotencyKeyIsRejected(string? key)
    {
        Assert.False(Keys.IsValidIdempotencyKey(key));
        Assert.Throws<ArgumentException>(() => Keys.OrderId("user1", key!));
    }

    [Theory]
    [InlineData("")]
    [InlineData("9F2C0000000000000000000000000000")]
    [InlineData("9f2c000000000000000000000000000")]
    [InlineData("9f2c00000000000000000000000000000")]
    [InlineData("9f2c00000000000000000000000000g0")]
    public void InvalidOrderIdIsRejected(string orderId)
    {
        Assert.False(Keys.IsValidOrderId(orderId));
    }

    [Fact]
    public void OtherKeysMatchDbMd()
    {
        const string orderId = "9f2c0000000000000000000000000000";
        var closure = new Guid("A1B2C3D4-0000-4000-8000-00000000000F");
        var closureId = Keys.ClosureId(closure);

        Assert.Equal("a1b2c3d4-0000-4000-8000-00000000000f", closureId);
        Assert.Equal("zone-0", Keys.ZoneId(0));
        Assert.Equal("z0-d1", Keys.DroneId(0, 1));
        Assert.Equal("z3-d3", Keys.DroneId(3, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => Keys.DroneId(0, 4));

        Assert.Equal("seed:user1", Keys.SeedTxId("user1"));
        Assert.Equal(orderId + ":hold", Keys.HoldTxId(orderId));
        Assert.Equal(orderId + ":release", Keys.ReleaseTxId(orderId));
        Assert.Equal(orderId + ":charge", Keys.ChargeTxId(orderId));
        Assert.Equal(orderId + ":refund", Keys.RefundTxId(orderId));
        Assert.Equal(orderId + ":storm-refund", Keys.StormRefundTxId(orderId));

        Assert.Equal(orderId + "|1|4-3", Keys.ReleaseKey(orderId, 1, "4-3"));
        Assert.Equal(closureId + "|" + orderId, Keys.StormNoticeKey(closureId, orderId));
        Assert.Equal(orderId + "|Delivered", Keys.DeliveredEventKey(orderId));
        Assert.Equal(orderId + "|Aborted", Keys.AbortedEventKey(orderId));

        Assert.Equal(orderId + "|cancel", Keys.CancelSignalKey(orderId));
        Assert.Equal(orderId + "|storm|" + closureId, Keys.StormSignalKey(orderId, closureId));
        Assert.Equal(orderId + "|flight|Delivered", Keys.DeliveredSignalKey(orderId));
        Assert.Equal(orderId + "|flight|Aborted", Keys.AbortedSignalKey(orderId));
    }

    /// <summary>Orkestrator signale jedne sage nalazi po ključu (zadatak 4.3).</summary>
    [Fact]
    [Trait("Zadatak", "4.3")]
    public void SignalKeysBelongOnlyToTheirOrder()
    {
        var orderId = Keys.OrderId("user1", "key-1");
        var other = Keys.OrderId("user2", "key-1");
        var closureId = Keys.ClosureId(Guid.NewGuid());

        Assert.True(Keys.IsSignalKeyOf(Keys.CancelSignalKey(orderId), orderId));
        Assert.True(Keys.IsSignalKeyOf(Keys.StormSignalKey(orderId, closureId), orderId));
        Assert.True(Keys.IsSignalKeyOf(Keys.DeliveredSignalKey(orderId), orderId));
        Assert.True(Keys.IsSignalKeyOf(Keys.AbortedSignalKey(orderId), orderId));

        Assert.False(Keys.IsSignalKeyOf(Keys.CancelSignalKey(other), orderId));
        Assert.False(Keys.IsSignalKeyOf(orderId, orderId));
        Assert.False(Keys.IsSignalKeyOf(orderId + "x|cancel", orderId));
    }
}
