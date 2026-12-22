using Contracts;
using Domain;
using Infrastructure;
using Xunit;

namespace Tests.Integration;

/// <summary>
/// Polijetanje, let, isporuka i povratak u DroneService-u (zadatak 4.4, db.md 5, tech.md 6.2 i 6.3), i
/// prekid leta (zadatak 6.3, tech.md 7).
/// Let se pokreće direktnim pozivima, bez sage: Assign, Reserve svih parova, pa TakeOff u prozoru.
/// Testovi koriste zonu 3 i sektore (8, 7) i (8, 8), koje drugi testovi ne koriste. Svaki test na
/// početku provjeri da zona ima 3 slobodna drona, a na kraju čeka da se dron vrati, odnosno oslobodi
/// svoje dodjele.
/// Prije pokretanja: <c>.\skripte\deploy.ps1 -SlotSeconds 5 -TestMode</c>.
/// </summary>
[Trait("Zadatak", "4.4")]
public sealed class DroneFlightTests
{
    private const int Zone = 3;

    /// <summary>Najkraće vrijeme do početka s0, da se svi parovi rezervišu prije njega.</summary>
    private static readonly TimeSpan ReserveLead = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>Koliko puta se let ponavlja kada FinishReturn stigne prije provjere (posljednji test).</summary>
    private const int ReturningAttempts = 3;

    /// <summary>Broj istovremenih poziva Abort za isti let.</summary>
    private const int ParallelAborts = 10;

    // Iz baze (7, 7): (8, 8) ima d = 2, a (8, 7) d = 1.
    private static readonly string[] TwoSectorRoute = RoutePlanner.Plan(new Sector(8, 8)).Plan!.SectorIds();
    private static readonly string[] OneSectorRoute = RoutePlanner.Plan(new Sector(8, 7)).Plan!.SectorIds();

    private readonly Proxies _proxies = new(Cluster.CallTimeout);
    private readonly ISlotClock _clock = Cluster.SlotClock();

    [Fact]
    public async Task TakeOffAfterWindowIsTooLateAndDroneStaysAssigned()
    {
        await AssertZoneHasThreeFreeDronesAsync();
        var orderId = NewOrderId();

        try
        {
            var assigned = await AssignAsync(orderId);
            Assert.Equal(AssignOutcome.Assigned, assigned.Outcome);

            // Prozor slota s0 je prošao: s0 je prethodni slot.
            var departureSlot = _clock.CurrentSlot - 1;
            Assert.Equal(TakeOffOutcome.TooLate, (await TakeOffAsync(orderId, OneSectorRoute, departureSlot)).Outcome);

            // TooLate ništa ne mijenja: dron ostaje Assigned, a let ne postoji (tech.md 6.2).
            var snapshot = await SnapshotAsync();
            var drone = Assert.Single(snapshot.Drones, d => d.DroneId == assigned.DroneId);
            Assert.Equal(DroneStatus.Assigned, drone.Status);
            Assert.Equal(orderId, drone.OrderId);
            Assert.Equal(AssignmentState.Active, Assert.Single(snapshot.Assignments, a => a.OrderId == orderId).State);
            Assert.DoesNotContain(snapshot.Flights, f => f.OrderId == orderId);
        }
        finally
        {
            await ReleaseAllAsync([orderId]);
        }

        await AssertZoneHasThreeFreeDronesAsync();
    }

    [Fact]
    public async Task DirectFlightVisitsRouteDeliversAndDroneIsFreeAtS0Plus2D()
    {
        await AssertZoneHasThreeFreeDronesAsync();
        var orderId = NewOrderId();
        var route = TwoSectorRoute;
        var distance = route.Length;

        var (droneId, departureSlot) = await TakeOffInWindowAsync(orderId, route);

        // Ponovljen TakeOff vraća Ok i ne pravi drugi let.
        Assert.Equal(TakeOffOutcome.Ok, (await TakeOffAsync(orderId, route, departureSlot)).Outcome);
        var afterTakeOff = await SnapshotAsync();
        var flight = Assert.Single(afterTakeOff.Flights, f => f.OrderId == orderId);
        Assert.Equal(droneId, flight.DroneId);
        Assert.Equal(FlightState.InFlight, flight.State);
        var inFlight = Assert.Single(afterTakeOff.Drones, d => d.DroneId == droneId);
        Assert.Equal(DroneStatus.InFlight, inFlight.Status);
        Assert.Equal(orderId, inFlight.OrderId);

        // Pivot je pređen: Release vraća NotAllowed dok je dron InFlight (db.md 5).
        Assert.Equal(DroneReleaseOutcome.NotAllowed, (await ReleaseAsync(orderId)).Outcome);

        await Cluster.WaitUntilAsync(
            async () => (await SnapshotAsync()).Flights.Single(f => f.OrderId == orderId).State == FlightState.Delivered,
            $"let {orderId} je isporučen");

        var delivered = await SnapshotAsync();
        flight = Assert.Single(delivered.Flights, f => f.OrderId == orderId);

        // Visited je jednak ruti, svaki sektor sa slotom s0 + k − 1.
        Assert.Equal(
            route.Select((sectorId, i) => new SectorPass { SectorId = sectorId, Slot = departureSlot + i }),
            flight.Visited);

        var freeAtSlot = departureSlot + 2L * distance;
        // Isporuka je u slotu s0 + d, a FreeAtSlot = s0 + 2d je bar d slotova kasnije.
        var drone = Assert.Single(delivered.Drones, d => d.DroneId == droneId);
        Assert.Equal(DroneStatus.Returning, drone.Status);
        Assert.Equal(freeAtSlot, drone.FreeAtSlot);
        Assert.Null(drone.OrderId);

        Assert.Equal(AssignmentState.Flown, Assert.Single(delivered.Assignments, a => a.OrderId == orderId).State);

        // Release i kada je dodjela Flown vraća NotAllowed (db.md 5, tech.md 6.2).
        Assert.Equal(DroneReleaseOutcome.NotAllowed, (await ReleaseAsync(orderId)).Outcome);

        // Događaj Delivered je upisan u istoj transakciji kao isporuka, a briše se kada ga orkestrator
        // potvrdi; za let bez sage orkestrator vraća Ignored (db.md 9, odluka uz 4.4).
        await Cluster.WaitUntilAsync(
            async () => !(await SnapshotAsync()).DroneOutbox.Any(e => e.OrderId == orderId),
            $"događaj Delivered za {orderId} je obrisan iz droneOutbox");

        // Dron je Returning do početka slota FreeAtSlot, a Free od tog slota.
        var freeSlot = await WaitUntilFreeAsync(droneId, freeAtSlot);
        Assert.Equal(freeAtSlot, freeSlot);

        await AssertZoneHasThreeFreeDronesAsync();
    }

    [Fact]
    public async Task ReturningDroneWithFreeAtSlotReachedIsAssignedBeforeFinishReturn()
    {
        await AssertZoneHasThreeFreeDronesAsync();

        // FinishReturn radi svakih 200 ms, pa ponekad oslobodi dron prije nego što ga test pročita.
        // Tada se let ponavlja; dovoljan je jedan let u kojem je dron pročitan kao Returning.
        for (var attempt = 1; attempt <= ReturningAttempts; attempt++)
        {
            if (await AssignReturningDroneAsync())
                return;
        }

        Assert.Fail($"U {ReturningAttempts} leta FinishReturn je uvijek oslobodio dron prije provjere.");
    }

    /// <summary>
    /// Jedan let za (8, 7), pa dodjela na samom početku slota FreeAtSlot. Vraća false ako je dron
    /// tada već bio Free, pa provjera nije ništa pokazala.
    /// </summary>
    private async Task<bool> AssignReturningDroneAsync()
    {
        var orderId = NewOrderId();
        var (droneId, departureSlot) = await TakeOffInWindowAsync(orderId, OneSectorRoute);
        var freeAtSlot = departureSlot + 2L * OneSectorRoute.Length;

        await Cluster.WaitUntilAsync(
            async () => (await SnapshotAsync()).Flights.Single(f => f.OrderId == orderId).State == FlightState.Delivered,
            $"let {orderId} je isporučen");

        // Ostala dva drona zone su zauzeta, pa nova dodjela može dobiti samo dron koji se vraća.
        var others = new[] { NewOrderId(), NewOrderId() };
        var next = NewOrderId();
        try
        {
            foreach (var other in others)
                Assert.Equal(AssignOutcome.Assigned, (await AssignAsync(other)).Outcome);

            Assert.True(_clock.CurrentSlot < freeAtSlot, "Slot FreeAtSlot je počeo prije zauzimanja ostalih dronova.");
            await DelayUntilSlotAsync(freeAtSlot);

            var before = Assert.Single((await SnapshotAsync()).Drones, d => d.DroneId == droneId);
            var assigned = await AssignAsync(next);

            Assert.Equal(AssignOutcome.Assigned, assigned.Outcome);
            Assert.Equal(droneId, assigned.DroneId);
            if (before.Status == DroneStatus.Free)
                return false;

            // Dron je pročitan kao Returning sa FreeAtSlot ≤ tekući slot, a dodjela ga je uzela (db.md 5).
            Assert.Equal(DroneStatus.Returning, before.Status);
            Assert.Equal(freeAtSlot, before.FreeAtSlot);
            Assert.True(before.FreeAtSlot <= _clock.CurrentSlot);
            return true;
        }
        finally
        {
            await ReleaseAllAsync([.. others, next]);
            await AssertZoneHasThreeFreeDronesAsync();
        }
    }

    /// <summary>
    /// Petlja leta sama prekida let kada je sljedeći sektor zatvoren (tech.md 6.3 i 7). Let nema sagu, pa
    /// orkestrator zanemaruje obavještenje o oluji i niko ne poziva Abort.
    /// </summary>
    [Fact]
    [Trait("Zadatak", "6.3")]
    public async Task FlightLoopAbortsBeforeClosedSector()
    {
        await AssertZoneHasThreeFreeDronesAsync();
        var orderId = NewOrderId();
        var route = TwoSectorRoute;
        var (droneId, departureSlot) = await TakeOffInWindowAsync(orderId, route);

        var closureId = Keys.ClosureId(Guid.NewGuid());
        var closure = await Cluster.RetryAsync(() => Airspace(route[1]).CloseSectorAsync(
            new CloseSectorRequest { ClosureId = closureId, SectorId = route[1], Slots = 1 }, CancellationToken.None));
        Assert.Equal((departureSlot + 1, 1), (closure.FromSlot, closure.AffectedOrders));

        await Cluster.WaitUntilAsync(
            async () => (await SnapshotAsync()).Flights.Single(f => f.OrderId == orderId).State == FlightState.Aborted,
            $"let {orderId} je prekinut");

        await AssertAbortedAsync(orderId, route, departureSlot, k: 1, closureId);
        Assert.Equal(DroneReleaseOutcome.NotAllowed, (await ReleaseAsync(orderId)).Outcome);
        await Cluster.WaitUntilAsync(
            async () => !(await SnapshotAsync()).DroneOutbox.Any(e => e.OrderId == orderId),
            $"događaj Aborted za {orderId} je obrisan iz droneOutbox");

        // Povratak traje k slotova, pa je dron slobodan od s0 + 2k.
        await WaitUntilFreeAsync(droneId, departureSlot + 2);
        await DelayUntilSlotAsync(closure.ToSlot + 1);
    }

    /// <summary>
    /// Istovremeni Abort na samom početku slota s0 + 1, kada i petlja upisuje drugi sektor: svi prvo
    /// nadoknade ulazak, pa je k = 2, a sektor je upisan jednom (tech.md 7).
    /// </summary>
    [Fact]
    [Trait("Zadatak", "6.3")]
    public async Task ParallelAbortsAtSlotStartCatchUpAndEnterSectorOnce()
    {
        await AssertZoneHasThreeFreeDronesAsync();
        var orderId = NewOrderId();
        var route = TwoSectorRoute;
        var (droneId, departureSlot) = await TakeOffInWindowAsync(orderId, route);

        var closureId = Keys.ClosureId(Guid.NewGuid());
        await DelayUntilSlotAsync(departureSlot + 1);
        var results = await Task.WhenAll(Enumerable.Range(0, ParallelAborts).Select(_ =>
            Cluster.RetryAsync(() => Drones().AbortAsync(orderId, closureId, CancellationToken.None))));

        var freeAtSlot = departureSlot + 4;
        Assert.All(results, r => Assert.Equal(
            (AbortOutcome.Aborted, (int?)2, (long?)freeAtSlot), (r.Outcome, r.K, r.FreeAtSlot)));
        await AssertAbortedAsync(orderId, route, departureSlot, k: 2, closureId);

        await WaitUntilFreeAsync(droneId, freeAtSlot);
    }

    private async Task AssertAbortedAsync(string orderId, string[] route, long departureSlot, int k, string closureId)
    {
        var snapshot = await SnapshotAsync();
        var flight = Assert.Single(snapshot.Flights, f => f.OrderId == orderId);
        Assert.Equal((FlightState.Aborted, closureId), (flight.State, flight.AbortClosureId));
        Assert.Equal(
            route.Take(k).Select((sectorId, i) => new SectorPass { SectorId = sectorId, Slot = departureSlot + i }),
            flight.Visited);
        Assert.Equal(AssignmentState.Flown, Assert.Single(snapshot.Assignments, a => a.OrderId == orderId).State);

        // Dron se vraća ili je već slobodan; nijedan više ne nosi ovu narudžbu.
        Assert.DoesNotContain(snapshot.Drones, d => d.OrderId == orderId);
    }

    /// <summary>
    /// Assign, Reserve svih parova rute za s0, pa TakeOff na početku slota s0, u prozoru za polijetanje.
    /// Vraća dron i s0.
    /// </summary>
    private async Task<(string DroneId, long DepartureSlot)> TakeOffInWindowAsync(string orderId, string[] route)
    {
        var assigned = await AssignAsync(orderId);
        Assert.Equal(AssignOutcome.Assigned, assigned.Outcome);
        var droneId = assigned.DroneId!;

        var departureSlot = _clock.CurrentSlot + 1;
        if (_clock.SlotStart(departureSlot) - _clock.UtcNow < ReserveLead)
            departureSlot++;

        // Par k je (sektor k, s0 + k − 1), u prvom pokušaju (tech.md 5.2).
        for (var k = 1; k <= route.Length; k++)
        {
            var reserve = await Cluster.RetryAsync(() => Airspace(route[k - 1]).ReserveAsync(new ReserveRequest
            {
                OrderId = orderId,
                DroneId = droneId,
                Attempt = 1,
                SectorId = route[k - 1],
                Slot = FlightMath.SectorSlot(departureSlot, k),
            }, CancellationToken.None));
            Assert.Equal(ReserveOutcome.Reserved, reserve.Outcome);
        }

        await DelayUntilSlotAsync(departureSlot);
        Assert.True(_clock.IsInTakeoffWindow(departureSlot, _clock.UtcNow), "Test je propustio prozor za polijetanje.");
        Assert.Equal(TakeOffOutcome.Ok, (await TakeOffAsync(orderId, route, departureSlot)).Outcome);
        return (droneId, departureSlot);
    }

    /// <summary>
    /// Čita dron dok ne postane Free i vraća slot poslije prvog čitanja u kojem je Free. Oslobađanje
    /// prije FreeAtSlot daje manji slot, a zakašnjelo veći.
    /// </summary>
    private async Task<long> WaitUntilFreeAsync(string droneId, long freeAtSlot)
    {
        var deadline = _clock.SlotStart(freeAtSlot + 1) + Cluster.RecoveryTimeout;
        while (_clock.UtcNow < deadline)
        {
            var drone = Assert.Single((await SnapshotAsync()).Drones, d => d.DroneId == droneId);
            if (drone.Status == DroneStatus.Free)
            {
                Assert.Null(drone.FreeAtSlot);
                Assert.Null(drone.OrderId);
                return _clock.CurrentSlot;
            }

            Assert.Equal(DroneStatus.Returning, drone.Status);
            Assert.True(_clock.CurrentSlot <= freeAtSlot + 1, $"Dron {droneId} je i poslije slota {freeAtSlot} Returning.");
            await Task.Delay(PollInterval);
        }

        throw new TimeoutException($"Dron {droneId} nije postao slobodan.");
    }

    private async Task DelayUntilSlotAsync(long slot)
    {
        var wait = _clock.SlotStart(slot) - _clock.UtcNow;
        if (wait > TimeSpan.Zero)
            await Task.Delay(wait + TimeSpan.FromMilliseconds(1));

        while (_clock.CurrentSlot < slot)
            await Task.Delay(1);
    }

    /// <summary>Seed zone (idempotentan, db.md 12), pa provjera da su sva 3 drona slobodna.</summary>
    private async Task AssertZoneHasThreeFreeDronesAsync()
    {
        var seed = await Cluster.RetryAsync(() => Drones().SeedAsync(CancellationToken.None));
        Assert.Equal(SeedOutcome.Ok, seed.Outcome);

        var snapshot = await SnapshotAsync();
        Assert.Equal(Zones.DroneIdsOf(Zone),
            snapshot.Drones.Where(d => d.Status == DroneStatus.Free).Select(d => d.DroneId).Order(StringComparer.Ordinal));
    }

    /// <summary>Oslobađa dodjele testa koje nisu poletjele; za narudžbu bez dodjele Release samo ostavlja trag.</summary>
    private async Task ReleaseAllAsync(IEnumerable<string> orderIds)
    {
        foreach (var orderId in orderIds)
            Assert.Equal(DroneReleaseOutcome.Ok, (await ReleaseAsync(orderId)).Outcome);
    }

    private Task<AssignResult> AssignAsync(string orderId) =>
        Cluster.RetryAsync(() => Drones().AssignAsync(orderId, CancellationToken.None));

    private Task<DroneReleaseResult> ReleaseAsync(string orderId) =>
        Cluster.RetryAsync(() => Drones().ReleaseAsync(orderId, CancellationToken.None));

    private Task<TakeOffResult> TakeOffAsync(string orderId, string[] route, long departureSlot) =>
        Cluster.RetryAsync(() => Drones().TakeOffAsync(
            new TakeOffRequest { OrderId = orderId, Route = route, DepartureSlot = departureSlot },
            CancellationToken.None));

    private Task<DroneServiceSnapshot> SnapshotAsync() =>
        Cluster.RetryAsync(() => Drones().GetSnapshotAsync(CancellationToken.None));

    /// <summary>orderId koji nijedan drugi test ne koristi, iz novog GUID-a (cjelina 3, „Kako se provjerava").</summary>
    private static string NewOrderId() => Keys.OrderId(Cluster.NewTestUserId(), Guid.NewGuid().ToString("N"));

    private IDroneService Drones() => _proxies.DroneZone<IDroneService>(Keys.ZoneId(Zone));

    private IAirspaceService Airspace(string sectorId) =>
        _proxies.Airspace<IAirspaceService>(PartitionKeyHelper.ForSector(sectorId));
}
