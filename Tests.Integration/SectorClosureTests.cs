using Contracts;
using Domain;
using Infrastructure;
using Xunit;

namespace Tests.Integration;

/// <summary>
/// Zatvaranje sektora, provjera pri ulasku i čitanje zatvaranja (zadatak 3.8, db.md 6).
/// Zatvaranje uvijek počinje od sljedećeg slota, pa ovi testovi rade sa slotovima oko tekućeg,
/// u sektorima iz <see cref="Cluster.ClosureSectors"/>.
/// Prije pokretanja: <c>.\skripte\deploy.ps1 -SlotSeconds 5 -TestMode</c>.
/// </summary>
[Trait("Zadatak", "3.8")]
public sealed class SectorClosureTests : IAsyncLifetime
{
    private const string DroneId = "z0-d1";

    private const int ConcurrentCloses = 10;

    /// <summary>Koliko tekućeg slota mora preostati da svi pozivi jednog koraka testa stanu u njega.</summary>
    private static readonly TimeSpan MinimumSlotRemainder = TimeSpan.FromSeconds(3);

    private static readonly ISlotClock Clock = Cluster.SlotClock();

    private readonly Proxies _proxies = new(Cluster.CallTimeout);

    // Provjere čitaju redove iz stormOutbox, pa slanje miruje dok test traje (zadatak 6.1).
    public Task InitializeAsync() => Cluster.SetStormOutboxPausedAsync(_proxies, paused: true);

    public Task DisposeAsync() => Cluster.SetStormOutboxPausedAsync(_proxies, paused: false);

    [Fact]
    public async Task ClosingThreeSlotsCoversNextThreeSlots()
    {
        var sector = await FreeSectorAsync();
        var current = await EarlyInSlotAsync();

        var closureId = NewClosureId();
        var result = await CloseAsync(closureId, sector, slots: 3);
        AssertClosed(result, current + 1, current + 3, affectedOrders: 0);

        // Zatvorena su tačno tri reda, bez rezervacije; tekući slot i slot iza intervala nemaju red.
        var snapshot = await SnapshotAsync(sector);
        Assert.Equal(
            new[] { ClosedCell(sector, current + 1, closureId), ClosedCell(sector, current + 2, closureId), ClosedCell(sector, current + 3, closureId) },
            CellsFrom(snapshot, sector, current));

        var closure = Assert.Single(snapshot.Closures, c => c.ClosureId == closureId);
        Assert.Equal((sector, current + 1, current + 3, 0),
            (closure.SectorId, closure.FromSlot, closure.ToSlot, closure.AffectedOrders));
        Assert.Equal(DateTimeKind.Utc, closure.CreatedAt.Kind);
        Assert.Equal(current, Clock.SlotOf(closure.CreatedAt));
        Assert.Empty(NoticesOf(snapshot, closureId));
    }

    [Fact]
    public async Task OnlyReservationsInsideIntervalGetNotice()
    {
        var sector = await FreeSectorAsync();
        var first = await EarlyInSlotAsync() + 1;

        // Pet rezervacija zaredom; druga je iz drugog pokušaja, da se vidi da ga obavještenje nosi.
        var requests = Enumerable.Range(0, 5)
            .Select(i => Request(sector, first + i) with { Attempt = i == 1 ? 2 : 1 })
            .ToArray();
        foreach (var request in requests)
            Assert.Equal(ReserveOutcome.Reserved, (await ReserveAsync(request)).Outcome);

        // Slot prve rezervacije je tekući, pa zatvaranje obuhvata drugu, treću i četvrtu.
        await WaitForSlotAsync(first);
        var closureId = NewClosureId();
        AssertClosed(await CloseAsync(closureId, sector, slots: 3), first + 1, first + 3, affectedOrders: 3);

        var snapshot = await SnapshotAsync(sector);
        Assert.Equal(requests[1..4].Select(r => NoticeOf(r, closureId)), NoticesOf(snapshot, closureId));

        // Rezervacije ostaju upisane: oslobađa ih saga, a ne zatvaranje.
        Assert.Equal(
            requests.Select((r, i) => CellOf(r) with { ClosureId = i is >= 1 and <= 3 ? closureId : null }),
            CellsFrom(snapshot, sector, first));
    }

    [Fact]
    public async Task RepeatedClosureReturnsExistingWithSameIntervalAndNoNewNotices()
    {
        var sector = await FreeSectorAsync();
        var current = await EarlyInSlotAsync();

        var inside = Request(sector, current + 2);
        var outside = Request(sector, current + 4);
        Assert.Equal(ReserveOutcome.Reserved, (await ReserveAsync(inside)).Outcome);
        Assert.Equal(ReserveOutcome.Reserved, (await ReserveAsync(outside)).Outcome);

        var closureId = NewClosureId();
        var first = await CloseAsync(closureId, sector, slots: 3);
        AssertClosed(first, current + 1, current + 3, affectedOrders: 1);
        var before = await SnapshotAsync(sector);

        // Odmah, pa u sljedećem slotu, kada bi novo zatvaranje obuhvatilo i drugu rezervaciju.
        Assert.Equal(first with { Outcome = CloseSectorOutcome.Existing }, await CloseAsync(closureId, sector, slots: 3));
        await WaitForSlotAsync(current + 1);
        Assert.Equal(first with { Outcome = CloseSectorOutcome.Existing }, await CloseAsync(closureId, sector, slots: 3));

        var after = await SnapshotAsync(sector);
        Assert.Equal(new[] { NoticeOf(inside, closureId) }, NoticesOf(after, closureId));
        Assert.Equal(CellsFrom(before, sector, current), CellsFrom(after, sector, current));
        Assert.Equal(
            Assert.Single(before.Closures, c => c.ClosureId == closureId),
            Assert.Single(after.Closures, c => c.ClosureId == closureId));
    }

    [Fact]
    public async Task ConcurrentClosuresWithSameIdCloseOnce()
    {
        var sector = await FreeSectorAsync();
        await EarlyInSlotAsync();

        var closureId = NewClosureId();
        var results = await Task.WhenAll(Enumerable.Range(0, ConcurrentCloses)
            .Select(_ => Task.Run(() => CloseAsync(closureId, sector, slots: 1))));

        var closed = Assert.Single(results, r => r.Outcome == CloseSectorOutcome.Closed);
        Assert.All(results.Where(r => r.Outcome != CloseSectorOutcome.Closed),
            r => Assert.Equal(closed with { Outcome = CloseSectorOutcome.Existing }, r));
    }

    [Fact]
    public async Task OverlappingClosuresKeepFirstClosureId()
    {
        var sector = await FreeSectorAsync();
        var current = await EarlyInSlotAsync();

        var request = Request(sector, current + 2);
        Assert.Equal(ReserveOutcome.Reserved, (await ReserveAsync(request)).Outcome);

        var firstId = NewClosureId();
        var secondId = NewClosureId();
        AssertClosed(await CloseAsync(firstId, sector, slots: 2), current + 1, current + 2, affectedOrders: 1);
        AssertClosed(await CloseAsync(secondId, sector, slots: 4), current + 1, current + 4, affectedOrders: 1);

        var snapshot = await SnapshotAsync(sector);
        Assert.Equal(
            new[]
            {
                ClosedCell(sector, current + 1, firstId),
                CellOf(request) with { ClosureId = firstId },
                ClosedCell(sector, current + 3, secondId),
                ClosedCell(sector, current + 4, secondId),
            },
            CellsFrom(snapshot, sector, current));

        // Obavještenje daje svako zatvaranje koje obuhvata rezervaciju (db.md 6).
        Assert.Equal(new[] { NoticeOf(request, firstId) }, NoticesOf(snapshot, firstId));
        Assert.Equal(new[] { NoticeOf(request, secondId) }, NoticesOf(snapshot, secondId));
    }

    [Fact]
    public async Task ConfirmEntryReturnsOpenClosedOrNotReserved()
    {
        var sector = await FreeSectorAsync();
        var current = await EarlyInSlotAsync();

        var closing = Request(sector, current + 1);
        var open = Request(sector, current + 3);
        Assert.Equal(ReserveOutcome.Reserved, (await ReserveAsync(closing)).Outcome);
        Assert.Equal(ReserveOutcome.Reserved, (await ReserveAsync(open)).Outcome);

        var entryOpen = new ConfirmEntryResult { Outcome = ConfirmEntryOutcome.Open };
        var entryNotReserved = new ConfirmEntryResult { Outcome = ConfirmEntryOutcome.NotReserved };
        Assert.Equal(entryOpen, await ConfirmAsync(closing.OrderId, sector, closing.Slot));

        var closureId = NewClosureId();
        AssertClosed(await CloseAsync(closureId, sector, slots: 2), current + 1, current + 2, affectedOrders: 1);
        var before = await SnapshotAsync(sector);

        // Zatvoren par: i za narudžbu koja ga drži, i kada rezervacije nema.
        var entryClosed = new ConfirmEntryResult { Outcome = ConfirmEntryOutcome.Closed, ClosureId = closureId };
        Assert.Equal(entryClosed, await ConfirmAsync(closing.OrderId, sector, closing.Slot));
        Assert.Equal(entryClosed, await ConfirmAsync(closing.OrderId, sector, current + 2));

        // Otvoren par: samo za narudžbu koja ga drži. Par bez reda nije rezervisan.
        Assert.Equal(entryOpen, await ConfirmAsync(open.OrderId, sector, open.Slot));
        Assert.Equal(entryNotReserved, await ConfirmAsync(closing.OrderId, sector, open.Slot));
        Assert.Equal(entryNotReserved, await ConfirmAsync(open.OrderId, sector, current + 4));

        // Provjera ništa ne mijenja.
        Assert.Equal(CellsFrom(before, sector, current), CellsFrom(await SnapshotAsync(sector), sector, current));
    }

    [Fact]
    public async Task ReleaseOfClosedSlotKeepsClosure()
    {
        var sector = await FreeSectorAsync();
        var current = await EarlyInSlotAsync();

        var request = Request(sector, current + 2);
        Assert.Equal(ReserveOutcome.Reserved, (await ReserveAsync(request)).Outcome);
        var closureId = NewClosureId();
        AssertClosed(await CloseAsync(closureId, sector, slots: 3), current + 1, current + 3, affectedOrders: 1);

        var release = await Cluster.RetryAsync(() => Airspace(sector).ReleaseAsync(
            request.OrderId, request.Attempt, sector, request.Slot, CancellationToken.None));
        Assert.Equal(SlotReleaseOutcome.Ok, release.Outcome);

        // Red gubi rezervaciju, a ostaje zatvoren, pa ga ne dobija ni druga narudžba.
        var cell = CellsFrom(await SnapshotAsync(sector), sector, current).Single(c => c.Slot == request.Slot);
        Assert.Equal(ClosedCell(sector, request.Slot, closureId), cell);
        Assert.Equal(new ReserveResult { Outcome = ReserveOutcome.Closed, ClosureId = closureId },
            await ReserveAsync(Request(sector, request.Slot)));
    }

    [Fact]
    public async Task GetClosuresReturnsClosuresOfSectorFromNewest()
    {
        var sector = await FreeSectorAsync();
        var other = await SectorOfSamePartitionAsync(sector);

        var ids = new[] { NewClosureId(), NewClosureId(), NewClosureId() };
        foreach (var id in ids)
            Assert.Equal(CloseSectorOutcome.Closed, (await CloseAsync(id, sector, slots: 1)).Outcome);
        var otherId = NewClosureId();
        Assert.Equal(CloseSectorOutcome.Closed, (await CloseAsync(otherId, other, slots: 1)).Outcome);

        var closures = await Cluster.RetryAsync(() =>
            _proxies.Airspace<IAirspaceQueries>(PartitionKeyHelper.ForSector(sector)).GetClosuresAsync(sector, CancellationToken.None));

        // Ranija pokretanja su možda već zatvarala isti sektor, pa su tri nova zatvaranja na početku.
        Assert.Equal(ids.Reverse(), closures.Take(ids.Length).Select(c => c.ClosureId));
        Assert.Equal(closures.OrderByDescending(c => c.CreatedAt), closures);

        // Ista particija čuva i zatvaranje drugog sektora, ali ga upit ne vraća.
        var snapshot = await SnapshotAsync(sector);
        Assert.Contains(snapshot.Closures, c => c.ClosureId == otherId);
        Assert.All(closures, c => Assert.Equal(sector, c.SectorId));
        Assert.Equal(snapshot.Closures.Count(c => c.SectorId == sector), closures.Length);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    public async Task ClosureWithInvalidSlotCountIsRejected(int slots)
    {
        var sector = Cluster.ClosureSectors[0];
        var closureId = NewClosureId();

        await SnapshotAsync(sector);
        var error = await Assert.ThrowsAnyAsync<Exception>(() => CloseAsync(closureId, sector, slots));

        // Remoting umotava izuzetak servisa, pa se uzrok traži u unutrašnjim izuzecima.
        Assert.Contains(nameof(CloseSectorRequest.Slots), error.ToString());
        Assert.DoesNotContain((await SnapshotAsync(sector)).Closures, c => c.ClosureId == closureId);
    }

    /// <summary>
    /// Sektor za zatvaranje bez redova od tekućeg slota nadalje. Redovi iz prethodnog testa ili
    /// pokretanja prođu za nekoliko slotova, pa se po potrebi čeka.
    /// </summary>
    private async Task<string> FreeSectorAsync()
    {
        string? free = null;
        await Cluster.WaitUntilAsync(async () =>
        {
            foreach (var sector in Cluster.ClosureSectors)
            {
                if (CellsFrom(await SnapshotAsync(sector), sector, Clock.CurrentSlot).Length > 0)
                    continue;

                free = sector;
                return true;
            }

            return false;
        }, "postoji sektor za zatvaranje bez redova od tekućeg slota nadalje");

        return free!;
    }

    /// <summary>Drugi sektor za zatvaranje koji je u istoj particiji AirspaceService-a.</summary>
    private static async Task<string> SectorOfSamePartitionAsync(string sector)
    {
        using var fabric = Cluster.Connect();
        var partitions = await Cluster.GetInt64PartitionsAsync(fabric, Proxies.AirspaceServiceUri);
        var key = PartitionKeyHelper.ForSector(sector);
        var partition = partitions.Single(p => p.LowKey <= key && key <= p.HighKey);

        return Cluster.ClosureSectors.First(s =>
            s != sector && PartitionKeyHelper.ForSector(s) is var other && partition.LowKey <= other && other <= partition.HighKey);
    }

    /// <summary>Tekući slot u kojem je preostalo dovoljno vremena za jedan korak testa; po potrebi čeka sljedeći.</summary>
    private static async Task<long> EarlyInSlotAsync()
    {
        var current = Clock.CurrentSlot;
        if (Clock.SlotStart(current + 1) - Clock.UtcNow >= MinimumSlotRemainder)
            return current;

        await WaitForSlotAsync(current + 1);
        return current + 1;
    }

    private static async Task WaitForSlotAsync(long slot)
    {
        while (Clock.CurrentSlot < slot)
        {
            var remaining = Clock.SlotStart(slot) - Clock.UtcNow;
            if (remaining > TimeSpan.Zero)
                await Task.Delay(remaining);
        }
    }

    private static void AssertClosed(CloseSectorResult result, long fromSlot, long toSlot, int affectedOrders) =>
        Assert.Equal(
            new CloseSectorResult
            {
                Outcome = CloseSectorOutcome.Closed,
                FromSlot = fromSlot,
                ToSlot = toSlot,
                AffectedOrders = affectedOrders,
            },
            result);

    private static string NewClosureId() => Keys.ClosureId(Guid.NewGuid());

    /// <summary>Prvi pokušaj nove narudžbe, koju nijedan drugi test ne koristi.</summary>
    private static ReserveRequest Request(string sectorId, long slot) => new()
    {
        OrderId = Keys.OrderId(Cluster.NewTestUserId(), Guid.NewGuid().ToString("N")),
        DroneId = DroneId,
        Attempt = 1,
        SectorId = sectorId,
        Slot = slot,
    };

    private static SlotCell CellOf(ReserveRequest request) => new()
    {
        SectorId = request.SectorId,
        Slot = request.Slot,
        OrderId = request.OrderId,
        DroneId = request.DroneId,
        Attempt = request.Attempt,
    };

    private static SlotCell ClosedCell(string sectorId, long slot, string closureId) => new()
    {
        SectorId = sectorId,
        Slot = slot,
        ClosureId = closureId,
    };

    private static StormNotice NoticeOf(ReserveRequest request, string closureId) => new()
    {
        ClosureId = closureId,
        OrderId = request.OrderId,
        Attempt = request.Attempt,
        SectorId = request.SectorId,
        Slot = request.Slot,
    };

    /// <summary>Redovi sektora od zadatog slota nadalje, rastućim redom slota.</summary>
    private static SlotCell[] CellsFrom(AirspaceServiceSnapshot snapshot, string sectorId, long slot) =>
        snapshot.Slots.Where(c => c.SectorId == sectorId && c.Slot >= slot).OrderBy(c => c.Slot).ToArray();

    /// <summary>Obavještenja jednog zatvaranja, rastućim redom slota.</summary>
    private static StormNotice[] NoticesOf(AirspaceServiceSnapshot snapshot, string closureId) =>
        snapshot.StormOutbox.Where(n => n.ClosureId == closureId).OrderBy(n => n.Slot).ToArray();

    private Task<ReserveResult> ReserveAsync(ReserveRequest request) =>
        Cluster.RetryAsync(() => Airspace(request.SectorId).ReserveAsync(request, CancellationToken.None));

    private Task<ConfirmEntryResult> ConfirmAsync(string orderId, string sectorId, long slot) =>
        Cluster.RetryAsync(() => Airspace(sectorId).ConfirmEntryAsync(orderId, sectorId, slot, CancellationToken.None));

    /// <summary>Bez ponavljanja: ponovljen poziv poslije isteka roka vratio bi Existing umjesto Closed.</summary>
    private Task<CloseSectorResult> CloseAsync(string closureId, string sectorId, int slots) =>
        Airspace(sectorId).CloseSectorAsync(
            new CloseSectorRequest { ClosureId = closureId, SectorId = sectorId, Slots = slots }, CancellationToken.None);

    private Task<AirspaceServiceSnapshot> SnapshotAsync(string sectorId) =>
        Cluster.RetryAsync(() => Airspace(sectorId).GetSnapshotAsync(CancellationToken.None));

    private IAirspaceService Airspace(string sectorId) =>
        _proxies.Airspace<IAirspaceService>(PartitionKeyHelper.ForSector(sectorId));
}
