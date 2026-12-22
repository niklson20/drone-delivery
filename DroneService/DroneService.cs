using System.Fabric;
using Contracts;
using Domain;
using Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.ServiceFabric.Data;
using Microsoft.ServiceFabric.Data.Collections;
using Microsoft.ServiceFabric.Services.Communication.Runtime;
using Microsoft.ServiceFabric.Services.Remoting.V2.FabricTransport.Runtime;
using Microsoft.ServiceFabric.Services.Runtime;

namespace DroneService;

/// <summary>
/// Dronovi, dodjele i letovi jedne zone (db.md 5). Particija je imenovana, <c>zone-{n}</c>, i iz
/// njenog imena se čita zona. Seed i GetSnapshot (zadatak 3.5), Assign i Release (3.6), TakeOff i
/// petlja leta sa isporukom, povratkom i <c>droneOutbox</c> (4.4), i Abort (6.3).
/// </summary>
internal sealed class DroneService : StatefulService, IDroneService
{
    private const string DronesDictionary = "drones";
    private const string AssignmentsDictionary = "assignments";
    private const string FlightsDictionary = "flights";
    private const string OutboxDictionary = "droneOutbox";

    /// <summary>Ruta ima od 1 do 4 sektora (db.md 5).</summary>
    private const int MaxRouteLength = 4;

    /// <summary>Koliko puta Abort nadoknađuje ulaske ako novi slot počne prije njegove transakcije.</summary>
    private const int MaxAbortAttempts = 3;

    // Čekanje na zaključan red traje najviše 2 s (tech.md 4).
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(2);

    private readonly AppSettings _settings;
    private readonly ISlotClock _clock;
    private readonly Proxies _proxies;
    private readonly ILogger _logger;

    public DroneService(StatefulServiceContext context, AppSettings settings, ISlotClock clock, Proxies proxies,
        ILogger logger)
        : base(context)
    {
        _settings = settings;
        _clock = clock;
        _proxies = proxies;
        _logger = logger;
    }

    /// <summary>Zona ove particije, iz imena <c>zone-{n}</c> (db.md 2).</summary>
    private int Zone => Zones.OfPartitionName(((NamedPartitionInformation)Partition.PartitionInfo).Name);

    // Bez listenOnSecondary: čita se samo sa primarne replike (tech.md 4, db.md 1).
    protected override IEnumerable<ServiceReplicaListener> CreateServiceReplicaListeners() => new[]
    {
        new ServiceReplicaListener(ctx => new FabricTransportServiceRemotingListener(ctx, this))
    };

    public async Task<SeedResult> SeedAsync(CancellationToken cancellationToken)
    {
        var zone = Zone;
        var drones = await StateManager.GetOrAddAsync<IReliableDictionary<string, Drone>>(DronesDictionary);

        using var tx = StateManager.CreateTransaction();

        // Dronovi se zaključavaju rastućim redom droneId (db.md 5), pa dva istovremena seed-a čekaju
        // jedan drugog, a drugi nalazi dronove koje je upisao prvi.
        var added = 0;
        foreach (var droneId in Zones.DroneIdsOf(zone).Order(StringComparer.Ordinal))
        {
            var existing = await drones.TryGetValueAsync(tx, droneId, LockMode.Update, LockTimeout, cancellationToken);

            // Ponovljen seed ne mijenja postojeće dronove, ni kada nisu slobodni (db.md 12).
            if (existing.HasValue)
                continue;

            var drone = new Drone { DroneId = droneId, Status = DroneStatus.Free, OrderId = null, FreeAtSlot = null };
            await drones.AddAsync(tx, droneId, drone, LockTimeout, cancellationToken);
            added++;
        }

        if (added > 0)
            await tx.CommitAsync();

        var result = new SeedResult { Outcome = SeedOutcome.Ok };
        _logger.LogInformation("Seed zone {ZoneId}: upisano {Added} novih dronova, {Outcome}",
            Keys.ZoneId(zone), added, result.Outcome);
        return result;
    }

    public async Task<AssignResult> AssignAsync(string orderId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(orderId);

        var drones = await StateManager.GetOrAddAsync<IReliableDictionary<string, Drone>>(DronesDictionary);
        var assignments = await StateManager.GetOrAddAsync<IReliableDictionary<string, Assignment>>(AssignmentsDictionary);

        using var tx = StateManager.CreateTransaction();

        // Redoslijed zaključavanja: red u assignments, pa dronovi rastućim redom droneId (db.md 5).
        var assignment = await assignments.TryGetValueAsync(tx, orderId, LockMode.Update, LockTimeout, cancellationToken);

        AssignResult result;
        var repeated = assignment.HasValue;
        if (assignment.HasValue)
        {
            // Ponovljen Assign vraća isti dron; zakašnjeli Assign poslije oslobađanja se odbija,
            // pa dron ne ostaje trajno dodijeljen (db.md 5).
            result = assignment.Value.State == AssignmentState.Active
                ? new AssignResult { Outcome = AssignOutcome.Assigned, DroneId = assignment.Value.DroneId }
                : new AssignResult { Outcome = AssignOutcome.AlreadyReleased, DroneId = null };
        }
        else
        {
            result = new AssignResult { Outcome = AssignOutcome.NoDrone, DroneId = null };
            var currentSlot = _clock.CurrentSlot;

            // Dronovi se čitaju uvijek istim redom i sa LockMode.Update, pa dvije istovremene dodjele
            // ne uzimaju isti dron i ne blokiraju jedna drugu (db.md 5).
            foreach (var droneId in Zones.DroneIdsOf(Zone).Order(StringComparer.Ordinal))
            {
                var drone = await drones.TryGetValueAsync(tx, droneId, LockMode.Update, LockTimeout, cancellationToken);
                if (!drone.HasValue || !IsAvailable(drone.Value, currentSlot))
                    continue;

                await drones.SetAsync(tx, droneId,
                    drone.Value with { Status = DroneStatus.Assigned, OrderId = orderId, FreeAtSlot = null },
                    LockTimeout, cancellationToken);

                // AddAsync, a ne SetAsync: ako bi dodjela ipak već postojala, transakcija pada kao
                // tehnička greška umjesto da se dodjela pregazi, a ponovljen poziv nalazi postojeću.
                var active = new Assignment { OrderId = orderId, DroneId = droneId, State = AssignmentState.Active };
                await assignments.AddAsync(tx, orderId, active, LockTimeout, cancellationToken);
                await tx.CommitAsync();

                result = new AssignResult { Outcome = AssignOutcome.Assigned, DroneId = droneId };
                break;
            }

            // NoDrone: bez upisa (db.md 5).
        }

        _logger.LogInformation("Assign {OrderId} u zoni {ZoneId}: {Outcome}, dron {DroneId}, ponovljen: {Repeated}",
            orderId, Keys.ZoneId(Zone), result.Outcome, result.DroneId, repeated);
        return result;
    }

    public async Task<DroneReleaseResult> ReleaseAsync(string orderId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(orderId);

        var drones = await StateManager.GetOrAddAsync<IReliableDictionary<string, Drone>>(DronesDictionary);
        var assignments = await StateManager.GetOrAddAsync<IReliableDictionary<string, Assignment>>(AssignmentsDictionary);

        using var tx = StateManager.CreateTransaction();

        // Redoslijed zaključavanja: red u assignments, pa dron (db.md 5).
        var assignment = await assignments.TryGetValueAsync(tx, orderId, LockMode.Update, LockTimeout, cancellationToken);

        DroneReleaseOutcome outcome;
        string? droneId = null;
        if (!assignment.HasValue)
        {
            // Trag bez drona: zakašnjeli Assign ga nalazi i vraća AlreadyReleased (db.md 5).
            var trace = new Assignment { OrderId = orderId, DroneId = null, State = AssignmentState.Released };
            await assignments.AddAsync(tx, orderId, trace, LockTimeout, cancellationToken);
            await tx.CommitAsync();
            outcome = DroneReleaseOutcome.Ok;
        }
        else if (assignment.Value.State == AssignmentState.Released)
        {
            // Ponovljen poziv ništa ne mijenja.
            outcome = DroneReleaseOutcome.Ok;
            droneId = assignment.Value.DroneId;
        }
        else if (assignment.Value.State == AssignmentState.Flown)
        {
            // Dron je poletio i let je završen: pivot je pređen, kao i za dron InFlight (db.md 5, tech.md 6.2).
            outcome = DroneReleaseOutcome.NotAllowed;
            droneId = assignment.Value.DroneId;
        }
        else
        {
            droneId = assignment.Value.DroneId
                ?? throw new InvalidOperationException($"Aktivna dodjela {orderId} nema dron.");
            var drone = await drones.TryGetValueAsync(tx, droneId, LockMode.Update, LockTimeout, cancellationToken);

            if (drone.HasValue && drone.Value.Status == DroneStatus.InFlight && drone.Value.OrderId == orderId)
            {
                // Pivot je pređen: dron je poletio, pa se dodjela više ne oslobađa (db.md 5).
                outcome = DroneReleaseOutcome.NotAllowed;
            }
            else if (drone.HasValue && drone.Value.Status == DroneStatus.Assigned && drone.Value.OrderId == orderId)
            {
                await drones.SetAsync(tx, droneId,
                    drone.Value with { Status = DroneStatus.Free, OrderId = null, FreeAtSlot = null },
                    LockTimeout, cancellationToken);
                await assignments.SetAsync(tx, orderId, assignment.Value with { State = AssignmentState.Released },
                    LockTimeout, cancellationToken);
                await tx.CommitAsync();
                outcome = DroneReleaseOutcome.Ok;
            }
            else
            {
                // Aktivna dodjela uvijek ima svoj dron u stanju Assigned ili InFlight (invarijanta 2).
                throw new InvalidOperationException(
                    $"Aktivna dodjela {orderId} ima dron {droneId} u stanju {(drone.HasValue ? drone.Value.Status.ToString() : "nepostojeći")}.");
            }
        }

        _logger.LogInformation("Release {OrderId} u zoni {ZoneId}: {Outcome}, dron {DroneId}, bila dodjela: {Existed}",
            orderId, Keys.ZoneId(Zone), outcome, droneId, assignment.HasValue);
        return new DroneReleaseResult { Outcome = outcome };
    }

    public async Task<TakeOffResult> TakeOffAsync(TakeOffRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrEmpty(request.OrderId);
        if (request.Route is not { Length: >= 1 and <= MaxRouteLength }
            || request.Route.Any(id => !Sector.TryParse(id, out var sector) || Zones.Of(sector) != Zone))
            throw new ArgumentException("Ruta mora imati od 1 do 4 sektora zone ove particije.", nameof(request));

        var orderId = request.OrderId;
        var drones = await StateManager.GetOrAddAsync<IReliableDictionary<string, Drone>>(DronesDictionary);
        var assignments = await StateManager.GetOrAddAsync<IReliableDictionary<string, Assignment>>(AssignmentsDictionary);
        var flights = await StateManager.GetOrAddAsync<IReliableDictionary<string, Flight>>(FlightsDictionary);

        using var tx = StateManager.CreateTransaction();

        // Redoslijed zaključavanja: dodjela, dron, pa let (db.md 5).
        var assignment = await assignments.TryGetValueAsync(tx, orderId, LockMode.Update, LockTimeout, cancellationToken);
        var droneId = assignment.HasValue ? assignment.Value.DroneId : null;
        var drone = droneId is null
            ? new ConditionalValue<Drone>()
            : await drones.TryGetValueAsync(tx, droneId, LockMode.Update, LockTimeout, cancellationToken);
        var flight = await flights.TryGetValueAsync(tx, orderId, LockMode.Update, LockTimeout, cancellationToken);

        TakeOffOutcome outcome;
        if (flight.HasValue)
        {
            // Ponovljen TakeOff nalazi postojeći let: pivot je već pređen (tech.md 6.2).
            outcome = TakeOffOutcome.Ok;
        }
        else if (assignment is not { HasValue: true, Value.State: AssignmentState.Active }
                 || drone is not { HasValue: true, Value.Status: DroneStatus.Assigned }
                 || drone.Value.OrderId != orderId)
        {
            outcome = TakeOffOutcome.NotAssigned;
        }
        else if (!_clock.IsInTakeoffWindow(request.DepartureSlot, _clock.UtcNow))
        {
            // Sat se čita tek poslije zaključavanja, jer čekanje na red može potrošiti prozor.
            // Ništa se ne mijenja: dron ostaje Assigned dok ga kompenzacija ne oslobodi.
            outcome = TakeOffOutcome.TooLate;
        }
        else
        {
            await drones.SetAsync(tx, droneId!, drone.Value with { Status = DroneStatus.InFlight }, LockTimeout, cancellationToken);

            // Pivot: let sa prvim sektorom u Visited, za slot s0. Prvi sektor je orkestrator provjerio
            // poslije početka s0, a zatvaranje počinje najranije od s0 + 1 (tech.md 6.2).
            var newFlight = new Flight
            {
                OrderId = orderId,
                DroneId = droneId!,
                Route = request.Route.ToArray(),
                DepartureSlot = request.DepartureSlot,
                Visited = [new SectorPass { SectorId = request.Route[0], Slot = request.DepartureSlot }],
                State = FlightState.InFlight,
                AbortClosureId = null,
            };
            await flights.AddAsync(tx, orderId, newFlight, LockTimeout, cancellationToken);
            await tx.CommitAsync();
            outcome = TakeOffOutcome.Ok;
        }

        _logger.LogInformation("TakeOff {OrderId} u zoni {ZoneId}, s0 {DepartureSlot}: {Outcome}, dron {DroneId}, let je postojao: {Existed}",
            orderId, Keys.ZoneId(Zone), request.DepartureSlot, outcome, droneId, flight.HasValue);
        return new TakeOffResult { Outcome = outcome };
    }

    public async Task<AbortResult> AbortAsync(string orderId, string closureId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(orderId);
        ArgumentException.ThrowIfNullOrEmpty(closureId);

        for (var attempt = 1; attempt <= MaxAbortAttempts; attempt++)
        {
            var flight = await ReadFlightAsync(orderId, cancellationToken);
            if (flight is null)
            {
                _logger.LogWarning("Abort {OrderId} u zoni {ZoneId}: let ne postoji", orderId, Keys.ZoneId(Zone));
                return new AbortResult { Outcome = AbortOutcome.NotFound };
            }

            // Prvo se nadoknade ulasci do tekućeg slota, van transakcije, pa su k i povratak tačni
            // (tech.md 7). Let se tu može i isporučiti, ili prekinuti zbog zatvorenog sektora.
            await FlyAsync(flight, cancellationToken);

            var result = await TryAbortAsync(orderId, closureId, closedEntry: null, cancellationToken);
            if (result is not null)
            {
                _logger.LogInformation("Abort {OrderId}, zatvaranje {ClosureId}: {Outcome}, k {K}, dron slobodan od slota {FreeAtSlot}",
                    orderId, closureId, result.Outcome, result.K, result.FreeAtSlot);
                return result;
            }
        }

        // Nema poslovnog ishoda: saga ponavlja isti poziv (tech.md 5.5).
        throw new InvalidOperationException($"Ulasci leta {orderId} nisu nadoknađeni ni iz {MaxAbortAttempts}. pokušaja.");
    }

    public async Task<DroneServiceSnapshot> GetSnapshotAsync(CancellationToken cancellationToken)
    {
        var drones = await StateManager.GetOrAddAsync<IReliableDictionary<string, Drone>>(DronesDictionary);
        var assignments = await StateManager.GetOrAddAsync<IReliableDictionary<string, Assignment>>(AssignmentsDictionary);
        var flights = await StateManager.GetOrAddAsync<IReliableDictionary<string, Flight>>(FlightsDictionary);
        var outbox = await StateManager.GetOrAddAsync<IReliableDictionary<string, DroneEvent>>(OutboxDictionary);

        using var tx = StateManager.CreateTransaction();
        return new DroneServiceSnapshot
        {
            Drones = await ReadAllAsync(drones, tx, cancellationToken),
            Assignments = await ReadAllAsync(assignments, tx, cancellationToken),
            Flights = await ReadAllAsync(flights, tx, cancellationToken),
            DroneOutbox = await ReadAllAsync(outbox, tx, cancellationToken),
        };
    }

    /// <summary>
    /// Petlja primarne replike, svakih <c>DroneTickMs</c>: letovi, povratak, pa outbox (tech.md 6.3).
    /// Poziv koji ne uspije ponavlja se u sljedećem otkucaju (T6).
    /// </summary>
    protected override async Task RunAsync(CancellationToken cancellationToken)
    {
        var tick = TimeSpan.FromMilliseconds(_settings.DroneTickMs);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            await FlyAllAsync(cancellationToken);
            await FinishReturnsAsync(cancellationToken);
            await SendOutboxAsync(cancellationToken);

            await Task.Delay(tick, cancellationToken);
        }
    }

    /// <summary>Posao 1: svaki let u stanju InFlight, svaki u svojim transakcijama.</summary>
    private async Task FlyAllAsync(CancellationToken cancellationToken)
    {
        Flight[] inFlight;
        try
        {
            var flights = await StateManager.GetOrAddAsync<IReliableDictionary<string, Flight>>(FlightsDictionary);
            using var tx = StateManager.CreateTransaction();
            inFlight = (await ReadAllAsync(flights, tx, cancellationToken))
                .Where(f => f.State == FlightState.InFlight)
                .ToArray();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Čitanje letova u zoni {ZoneId} nije uspjelo; ponavlja se u sljedećem otkucaju",
                Keys.ZoneId(Zone));
            return;
        }

        foreach (var flight in inFlight)
        {
            try
            {
                await FlyAsync(flight, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // Jedan neuspješan let ne zadržava ostale (tech.md 6.3).
                _logger.LogWarning(ex, "Let {OrderId}, dron {DroneId}: korak nije uspio; ponavlja se u sljedećem otkucaju",
                    flight.OrderId, flight.DroneId);
            }
        }
    }

    /// <summary>
    /// Pomjera jedan let dok ima dospjelih sektora, pa se propušteni slotovi nadoknađuju redom (T3).
    /// ConfirmEntry se poziva van transakcije (tech.md 4).
    /// </summary>
    private async Task FlyAsync(Flight flight, CancellationToken cancellationToken)
    {
        var current = flight;
        while (true)
        {
            switch (FlightDecider.Next(current, _clock.CurrentSlot))
            {
                case FlightDecision.CheckSector check:
                    var entry = await _proxies.Airspace<IAirspaceService>(PartitionKeyHelper.ForSector(check.SectorId))
                        .ConfirmEntryAsync(current.OrderId, check.SectorId, check.Slot, cancellationToken);

                    switch (entry.Outcome)
                    {
                        case ConfirmEntryOutcome.Open:
                            var next = await EnterSectorAsync(current.OrderId, check.K, cancellationToken);
                            if (next is null)
                                return;

                            current = next;
                            continue;

                        case ConfirmEntryOutcome.Closed:
                            _logger.LogInformation(
                                "Let {OrderId}, dron {DroneId}: sektor {SectorId} u slotu {Slot} je zatvoren ({ClosureId}); let se prekida",
                                current.OrderId, current.DroneId, check.SectorId, check.Slot, entry.ClosureId);
                            var closureId = entry.ClosureId
                                ?? throw new InvalidOperationException("Uz ConfirmEntry Closed mora doći closureId.");
                            await TryAbortAsync(current.OrderId, closureId, check, cancellationToken);
                            return;

                        default:
                            // Greška u kodu: let ostaje kakav jeste (tech.md 6.3 i 5.5).
                            _logger.LogError(
                                "Let {OrderId}, dron {DroneId}: ConfirmEntry za sektor {SectorId} u slotu {Slot} vratio je {Outcome}",
                                current.OrderId, current.DroneId, check.SectorId, check.Slot, entry.Outcome);
                            return;
                    }

                case FlightDecision.Deliver:
                    await DeliverAsync(current.OrderId, cancellationToken);
                    return;

                default:
                    return;
            }
        }
    }

    /// <summary>
    /// EnterSector (db.md 5): dodaje k-ti sektor samo ako <c>Visited</c> ima tačno k − 1 sektor. Vraća
    /// upisani let, postojeći let ako je sektor već upisan, ili null ako leta nema.
    /// </summary>
    private async Task<Flight?> EnterSectorAsync(string orderId, int k, CancellationToken cancellationToken)
    {
        var flights = await StateManager.GetOrAddAsync<IReliableDictionary<string, Flight>>(FlightsDictionary);

        using var tx = StateManager.CreateTransaction();
        var flight = await flights.TryGetValueAsync(tx, orderId, LockMode.Update, LockTimeout, cancellationToken);
        if (!flight.HasValue)
            return null;

        var entered = FlightDecider.EnterSector(flight.Value, k);
        if (entered is null)
            return flight.Value;

        await flights.SetAsync(tx, orderId, entered, LockTimeout, cancellationToken);
        await tx.CommitAsync();

        var pass = entered.Visited[^1];
        _logger.LogInformation("Let {OrderId}, dron {DroneId}: ušao u sektor {SectorId} ({K}. od {Distance}) u slotu {Slot}",
            orderId, entered.DroneId, pass.SectorId, k, entered.Route.Length, pass.Slot);
        return entered;
    }

    /// <summary>
    /// Deliver (db.md 5): let Delivered, dron Returning sa FreeAtSlot = s0 + 2d i bez OrderId, dodjela
    /// Flown i događaj Delivered u <c>droneOutbox</c>, u jednoj transakciji (db.md 9).
    /// </summary>
    private async Task DeliverAsync(string orderId, CancellationToken cancellationToken)
    {
        using var tx = StateManager.CreateTransaction();
        var locked = await LockFlightAsync(tx, orderId, cancellationToken);

        // Let je u međuvremenu možda već završen; ponovo se odlučuje nad zaključanim redom.
        if (FlightDecider.Next(locked.Flight, _clock.CurrentSlot) is not FlightDecision.Deliver)
            return;

        var delivered = locked.Flight with { State = FlightState.Delivered };
        var freeAtSlot = FlightMath.FreeAtSlotAfterDelivery(delivered.DepartureSlot, delivered.Route.Length);
        await EndFlightAsync(tx, locked, delivered, freeAtSlot, Keys.DeliveredEventKey(orderId),
            new DroneEvent { OrderId = orderId, Type = DroneEventType.Delivered, AbortK = null, ClosureId = null },
            cancellationToken);

        _logger.LogInformation("Let {OrderId}, dron {DroneId}: isporučeno u slotu {Slot}, dron slobodan od slota {FreeAtSlot}",
            orderId, delivered.DroneId, _clock.CurrentSlot, freeAtSlot);
    }

    /// <summary>
    /// Transakcija Abort (db.md 5): let Aborted, dron Returning sa FreeAtSlot = s0 + 2k i bez OrderId,
    /// dodjela Flown i događaj Aborted u <c>droneOutbox</c>. Za završen let samo vraća njegov ishod.
    /// <paramref name="closedEntry"/> je ulazak za koji je ConfirmEntry vratio Closed, a null kada let prekida
    /// orkestrator. Vraća null, bez upisa, ako let ima drugi dospio ulazak ili isporuku: tada k još nije tačan.
    /// </summary>
    private async Task<AbortResult?> TryAbortAsync(string orderId, string closureId,
        FlightDecision.CheckSector? closedEntry, CancellationToken cancellationToken)
    {
        using var tx = StateManager.CreateTransaction();
        var locked = await LockFlightAsync(tx, orderId, cancellationToken);
        var flight = locked.Flight;

        if (flight.State == FlightState.Delivered)
            return new AbortResult { Outcome = AbortOutcome.AlreadyDelivered };

        // Dron je u k-tom sektoru; ponovljen Abort vraća isti k.
        var k = flight.Visited.Length;
        var freeAtSlot = FlightMath.FreeAtSlotAfterAbort(flight.DepartureSlot, k);
        var result = new AbortResult { Outcome = AbortOutcome.Aborted, K = k, FreeAtSlot = freeAtSlot };
        if (flight.State == FlightState.Aborted)
            return result;

        // Sat se čita tek poslije zaključavanja: novi slot je možda počeo poslije nadoknade ulazaka.
        var next = FlightDecider.Next(flight, _clock.CurrentSlot);
        if (next is not FlightDecision.Wait && next != closedEntry)
            return null;

        await EndFlightAsync(tx, locked, flight with { State = FlightState.Aborted, AbortClosureId = closureId },
            freeAtSlot, Keys.AbortedEventKey(orderId),
            new DroneEvent { OrderId = orderId, Type = DroneEventType.Aborted, AbortK = k, ClosureId = closureId },
            cancellationToken);

        _logger.LogInformation("Let {OrderId}, dron {DroneId}: prekinut u {K}. sektoru zbog zatvaranja {ClosureId}, dron slobodan od slota {FreeAtSlot}",
            orderId, flight.DroneId, k, closureId, freeAtSlot);
        return result;
    }

    /// <summary>Let bez zaključavanja za izmjenu, ili null ako ne postoji.</summary>
    private async Task<Flight?> ReadFlightAsync(string orderId, CancellationToken cancellationToken)
    {
        var flights = await StateManager.GetOrAddAsync<IReliableDictionary<string, Flight>>(FlightsDictionary);

        using var tx = StateManager.CreateTransaction();
        var flight = await flights.TryGetValueAsync(tx, orderId, LockTimeout, cancellationToken);
        return flight.HasValue ? flight.Value : null;
    }

    /// <summary>Let sa svojom dodjelom i dronom, zaključani u istoj transakciji.</summary>
    private sealed record LockedFlight(Assignment Assignment, Drone Drone, Flight Flight);

    /// <summary>
    /// Zaključava redove postojećeg leta redom dodjela, dron, pa let (db.md 5). Let se ne briše, pa red koji
    /// nedostaje znači grešku u kodu.
    /// </summary>
    private async Task<LockedFlight> LockFlightAsync(ITransaction tx, string orderId, CancellationToken cancellationToken)
    {
        var drones = await StateManager.GetOrAddAsync<IReliableDictionary<string, Drone>>(DronesDictionary);
        var assignments = await StateManager.GetOrAddAsync<IReliableDictionary<string, Assignment>>(AssignmentsDictionary);
        var flights = await StateManager.GetOrAddAsync<IReliableDictionary<string, Flight>>(FlightsDictionary);

        var assignment = await assignments.TryGetValueAsync(tx, orderId, LockMode.Update, LockTimeout, cancellationToken);
        if (!assignment.HasValue || assignment.Value.DroneId is not { } droneId)
            throw new InvalidOperationException($"Let {orderId} nema dodjelu sa dronom.");

        var drone = await drones.TryGetValueAsync(tx, droneId, LockMode.Update, LockTimeout, cancellationToken);
        var flight = await flights.TryGetValueAsync(tx, orderId, LockMode.Update, LockTimeout, cancellationToken);
        if (!drone.HasValue || !flight.HasValue)
            throw new InvalidOperationException($"Let {orderId} ili njegov dron {droneId} ne postoji.");

        return new LockedFlight(assignment.Value, drone.Value, flight.Value);
    }

    /// <summary>
    /// Zajednički kraj isporuke i prekida (db.md 5 i 9): završen let, dron Returning bez OrderId, dodjela
    /// Flown i događaj u <c>droneOutbox</c>, pa Commit.
    /// </summary>
    private async Task EndFlightAsync(ITransaction tx, LockedFlight locked, Flight ended, long freeAtSlot,
        string eventKey, DroneEvent droneEvent, CancellationToken cancellationToken)
    {
        var (assignment, drone, _) = locked;
        var orderId = ended.OrderId;
        if (drone.Status != DroneStatus.InFlight || drone.OrderId != orderId || assignment.State != AssignmentState.Active)
            throw new InvalidOperationException(
                $"Let {orderId} je InFlight, a dron {drone.DroneId} ili dodjela nisu u letu za tu narudžbu (invarijanta 2).");

        var drones = await StateManager.GetOrAddAsync<IReliableDictionary<string, Drone>>(DronesDictionary);
        var assignments = await StateManager.GetOrAddAsync<IReliableDictionary<string, Assignment>>(AssignmentsDictionary);
        var flights = await StateManager.GetOrAddAsync<IReliableDictionary<string, Flight>>(FlightsDictionary);
        var outbox = await StateManager.GetOrAddAsync<IReliableDictionary<string, DroneEvent>>(OutboxDictionary);

        await flights.SetAsync(tx, orderId, ended, LockTimeout, cancellationToken);
        await drones.SetAsync(tx, drone.DroneId,
            drone with { Status = DroneStatus.Returning, OrderId = null, FreeAtSlot = freeAtSlot },
            LockTimeout, cancellationToken);
        await assignments.SetAsync(tx, orderId, assignment with { State = AssignmentState.Flown },
            LockTimeout, cancellationToken);
        await outbox.SetAsync(tx, eventKey, droneEvent, LockTimeout, cancellationToken);
        await tx.CommitAsync();
    }

    /// <summary>Posao 2, FinishReturn (db.md 5): dron Returning sa FreeAtSlot ≤ tekući slot postaje Free.</summary>
    private async Task FinishReturnsAsync(CancellationToken cancellationToken)
    {
        try
        {
            var drones = await StateManager.GetOrAddAsync<IReliableDictionary<string, Drone>>(DronesDictionary);
            foreach (var droneId in Zones.DroneIdsOf(Zone).Order(StringComparer.Ordinal))
            {
                using var tx = StateManager.CreateTransaction();
                var drone = await drones.TryGetValueAsync(tx, droneId, LockMode.Update, LockTimeout, cancellationToken);
                if (drone is not { HasValue: true, Value.Status: DroneStatus.Returning } || drone.Value.FreeAtSlot > _clock.CurrentSlot)
                    continue;

                await drones.SetAsync(tx, droneId, drone.Value with { Status = DroneStatus.Free, OrderId = null, FreeAtSlot = null },
                    LockTimeout, cancellationToken);
                await tx.CommitAsync();

                _logger.LogInformation("Dron {DroneId} je slobodan od slota {FreeAtSlot}, tekući slot {Slot}",
                    droneId, drone.Value.FreeAtSlot, _clock.CurrentSlot);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Povratak dronova u zoni {ZoneId} nije upisan; ponavlja se u sljedećem otkucaju",
                Keys.ZoneId(Zone));
        }
    }

    /// <summary>
    /// Posao 3: svaka poruka iz <c>droneOutbox</c> ide orkestratoru i briše se kada odgovor bude
    /// Recorded ili Ignored (db.md 9). Neposlata poruka ne zadržava ostale.
    /// </summary>
    private async Task SendOutboxAsync(CancellationToken cancellationToken)
    {
        KeyValuePair<string, DroneEvent>[] messages;
        IReliableDictionary<string, DroneEvent> outbox;
        try
        {
            outbox = await StateManager.GetOrAddAsync<IReliableDictionary<string, DroneEvent>>(OutboxDictionary);
            using var tx = StateManager.CreateTransaction();
            messages = await ReadRowsAsync(outbox, tx, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Čitanje droneOutbox u zoni {ZoneId} nije uspjelo; ponavlja se u sljedećem otkucaju",
                Keys.ZoneId(Zone));
            return;
        }

        foreach (var (key, droneEvent) in messages)
        {
            try
            {
                // Drugi servis se poziva van transakcije (tech.md 4).
                var result = await _proxies.Orchestrator<IDeliveryOrchestrator>(PartitionKeyHelper.ForOrder(droneEvent.OrderId))
                    .NotifyFlightAsync(droneEvent, cancellationToken);

                using (var tx = StateManager.CreateTransaction())
                {
                    // Brisanje sa TryRemoveAsync (T16).
                    await outbox.TryRemoveAsync(tx, key, LockTimeout, cancellationToken);
                    await tx.CommitAsync();
                }

                _logger.LogInformation("Događaj {Event} za {OrderId} poslat orkestratoru: {Outcome}; obrisan iz droneOutbox",
                    droneEvent.Type, droneEvent.OrderId, result.Outcome);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Događaj {Event} za {OrderId} nije poslat; ponavlja se u sljedećem otkucaju",
                    droneEvent.Type, droneEvent.OrderId);
            }
        }
    }

    /// <summary>
    /// Dron se smije dodijeliti: Free, ili Returning čiji je povratak završen (FreeAtSlot ≤ tekući
    /// slot), a FinishReturn ga još nije oslobodio (db.md 5).
    /// </summary>
    private static bool IsAvailable(Drone drone, long currentSlot) =>
        drone.Status == DroneStatus.Free
        || (drone.Status == DroneStatus.Returning && drone.FreeAtSlot <= currentSlot);

    /// <summary>Sve vrijednosti kolekcije, bez izmjene (tech.md 4, Snimci).</summary>
    private static async Task<TValue[]> ReadAllAsync<TValue>(IReliableDictionary<string, TValue> dictionary,
        ITransaction tx, CancellationToken cancellationToken) =>
        (await ReadRowsAsync(dictionary, tx, cancellationToken)).Select(row => row.Value).ToArray();

    /// <summary>Svi redovi kolekcije, sa ključem.</summary>
    private static async Task<KeyValuePair<string, TValue>[]> ReadRowsAsync<TValue>(
        IReliableDictionary<string, TValue> dictionary, ITransaction tx, CancellationToken cancellationToken)
    {
        var rows = new List<KeyValuePair<string, TValue>>();
        var enumerable = await dictionary.CreateEnumerableAsync(tx);
        using var enumerator = enumerable.GetAsyncEnumerator();
        while (await enumerator.MoveNextAsync(cancellationToken))
            rows.Add(enumerator.Current);

        return rows.ToArray();
    }
}
