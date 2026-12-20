using Contracts;
using Domain;
using Infrastructure;
using Xunit;

namespace Tests.Integration;

/// <summary>
/// Rezervacija i oslobađanje para (sektor, slot) (zadatak 3.7, db.md 6). Par drži najviše jedna
/// narudžba, a trag u <c>releases</c> odbija Reserve koji zakasni za oslobađanjem.
/// Testovi koriste slotove daleko u budućnosti, osim testa za tekući slot (cjelina 3, „Kako se provjerava").
/// Prije pokretanja: <c>.\skripte\deploy.ps1 -SlotSeconds 5 -TestMode</c>.
/// </summary>
[Trait("Zadatak", "3.7")]
public sealed class SlotReservationTests
{
    private const string SectorId = "4-2";

    private const string DroneId = "z0-d1";

    private const int ConcurrentReserves = 50;

    private const int ConcurrentPairs = 20;

    private static readonly ISlotClock Clock = Cluster.SlotClock();

    private readonly Proxies _proxies = new(Cluster.CallTimeout);

    [Fact]
    public async Task OfFiftyConcurrentReservesOfSameSlotExactlyOneSucceeds()
    {
        var slot = FutureSlot();
        var requests = Enumerable.Range(0, ConcurrentReserves).Select(_ => Request(slot)).ToArray();

        // Svi pozivi kreću odjednom. Reserve je idempotentan (db.md 1), pa se poziv koji ne uspije
        // zbog isteka roka smije ponoviti.
        var results = await Task.WhenAll(requests.Select(request => Task.Run(() => ReserveAsync(request))));

        Assert.Single(results, r => r.Outcome == ReserveOutcome.Reserved);
        Assert.Equal(ConcurrentReserves - 1, results.Count(r => r.Outcome == ReserveOutcome.Taken));

        // U snimku je rezervacija upravo one narudžbe koja je dobila Reserved.
        var winner = requests[Array.FindIndex(results, r => r.Outcome == ReserveOutcome.Reserved)];
        Assert.Equal(CellOf(winner), CellAt(await SnapshotAsync(), slot));
    }

    [Fact]
    public async Task RepeatedReserveOfSameAttemptIsReservedWithoutChange()
    {
        var request = Request(FutureSlot());

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(ReserveOutcome.Reserved, (await ReserveAsync(request)).Outcome);
            Assert.Equal(CellOf(request), CellAt(await SnapshotAsync(), request.Slot));
        }
    }

    [Fact]
    public async Task ReserveAfterReleaseIsAlreadyReleased()
    {
        var request = Request(FutureSlot());
        Assert.Equal(ReserveOutcome.Reserved, (await ReserveAsync(request)).Outcome);

        Assert.Equal(SlotReleaseOutcome.Ok, (await ReleaseAsync(request)).Outcome);
        var released = await SnapshotAsync();
        Assert.Null(CellAt(released, request.Slot));
        var mark = MarkOf(released, request);
        Assert.NotNull(mark);
        Assert.Equal(request.Slot, mark.Slot);

        // Ponovljen Release ne mijenja trag.
        Assert.Equal(SlotReleaseOutcome.Ok, (await ReleaseAsync(request)).Outcome);
        Assert.Equal(mark, MarkOf(await SnapshotAsync(), request));

        Assert.Equal(ReserveOutcome.AlreadyReleased, (await ReserveAsync(request)).Outcome);
        Assert.Null(CellAt(await SnapshotAsync(), request.Slot));

        // Par je zaista slobodan: dobija ga druga narudžba.
        Assert.Equal(ReserveOutcome.Reserved, (await ReserveAsync(Request(request.Slot))).Outcome);
    }

    [Fact]
    public async Task ReserveIsAlreadyReleasedWhenReleaseCameFirst()
    {
        var request = Request(FutureSlot());

        Assert.Equal(SlotReleaseOutcome.Ok, (await ReleaseAsync(request)).Outcome);
        Assert.NotNull(MarkOf(await SnapshotAsync(), request));

        Assert.Equal(ReserveOutcome.AlreadyReleased, (await ReserveAsync(request)).Outcome);
        Assert.Null(CellAt(await SnapshotAsync(), request.Slot));
    }

    [Fact]
    public async Task ReleaseOfAnotherAttemptKeepsReservation()
    {
        var request = Request(FutureSlot());
        var otherAttempt = request with { Attempt = request.Attempt + 1 };
        Assert.Equal(ReserveOutcome.Reserved, (await ReserveAsync(request)).Outcome);

        Assert.Equal(SlotReleaseOutcome.Ok, (await ReleaseAsync(otherAttempt)).Outcome);

        // Rezervacija je ista, a trag je ostao samo za drugi pokušaj.
        var snapshot = await SnapshotAsync();
        Assert.Equal(CellOf(request), CellAt(snapshot, request.Slot));
        Assert.NotNull(MarkOf(snapshot, otherAttempt));
        Assert.Null(MarkOf(snapshot, request));
        Assert.Equal(ReserveOutcome.Reserved, (await ReserveAsync(request)).Outcome);
    }

    [Fact]
    public async Task ReserveOfCurrentSlotIsSlotStarted()
    {
        // Ako slot u međuvremenu prođe, traženi slot je prošli, a ishod isti.
        var request = Request(Clock.CurrentSlot);

        Assert.Equal(ReserveOutcome.SlotStarted, (await ReserveAsync(request)).Outcome);
        Assert.DoesNotContain((await SnapshotAsync()).Slots, c => c.OrderId == request.OrderId);
    }

    [Fact]
    public async Task ConcurrentReserveAndReleaseNeverBlockAndLeaveNoReservation()
    {
        var firstSlot = FutureSlot();
        var requests = Enumerable.Range(0, ConcurrentPairs).Select(i => Request(firstSlot + i)).ToArray();

        // Razrješava adresu primarne replike prije trke.
        await SnapshotAsync();

        // Pozivi idu direktno, bez ponavljanja: TimeoutException zbog međusobnog blokiranja mora
        // oboriti test. U svakom drugom paru Release kreće prvi, da se probaju oba redoslijeda.
        var pairs = await Task.WhenAll(requests.Select(async (request, i) =>
        {
            Task<ReserveResult> reserve;
            Task<SlotReleaseResult> release;
            if (i % 2 == 0)
            {
                reserve = Task.Run(() => ReserveOnceAsync(request));
                release = Task.Run(() => ReleaseOnceAsync(request));
            }
            else
            {
                release = Task.Run(() => ReleaseOnceAsync(request));
                reserve = Task.Run(() => ReserveOnceAsync(request));
            }

            return (Reserve: await reserve, Release: await release);
        }));

        Assert.All(pairs, pair =>
        {
            Assert.True(pair.Reserve.Outcome is ReserveOutcome.Reserved or ReserveOutcome.AlreadyReleased,
                $"Neočekivan ishod Reserve: {pair.Reserve.Outcome}.");
            Assert.Equal(SlotReleaseOutcome.Ok, pair.Release.Outcome);
        });

        var snapshot = await SnapshotAsync();
        Assert.All(requests, request =>
        {
            Assert.Null(CellAt(snapshot, request.Slot));
            Assert.NotNull(MarkOf(snapshot, request));
        });
    }

    /// <summary>
    /// Slot daleko u budućnosti (cjelina 3, „Kako se provjerava"), sa slučajnim pomakom, da se
    /// ponovljena pokretanja ne sretnu u istom paru.
    /// </summary>
    private static long FutureSlot() => Clock.CurrentSlot + 1000 + Random.Shared.Next(1_000_000_000);

    /// <summary>Prvi pokušaj nove narudžbe, koju nijedan drugi test ne koristi.</summary>
    private static ReserveRequest Request(long slot) => new()
    {
        OrderId = Keys.OrderId(Cluster.NewTestUserId(), Guid.NewGuid().ToString("N")),
        DroneId = DroneId,
        Attempt = 1,
        SectorId = SectorId,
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

    private static SlotCell? CellAt(AirspaceServiceSnapshot snapshot, long slot) =>
        snapshot.Slots.SingleOrDefault(c => c.SectorId == SectorId && c.Slot == slot);

    private static ReleaseMark? MarkOf(AirspaceServiceSnapshot snapshot, ReserveRequest request) =>
        snapshot.Releases.SingleOrDefault(r =>
            r.Key == Keys.ReleaseKey(request.OrderId, request.Attempt, request.SectorId))?.Mark;

    private Task<ReserveResult> ReserveAsync(ReserveRequest request) =>
        Cluster.RetryAsync(() => ReserveOnceAsync(request));

    private Task<SlotReleaseResult> ReleaseAsync(ReserveRequest request) =>
        Cluster.RetryAsync(() => ReleaseOnceAsync(request));

    private Task<ReserveResult> ReserveOnceAsync(ReserveRequest request) =>
        Airspace().ReserveAsync(request, CancellationToken.None);

    private Task<SlotReleaseResult> ReleaseOnceAsync(ReserveRequest request) =>
        Airspace().ReleaseAsync(request.OrderId, request.Attempt, request.SectorId, request.Slot, CancellationToken.None);

    private Task<AirspaceServiceSnapshot> SnapshotAsync() =>
        Cluster.RetryAsync(() => Airspace().GetSnapshotAsync(CancellationToken.None));

    private IAirspaceService Airspace() =>
        _proxies.Airspace<IAirspaceService>(PartitionKeyHelper.ForSector(SectorId));
}
