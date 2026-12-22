using Contracts;
using Domain;
using Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Tests.Integration;

/// <summary>
/// Trka rezervacije i zatvaranja nad parom koji još nema red (zadatak 3.9, db.md 6). Provjerava
/// pretpostavku da <c>LockMode.Update</c> zaključava i ključ koji još ne postoji: tada je ili
/// zatvaranje prvo i Reserve vraća Closed, ili je rezervacija prva i zatvaranje upisuje obavještenje.
/// Svaki par je (sektor iz <see cref="Cluster.ClosureSectors"/>, tekući slot + 1), pa se sektor u
/// jednom slotu koristi samo jednom. Prije pokretanja: <c>.\skripte\deploy.ps1 -SlotSeconds 5 -TestMode</c>.
/// </summary>
[Trait("Zadatak", "3.9")]
public sealed class ReservationClosureRaceTests : IAsyncLifetime
{
    private const string DroneId = "z0-d1";

    /// <summary>Broj trka u kojima su oba poziva vratila ishod.</summary>
    private const int Races = 200;

    /// <summary>Najviše slotova za sve trke; 200 trka sa 20 sektora traži oko 10 slotova.</summary>
    private const int MaxSlots = 40;

    /// <summary>
    /// Koliko tekućeg slota mora preostati za jednu trku. Veće je od roka zaključavanja u servisu,
    /// pa se ni Reserve koji čeka zatvaranje ne završava u sljedećem slotu.
    /// </summary>
    private static readonly TimeSpan MinimumSlotRemainder = TimeSpan.FromSeconds(2.5);

    private static readonly ISlotClock Clock = Cluster.SlotClock();

    private readonly Proxies _proxies = new(Cluster.CallTimeout);

    private readonly ITestOutputHelper _output;

    public ReservationClosureRaceTests(ITestOutputHelper output) => _output = output;

    // Provjere čitaju redove iz stormOutbox, pa slanje miruje dok test traje (zadatak 6.1).
    public Task InitializeAsync() => Cluster.SetStormOutboxPausedAsync(_proxies, paused: true);

    public Task DisposeAsync() => Cluster.SetStormOutboxPausedAsync(_proxies, paused: false);

    [Fact]
    public async Task ConcurrentReserveAndCloseOfNewPairNeverBothSucceedWithoutNotice()
    {
        var partitionKeys = await PartitionKeysOfClosureSectorsAsync();
        var races = new List<Race>();

        for (var slots = 0; races.Count(r => r.Complete) < Races; slots++)
        {
            Assert.True(slots < MaxSlots,
                $"Za {MaxSlots} slotova urađeno je samo {races.Count(r => r.Complete)} od {Races} trka.");

            var current = await EarlyInSlotAsync();
            var target = current + 1;
            var cells = await CellsAsync(partitionKeys);
            var free = Cluster.ClosureSectors
                .Where(s => !cells.Any(c => c.SectorId == s && c.Slot == target))
                .ToArray();

            foreach (var sector in free)
            {
                if (races.Count(r => r.Complete) == Races || Clock.CurrentSlot != current
                    || Clock.SlotStart(current + 1) - Clock.UtcNow < MinimumSlotRemainder)
                    break;

                races.Add(await RaceAsync(sector, target));
            }

            if (free.Length == 0)
                await WaitForSlotAsync(current + 1);
        }

        // Poziv sa izuzetkom ima nepoznat ishod (tech.md 4). Takva trka se ne broji, a stanje se ipak provjerava.
        foreach (var race in races.Where(r => !r.Complete))
            _output.WriteLine($"Trka bez ishoda, sektor {race.Request.SectorId}, slot {race.Request.Slot}: {race.Error}");
        _output.WriteLine($"Trka: {races.Count}, bez ishoda: {races.Count(r => !r.Complete)}, "
                          + $"Reserve prvi: {races.Count(r => r.Reserve?.Outcome == ReserveOutcome.Reserved)}, "
                          + $"zatvaranje prvo: {races.Count(r => r.Reserve?.Outcome == ReserveOutcome.Closed)}");

        var snapshots = await SnapshotsAsync(partitionKeys);
        var state = new State(
            snapshots.SelectMany(s => s.Slots).ToArray(),
            snapshots.SelectMany(s => s.Closures).ToArray(),
            snapshots.SelectMany(s => s.StormOutbox).ToArray());

        Assert.All(races, race => AssertConsistent(race, state));
    }

    /// <summary>Reserve i CloseSector za isti par, pokrenuti u isto vrijeme, svaki jednom.</summary>
    private async Task<Race> RaceAsync(string sector, long slot)
    {
        var request = new ReserveRequest
        {
            OrderId = Keys.OrderId(Cluster.NewTestUserId(), Guid.NewGuid().ToString("N")),
            DroneId = DroneId,
            Attempt = 1,
            SectorId = sector,
            Slot = slot,
        };
        var close = new CloseSectorRequest { ClosureId = Keys.ClosureId(Guid.NewGuid()), SectorId = sector, Slots = 1 };
        var airspace = Airspace(sector);

        // Bez ponavljanja: ponovljen CloseSector bi vratio Existing, a ponovljen Reserve SlotStarted
        // ako slot u međuvremenu počne. Ishod poziva sa izuzetkom se čita iz stanja na kraju.
        using var start = new ManualResetEventSlim();
        var reserveTask = Task.Run(() => OnceAsync(start, () => airspace.ReserveAsync(request, CancellationToken.None)));
        var closeTask = Task.Run(() => OnceAsync(start, () => airspace.CloseSectorAsync(close, CancellationToken.None)));
        start.Set();

        var (reserve, reserveError) = await reserveTask;
        var (closed, closeError) = await closeTask;
        var error = string.Join("; ", new[] { reserveError, closeError }.Where(e => e is not null));

        return new Race(request, close.ClosureId, reserve, closed, error);
    }

    private static async Task<(T? Result, string? Error)> OnceAsync<T>(ManualResetEventSlim start, Func<Task<T>> call)
        where T : class
    {
        start.Wait();
        try
        {
            return (await call(), null);
        }
        catch (Exception ex)
        {
            return (null, $"{typeof(T).Name}: {ex.GetType().Name}: {ex.GetBaseException().Message}");
        }
    }

    private static void AssertConsistent(Race race, State state)
    {
        var request = race.Request;
        var describe = $"sektor {request.SectorId}, slot {request.Slot}, narudžba {request.OrderId}, "
                       + $"Reserve {race.Reserve?.Outcome.ToString() ?? "bez ishoda"}, "
                       + $"CloseSector {race.Close?.Outcome.ToString() ?? "bez ishoda"}";

        var cell = state.Cells.SingleOrDefault(c => c.SectorId == request.SectorId && c.Slot == request.Slot);
        var closure = state.Closures.SingleOrDefault(c => c.ClosureId == race.ClosureId);
        var notices = state.Notices.Where(n => n.ClosureId == race.ClosureId).ToArray();
        var reserved = cell?.OrderId == request.OrderId;

        // Zatvaranje, ako je upisano, obuhvata tačno taj par i označava njegov red.
        if (closure is not null)
        {
            Assert.True((closure.SectorId, closure.FromSlot, closure.ToSlot) == (request.SectorId, request.Slot, request.Slot), describe);
            Assert.True(cell?.ClosureId == race.ClosureId, describe);
        }
        else
        {
            Assert.True(race.Close is null && cell?.ClosureId is null, describe);
        }

        // Nijednom nisu oba uspjela bez obavještenja: zatvoren red sa rezervacijom ima obavještenje za nju.
        if (closure is not null && reserved)
        {
            Assert.True(closure.AffectedOrders == 1 && notices.Length == 1 && notices[0] == new StormNotice
            {
                ClosureId = race.ClosureId,
                OrderId = request.OrderId,
                Attempt = request.Attempt,
                SectorId = request.SectorId,
                Slot = request.Slot,
            }, describe);
        }
        else
        {
            Assert.True(notices.Length == 0 && (closure?.AffectedOrders ?? 0) == 0, describe);
        }

        if (race.Close is not null)
        {
            Assert.Equal(
                new CloseSectorResult
                {
                    Outcome = CloseSectorOutcome.Closed,
                    FromSlot = closure!.FromSlot,
                    ToSlot = closure.ToSlot,
                    AffectedOrders = closure.AffectedOrders,
                },
                race.Close);
        }

        switch (race.Reserve?.Outcome)
        {
            case ReserveOutcome.Closed:
                // Zatvaranje je prvo: rezervacija je odbijena.
                Assert.True(race.Reserve.ClosureId == race.ClosureId && !reserved, describe);
                break;

            case ReserveOutcome.Reserved:
                Assert.True(reserved, describe);
                break;

            case null:
                break;

            default:
                Assert.Fail($"Neočekivan ishod rezervacije: {describe}.");
                break;
        }

        // Kada su oba poziva vratila ishod: ili je Reserve vratio Closed, ili postoji obavještenje.
        if (race.Complete)
            Assert.True(race.Reserve!.Outcome == ReserveOutcome.Closed || notices.Length == 1, describe);
    }

    /// <summary>Po jedan ključ za svaku particiju AirspaceService-a koja drži neki sektor za zatvaranje.</summary>
    private static async Task<long[]> PartitionKeysOfClosureSectorsAsync()
    {
        using var fabric = Cluster.Connect();
        var partitions = await Cluster.GetInt64PartitionsAsync(fabric, Proxies.AirspaceServiceUri);
        var keys = Cluster.ClosureSectors.Select(PartitionKeyHelper.ForSector).ToArray();

        return partitions
            .Where(p => keys.Any(k => p.LowKey <= k && k <= p.HighKey))
            .Select(p => p.LowKey)
            .ToArray();
    }

    private async Task<AirspaceServiceSnapshot[]> SnapshotsAsync(long[] partitionKeys) =>
        await Task.WhenAll(partitionKeys.Select(key => Cluster.RetryAsync(() =>
            _proxies.Airspace<IAirspaceService>(key).GetSnapshotAsync(CancellationToken.None))));

    private async Task<SlotCell[]> CellsAsync(long[] partitionKeys) =>
        (await SnapshotsAsync(partitionKeys)).SelectMany(s => s.Slots).ToArray();

    /// <summary>Tekući slot u kojem je preostalo dovoljno vremena za bar jednu trku; po potrebi čeka sljedeći.</summary>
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

    private IAirspaceService Airspace(string sectorId) =>
        _proxies.Airspace<IAirspaceService>(PartitionKeyHelper.ForSector(sectorId));

    private sealed record Race(ReserveRequest Request, string ClosureId, ReserveResult? Reserve, CloseSectorResult? Close, string Error)
    {
        public bool Complete => Reserve is not null && Close is not null;
    }

    private sealed record State(SlotCell[] Cells, Closure[] Closures, StormNotice[] Notices);
}
