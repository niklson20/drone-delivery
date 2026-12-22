using Contracts;
using Domain;
using Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Tests.Integration;

/// <summary>
/// Zatvaranje oko početka slota F, pod pravim zaključavanjem (zadatak 6.5, tech.md 7): ili zatvaranje
/// obuhvata F i ConfirmEntry za F vraća Closed, ili počinje od F + 1 i F ostaje otvoren.
/// Na jednoj granici slota provjerava se više sektora iz <see cref="Cluster.ClosureSectors"/>, svaki sa
/// svojom rezervacijom i svojim slučajnim trenutkom zatvaranja.
/// Prije pokretanja: <c>.\skripte\deploy.ps1 -SlotSeconds 5 -TestMode</c>.
/// </summary>
[Trait("Zadatak", "6.5")]
public sealed class SlotBoundaryTests
{
    private const string DroneId = "z0-d1";

    private const int MinimumAttempts = 50;

    /// <summary>Koliko puta se mora desiti svaki od dva slučaja.</summary>
    private const int MinimumPerCase = 10;

    private const int SectorsPerBoundary = 10;

    /// <summary>Najviše slotova za sve pokušaje; 50 pokušaja traži oko 5.</summary>
    private const int MaxSlots = 20;

    /// <summary>CloseSector se šalje najviše ovoliko prije ili poslije početka slota F.</summary>
    private const double MaxOffsetMs = 50;

    /// <summary>Koliko tekućeg slota mora preostati za rezervacije prije granice.</summary>
    private static readonly TimeSpan MinimumSlotRemainder = TimeSpan.FromSeconds(2.5);

    /// <summary>Koliko prije prvog slanja nit prestaje da spava i počinje da prati sat.</summary>
    private static readonly TimeSpan SpinLead = TimeSpan.FromMilliseconds(50);

    private static readonly ISlotClock Clock = Cluster.SlotClock();

    private readonly Proxies _proxies = new(Cluster.CallTimeout);

    private readonly ITestOutputHelper _output;

    public SlotBoundaryTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task ClosureAroundSlotStartEitherCoversSlotAndEntryIsClosedOrStartsOneSlotLater()
    {
        var attempts = new List<Attempt>();

        for (var slots = 0; !Enough(attempts); slots++)
        {
            Assert.True(slots < MaxSlots, $"Za {MaxSlots} slotova nema dovoljno pokušaja: {Summary(attempts)}.");

            var target = await EarlyInSlotAsync() + 1;
            var sectors = await FreeSectorsAsync(target);
            var boundary = await Task.WhenAll(sectors.Select(sector => ReserveAsync(sector, target)));

            await RunBoundaryAsync(boundary, target);
            foreach (var attempt in boundary)
                await AssertConsistentAsync(attempt);

            attempts.AddRange(boundary);
        }

        _output.WriteLine(Summary(attempts));
    }

    private static bool Enough(IReadOnlyCollection<Attempt> attempts) =>
        attempts.Count >= MinimumAttempts
        && attempts.Count(a => a.CoversTarget) >= MinimumPerCase
        && attempts.Count(a => !a.CoversTarget) >= MinimumPerCase;

    private static string Summary(IReadOnlyCollection<Attempt> attempts) =>
        $"pokušaja: {attempts.Count}, zatvaranje od F: {attempts.Count(a => a.CoversTarget)}, "
        + $"od F + 1: {attempts.Count(a => !a.CoversTarget)}";

    private async Task<Attempt> ReserveAsync(string sector, long slot)
    {
        var request = new ReserveRequest
        {
            OrderId = Keys.OrderId(Cluster.NewTestUserId(), Guid.NewGuid().ToString("N")),
            DroneId = DroneId,
            Attempt = 1,
            SectorId = sector,
            Slot = slot,
        };
        var result = await Cluster.RetryAsync(() => Airspace(sector).ReserveAsync(request, CancellationToken.None));
        Assert.Equal(ReserveOutcome.Reserved, result.Outcome);

        var offsetMs = (Random.Shared.NextDouble() * 2 - 1) * MaxOffsetMs;
        return new Attempt(request, Keys.ClosureId(Guid.NewGuid()), Clock.SlotStart(slot).AddMilliseconds(offsetMs));
    }

    /// <summary>
    /// Šalje CloseSector svakog sektora u njegovom trenutku, a ConfirmEntry za sve čim F počne.
    /// Sve pozive pokreće jedna nit koja prati sat, jer je Task.Delay netačan za desetak milisekundi.
    /// </summary>
    private async Task RunBoundaryAsync(IReadOnlyCollection<Attempt> attempts, long slot)
    {
        var start = Clock.SlotStart(slot);
        var calls = attempts
            .Select(a => (At: a.CloseAt, Send: (Action)(() => a.Close = CloseAsync(a))))
            .Concat(attempts.Select(a => (At: start, Send: (Action)(() => a.Confirm = ConfirmAsync(a)))))
            .OrderBy(c => c.At)
            .ToArray();

        var wait = calls[0].At - SpinLead - Clock.UtcNow;
        Assert.True(wait > TimeSpan.Zero, "Rezervacije nisu završene prije granice slota.");
        await Task.Delay(wait);

        await Task.Factory.StartNew(() =>
        {
            foreach (var (at, send) in calls)
            {
                while (Clock.UtcNow < at)
                    Thread.SpinWait(50);
                send();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        await Task.WhenAll(attempts.SelectMany(a => new Task[] { a.Close!, a.Confirm! }));
    }

    private async Task AssertConsistentAsync(Attempt attempt)
    {
        var request = attempt.Request;
        var close = await attempt.Close!;
        var confirm = await attempt.Confirm!;
        var describe = $"sektor {request.SectorId}, F = {request.Slot}, "
                       + $"CloseSector poslat {(attempt.CloseAt - Clock.SlotStart(request.Slot)).TotalMilliseconds:0.0} ms od početka F, "
                       + $"{close}, {confirm}";

        var snapshot = await SnapshotAsync(request.SectorId);
        var cell = snapshot.Slots.Single(c => c.SectorId == request.SectorId && c.Slot == request.Slot);
        var closure = snapshot.Closures.Single(c => c.ClosureId == attempt.ClosureId);

        Assert.True(close.Outcome == CloseSectorOutcome.Closed, describe);
        Assert.True((closure.FromSlot, closure.ToSlot) == (close.FromSlot, close.ToSlot), describe);

        // CreatedAt je čitanje sata poslije zaključavanja: zatvaranje počinje od prvog slota poslije njega.
        Assert.True(closure.FromSlot == Clock.SlotOf(closure.CreatedAt) + 1, describe);

        if (cell.ClosureId is not null)
        {
            Assert.True(cell.ClosureId == attempt.ClosureId, describe);
            Assert.True(close.FromSlot == request.Slot && close.AffectedOrders == 1, describe);
            Assert.True(confirm.Outcome == ConfirmEntryOutcome.Closed && confirm.ClosureId == attempt.ClosureId, describe);
        }
        else
        {
            Assert.True(close.FromSlot == request.Slot + 1 && close.AffectedOrders == 0, describe);
            Assert.True(confirm.Outcome == ConfirmEntryOutcome.Open, describe);
        }
    }

    /// <summary>
    /// Sektori bez reda za zadati i sljedeći slot. Zatvaranje sa prethodne granice može obuhvatiti
    /// zadati slot, pa se sektori smjenjuju.
    /// </summary>
    private async Task<string[]> FreeSectorsAsync(long slot)
    {
        var snapshots = await Task.WhenAll(Cluster.ClosureSectors.Select(async sector =>
            (Sector: sector, Snapshot: await SnapshotAsync(sector))));

        return snapshots
            .Where(s => !s.Snapshot.Slots.Any(c => c.SectorId == s.Sector && c.Slot >= slot))
            .Select(s => s.Sector)
            .Take(SectorsPerBoundary)
            .ToArray();
    }

    /// <summary>Tekući slot u kojem je preostalo dovoljno vremena za rezervacije; po potrebi čeka sljedeći.</summary>
    private static async Task<long> EarlyInSlotAsync()
    {
        while (true)
        {
            var current = Clock.CurrentSlot;
            var remaining = Clock.SlotStart(current + 1) - Clock.UtcNow;
            if (remaining >= MinimumSlotRemainder)
                return current;

            if (remaining > TimeSpan.Zero)
                await Task.Delay(remaining);
        }
    }

    /// <summary>Bez ponavljanja: ponovljen poziv poslije isteka roka vratio bi Existing umjesto Closed.</summary>
    private Task<CloseSectorResult> CloseAsync(Attempt attempt) =>
        Airspace(attempt.Request.SectorId).CloseSectorAsync(
            new CloseSectorRequest { ClosureId = attempt.ClosureId, SectorId = attempt.Request.SectorId, Slots = 1 },
            CancellationToken.None);

    private Task<ConfirmEntryResult> ConfirmAsync(Attempt attempt) =>
        Airspace(attempt.Request.SectorId).ConfirmEntryAsync(
            attempt.Request.OrderId, attempt.Request.SectorId, attempt.Request.Slot, CancellationToken.None);

    private Task<AirspaceServiceSnapshot> SnapshotAsync(string sectorId) =>
        Cluster.RetryAsync(() => Airspace(sectorId).GetSnapshotAsync(CancellationToken.None));

    private IAirspaceService Airspace(string sectorId) =>
        _proxies.Airspace<IAirspaceService>(PartitionKeyHelper.ForSector(sectorId));

    /// <summary>Jedan sektor na jednoj granici slota: rezervacija za F i zatvaranje poslato oko početka F.</summary>
    private sealed record Attempt(ReserveRequest Request, string ClosureId, DateTime CloseAt)
    {
        public Task<CloseSectorResult>? Close { get; set; }

        public Task<ConfirmEntryResult>? Confirm { get; set; }

        /// <summary>Zatvaranje je zaključalo red prije početka F, pa obuhvata F.</summary>
        public bool CoversTarget => Close!.Result.FromSlot == Request.Slot;
    }
}
