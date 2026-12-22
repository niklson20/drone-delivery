using System.Fabric;
using Contracts;
using Domain;
using Infrastructure;
using Xunit;

namespace Tests.Integration;

/// <summary>
/// Slanje iz <c>stormOutbox</c> i <c>NotifyStormAsync</c> (zadatak 6.1, tech.md 7, db.md 9).
/// <para>
/// Saga ostaje aktivna jer polazi 10 slotova kasnije, a na kraju testa se otkazuje. Test uz njen orderId
/// sam rezerviše par u sektoru iz <see cref="Cluster.ClosureSectors"/>, koji saga ne drži. Obavještenje za
/// takav par <c>SagaDecider</c> zanemaruje (tech.md 7), pa signal ostaje upisan dok saga ne završi.
/// </para>
/// Prije pokretanja: <c>.\skripte\deploy.ps1 -SlotSeconds 5 -TestMode</c>, a za test sa oznakom
/// <c>TestModeOff</c> <c>.\skripte\deploy.ps1 -SlotSeconds 5</c>.
/// </summary>
[Trait("Zadatak", "6.1")]
public sealed class StormOutboxTests
{
    private const string DroneId = "z0-d1";
    private const int DestinationZone = 0;
    private const int TargetReplicaSetSize = 3;

    // Rezervacija je nekoliko slotova unaprijed, a zatvaranje je obuhvata i ako slot u međuvremenu počne.
    private const int ReservedSlotsAhead = 4;
    private const int ClosureSlots = 6;

    /// <summary>Koliko se čeka da se vidi da pauzirana petlja ne šalje: deset otkucaja od 200 ms.</summary>
    private static readonly TimeSpan PausedObservation = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan SagaTimeout = TimeSpan.FromSeconds(120);

    private static readonly Sector Destination = new(4, 3);
    private static readonly ISlotClock Clock = Cluster.SlotClock();

    private readonly Proxies _proxies = new(Cluster.CallTimeout, Cluster.Endpoint);

    [Fact]
    public async Task ClosingReservedSectorGivesSignalAndEmptiesOutbox()
    {
        await WithWaitingSagaAsync(async orderId =>
        {
            var notice = await ReserveAndCloseAsync(orderId);

            await WaitForDeliveryAsync(notice);
            await AssertSingleSignalAsync(notice);
        });
    }

    [Fact]
    public async Task PausedOutboxKeepsNoticeUntilResumed()
    {
        await WithWaitingSagaAsync(async orderId =>
        {
            await Cluster.SetStormOutboxPausedAsync(_proxies, paused: true);
            try
            {
                var notice = await ReserveAndCloseAsync(orderId);
                await Task.Delay(PausedObservation);
                Assert.Equal(notice, Assert.Single(await NoticesAsync(notice)));
                Assert.Empty(await StormSignalsAsync(orderId));

                await Cluster.SetStormOutboxPausedAsync(_proxies, paused: false);
                await WaitForDeliveryAsync(notice);
                await AssertSingleSignalAsync(notice);
            }
            finally
            {
                await Cluster.SetStormOutboxPausedAsync(_proxies, paused: false);
            }
        });
    }

    /// <summary>
    /// Pauza garantuje da obavještenje nije poslato prije pada. Nova primarna replika nije pauzirana
    /// (db.md 6), pa ga šalje bez ikakvog poziva testa.
    /// </summary>
    [Fact]
    public async Task NoticeSurvivesPrimaryRestartAndArrivesOnce()
    {
        using var fabric = Cluster.Connect();
        var partitionKey = PartitionKeyHelper.ForSector(await FreeSectorAsync());
        var partitionId = await Cluster.GetPartitionIdAsync(fabric, Proxies.AirspaceServiceUri, partitionKey);
        await WaitForStablePartitionAsync(fabric, partitionId);

        await WithWaitingSagaAsync(async orderId =>
        {
            await Cluster.SetStormOutboxPausedAsync(_proxies, paused: true);
            try
            {
                var notice = await ReserveAndCloseAsync(orderId, partitionId);
                Assert.Equal(notice, Assert.Single(await NoticesAsync(notice)));
                Assert.Empty(await StormSignalsAsync(orderId));

                var primaryBefore = Cluster.ReadyPrimary(await Cluster.GetReplicasAsync(fabric, partitionId))
                                    ?? throw new InvalidOperationException("Particija nema spremnu primarnu repliku.");
                var restart = await fabric.FaultManager.RestartReplicaAsync(
                    ReplicaSelector.PrimaryOf(PartitionSelector.PartitionKeyOf(Proxies.AirspaceServiceUri, partitionKey)),
                    CompletionMode.DoNotVerify);
                Assert.Equal(primaryBefore.Id, restart.SelectedReplica.ReplicaOrInstanceId);

                await WaitForDeliveryAsync(notice);
                await AssertSingleSignalAsync(notice);

                await Cluster.WaitUntilAsync(async () =>
                {
                    var primaryAfter = Cluster.ReadyPrimary(await Cluster.GetReplicasAsync(fabric, partitionId));
                    return primaryAfter is not null && primaryAfter.Id != primaryBefore.Id;
                }, $"spremna primarna replika više nije {primaryBefore.Id}");
            }
            finally
            {
                await Cluster.SetStormOutboxPausedAsync(_proxies, paused: false);
            }
        });

        // Sljedeći test počinje tek kada je particija ponovo zdrava (cjelina 6, „Kako se provjerava").
        await WaitForStablePartitionAsync(fabric, partitionId);
    }

    [Fact]
    public async Task NotifyStormTwiceGivesOneSignalAndForDoneSagaIsIgnored()
    {
        StormNotice? sent = null;
        await WithWaitingSagaAsync(async orderId =>
        {
            sent = new StormNotice
            {
                ClosureId = NewClosureId(),
                OrderId = orderId,
                Attempt = 1,
                SectorId = Cluster.ClosureSectors[0],
                Slot = Clock.CurrentSlot + ReservedSlotsAhead,
            };

            Assert.Equal(NotifyOutcome.Recorded, (await NotifyStormAsync(sent)).Outcome);
            Assert.Equal(NotifyOutcome.Recorded, (await NotifyStormAsync(sent)).Outcome);
            await AssertSingleSignalAsync(sent);
        });

        // Saga je sada Done: signali su obrisani, a ista poruka se potvrđuje bez upisa.
        Assert.Empty(await StormSignalsAsync(sent!.OrderId));
        Assert.Equal(NotifyOutcome.Ignored, (await NotifyStormAsync(sent)).Outcome);
        Assert.Empty(await StormSignalsAsync(sent.OrderId));
    }

    /// <summary>AirspaceService i sam odbija pauzu van testnog režima (tech.md 9).</summary>
    [Fact]
    [Trait("Category", "TestModeOff")]
    public async Task WithoutTestModePauseIsNotTestMode()
    {
        foreach (var paused in new[] { true, false })
        {
            var result = await Cluster.RetryAsync(() => Airspace(Cluster.ClosureSectors[0])
                .SetStormOutboxPausedAsync(paused, CancellationToken.None));
            Assert.True(result.Outcome == SetStormOutboxPausedOutcome.NotTestMode,
                "Test traži aplikaciju bez testnog režima: .\\skripte\\deploy.ps1 -SlotSeconds 5.");
        }
    }

    /// <summary>
    /// Pokreće sagu, čeka da bude u WaitingTakeoff i izvršava provjeru. Na kraju otkazuje sagu i čeka Done,
    /// pa su dron i slotovi slobodni prije sljedećeg testa.
    /// </summary>
    private async Task WithWaitingSagaAsync(Func<string, Task> check)
    {
        var userId = Cluster.NewTestUserId();
        var seed = await Cluster.RetryAsync(() => _proxies.OrderService<IOrderService>(PartitionKeyHelper.ForAccount(userId))
            .SeedAccountAsync(userId, World.InitialBalanceCents, CancellationToken.None));
        Assert.Equal(SeedOutcome.Ok, seed.Outcome);
        await Cluster.RetryAsync(() => DroneZone().SeedAsync(CancellationToken.None));
        await Cluster.WaitUntilAsync(async () =>
                (await DroneZone().GetSnapshotAsync(CancellationToken.None)).Drones.Any(d => d.Status == DroneStatus.Free),
            $"zona {DestinationZone} ima slobodan dron", SagaTimeout);

        var orderId = Keys.OrderId(userId, Guid.NewGuid().ToString("N"));
        var start = await Cluster.RetryAsync(() => Orchestrator(orderId).StartAsync(new StartRequest
        {
            OrderId = orderId,
            UserId = userId,
            DestX = Destination.X,
            DestY = Destination.Y,
            DepartureDelaySlots = StartRequest.MaxDepartureDelaySlots,
        }, CancellationToken.None));
        Assert.True(start.Outcome is StartOutcome.Created or StartOutcome.Existing, $"Start: {start.Outcome}");

        try
        {
            await WaitForStateAsync(orderId, SagaState.WaitingTakeoff);
            await check(orderId);
        }
        finally
        {
            await Cluster.RetryAsync(() => Orchestrator(orderId)
                .RequestCancelAsync(orderId, userId, Guid.NewGuid().ToString("N"), CancellationToken.None));
            await WaitForStateAsync(orderId, SagaState.Done);
        }
    }

    /// <summary>
    /// Rezerviše par za narudžbu i zatvara njegov sektor; vraća očekivano obavještenje. Rezervacija se poslije
    /// zatvaranja oslobađa, jer je ne drži saga; obavještenje je tada već upisano.
    /// </summary>
    private async Task<StormNotice> ReserveAndCloseAsync(string orderId, Guid? partitionId = null)
    {
        var sector = await FreeSectorAsync(partitionId);
        var notice = new StormNotice
        {
            ClosureId = NewClosureId(),
            OrderId = orderId,
            Attempt = 1,
            SectorId = sector,
            Slot = Clock.CurrentSlot + ReservedSlotsAhead,
        };

        var reserve = await Cluster.RetryAsync(() => Airspace(sector).ReserveAsync(new ReserveRequest
        {
            OrderId = orderId,
            DroneId = DroneId,
            Attempt = notice.Attempt,
            SectorId = sector,
            Slot = notice.Slot,
        }, CancellationToken.None));
        Assert.Equal(ReserveOutcome.Reserved, reserve.Outcome);

        // Ponovljen poziv vraća isti broj pogođenih narudžbi (db.md 6).
        var close = await Cluster.RetryAsync(() => Airspace(sector).CloseSectorAsync(
            new CloseSectorRequest { ClosureId = notice.ClosureId, SectorId = sector, Slots = ClosureSlots },
            CancellationToken.None));
        Assert.Equal(1, close.AffectedOrders);

        await Cluster.RetryAsync(() => Airspace(sector)
            .ReleaseAsync(orderId, notice.Attempt, sector, notice.Slot, CancellationToken.None));
        return notice;
    }

    /// <summary>Sektor za zatvaranje bez redova od tekućeg slota nadalje, po želji iz zadate particije.</summary>
    private async Task<string> FreeSectorAsync(Guid? partitionId = null)
    {
        using var fabric = Cluster.Connect();
        string? free = null;
        await Cluster.WaitUntilAsync(async () =>
        {
            foreach (var sector in Cluster.ClosureSectors)
            {
                var key = PartitionKeyHelper.ForSector(sector);
                if (partitionId is { } id && await Cluster.GetPartitionIdAsync(fabric, Proxies.AirspaceServiceUri, key) != id)
                    continue;

                var snapshot = await Airspace(sector).GetSnapshotAsync(CancellationToken.None);
                if (snapshot.Slots.Any(c => c.SectorId == sector && c.Slot >= Clock.CurrentSlot))
                    continue;

                free = sector;
                return true;
            }

            return false;
        }, "postoji sektor za zatvaranje bez redova od tekućeg slota nadalje");

        return free!;
    }

    /// <summary>Čeka da poruka nestane iz <c>stormOutbox</c>; briše se tek kada je orkestrator potvrdi.</summary>
    private Task WaitForDeliveryAsync(StormNotice notice) =>
        Cluster.WaitUntilAsync(async () => (await NoticesAsync(notice)).Length == 0,
            $"obavještenje {notice.ClosureId} za {notice.OrderId} je obrisano iz stormOutbox");

    private async Task AssertSingleSignalAsync(StormNotice notice)
    {
        var signal = Assert.Single(await StormSignalsAsync(notice.OrderId));
        Assert.Equal(Keys.StormSignalKey(notice.OrderId, notice.ClosureId), signal.Key);
        Assert.Equal(notice, signal.Signal.Storm);
    }

    private async Task<StormNotice[]> NoticesAsync(StormNotice notice) =>
        (await Cluster.RetryAsync(() => Airspace(notice.SectorId).GetSnapshotAsync(CancellationToken.None)))
        .StormOutbox.Where(n => n.ClosureId == notice.ClosureId).ToArray();

    private async Task<SignalEntry[]> StormSignalsAsync(string orderId) =>
        (await Cluster.RetryAsync(() => Orchestrator(orderId).GetSnapshotAsync(CancellationToken.None)))
        .Signals.Where(s => Keys.IsSignalKeyOf(s.Key, orderId) && s.Signal.Type == SignalType.Storm).ToArray();

    private Task<NotifyResult> NotifyStormAsync(StormNotice notice) =>
        Cluster.RetryAsync(() => Orchestrator(notice.OrderId).NotifyStormAsync(notice, CancellationToken.None));

    private Task WaitForStateAsync(string orderId, SagaState state) =>
        Cluster.WaitUntilAsync(async () =>
                (await Orchestrator(orderId).GetSagaForAdminAsync(orderId, CancellationToken.None))?.State == state,
            $"saga {orderId} je u stanju {state}", SagaTimeout);

    private static Task WaitForStablePartitionAsync(FabricClient fabric, Guid partitionId) =>
        Cluster.WaitUntilAsync(
            async () => Cluster.IsStable(await Cluster.GetReplicasAsync(fabric, partitionId), TargetReplicaSetSize),
            "particija ima spremnu primarnu i dvije sekundarne replike", SagaTimeout);

    private static string NewClosureId() => Keys.ClosureId(Guid.NewGuid());

    private IAirspaceService Airspace(string sectorId) =>
        _proxies.Airspace<IAirspaceService>(PartitionKeyHelper.ForSector(sectorId));

    private IDroneService DroneZone() => _proxies.DroneZone<IDroneService>(Keys.ZoneId(DestinationZone));

    private IDeliveryOrchestrator Orchestrator(string orderId) =>
        _proxies.Orchestrator<IDeliveryOrchestrator>(PartitionKeyHelper.ForOrder(orderId));
}
