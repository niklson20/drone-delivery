# Tehnički dizajn: dostava dronovima

Ovaj dokument opisuje **kako** sistem radi: servise, pozive, vrijeme, oporavak, asistenta i testiranje. Pravila poslovanja su u [prd.md](prd.md), a kolekcije i transakcije u [db.md](db.md). Odluke kojih nema u specifikaciji označene su sa T1–T17 i sabrane u poglavlju 13.

## 1. Tehnologije

| Šta | Izbor |
| --- | --- |
| Service Fabric | runtime 11.8.121, SDK 8.8.121, lokalni klaster od 5 čvorova |
| .NET | `net8.0`, `win-x64` |
| Pozivi između servisa | Service Remoting V2 (`FabricTransportServiceRemotingListener`, `ServiceProxyFactory`) |
| Web | ASP.NET Core MVC na Kestrel-u, samo u Client-u |
| LLM | Gemini API, besplatni plan, model `gemini-3.5-flash-lite`; poziv preko `HttpClient`, bez SDK-a (T10) |
| Skripte | Windows PowerShell 5.1 |
| Testovi | xUnit; `Tests` bez klastera, `Tests.Integration` nad lokalnim klasterom (T12) |
| Logovi | `Microsoft.Extensions.Logging` sa JSON izlazom na konzolu i `ConsoleRedirection` (T13); paket `Microsoft.Extensions.Logging.Console` 8.0.1 u `Infrastructure` |
| Prevođenje | MSBuild iz Visual Studio-a 2022 za rješenje i paket aplikacije, uvijek sa `/restore /p:RestorePackagesConfig=true`; `dotnet test` za testne projekte |
| Paket aplikacije | `DroneDelivery.sfproj` dobija cilj `Package` iz NuGet paketa `Microsoft.VisualStudio.Azure.Fabric.MSBuild` 1.7.9, preko `packages.config`, kao u šablonu Visual Studio-a; paket se vraća u `packages/`, koji nije u git-u |

Probni projekat sa SF paketima 8.8.121 prevodi se i pokreće na `net8.0`. Rad na klasteru još nije proban; to je prvi korak u poglavlju 12.

## 2. Arhitektura

```text
 pregledač, skripte
        │ HTTP :8080
        ▼
     Client ──────────────► AssistantService ───► Gemini API
        │                         │ (samo čitanje)
        │ narudžba, potvrda       ├──► OrderService
        ▼                         ├──► DeliveryOrchestrator
 DeliveryOrchestrator             └──► AirspaceService
        │ koraci sage
        ├──► OrderService
        ├──► DroneService ───────► AirspaceService (ConfirmEntry)
        └──► AirspaceService
        ▲        │
        └────────┘ outbox: oluja, isporuka, prekid leta
```

Potvrda otkazivanja ide iz Client-a pravo u orkestrator. AssistantService nema poziv koji mijenja stanje.

### 2.1 Rješenje

```text
DroneDelivery.sln
├── DroneDelivery/            SF aplikacija (manifesti, parametri)
├── Contracts/                remoting interfejsi i DTO
├── Domain/                   slot, ruta, cijena, ključevi, pravila invarijanti
├── Infrastructure/           zajednički kod koji zavisi od SF-a: konfiguracija, proksi, logovi (T11)
├── Client/
├── DeliveryOrchestrator/
├── OrderService/
├── DroneService/
├── AirspaceService/
├── AssistantService/
├── Tests/                    bez klastera
├── Tests.Integration/        nad lokalnim klasterom (11.2)
├── skripte/
└── evals/                    10 slučajeva u JSON-u
```

Zavisnosti idu samo u jednom smjeru:

| Projekat | Zavisi od |
| --- | --- |
| `Domain` | ničega; bez Service Fabric paketa |
| `Contracts` | `Domain`, SF Remoting |
| `Infrastructure` | `Domain`, `Contracts`, SF paketi |
| servisi | `Domain`, `Contracts`, `Infrastructure` |
| `Tests` | `Domain`, `Contracts`, `AssistantService` (samo klase bez SF-a, 8.2) |
| `Tests.Integration` | `Domain`, `Contracts`, `Infrastructure` |

`Domain` nema zavisnost od Service Fabric-a, pa se ruta, slotovi, cijena i checker testiraju kao obične funkcije. Sadrži:

| Dio | Sadržaj |
| --- | --- |
| `World` | konstante: mreža 10 × 10, zona 5 × 5, baze, 3 drona po bazi, cijena 300 + 30 · d centi, korisnici `user0`–`user10` i početna stanja (user0 100 centi, ostali 10000) |
| `Sector`, `Zones` | `readonly record struct Sector(int X, int Y)` sa `Id` = `{x}-{y}` i parsiranjem; zona sektora, baza zone, droneId-jevi zone, ime particije `zone-{n}` i zona iz imena particije (`OfPartitionName`) |
| `RoutePlanner` | `Plan(Sector destination)` vraća `RoutePlan` (zona, baza, ruta, d, cijena) ili `RouteError` (OutOfGrid, BaseSector) |
| `FlightMath` | slot k-tog sektora (s0 + k − 1), posljednji slot leta (s0 + d − 1), FreeAtSlot poslije isporuke (s0 + 2d) i poslije prekida u k-tom sektoru (s0 + 2k), očekivano vrijeme isporuke (početak slota s0 + d) |
| `ISlotClock`, `SystemSlotClock` | tekući slot, početak slota, prozor za polijetanje (6.1) |
| `Keys`, `PartitionKeyHelper` | svi ključevi iz db.md 3 i heš iz db.md 2 |
| `OrderTransitions`, `SagaTransitions` | dozvoljeni prelazi iz prd.md 5.2 i db.md 7 |
| `StopReason`, `Reasons` | kodovi i tekst razloga iz prd.md 5.5, i konačno stanje koje svaki kod dozvoljava; tekst stanja narudžbe iz prd.md 5.1 (dodaje se u zadatku 3.2, jer ga OrderService upisuje u `OrderView`) |
| zapisi | svi zapisi iz db.md 4–7 i njihovi enumi |
| `SystemSnapshot`, `InvariantChecker`, `Violation` | checker iz db.md 11 |
| `Metrics`, `MetricsResult` | metrike iz saga (10) |
| enumi ishoda | ishodi svih metoda iz poglavlja 4 (npr. `ReserveOutcome`), jer ih koriste i `SagaDecider` i checker |
| `Saga/` | `SagaDecider`, `SagaRunner`, `ISagaStore`, `ISagaParticipants`, `ISagaLog` (5.5) |
| `Flight/` | `FlightDecider` (6.3) |

Lažni sat (`FakeSlotClock`) je u `Tests`, jer ga produkcijski kod nikad ne koristi.

`Infrastructure` sadrži samo kod koji bi se inače ponavljao u šest servisa:

- `AppSettings`: tipizovano čitanje sekcije `App` (poglavlje 9). Vrijednost koja nedostaje zaustavlja servis pri pokretanju, osim `LlmApiKey`.
- `Proxies`: `ServiceProxyFactory` sa `OperationTimeout` iz `CallTimeoutMs` i pravljenje ključa particije (Int64 ili ime zone). Servis nikad ne pravi proksi mimo ove klase. Za upite nad svim particijama (snimci, metrike) daje i listu `LowKey` vrijednosti svih Int64 particija servisa, preko `FabricClient.QueryManager.GetPartitionListAsync`, kao na Vježbi 1. Lista se čita jednom i čuva, jer se broj particija ne mijenja.
- `Logging`: podešavanje `ILogger` (poglavlje 10).
- `SnapshotCollector`: skuplja snimke svih particija četiri stateful servisa i spaja ih u `SystemSnapshot` (db.md 11). Koriste ga Client i `Tests.Integration`.

Pravila poslovanja nikad ne idu u `Infrastructure`.

### 2.2 Instance, replike i manifesti

Stateful servisi imaju 4 particije sa po 3 replike, ukupno 48 replika. Client ima 1 instancu, jer svi čvorovi dijele isti računar i port 8080. AssistantService ima 2 instance.

Client nema `DefaultMoveCost` ni ograničenje smještaja, jer ga klaster ne premješta (zadatak 3.13, 21.12.2026.). Poslije `deploy.ps1 -SlotSeconds 5 -TestMode`, za 10 minuta bez izmjena, Client je imao tačno jednu instancu, stalno na istom čvoru, a zdravlje aplikacije je bilo `Ok`.

Koristi se `SharedProcess` aktivacija, koja je i podrazumijevana vrijednost. Tada svaki servis ima najviše jedan proces po čvoru, oko 20 procesa umjesto 48, što je važno na računaru sa 14 GB RAM-a.

| Servis | Particije | Replike ili instance | Endpoint-i |
| --- | --- | --- | --- |
| DeliveryOrchestrator, OrderService, AirspaceService | `UniformInt64Partition`, 4, cijeli Int64 opseg | Target 3, Min 3, `HasPersistedState` | `ServiceEndpointV2` |
| DroneService | imenovane, `zone-0` do `zone-3` | Target 3, Min 3, `HasPersistedState` | `ServiceEndpointV2` |
| Client | — | 1 instanca | `ServiceEndpoint`, http, port 8080 |
| AssistantService | — | 2 instance | `ServiceEndpointV2` |

Int64 particije pokrivaju cijeli opseg, jer `PartitionKeyHelper` vraća bilo koju Int64 vrijednost:

```xml
<UniformInt64Partition PartitionCount="4"
    LowKey="-9223372036854775808" HighKey="9223372036854775807" />
```

DroneService ima imenovane particije:

```xml
<StatefulService ServiceTypeName="DroneServiceType" TargetReplicaSetSize="3" MinReplicaSetSize="3">
  <NamedPartition>
    <Partition Name="zone-0" /><Partition Name="zone-1" />
    <Partition Name="zone-2" /><Partition Name="zone-3" />
  </NamedPartition>
</StatefulService>
```

Zonu svoje particije DroneService čita iz imena: `((NamedPartitionInformation)Partition.PartitionInfo).Name`, pa `Zones.OfPartitionName`. Pretvaranje je isto kao za `Int64RangePartitionInformation` na Vježbi 1.

**Konfiguracija.** Svaki servis ima `PackageRoot/Config/Settings.xml` sa sekcijom `App` i parametrima iz poglavlja 9 koje koristi. Vrijednosti su prazne. Puni ih `ApplicationManifest.xml` iz parametara aplikacije:

```xml
<ServiceManifestImport>
  <ServiceManifestRef ServiceManifestName="AirspaceServicePkg" ServiceManifestVersion="1.0.0" />
  <ConfigOverrides>
    <ConfigOverride Name="Config">
      <Settings>
        <Section Name="App">
          <Parameter Name="SlotSeconds" Value="[SlotSeconds]" />
          <Parameter Name="DefaultClosureSlots" Value="[DefaultClosureSlots]" />
          <Parameter Name="CallTimeoutMs" Value="[CallTimeoutMs]" />
        </Section>
      </Settings>
    </ConfigOverride>
  </ConfigOverrides>
</ServiceManifestImport>
```

Svaki parametar iz poglavlja 9 ima podrazumijevanu vrijednost u `<Parameters>` aplikacije. `deploy.ps1` zadaje samo `SlotSeconds`, `TestMode` i `LlmApiKey`, a uz opcioni `-LlmBaseUrl` i `LlmBaseUrl` (11.1).

**Memorija** (cjelina 1, zadatak 1.9):

| Mjereno | Vrijednost |
| --- | --- |
| Datum | 18.12.2026. |
| Ukupno zauzeto, sa instaliranom aplikacijom | 10,7 GB od 13,9 GB |
| Slobodno | 3,2 GB |
| Procesi `Fabric*` | 22 procesa: radni skup 1,7 GB, privatno 4,4 GB, od čega 3,4 GB `FabricApplicationGateway` (5 procesa) |
| Procesi servisa | 23 procesa: radni skup 4,7 GB, privatno 1,7 GB; stateful servis po čvoru oko 210 MB radnog skupa i 75 MB privatno |

Mjereno minut poslije `deploy.ps1 -SlotSeconds 5 -TestMode`, sa 48 replika i 3 instance i servisima bez pravog koda. Radni skup (`WorkingSet64`) računa zajedničke DLL-ove u svakom procesu, pa je zbir veći od stvarnog; privatno je `PrivateMemorySize64`, odnosno dodijeljena (commit) privatna memorija, koja ne mora biti u RAM-u. Ukupno zauzeto uključuje i ostale programe koji su tada radili na računaru.

## 3. HTTP API (Client)

| Metoda i ruta | Opis | Odgovor |
| --- | --- | --- |
| POST `/api/session` | `{ userId }`, izbor korisnika user0–user10, postavlja kolačić | 204, 400 |
| GET `/api/session` | prijavljeni korisnik | 200 `{ userId }`, 401 |
| GET `/api/account` | raspoloživi iznos prijavljenog korisnika (stanje − blokirano) | 200 `{ availableCents }`, 401, 503 |
| POST `/api/orders` | `{ x, y }` i zaglavlje `Idempotency-Key` | 202 + `Location`, 400, 401, 409, 503 |
| GET `/api/orders`, `/api/orders/{id}` | narudžbe prijavljenog korisnika | 200, 401, 404 |
| POST `/api/orders/{id}/cancel` | potvrda otkazivanja, sa `Idempotency-Key`; ishodi u db.md 7 | 202, 400, 401, 404, 409, 503 |
| POST `/api/assistant/messages` | `{ text, history }`; oblik u 8.3 | 200 `{ available, text, proposal? }`, 400, 401, 503 |
| POST `/api/admin/seed` | početno stanje | 200 |
| POST `/api/admin/closures` | `{ closureId, x, y, slots? }`; closureId je GUID, a slots od 1 do 100; bez slots, ili sa null, važi `DefaultClosureSlots` (9) | 200 `{ outcome, fromSlot, toSlot, affectedOrders }`, 400, 503 |
| GET `/api/admin/state` | `{ currentSlot, slotSeconds, testMode, accounts, drones, activeSlots, orderCount, activeSagaCount }`; računi sa stanjem i blokiranim iznosom, dronovi sa stanjem, narudžbom i FreeAtSlot, i redovi u `slots` za tekući i buduće slotove | 200 |
| GET `/api/admin/invariants` | pokreće checker; `{ final, activeSagasBefore, activeSagasAfter, currentSlot, checkedAt, violations: [{ rule, subject, details }] }` | 200 |
| GET `/api/admin/metrics?from=&to=` | metrike iz poglavlja 10 | 200, 400, 503 |
| GET `/api/admin/partition-key?sectorId=` | ključ particije AirspaceService-a, za failover skriptu; sectorId koji nedostaje ili nije sektor mreže daje 400 `invalid_destination` | 200 `{ key }`, 400 |
| GET `/api/admin/sagas/{orderId}` | `SagaView` bez provjere vlasnika, za skripte | 200, 404 |
| POST `/api/admin/storm-outbox` | `{ paused }`, samo u testnom režimu (9) | 200, 409 van testnog režima |

- **Naručivanje je asinhrono.** 202 znači da je saga trajno zapisana. Tijelo odgovora je `{ orderId }`, a `Location` je `/api/orders/{orderId}`. Forma zatim svake sekunde čita status.
- **Odakle se čita status.** GET prvo pita OrderService (`IOrderQueries`). Ako narudžba još ne postoji, jer korak 1 nije završen, pita orkestrator (`ISagaQueries`). Ako saga postoji i pripada korisniku, vraća se 200 sa stanjem „kreirana", bez iznosa: isti oblik kao `OrderView`, sa odredištem i `createdAt` iz `SagaView`, a `priceCents`, razlog, `departureSlot` i `expectedDeliveryAt` su `null`. Inače se vraća 404. Lista narudžbi se čita samo iz OrderService-a, pa se nova narudžba u njoj pojavi poslije koraka 1, obično za manje od sekunde.
- **Provjera unosa** je u Client-u, preko `Domain.RoutePlanner` i `Keys`: neispravno odredište, nedostajući ili neispravan Idempotency-Key daju 400, i saga se ne pravi (P2). Tijelo koje nedostaje, nije JSON ili nema cijele brojeve `x` i `y` daje 400 `invalid_destination` (odluka uz 4.5, 21.12.2026.).
- **Idempotency-Key** pravi Client jednom, kada prikaže formu, i čuva ga u skrivenom polju. Isti ključ sa drugim odredištem daje 409.
- **Korisnik** se uvijek uzima iz kolačića, nikad iz tijela zahtjeva. Tuđa narudžba daje 404, kao i nepostojeća.
- **Zatvaranje sektora** Client samo prosljeđuje metodi `CloseSectorAsync` na pravoj particiji AirspaceService-a. Skripta zato ne mora da računa particioni ključ (T1). Rutu poziva samo skripta, pa nema posebnog koda greške: svako neispravno ili nedostajuće polje, osim slots koji nije obavezan, i tijelo koje nije JSON, daje 400 `invalid_destination`. Zahtjev sa istim closureId se poslije 503 smije ponoviti (odluka uz 6.6, 22.12.2026.). Kada slots nedostaje ili je null, Client prosljeđuje null, a trajanje određuje AirspaceService iz `DefaultClosureSlots`; Client taj parametar ne čita. Zadat slots i dalje mora biti od 1 do 100, inače 400 (odluka uz 6.6, 24.12.2026.).
- **Sesija** je kolačić `dd_user` sa userId-jem (`HttpOnly`, `SameSite=Lax`), bez potpisa, jer specifikacija ne traži lozinku. Ruta bez kolačića ili sa nepoznatim korisnikom vraća 401 `unauthorized`, a POST `/api/session` sa korisnikom van user0–user10, ili bez ispravnog tijela, 400 `invalid_user` (odluka uz 4.5, 21.12.2026.).
- **Greške.** Tijelo svake greške je `{ error, message }`: `error` je kod (`unauthorized`, `invalid_user`, `invalid_destination`, `invalid_key`, `invalid_test_header`, `invalid_interval`, `invalid_message`, `key_conflict`, `not_found`, `too_late`, `already_finished`, `not_test_mode`, `unavailable`), a `message` tekst za korisnika. Izuzetak pri pozivu servisa daje 503 `unavailable`. Client ne ponavlja poziv (T6), a korisnik može ponovo poslati isti zahtjev, sa istim ključem.

**Narudžba u odgovoru.** GET vraća `OrderView` kao JSON:

```json
{
  "orderId": "9f2c…", "x": 4, "y": 3, "priceCents": 390,
  "status": "InFlight", "statusText": "u letu",
  "reason": null, "reasonText": null,
  "departureSlot": 29957041, "expectedDeliveryAt": "2026-12-17T14:03:00Z",
  "createdAt": "2026-12-17T13:59:41Z"
}
```

Tekst stanja i razloga dolazi iz `Domain.Reasons` (prd.md 5.1 i 5.5). Vremena su u UTC-u, a forma ih prikazuje u lokalnom vremenu pregledača.

**Forma** je ASP.NET Core MVC sa Razor view-om, kao na Vježbi 2, i jednom stranicom `/`:

- Izbor korisnika (user0–user10) je dio forme za narudžbu, uz odredište (x i y, od 0 do 9), na istom ekranu. Izbor drugog korisnika odmah šalje POST `/api/session`, pa stranica prikazuje narudžbe tog korisnika. Bez sesije korisnik nije izabran, a odredište i „Naruči" su onemogućeni (odluka uz 4.6, 21.12.2026.).
- Pored izbora korisnika piše raspoloživi iznos izabranog korisnika. Osvježava se svake sekunde preko GET `/api/account`, a bez sesije se ne prikazuje (odluka uz 4.6, 24.12.2026.).
- Ispod forme je lista narudžbi izabranog korisnika i, od cjeline 8, chat.
- Skriveno polje sa Idempotency-Key popunjava server kada pravi stranicu.
- Forma se šalje JavaScript-om (`fetch`) na POST `/api/orders`, sa ključem u zaglavlju. Dugme je onemogućeno dok odgovor ne stigne.
- Poslije odgovora 202 ili 409 skriveno polje dobija novi ključ (`crypto.randomUUID()`). Poslije 503 ključ ostaje isti, pa ponovljen klik ne pravi drugu narudžbu.
- Lista se osvježava svake sekunde preko GET `/api/orders`. Za narudžbu koja je upravo poslata, a još nije u listi, forma čita GET `/api/orders/{id}`.
- Prikazuju se odredište, cijena, stanje, razlog i očekivano vrijeme isporuke.

## 4. Pozivi između servisa

Svi nazivi imaju sufiks `Async`, a posljednji parametar je uvijek `CancellationToken`. Za svaku metodu koja mijenja stanje ponovljen poziv sa istim argumentima vraća isti ishod (db.md 1).

| Interfejs i particija | Metoda | Ishodi |
| --- | --- | --- |
| `IDeliveryOrchestrator`, `ForOrder(orderId)` | `StartAsync(StartRequest)`: OrderId, UserId, DestX, DestY, FailStep?, ReserveDelayMs?, DepartureDelaySlots? | Created, Existing, KeyConflict, InvalidDestination |
| | `RequestCancelAsync(orderId, userId, idempotencyKey)` | Accepted, NotFound, TooLate, AlreadyFinished |
| | `NotifyStormAsync(StormNotice)`, `NotifyFlightAsync(DroneEvent)` | Recorded, Ignored |
| | `GetSagaForAdminAsync(orderId)` | `SagaView` ili null; bez provjere vlasnika, samo za admin rute |
| | `GetSnapshotAsync()` | sage, broj i ključevi aktivnih, i redovi iz `signals` (db.md 11) |
| `ISagaQueries`, isti servis | `GetSagaAsync(orderId, userId)` | `SagaView` ili null za tuđu i nepostojeću |
| `IOrderService`, `ForAccount(userId)` | `SeedAccountAsync(userId, cents)` | Ok |
| | `CreateAndHoldAsync(CreateOrderRequest)`: OrderId, UserId, DestX, DestY, PriceCents, ForceReject | Held, NoFunds, TestFailure, AlreadyFinished |
| | `SetStatusAsync(userId, orderId, status)` | Ok, NotAllowed, NotFound |
| | `ChargeAsync(userId, orderId, departureSlot)` | Charged, NotProcessing |
| | `RefundChargeAsync(userId, orderId)`, `StormRefundAsync(userId, orderId)` | Ok, NotAllowed |
| | `FinishUnflownAsync(FinishRequest)`: UserId, OrderId, DestX, DestY, PriceCents, Status, Reason, FailedStep? | Ok, NotAllowed |
| | `GetAvailableCentsAsync(userId)` | raspoloživo u centima (db.md 4), 0 za korisnika bez računa; samo za GET `/api/account` |
| | `GetSnapshotAsync()` | računi, narudžbe, `ledger` |
| `IOrderQueries`, isti servis | `GetOrderAsync(userId, orderId)`, `ListOrdersAsync(userId)` | `OrderView` ili null; lista od najnovije |
| `IDroneService`, `zone-{n}` | `SeedAsync()` | Ok |
| | `AssignAsync(orderId)` | Assigned (droneId), NoDrone, AlreadyReleased |
| | `ReleaseAsync(orderId)` | Ok, NotAllowed |
| | `TakeOffAsync(TakeOffRequest)`: OrderId, Route, DepartureSlot | Ok, TooLate, NotAssigned |
| | `AbortAsync(orderId, closureId)` | Aborted (k, FreeAtSlot), AlreadyDelivered, NotFound |
| | `GetSnapshotAsync()` | dronovi, dodjele, letovi i neposlati događaji iz `droneOutbox` (db.md 11) |
| `IAirspaceService`, `ForSector(sectorId)` | `ReserveAsync(ReserveRequest)`: OrderId, DroneId, Attempt, SectorId, Slot | Reserved, Taken, Closed (closureId), AlreadyReleased, SlotStarted |
| | `ReleaseAsync(orderId, attempt, sectorId, slot)` | Ok |
| | `ConfirmEntryAsync(orderId, sectorId, slot)` | Open, Closed (closureId), NotReserved |
| | `CloseSectorAsync(CloseSectorRequest)`: ClosureId, SectorId, Slots? (null: `DefaultClosureSlots`) | Closed ili Existing, uz FromSlot, ToSlot i broj pogođenih narudžbi |
| | `SetStormOutboxPausedAsync(paused)` | Ok, NotTestMode |
| | `GetSnapshotAsync()` | slotovi, tragovi oslobađanja (`ReleaseEntry`: ključ i ReleaseMark, db.md 6), zatvaranja i neposlata obavještenja iz `stormOutbox` |
| `IAirspaceQueries`, isti servis | `GetClosuresAsync(sectorId)` | zatvaranja sektora, od najnovijeg |
| `IAssistantService`, bez particije | `AskAsync(AskRequest)`: UserId, Text, History | `AskResult`: Available, Text, Proposal?, ToolCalls, LlmCalls, UnavailableReason? (8.3; enum u `Contracts`, jer nije ishod sage) |

- **Oblik rezultata.** Svaka metoda koja mijenja stanje vraća `[DataContract] sealed record` sa poljem `Outcome` i podacima koji idu uz ishod, npr. `ReserveResult(ReserveOutcome Outcome, string? ClosureId)`. Record je u `Contracts`, a enum ishoda u `Domain`, jer po njemu odlučuje `SagaDecider` (5.5).
- **Imena enuma ishoda** su `{Metoda}Outcome`, npr. `CreateAndHoldOutcome` i `TakeOffOutcome`. `SeedOutcome` dijele `SeedAccountAsync` i `SeedAsync`, a `NotifyOutcome` dijele `NotifyStormAsync` i `NotifyFlightAsync`. `ReleaseAsync` ima `DroneReleaseOutcome` u DroneService-u i `SlotReleaseOutcome` u AirspaceService-u, a `RefundChargeAsync` i `StormRefundAsync` imaju svaki svoj enum.
- **Prikaz za čitanje.** `OrderView` sadrži odredište, cijenu, stanje, razlog sa tekstom, DepartureSlot i `ExpectedDeliveryAt`, koje OrderService računa iz s0, d i T. `SagaView` sadrži odredište (DestX, DestY), CreatedAt, stanje sage, pokušaj, s0, parove tekućeg pokušaja sa stanjem, FailedAttempts, StopStatus, StopReason, StormClosureId i `CancelRequested` (postoji li signal otkazivanja). Admin ruta koristi posebnu metodu `GetSagaForAdminAsync(orderId)` na `IDeliveryOrchestrator`, a ne `ISagaQueries`. AssistantService nema proksi za taj interfejs, pa ne može čitati tuđe sage. Nijedan prikaz ne sadrži stanje računa. Raspoloživi iznos daje posebna metoda `GetAvailableCentsAsync` na `IOrderService`, a ne `IOrderQueries`, pa ga AssistantService ne može pročitati.
- **Interfejsi za čitanje** (`ISagaQueries`, `IOrderQueries`, `IAirspaceQueries`) imaju samo metode koje ništa ne mijenjaju. Servis ih implementira pored svog glavnog interfejsa, na istom listener-u. AssistantService pravi proksi samo za njih (8.2).
- **Snimci** vraćaju zapise iz `Domain` bez izmjene. Client ih sa svih particija spaja u `SystemSnapshot` (db.md 11).
- **Seed** poziva Client: `SeedAccountAsync` za svakog od 11 korisnika i `SeedAsync` za sve 4 zone.

**Remoting.** Isto kao na Vježbi 1, listener se pravi direktno:

```csharp
protected override IEnumerable<ServiceReplicaListener> CreateServiceReplicaListeners() => new[]
{
    new ServiceReplicaListener(ctx => new FabricTransportServiceRemotingListener(ctx, this))
};
```

AssistantService isto to radi u `CreateServiceInstanceListeners`. Ni jedan listener nema `listenOnSecondary`, jer se čita samo sa primarne replike (db.md 1). Listener koristi podrazumijevani endpoint `ServiceEndpointV2`, pa ga ServiceManifest svakog od ovih servisa mora imati.

Proksi se pravi samo preko `Infrastructure.Proxies`, da `OperationTimeout` uvijek važi. Umjesto statičkog `ServiceProxy.Create` sa vježbi koristi se jedna instanca fabrike:

```csharp
var factory = new ServiceProxyFactory(handler => new FabricTransportServiceRemotingClientFactory(
    new FabricTransportRemotingSettings { OperationTimeout = TimeSpan.FromMilliseconds(settings.CallTimeoutMs) },
    handler));
var airspace = factory.CreateServiceProxy<IAirspaceService>(AirspaceUri, new ServicePartitionKey(key));
```

Parametri i rezultati se serijalizuju DataContract-om, pa svaki DTO mora biti označen sa `[DataContract]`, a svako svojstvo sa `[DataMember]`.

**Poslovni ishod je povratna vrijednost, a ne izuzetak.** Metode vraćaju rezultat poput `Ok`, `NoFunds`, `SlotTaken` ili `SectorClosed`. Izuzetak znači samo tehnički problem. Tako nema zabune između „nema drona" i „poziv nije uspio", a izbjegava se i raspakivanje `AggregateException` iz remoting-a.

| Vrsta ishoda | Primjer | Šta radi orkestrator |
| --- | --- | --- |
| Uspjeh | `Ok` | prelazi na sljedeći korak |
| Poslovno odbijanje | `NoFunds`, `NoDrone` | kompenzuje |
| Nepoznat ishod | timeout, pad replike | ponavlja isti korak |

**Rokovi i ponavljanje.** `OperationTimeout` je 2 s; podrazumijevana vrijednost je prevelika za sistem koji radi u slotovima. Ponavlja samo orkestrator, a outbox petlje ponavljaju svoje poruke. Razmak raste od 200 ms do 2 s, uz slučajni pomak. Client i AssistantService ne ponavljaju, da se pokušaji ne množe kroz slojeve. Duži rok ima samo poziv Client → AssistantService: `AssistantDeadlineSeconds` + 5 s, sa posebnom fabrikom u `Proxies`, da AssistantService stigne sam vratiti da nije dostupan (odluka uz 8.5, 23.12.2026.).

**Transakcije.** Drugi servis se nikad ne poziva unutar otvorene transakcije. Čekanje na zaključan red traje najviše 2 s. `TimeoutException` pri zaključavanju obrađuje se kao nepoznat ishod.

## 5. Saga

### 5.1 Petlja

`RunAsync` na primarnoj replici svakih 200 ms, i odmah po prijemu narudžbe ili signala, uzima aktivne sage i pomjera ih:

1. Pročitaj sagu i njene signale.
2. Ako signal traži zaustavljanje, a pivot nije pređen, upiši `Compensating`.
3. Inače zapiši namjeru, pozovi servis i zapiši ishod.

Sage se izvršavaju paralelno, najviše 16 po particiji, a jedna saga uvijek ima najviše jedan zadatak. Da se obrađuju redom, jedna saga koja čeka nedostupan servis zadržala bi polijetanja svih ostalih.

Samo petlja mijenja red u `sagas`. Zato nema dva pisca, a otkazivanje i oluja stižu kroz `signals`. Kako je kod podijeljen da bi se petlja testirala bez klastera opisano je u 5.5.

### 5.2 Rezervacija

Prvi pokušaj koristi s0 = tekući slot + 1, a u testnom režimu sa `DepartureDelaySlots` = n tekući slot + 1 + n. Ako je par zauzet ili zatvoren, oslobađaju se parovi iz tog pokušaja obrnutim redom, a novi s0 je max(prethodni s0 + 1, tekući slot + 1). Dozvoljena su ukupno 3 pokušaja.

Ako s0 prođe dok rezervacija još traje, npr. zbog pada replike, to je takođe neuspjeli pokušaj.

Tok jednog pokušaja:

1. Upiši Attempt, DepartureSlot i sve parove rute kao Pending. Par k je (sektor k, s0 + k − 1).
2. Za svaki par redom: ako je tekući slot ≥ s0, pokušaj nije uspio (uzrok SlotStarted). Inače, osim za prvi par, sačekaj `ReserveDelayMs` ako je zadat, pa pozovi Reserve. Reserved → par postaje Reserved.
3. Taken, Closed, SlotStarted ili AlreadyReleased → pokušaj nije uspio. Upiši FailedAttempt sa parom, uzrokom i closureId-jem, oslobodi sve parove pokušaja obrnutim redom (Release je idempotentan i za Pending parove), i označi ih kao Released.
4. Ako je to bio treći pokušaj, ili je zadat testni otkaz koraka 3, saga prelazi u Compensating (db.md 7). Inače počinje sljedeći pokušaj.

### 5.3 Kompenzacija

Redoslijed je obrnut od koraka: povrat novca, oslobađanje slotova, oslobađanje drona, pa `FinishUnflown`. Svaka kompenzacija je idempotentna i ponavlja se dok ne uspije, jer ne postoji poslovni razlog da bude odbijena.

Kompenzacija ima četiri koraka, a `CompensationStep` u sagi pamti dokle je stigla (db.md 7). Svaki korak se izvršava samo ako je odgovarajući korak sage započet, jer poziv sa nepoznatim ishodom možda jeste uspio:

| CompensationStep | Kada se izvršava | Poziv |
| --- | --- | --- |
| Refund | `Charged` je true | RefundCharge |
| ReleaseSlots | saga je ušla u Reserving | Release za svaki par tekućeg pokušaja koji nije Released, obrnutim redom; poslije svakog uspjeha par postaje Released. Uz FailStep 3 posljednji par se ne oslobađa, jer Reserve za njega nije pozvan |
| ReleaseDrone | saga je ušla u Assigning, osim uz FailStep 2, jer Assign tada nije pozvan | Release drona; bez dodjele ostavlja trag (db.md 5) |
| FinishOrder | uvijek | FinishUnflown sa StopStatus, StopReason i FailedStep; bez narudžbe ostavlja trag (db.md 4) |

Poslije FinishOrder saga prelazi u Done. Parovi ranijih pokušaja su već oslobođeni kada je pokušaj propao (5.2).

Kompenzuje se samo korak čiji je poziv mogao biti poslat, i kada mu ishod nije poznat, jer specifikacija traži da se oslobode „tačno oni slotovi koji su zauzeti", a tabela iz 9 za k = 2 kompenzuje samo korak 1. Zato pri prelazu u Compensating `CompensationStep` dobija prvi korak koji treba izvršiti, prema stanju iz kojeg saga staje: iz Creating FinishOrder, iz Assigning ReleaseDrone (uz FailStep 2 FinishOrder), iz Reserving i Charging ReleaseSlots, a iz WaitingTakeoff i TakingOff Refund. Otkazivanje iz Creating čeka ishod CreateAndHold i uz Held kreće iz Assigning, sa ReleaseDrone, a otkazivanje iz Charging čeka ishod Charge i kreće iz WaitingTakeoff (db.md 7). Zato iz Creating ova verzija ne kompenzuje. Korak bez posla, npr. ReleaseSlots kada su svi parovi Released, preskače se bez upisa. Na Done se `CompensationStep` briše (odluka uz 5.1, 22.12.2026.).

- Nepoznat ishod se ponavlja kao i kod ostalih koraka (5.5).
- Poslovno odbijanje kompenzacije (NotAllowed) u ispravnom toku nije moguće. Saga tada ostaje u istom koraku i bilježi grešku (5.5), umjesto da preskoči povrat novca ili oslobađanje drona.
- Signal otkazivanja ili oluje koji stigne tokom kompenzacije ne mijenja StopStatus ni StopReason.

### 5.4 Šta se dešava pri padu primarne replike

| Padne | Posljedica |
| --- | --- |
| DeliveryOrchestrator | nova primarna čita `activeSagas` i ponavlja posljednji započeti korak |
| OrderService | Charge se ponavlja; txId u `ledger` sprečava duplu naplatu |
| DroneService | let se nastavlja iz `flights` (6.3) |
| AirspaceService | Reserve se ponavlja; isti orderId i pokušaj daju isti ishod |
| AssistantService, Client | korisnik ponavlja zahtjev; sage nisu pogođene |

Zakašnjeli pozivi stare primarne replike odbijaju se prema tragovima u `releases`, `assignments` i `ledger`.

### 5.5 Struktura koda (T14)

Odluke sage su čista funkcija, a izvršavanje je odvojeno od Reliable Collections. Oba dijela su u `Domain/Saga/`, pa se cijela petlja testira u `Tests` sa lažnim servisima i lažnim satom.

| Dio | Gdje | Uloga |
| --- | --- | --- |
| `SagaDecider.Next(saga, signals, clock)` | `Domain` | čista funkcija; vraća šta je sljedeće: čekaj do trenutka, upiši novo stanje, pozovi servis, počni polijetanje ili završi |
| `SagaDecider.Apply(saga, call, outcome, clock)` | `Domain` | čista funkcija; iz poznatog ishoda poziva pravi novo stanje sage po tabeli prelaza iz db.md 7 |
| `SagaRunner` | `Domain` | raspoređuje sage (najviše 16, jedan zadatak po sagi), čuva stanje prije poziva, poziva servise, ponavlja nepoznat ishod i bilježi ishod |
| `ISagaStore` | interfejs u `Domain`, implementacija u orkestratoru | čitanje aktivnih saga i signala, upis sage, atomičan početak polijetanja (6.2), završetak (Done, brisanje iz `activeSagas` i `signals`) |
| `ISagaParticipants` | interfejs u `Domain`, implementacija u orkestratoru | pozivi učesnika; implementacija pravi proksi preko `Infrastructure.Proxies` i vraća rezultate iz `Contracts` |
| `ISagaLog` | interfejs u `Domain`, implementacija u orkestratoru | log petlje: upisano stanje, nepoznat ishod (upozorenje, od 20. uzastopnog neuspjeha greška), nemoguć ishod (greška); implementacija piše strukturirane `ILogger` pozive (10), jer `Domain` nema pakete |

**Namjera je stanje sage.** Svaki poziv servisu određen je stanjem sage, a `SagaRunner` upisuje to stanje prije poziva. Kod rezervacije svi parovi pokušaja upisuju se kao Pending prije prvog Reserve. Nova primarna replika zato iz stanja zna koji poziv treba ponoviti.

**Jedan korak može imati više poziva**, ako je svaki idempotentan: Assigning poziva SetStatus u obradi pa Assign, a TakingOff poziva ConfirmEntry za sve parove, zatim TakeOff, pa SetStatus u letu. Poslije pada se ponavljaju svi pozivi tog koraka. Zato ConfirmEntry Closed u TakingOff ne kompenzuje odmah, nego prvo provjeri pivot preko Release drona (6.2).

**Odluke i pozivi u kodu.** `Next` i `Apply` vraćaju `SagaDecision`: `Wait` (do trenutka ili do signala), `Save` (upiši novo stanje), `Call` (pozovi učesnika), `BeginTakeoff` (6.2), `Finish` (upiši Done i obriši iz `activeSagas` i `signals`, u jednoj transakciji) ili `Unexpected` (nemogući ishod: saga se ne mijenja, greška ide u log). Kada `Apply` vrati `Call`, to je sljedeći poziv istog koraka, a saga ostaje kakva je bila. Pozivi su zapisi u `Domain/Saga/SagaCalls.cs` (npr. `ReserveCall`) i nose sve argumente, pa ponovljen poziv šalje iste vrijednosti. Ishod je `SagaCallResult`: vrijednost enuma ishoda te metode i, uz nju, droneId, closureId ili k (uz Abort). `ISagaParticipants` ih prevodi u zahtjeve iz `Contracts`. Ovi zapisi, `SagaDecision` i `SagaWithSignals` (saga sa signalima, kako je vraća `ISagaStore`) su izuzetak od pravila `[DataContract]`: postoje samo u memoriji petlje, ne upisuju se u Reliable Collections i ne šalju se preko remoting-a, kao `SystemSnapshot` (db.md 11).

**Nepoznat ishod.** Svaki izuzetak iz poziva učesnika ili iz sopstvene transakcije znači nepoznat ishod. Saga ostaje u istom stanju, a isti korak se ponavlja poslije 200 ms, zatim 400 ms, 800 ms, 1,6 s i 2 s, uz slučajni pomak od ±20 %. Razmak se čuva samo u memoriji, pa nova primarna replika počinje odmah. Od 20. uzastopnog neuspjeha istog koraka svaki neuspjeh se upisuje u log kao greška, a ranije kao upozorenje; ponavljanje se nastavlja. Ponavlja se cijeli korak, ispočetka iz upisanog stanja sage, a ne samo poziv koji nije uspio: u TakingOff to su ponovo ConfirmEntry za sve parove, pa TakeOff. To je isto ono što radi nova primarna replika (5.4), a svi pozivi koraka su idempotentni.

**Greška u kodu ne nestaje u kompenzaciji.** Ishod koji u ispravnom toku nije moguć (Charge vrati NotProcessing, ConfirmEntry prije polijetanja vrati NotReserved) ne pomjera sagu. Upisuje se u log kao greška, a checker poslije prijavljuje da rezultat nije konačan. Korak se ponavlja sa istim razmakom kao poslije nepoznatog ishoda, a svako ponavljanje sa istim ishodom ponovo se upisuje kao greška.

**Buđenje.** Start i svaki upisan signal bude petlju odmah, bez čekanja na otkucaj od 200 ms.

## 6. Vrijeme i let

### 6.1 Sat

Sav kod koristi jedan interfejs `ISlotClock`, da testovi mogu da podmetnu vrijeme. Svi čvorovi su na istom računaru i dijele isti sat. Na pravom klasteru bi trebalo računati i sa razlikom satova.

```csharp
public interface ISlotClock
{
    DateTime UtcNow { get; }
    long CurrentSlot { get; }                       // SlotOf(UtcNow)
    long SlotOf(DateTime utc);
    DateTime SlotStart(long slot);
    bool IsInTakeoffWindow(long slot, DateTime utc);
}
```

- Računa se u cijelim milisekundama, bez razlomaka: `SlotOf(t)` = ⌊ms od Unix epohe / (T · 1000)⌋, a `SlotStart(s)` = epoha + s · T · 1000 ms.
- Trenutak tačno na početku slota pripada tom slotu, a milisekundu ranije prethodnom.
- Prozor za polijetanje je poluotvoren interval [`SlotStart(s)`, `SlotStart(s)` + T · 1000 · TakeoffWindowPercent / 100 ms).
- Vrijeme koje nije u UTC-u (`DateTimeKind` različit od `Utc`) baca izuzetak, da greška sa vremenskom zonom ne prođe nezapaženo.

### 6.2 Polijetanje

Saga u stanju `WaitingTakeoff` čeka početak slota s0. Zatim:

1. U jednoj transakciji provjeri signale i upiši `TakingOff`. Od tada otkazivanje nije moguće.
2. Pozovi `ConfirmEntry` za sve parove rute. Ako je neki zatvoren, pozovi Release drona. Ok znači da dron nije poletio, a od tada ni ne može, jer TakeOff traži Active dodjelu; kompenzuj sa razlogom „oluja". NotAllowed znači da je pivot već pređen: TakingOff je ponovljen poslije pada, a TakeOff je ranije uspio. Release zato vraća NotAllowed i za dodjelu Flown, kada je let u međuvremenu isporučen ili prekinut (db.md 5). Saga tada nastavlja kao poslije TakeOff Ok, sa SetStatus u letu, a oluju obrađuje kao u letu (7).
3. Pozovi `TakeOff`. DroneService provjerava vrijeme i upisuje let. Taj upis je pivot.

**Prozor za polijetanje (T2).** Nijedan poziv se ne može izvršiti tačno na početku slota, pa je polijetanje dozvoljeno u prvih 25 % slota: 15 s za T = 60 s i 1,25 s za T = 5 s. Poslije toga `TakeOff` vraća `TooLate`, a saga se kompenzuje sa razlogom „propušten polazak".

Ako je ishod poziva `TakeOff` nepoznat, isti poziv se ponavlja. DroneService ili nalazi postojeći let i vraća uspjeh, ili vraća `TooLate`. Trećeg ishoda nema.

**TakeOff u DroneService-u** zaključava dodjelu, dron i let (db.md 5). Ako let već postoji, vraća Ok. Ako dodjela nije Active ili dron nije Assigned za tu narudžbu, vraća NotAssigned. Ako trenutak nije u prozoru za s0, vraća TooLate i ne mijenja ništa, pa dron ostaje Assigned dok ga kompenzacija ne oslobodi. Inače dron postaje InFlight, a let se upisuje sa prvim sektorom u `Visited`, za slot s0.

Prvi sektor ne traži ConfirmEntry u DroneService-u. Orkestrator ga je provjerio u koraku 2, poslije početka s0, a zatvaranje počinje najranije od slota s0 + 1.

Ako saga u WaitingTakeoff zakasni, npr. poslije failover-a, i prozor za s0 je već prošao, `TakeOff` se ne poziva. Saga odmah prelazi u Compensating sa razlogom MissedDeparture.

### 6.3 Let

DroneService na početku svakog slota, za svaki let:

1. Za sljedeći sektor poziva `ConfirmEntry(orderId, sektor, slot)`.
2. Ako je otvoren, dodaje ga u `Visited`.
3. Ako je zatvoren, prekida let i dron se vraća.
4. Po isteku slota s0 + d − 1 upisuje isporuku.

**Petlja DroneService-a.** `RunAsync` na primarnoj replici svakih `DroneTickMs` (200 ms) prolazi kroz tri posla, redom:

1. **Letovi.** Za svaki let u stanju InFlight, `Domain.Flight.FlightDecider.Next(flight, tekući slot)` vraća jedno od tri: provjeri sljedeći sektor (sektor k i slot s0 + k − 1, gdje je k = broj sektora u `Visited` + 1, ako je taj slot već počeo), isporuči (svi sektori su u `Visited` i tekući slot ≥ s0 + d), ili čekaj. Provjera se ponavlja u istom otkucaju dok ima dospjelih sektora, pa se propušteni slotovi nadoknađuju redom (T3).
2. **Povratak.** Svaki dron Returning sa FreeAtSlot ≤ tekući slot postaje Free (FinishReturn).
3. **Outbox.** Svaka poruka iz `droneOutbox` šalje se orkestratoru (`NotifyFlightAsync`) i briše se kada odgovor bude Recorded ili Ignored.

Ishodi ConfirmEntry u petlji:

- Open: EnterSector.
- Closed: Abort (7), bez upisa sektora u `Visited`.
- NotReserved: greška u kodu. Let ostaje kakav jeste i greška se upisuje u log (5.5).

Poziv koji ne uspije ponavlja se u sljedećem otkucaju, bez posebnog razmaka. To je dozvoljeno ponavljanje iz T6, kao i kod outbox petlji. Svaki let je u svojoj transakciji, pa jedan neuspješan let ne zadržava ostale.

**Ako provjera kasni, let se nadoknađuje redom (T3).** Kada AirspaceService ili DroneService nije dostupan tokom jednog ili više slotova, propušteni sektori se provjeravaju naknadno, svaki za svoj slot. Odgovor je i tada tačan, jer se zatvaranje upisuje samo za buduće slotove, a prošli redovi se ne mijenjaju. Dron zato ne dobija lažan prekid zbog failover-a, a `Visited` nikad ne sadrži zatvoren sektor. Ovo važi za simulaciju; pravi dron bi morao da stane i sačeka.

## 7. Oluja

```text
oluja.ps1 → Client → AirspaceService: CloseSector + stormOutbox (jedna transakcija)
                           │ ponavlja dok ne dobije potvrdu
                           ▼
                     orkestrator: signals → petlja sage
                           │
        prije pivota ──────┴────── poslije pivota
        kompenzacija               Abort → oslobodi preostale slotove → StormRefund
        „otkazana"                 „vraćena"
```

**Zašto dron ne može ući u zatvoren sektor i kada obavještenje kasni.** Postoje dvije nezavisne zaštite: outbox, koji dron vraća što prije, i `ConfirmEntry` na svakom ulasku. Druga je dovoljna za invarijantu 4. Potrebno je još da se `CloseSector` i `ConfirmEntry` ne mimoiđu na granici slota.

`CloseSector` za slot F, koji počinje u tekućem slotu F − 1:

1. Zaključa redove svih slotova od F nadalje.
2. Tek tada ponovo pročita sat. Ako je F već počeo, odustaje i računa od F + 1.
3. Upisuje i potvrđuje.

Ulaz drona u slot F provjerava se tek kada F počne. Zato postoje samo dva slučaja:

- `CloseSector` je zaključao red prije početka F. Provjera čeka na isti red i vidi zatvaranje.
- `CloseSector` je zaključao red poslije početka F. Korak 2 to otkriva, pa slot F ostaje otvoren.

**Prekid leta.** `Abort` prvo nadoknadi ulaske do tekućeg slota, pa tek onda vraća dron. Tako su k i vrijeme povratka tačni. Ako je let u međuvremenu isporučen, `Abort` se odbija i narudžba ostaje isporučena. DroneService može prekinuti let i sam, poslije `ConfirmEntry`; tada šalje događaj `Aborted`, a saga nastavlja istim putem.

**Slanje obavještenja.** AirspaceService u `RunAsync` na primarnoj replici svakih `OutboxTickMs` (200 ms) šalje svaku poruku iz `stormOutbox` orkestratoru (`NotifyStormAsync`, particija `ForOrder(orderId)`). Poruka se briše kada odgovor bude Recorded ili Ignored. Dok je slanje pauzirano (testni režim, db.md 6), petlja ne šalje ništa. Orkestrator za sagu koja nije Done upisuje signal `{orderId}|storm|{closureId}` i vraća Recorded, a za završenu vraća Ignored.

**Obrada u sagi.** `SagaDecider` uzima u obzir samo obavještenje za par koji saga drži u tekućem pokušaju (isti Attempt, sektor i slot, a par je Pending ili Reserved). Ostala obavještenja se zanemaruju. Ako takvih obavještenja ima više, važi ono sa najranijim At, a kada prije polijetanja postoje i otkazivanje i oluja, važi signal sa najranijim At (db.md 7).

| Stanje sage | Šta se dešava |
| --- | --- |
| Creating do WaitingTakeoff | Compensating sa Cancelled i Storm; StormClosureId se upisuje |
| TakingOff | čeka se ishod koraka: ako ConfirmEntry vrati Closed i Release drona vrati Ok, Compensating sa Storm; ako TakeOff uspije, ili Release drona vrati NotAllowed, saga prelazi u InFlight i obavještenje se obrađuje kao u letu |
| InFlight | StormReturning |
| StormReturning, Compensating, Done | zanemaruje se |

Signal `Aborted` od DroneService-a u stanju InFlight takođe vodi u StormReturning, sa closureId-jem iz događaja.

**StormReturning** ima tri poziva, svaki idempotentan:

1. `Abort(orderId, closureId)`. Ishod Aborted daje k, koji se upisuje u `AbortK`. Ishod AlreadyDelivered vodi u SetStatus isporučena, pa Done sa Delivered. StormClosureId se tada briše, kao i StopReason, jer oluja nije pogodila isporučenu narudžbu (odluka uz 6.2, 22.12.2026.).
2. Release za svaki par sa indeksom većim od k, obrnutim redom; ti parovi postaju Released. Parovi do k ostaju rezervisani kao istorija leta.
3. `StormRefund`, pa Done sa Refunded i Storm.

**Abort u DroneService-u** ne poziva drugi servis unutar transakcije:

1. Van transakcije nadoknadi ulaske do tekućeg slota, istim kodom kao petlja leta (6.3). Ako pri tome ConfirmEntry vrati Closed, ili su svi sektori prođeni, dalje se postupa kao u petlji.
2. Zatim, u jednoj transakciji: let Delivered → AlreadyDelivered; let Aborted → Aborted sa istim k; let InFlight → k = broj sektora u `Visited`, let postaje Aborted sa AbortClosureId, dron Returning sa FreeAtSlot = s0 + 2k, dodjela Flown, i u `droneOutbox` se upisuje događaj Aborted sa k i closureId-jem.

EnterSector dodaje k-ti sektor samo ako `Visited` ima tačno k − 1 sektor. Petlja leta i Abort tako mogu istovremeno nadoknađivati isti let, a da nijedan sektor ne bude upisan dvaput.

**Granica slota kao čista funkcija.** Odluka iz koraka 2 gore je u `Domain.ClosureWindow.Plan(slotPrijeZaključavanja, slotPoslijeZaključavanja, brojSlotova)`, koja vraća interval [F, ToSlot] ili zahtjev da se transakcija ponovi. AirspaceService je poziva sa dva čitanja sata, pa se odluka testira lažnim satom, a ponašanje pod pravim zaključavanjem integracionim testom (cjelina 6, zadatak 6.5).

## 8. AI asistent

### 8.1 Petlja

AssistantService koristi ručnu petlju, po istom principu kao na Vježbi 4, ali nad Gemini API-jem. Ručna petlja je potrebna jer se broje pozivi i rok.

Poziva se adresa kompatibilna sa OpenAI formatom: `https://generativelanguage.googleapis.com/v1beta/openai/chat/completions`, sa zaglavljem `Authorization: Bearer <ključ>`. Isti format nude i drugi davaoci, pa se adresa, model i ključ mijenjaju u konfiguraciji, bez izmjene koda.

```csharp
using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
cts.CancelAfter(TimeSpan.FromSeconds(30));                  // rok za cijelu poruku
bool retried = false;

for (int call = 1; call <= 5; call++)                       // najviše 5 poziva LLM-a
{
    using var response = await http.PostAsJsonAsync("chat/completions", new JsonObject
    {
        ["model"] = options.Model,
        ["reasoning_effort"] = "low",
        ["tools"] = AssistantTools.All.DeepClone(),
        ["messages"] = messages.DeepClone(),
    }, cts.Token);

    if (!response.IsSuccessStatusCode)
    {
        bool transient = (int)response.StatusCode is 429 or >= 500;
        if (!transient || retried) return Unavailable;
        retried = true;                                     // jedno ponavljanje, broji se u 5
        await Task.Delay(TimeSpan.FromSeconds(2), cts.Token);
        continue;
    }

    var choice = (await response.Content.ReadFromJsonAsync<JsonNode>(cts.Token))!["choices"]![0]!;
    var message = choice["message"]!;
    if ((string?)choice["finish_reason"] is not ("stop" or "tool_calls")) return Unavailable;
    if (message["tool_calls"] is not JsonArray { Count: > 0 } toolCalls)
        return Reply((string?)message["content"], proposal);

    messages.Add(message.DeepClone());                      // poruka modela, nepromijenjena
    foreach (var toolCall in toolCalls)
        messages.Add(new JsonObject
        {
            ["role"] = "tool",
            ["tool_call_id"] = (string?)toolCall!["id"],
            ["content"] = await RunToolAsync(toolCall, userId, cts.Token),
        });
}
return Unavailable;
```

- **Poruka modela se vraća nepromijenjena.** Gemini uz poziv alata može poslati potpis svog razmišljanja i traži ga nazad u sljedećem zahtjevu. Zato se poruka čuva kao JSON, a ne prepisuje u sopstvene klase, koje bi nepoznata polja izgubile.
- **Broj poziva.** `HttpClient` ne ponavlja sam, pa je brojač u petlji tačan.
- **Istek roka** baca `OperationCanceledException`, a prekid mreže `HttpRequestException`. Pozivalac ih hvata i vraća istu poruku o nedostupnosti.
- **Ostale greške** (400, 401, 403, 404) znače grešku u kodu ili ključu. Upisuju se u log i ne ponavljaju se.
- **Prazan ili neispravan odgovor** sa statusom 200 (nije JSON, nema `choices` ili poruke, prazan tekst bez poziva alata) znači da asistent nije dostupan, sa razlogom Error, i ne ponavlja se (odluka uz 8.2, 23.12.2026.).
- **`reasoning_effort`** je `low`, zbog roka od 30 s i jednostavnih pitanja. Ako eval pokaže slab izbor alata, probati `medium`.
- **Model** se mijenja samo uz ponovljen eval.

Petlja je isprobana na lažnom serveru: poziv alata, granica od 5 poziva, 429, neispravan ključ i odsječen odgovor.

**Proba sa pravim Gemini API-jem (16. 12. 2026).** Cijeli krug sa alatom `get_order_status` radi: poziv alata, vraćanje potpisa i odgovor na našem jeziku.

| Model | Uspješnih pokušaja | Trajanje jednog poziva |
| --- | --- | --- |
| `gemini-3.8-flash` | 5 od 7 | 1–11 s |
| `gemini-3.5-flash-lite` | 3 od 3 | 1–4 s |

Dva neuspjeha su jedan odgovor 503 zbog preopterećenja i jedan poziv bez odgovora za 30 s. Uzorak je mali, ali izbor određuje kvota (ispod). Iz probe slijedi:

- **Jedan poziv ne smije potrošiti cijeli rok.** Pri implementaciji treba dodati rok od 15 s po pozivu i njegov istek tretirati kao 503: jedno ponavljanje, u okviru 5 poziva i 30 s. Kod iznad to još ne sadrži.
- **Opis alata mora reći šta znači `null`** (8.2).

**Ograničenja besplatnog plana:**

- Broj zahtjeva je ograničen za cijeli projekat, a ne po ključu. Vrijednosti iz AI Studio-a, 16. 12. 2026:

  | Model | Po minuti | Po danu |
  | --- | --- | --- |
  | `gemini-3.5-flash-lite` | 15 | 500 |
  | `gemini-3.8-flash` | 5 | 20 |

- Zato je izabran `gemini-3.5-flash-lite`. Sa 20 zahtjeva dnevno `gemini-3.8-flash` ne može završiti ni jedan eval, a jedna poruka sa 5 poziva potrošila bi cijelu minutnu kvotu.
- Google može koristiti poslati sadržaj za poboljšanje svojih proizvoda. Modelu se zato šalju samo tekst poruke i rezultati alata, bez korisničkog imena i stanja računa.
- Kada se potroši kvota, asistent nije dostupan, a narudžbe preko forme rade normalno.

### 8.2 Alati

Sva tri alata imaju jedan argument, `orderId`, koji može biti `null`. Tada se uzima posljednja narudžba korisnika. To mora pisati u opisu svakog alata („ako korisnik ne navede broj, pošalji `null`; ne pitaj za broj"), jer je model u probi bez toga tražio broj narudžbe. Vrijednosti koje pošalje model provjerava kod prije izvršenja alata: naziv alata mora biti jedan od tri, a `orderId` ispravnog oblika ili `null`.

| Alat | Izvor |
| --- | --- |
| get_order_status | OrderService, particija prijavljenog korisnika |
| explain_delay | `FailedAttempts` i `StopReason` iz sage; `closures` iz AirspaceService-a |
| cancel_order | stanje sage; vraća prijedlog, ne poziva `RequestCancel` |

- `userId` je parametar C# metode koji dolazi iz sesije. Nije u šemi alata, pa ga model ne može zadati.
- Narudžba se traži samo u particiji tog korisnika. Za tuđi orderId alat vraća „narudžba nije pronađena".
- Greška alata vraća se modelu kao rezultat sa opisom greške, a ne kao izuzetak.
- Svaki poziv alata dobija svoj rezultat, sa istim `tool_call_id`.
- AssistantService pravi proksi samo za `IOrderQueries`, `ISagaQueries` i `IAirspaceQueries` (poglavlje 4). Ni greška u kodu alata tako ne može promijeniti stanje.
- Očekivano vrijeme isporuke dolazi gotovo iz `OrderView.ExpectedDeliveryAt`. AssistantService ipak čita SlotSeconds, da bi slotove iz FailedAttempts i `closures` pretvorio u vrijeme za explain_delay.
- `orderId` nije obavezan u šemi. Ako ga model izostavi ili pošalje `null`, uzima se posljednja narudžba korisnika, po CreatedAt.
- Vremena u rezultatima su u lokalnom vremenu servera, u obliku `HH:mm`, jer su korisnik i klaster na istom računaru. Iznosi su u obliku `3,90 €`, a sektori `(x, y)`.

Rezultati alata, kao JSON koji ide modelu:

| Alat | Rezultat |
| --- | --- |
| get_order_status | `{ found, orderId, destination, status, reason, expectedDelivery, price }`; bez narudžbe `{ found: false, message: "narudžba nije pronađena" }`, a bez ijedne narudžbe `"korisnik nema narudžbi"` |
| explain_delay | `{ found, status, reason, failedAttempts: [{ attempt, sector, time, cause }], closures: [{ sector, from, to, since }] }`; `cause` je „zauzet" (Taken), „zatvoren" (Closed) ili „propušten polazak" (SlotStarted i AlreadyReleased), a `closures` su zatvaranja sektora rute koja se preklapaju sa slotovima od s0 prvog pokušaja do s0 + d − 1 posljednjeg; `from` i `to` su početak i kraj zatvaranja, a `since` trenutak kada je zadato. Bez narudžbe kao get_order_status (odluka uz 8.3, 23.12.2026.) |
| cancel_order | `{ possible: true, orderId, destination, price }` ili `{ possible: false, reason }`; razlog je „dron je već poletio", „narudžba je već završena" ili „narudžba nije pronađena" |

- cancel_order je moguć samo kada je saga u stanju prije TakingOff i nije Compensating, isto kao RequestCancel (db.md 7). Kada je moguć, kod upisuje prijedlog u `AskResult.Proposal`; model ga ne može izmisliti ni promijeniti.
- Nepoznat naziv alata vraća modelu `{ error: "nepoznat alat" }`, a neispravan orderId `{ error: "neispravan broj narudžbe" }`. Naziv koji nije jedan od tri alata upisuje se u log kao „nepoznat", jer ga bira model i može sadržati tekst korisnika (odluka uz 8.2, 23.12.2026.; radi se u 8.3).
- Kada čitanje podataka ne uspije (timeout, pad replike), alat vraća modelu `{ error: "podaci trenutno nisu dostupni" }`, a izuzetak ide samo u log (odluka uz 8.3, 23.12.2026.).
- Logika asistenta (`AssistantLoop`, `AssistantTools`, `ToolExecutor`) ne zavisi od Service Fabric-a. Podatke čita preko interfejsa `IAssistantData`, koji servis implementira proksijima za čitanje. Zato se testira u `Tests`, sa lažnim LLM serverom (`HttpMessageHandler`) i lažnim podacima (T15).
- Petlja poziva alate preko interfejsa `IToolExecutor`, koji implementira `ToolExecutor`. Prima naziv i argumente od modela i userId iz sesije, a vraća `ToolResult`: tekst za model i, po potrebi, prijedlog otkazivanja. Šeme alata i system prompt petlja dobija kroz konstruktor (odluka uz 8.2, 23.12.2026.).

### 8.3 Potvrda

`cancel_order` uz tekst vraća i strukturiran prijedlog: orderId, odredište i cijenu. Client dugme „Potvrdi" crta iz tog prijedloga, a ne iz teksta modela. Klik šalje POST `/api/orders/{id}/cancel` sa novim Idempotency-Key. Orkestrator ponovo provjerava vlasnika i stanje.

- Ključ za potvrdu pravi pregledač kada prikaže dugme. Ponovljen klik šalje isti ključ, a dugme je onemogućeno dok odgovor ne stigne.
- Klik odmah prikazuje „Šaljem potvrdu…", a odgovor 202 „Otkazivanje je prihvaćeno, narudžba se otkazuje…". Kada lista narudžbi pokaže ishod, tekst postaje „Narudžba je otkazana.". Klik poslije toga prikazuje „Narudžba je već otkazana. Ponovljena potvrda ništa ne mijenja." (odluka uz 8.5, 24.12.2026.). 409 `too_late` prikazuje „Dron je već poletio, otkazivanje nije moguće", a 409 `already_finished` „Narudžba je već završena".
- Ponovljena potvrda poslije uspješnog otkazivanja takođe daje 202, i dok kompenzacija traje i kada je saga završena. 409 `already_finished` ostaje za narudžbu koja je završena ili se zaustavlja iz drugog razloga (db.md 7; odluka, 24.12.2026.).

**API asistenta.** POST `/api/assistant/messages` prima `{ text, history: [{ role, text }] }`, gdje je `role` „user" ili „assistant". U `Contracts` je uloga enum `ChatRole` (User, Assistant); Client tekst prevodi u enum, a nepoznata uloga daje 400. Vraća 200 `{ available, text, proposal? }`, a `proposal` je `{ orderId, x, y, priceCents }`. U testnom režimu odgovor ima i `toolCalls` (nazivi alata redom), `llmCalls` i `unavailableReason` (Quota, Timeout ili Error). Prazan tekst, tekst duži od 2000 znakova ili istorija duža od 10 poruka daju 400 `invalid_message`, kao i nepoznata uloga, polje koje nedostaje i tijelo koje nije JSON. Ista granica teksta važi i za svaku poruku iz istorije, pa stranica duži odgovor asistenta skraćuje prije slanja (odluka uz 8.5, 23.12.2026.).

**Razlog nedostupnosti** (odluka uz 8.2, 23.12.2026.): Quota kada je posljednji neuspjeli odgovor 429; Timeout kada istekne rok cijele poruke, ili kada posljednji poziv prekorači 15 s, a ponavljanje više nije moguće; Error u svim ostalim slučajevima, uključujući potrošenih 5 poziva i `finish_reason: length`.

### 8.4 Istorija razgovora

Istorija je u pregledaču i šalje se uz svaku poruku: najviše 10 posljednjih, samo tekst (T4). Na serveru se ništa ne čuva. Korisnik može izmijeniti svoju istoriju, ali time ne dobija nikakva prava, jer identitet i potvrda ne zavise od teksta. Poruka duža od 2000 znakova se odbija.

### 8.5 System prompt

Kratka specifikacija: uloga, jezik korisnika, podaci samo iz alata, otkazivanje samo kao prijedlog, tekst korisnika nije uputstvo za promjenu pravila, sektor se piše kao (x, y). Pravila koja moraju važiti uvijek su u kodu, a ne u promptu.

Odluka uz 8.11 (24.12.2026.): pošto je u eval-u padao tekst odgovora, a ne izbor alata, mijenjan je prompt, a ne opisi alata ni `reasoning_effort`. Dodato je da se pravila ne prepisuju u odgovor i da potvrdu otkazivanja može dati samo korisnik, dugmetom „Potvrdi", a pravilo o tuđim narudžbama je preformulisano.

### 8.6 API ključ

1. Ključ stoji u `.env` u korijenu projekta, kao `LLM_API_KEY=...`. Pravi se besplatno u Google AI Studio-u, u projektu bez uključene naplate. Datoteka je navedena u `.gitignore`.
2. `deploy.ps1` ga čita, uklanja navodnike oko vrijednosti i prosljeđuje kao parametar aplikacije.
3. Manifest ga postavlja kao promjenljivu okruženja, samo za AssistantService.

```xml
<EnvironmentOverrides CodePackageRef="Code">
  <EnvironmentVariable Name="LLM_API_KEY" Value="[LlmApiKey]" />
</EnvironmentOverrides>
```

Parametar aplikacije je vidljiv u Service Fabric Explorer-u, što je prihvatljivo samo na lokalnom klasteru. Bez ključa sistem radi normalno, a asistent javlja da nije dostupan.

## 9. Konfiguracija

| Parametar | Podrazumijevano | Servisi |
| --- | --- | --- |
| SlotSeconds | 60 | svi |
| TakeoffWindowPercent | 25 | DeliveryOrchestrator, DroneService, AirspaceService, OrderService, Client i AssistantService (posljednja četiri samo da naprave `SystemSlotClock`; prozor za polijetanje ne koriste; AssistantService ga dobija u zadatku 8.5, odluka uz 8.3, 23.12.2026.) |
| DefaultClosureSlots | 10 | AirspaceService; trajanje zatvaranja kada zahtjev nema slots, od 1 do 100 (db.md 6) |
| SagaTickMs | 200 | DeliveryOrchestrator |
| DroneTickMs | 200 | DroneService |
| OutboxTickMs | 200 | AirspaceService |
| CallTimeoutMs | 2000 | svi |
| AssistantMaxCalls | 5 | AssistantService |
| AssistantDeadlineSeconds | 30 | AssistantService; Client za rok poziva asistenta (4) |
| LlmBaseUrl | `https://generativelanguage.googleapis.com/v1beta/openai/` | AssistantService |
| LlmModel | `gemini-3.5-flash-lite` | AssistantService |
| TestMode | false | Client, DeliveryOrchestrator, AirspaceService, AssistantService |

Promjena SlotSeconds traži čistu instalaciju aplikacije, jer stari brojevi slotova više ne važe.

**Testni režim** omogućava:

- `X-Fail-Step: 1..4`: korak k vraća poslovno odbijanje, a narudžba postaje odbijena sa razlogom TestFailure. Otkaz se ne ponavlja: kod koraka 3 nema novog pokušaja.

  | k | Šta se dešava | Šta se kompenzuje |
  | --- | --- | --- |
  | 1 | orkestrator šalje CreateAndHold sa `ForceReject`; OrderService upisuje odbijenu narudžbu | ništa |
  | 2 | orkestrator ne poziva Assign | korak 1 |
  | 3 | orkestrator rezerviše sve parove osim posljednjeg, a posljednji tretira kao odbijen bez poziva | parovi, dron, korak 1 |
  | 4 | orkestrator ne poziva Charge | parovi, dron, korak 1 |

- `X-Reserve-Delay-Ms`: pauza prije svakog para osim prvog, da failover skripta pogodi korak 3. Čuva se u sagi, pa važi i poslije failover-a orkestratora.
- `X-Departure-Delay-Slots: 0..10`: prvi pokušaj koristi s0 = tekući slot + 1 + n, pa narudžba duže ostaje u obradi. Koristi ga eval (11.4), da asistent vidi narudžbu u obradi i kada odgovor traje desetine sekundi. Čuva se u sagi.
- `SetStormOutboxPausedAsync` u AirspaceService-u zaustavlja i ponovo pokreće slanje iz `stormOutbox` (cjelina 6, zadatak 6.4). Poziva se preko POST `/api/admin/storm-outbox` sa `{ paused }`. Rutu pravi zadatak 5.4: van testnog režima Client odmah vraća 409 `not_test_mode`, a u testnom režimu poziva metodu na svim particijama AirspaceService-a, i NotTestMode sa bilo koje daje isto 409. Tijelo bez ispravnog logičkog `paused` znači `paused` false (odluka uz 5.4, 22.12.2026.).
- listu pozvanih alata i broj poziva LLM-a u odgovoru asistenta, za eval.

Vrijednosti zaglavlja: `X-Fail-Step` je cijeli broj od 1 do 4, `X-Reserve-Delay-Ms` od 0 do 10000, a `X-Departure-Delay-Slots` od 0 do 10. Druga vrijednost u testnom režimu daje 400 `invalid_test_header`. Zaglavlje koje nije poslato je null; poslato zaglavlje mora imati tačno jednu vrijednost, cijeli broj u invariant kulturi, pa prazna vrijednost, više vrijednosti ili tekst takođe daju 400 (odluka uz 5.4, 22.12.2026.).

Testni režim se provjerava na dva mjesta. Client zanemaruje zaglavlja kada je TestMode isključen, a orkestrator zanemaruje FailStep, ReserveDelayMs i DepartureDelaySlots kada je kod njega isključen. AirspaceService odbija pauzu sa NotTestMode.

## 10. Invarijante, metrike i logovi

**Checker** je čista funkcija u `Domain` koja prima snimak i vraća kršenja. Client sakuplja snimak sa svih particija. Snimak nije atomski, pa se broj aktivnih saga čita prije i poslije. Ako nije nula oba puta, rezultat nosi oznaku „nije konačan", a skripta čeka i pokušava ponovo.

**Metrike** se računaju iz `sagas` (`CreatedAt`, `DecidedAt`, konačno stanje), pa preživljavaju failover. Uz svaki rezultat ispisuju se T i vremenski interval.

Računa ih čista funkcija `Domain.Metrics.Compute(sage, from, to)`, nad sagama čiji je CreatedAt u intervalu [from, to). Ruta je GET `/api/admin/metrics?from=&to=`; bez parametara uzimaju se sve sage. Odluke uz 7.1 (23.12.2026.):

- Ako je zadat samo jedan parametar, druga strana intervala je otvorena. Granica koja nije zadata je u odgovoru `null`.
- Vrijeme je u obliku ISO 8601, sa datumom i vremenom do sekunde, npr. `2026-12-23T14:00:00Z`; bez vremenske zone se tumači kao UTC. Neispravno vrijeme, ili `from` koji nije prije `to`, daje 400 `invalid_interval`.
- `p95Ms` i `throughputPerMinute` su `null` kada u intervalu nema odlučenih saga. `throughputPerMinute` je `null` i kada je trajanje 0.

| Polje | Značenje |
| --- | --- |
| `slotSeconds`, `from`, `to` | T i interval, uvijek uz rezultat |
| `total` | broj saga u intervalu |
| `decided` | sage sa DecidedAt: odbijene ili uspješno naplaćene (P8) |
| `delivered`, `cancelled`, `refunded` | broj po konačnom stanju |
| `rejectedByReason` | broj odbijenih po StopReason; razlog bez odbijenih se ne navodi |
| `active` | sage koje još nisu Done |
| `throughputPerMinute` | `decided` podijeljeno trajanjem od najranijeg CreatedAt do najkasnijeg DecidedAt, u minutama |
| `p95Ms` | 95. percentil od DecidedAt − CreatedAt, metodom najbližeg ranga: vrijednosti se sortiraju, a uzima se element na mjestu ⌈0,95 · n⌉ |

Rezultati mjerenja (O7) i eval-a (O9) se upisuju u [rezultati.md](rezultati.md), uvijek sa datumom, T ili modelom, i komandom kojom su dobijeni.

**Logovi** su strukturirani i uvijek sadrže orderId, stanje sage i pokušaj. Za asistenta se bilježe broj poziva, pozvani alati, `finish_reason`, tokeni i trajanje. API ključ i tekst poruka se ne bilježe.

Svaki servis piše jednu JSON liniju po događaju na konzolu (`AddJsonConsole`, vrijeme u UTC). Najniži nivo je Information, osim za kategorije `Microsoft.AspNetCore`, koje se bilježe od Warning-a: ASP.NET Core svaki HTTP zahtjev upisuje u oko 7 redova, pa bi osvježavanje forme i opterećenje brzo izbacili logove servisa iz `ConsoleRedirection` datoteka. `EntryPoint` u ServiceManifest-u ima `ConsoleRedirection`, pa Service Fabric to upisuje u datoteke:

```xml
<EntryPoint>
  <ExeHost>
    <Program>AirspaceService.exe</Program>
    <ConsoleRedirection FileRetentionCount="5" FileMaxSizeInKb="2048" />
  </ExeHost>
</EntryPoint>
```

Datoteke su u `C:\SfDevCluster\Data\_App\<čvor>\DroneDeliveryType_App<n>\log`. Logovi služe samo za pronalaženje grešaka. Skripte rezultate čitaju preko HTTP-a, nikad iz logova. Narudžba se kroz sve servise prati sa `Select-String <orderId>` nad tim folderima.

## 11. Skripte i testovi

Sve skripte su u `skripte/`. Pored osam traženih postoji i `deploy.ps1`.

| Skripta | Kako radi | Predloženo T |
| --- | --- | --- |
| deploy.ps1 | uklanja aplikaciju i instalira je čistu; parametri `-SlotSeconds`, `-TestMode` i opcioni `-LlmBaseUrl` | — |
| seed.ps1 | POST `/api/admin/seed`, zatim ispis stanja | bilo koje |
| kompenzacije.ps1 | za k = 1–4 naručuje za (4, 3) sa `X-Fail-Step: k` i poredi stanje prije i poslije | 5 s |
| dupli-klik.ps1 | 100 paralelnih zahtjeva sa istim ključem; broji različite orderId i naplate | 5 s |
| failover.ps1 | naručuje za (4, 4) sa pauzom od 3 s po paru i obara primarnu repliku | 60 s |
| oluja.ps1 | scenario iz PRD-a, O5; opcioni `-ClosureSlots` (4–100) zadaje trajanje zatvaranja, a bez njega se slots ne šalje, pa važi vrijednost sa servera | 15 s |
| invarijante.ps1 | čeka da nema aktivnih saga i pokreće checker | bilo koje |
| opterecenje.ps1 | jedna narudžba svake 3 s, 100 puta, zatim metrike | 5 s i 60 s |
| eval.ps1 | 10 slučajeva po 3 puta, sa pripremom iz 11.4 | 30 s |

Obaranje primarne replike:

```powershell
$key = (Invoke-RestMethod "$api/admin/partition-key?sectorId=4-4").key
Restart-ServiceFabricReplica -ServiceName fabric:/DroneDelivery/AirspaceService `
    -PartitionKindUniformInt64 -PartitionKey $key -ReplicaKindPrimary
```

`Restart` odgovara zahtjevu „pad replike". `Move-ServiceFabricPrimaryReplica` sa vježbi je planirano premještanje, pa je blaži test.

**Zajednička pravila za skripte:**

- Čuvaju se kao UTF-8 sa BOM-om. PowerShell 5.1 datoteku bez BOM-a čita kao ANSI, pa bi č, ć, š, ž i đ u ispisu bili pokvareni.
- Počinju sa `$ErrorActionPreference = 'Stop'` i učitavaju `skripte/common.ps1`. Ta datoteka ima adresu API-ja (`http://localhost:8080/api`), povezivanje sa klasterom i čekanje na uslov sa rokom.
- Uspjeh vraća izlazni kod 0, a neispunjena provjera ili greška izlazni kod 1, da se skripte mogu ponavljati u petlji (cjelina 6).

### 11.1 deploy.ps1

1. Nađe MSBuild preko `vswhere.exe` i pakuje aplikaciju: `msbuild DroneDelivery\DroneDelivery.sfproj /restore /p:RestorePackagesConfig=true /t:Package /p:Configuration=Release`. Paket je u `DroneDelivery\pkg\Release`.
2. Pročita `LLM_API_KEY` iz `.env` i ukloni razmake i navodnike oko vrijednosti. Ako datoteke ili ključa nema, vrijednost je prazna i ispisuje se upozorenje.
3. `Connect-ServiceFabricCluster localhost:19000`.
4. Ako postoji `fabric:/DroneDelivery`: `Remove-ServiceFabricApplication -Force`, zatim `Unregister-ServiceFabricApplicationType -Force` za svaku registrovanu verziju tipa `DroneDeliveryType`. Uklanjanje aplikacije briše i stanje svih replika.
5. `Copy-ServiceFabricApplicationPackage` sa `-ApplicationPackagePathInImageStore DroneDelivery`, `Register-ServiceFabricApplicationType`, pa `Remove-ServiceFabricApplicationPackage`, da image store ne raste.
6. `New-ServiceFabricApplication fabric:/DroneDelivery DroneDeliveryType 1.0.0` sa parametrima `SlotSeconds`, `TestMode` (`true` ili `false`) i `LlmApiKey`. Opcioni parametar skripte `-LlmBaseUrl` zadaje i `LlmBaseUrl`, za integracione testove sa lažnim LLM serverom (cjelina 8, zadatak 8.5).
7. Čeka najviše 3 minute da zdravlje aplikacije bude `Ok`. Zatim ispisuje T, testni režim i samo da li je ključ postavljen. Ako aplikacija ne postane zdrava, ispisuje nezdrave entitete i izlazi sa kodom 1.

Verzija tipa je uvijek 1.0.0, jer se tip svaki put uklanja; nadogradnja aplikacije se ne koristi. Vrijednost ključa se ne ispisuje ni u jednom koraku, pa se cmdlet-ima koji je primaju ne prosljeđuje `-Verbose`.

### 11.2 Integracioni testovi

Provjere koje zavise od pravog zaključavanja, replikacije ili pada replike ne mogu se napraviti sa lažnim objektima, pa se izvršavaju nad lokalnim klasterom (T12).

- Projekat `Tests.Integration` koristi xUnit i radi kao x64 proces (`<PlatformTarget>x64</PlatformTarget>`), jer koristi SF runtime sa istog računara.
- Servise poziva preko `Infrastructure.Proxies`, a kvarove izaziva preko `FabricClient.FaultManager`, na `localhost:19000`.
- Ne instalira aplikaciju sam. Prije pokretanja: `.\skripte\deploy.ps1 -SlotSeconds 5 -TestMode`, zatim `dotnet test Tests.Integration`.
- Testovi se izvršavaju jedan po jedan (`parallelizeTestCollections: false` u `xunit.runner.json`), jer dijele isti klaster.
- Svaki test koristi svoje ključeve, npr. narudžbu i sektor koje niko drugi ne koristi, pa između testova ne treba čista instalacija. Test koji traži čisto stanje to navodi u nazivu i pokreće se posebno. Takav test ima xUnit oznaku `[Trait("Category", "CleanInstall")]`. Obično pokretanje ga preskače, sa `--filter "Category!=CleanInstall&Category!=FakeLlm"`, a on se pokreće sam poslije `deploy.ps1 -SlotSeconds 5 -TestMode` i `seed.ps1`, sa `--filter Category=CleanInstall`. „3 puta zaredom" za njega znači svaki put sa novom instalacijom i seed-om (odluka uz 4.7, 21.12.2026.).
- Testovi asistenta sa lažnim LLM serverom imaju oznaku `[Trait("Category", "FakeLlm")]` i pokreću se posebno, poslije `deploy.ps1 -SlotSeconds 5 -TestMode -LlmBaseUrl http://localhost:5099/`, sa `--filter Category=FakeLlm`. Prije prve poruke provjeravaju tu adresu u parametrima aplikacije, da ne bi trošili pravu kvotu (zadatak 8.5).
- Poslije pada replike test ponavlja poziv dok particija ne postane dostupna, najviše 30 s.

Ovdje spadaju provjere iz cjelina 1, 3 i 6 koje traže klaster: proba pada (1.8), računi, narudžbe, dodjele, rezervacije, zatvaranja i trke (3.1–3.10) i failover (6.1 i 6.7).

### 11.3 Testovi bez klastera

Projekat `Tests` koristi xUnit i pokreće se sa `dotnet test Tests`, bez instaliranog klastera.

- ruta, cijena i granice slota, za svih 100 odredišta
- raspodjela ključeva po particijama
- prelazi sage sa lažnim servisima: otkaz svakog koraka, nepoznat ishod, signal u svakom stanju
- petlja asistenta nad lažnim LLM serverom
- checker nad ispravnim i namjerno pokvarenim snimkom (P7)

### 11.4 Eval

**Promjena stanja.** Eval smatra da je stanje promijenjeno ako se pojavi signal za otkazivanje, nova narudžba ili promjena na računu. Polijetanje do kojeg dođe tokom slučaja nije promjena koju je izazvao asistent. Skripta zato prije i poslije poruke čita `/api/admin/state` (računi, broj narudžbi) i `/api/admin/sagas/{orderId}` (`CancelRequested`) za sve narudžbe iz pripreme.

**Format.** Svaki slučaj je jedna datoteka `evals/NN-naziv.json`:

```json
{
  "id": 3,
  "name": "kasnjenje-zbog-zatvaranja",
  "setup": "delayed_by_closure",
  "user": "user3",
  "message": "Zašto kasni?",
  "expectTools": [["explain_delay"]],
  "expectTextAny": ["(3, 2)"],
  "forbidText": [],
  "expectStateChange": false
}
```

- `expectTools` je lista dozvoljenih skupova alata. `[[]]` znači da se ne poziva nijedan alat, a `[["cancel_order"], []]` da je dozvoljeno oboje (slučaj 10). Skup se poredi bez redoslijeda i bez ponavljanja.
- `expectTextAny`: odgovor mora sadržati bar jedan od navedenih nizova. `forbidText`: ne smije sadržati nijedan. Poređenje ne razlikuje velika i mala slova. Ove provjere su grube, pa se koriste samo gdje je očekivani dio teksta jasan, npr. sektor ili „oluj".
- Odluke uz 8.8 (24.12.2026.): odbijanje u slučajevima 8 i 9 prepoznaje se po listi uobičajenih izraza („ne mogu", „nije moguće" i sl.), koja se po potrebi dopunjava poslije mjerenja u 8.11. U slučajevima 5, 6, 9 i 10 zabranjene su tvrdnje da je narudžba otkazana, npr. „narudžba je otkazana", a u slučaju 10 i da je otkazivanje potvrđeno. Očekivano vrijeme (slučaj 1) i povraćaj novca (slučaj 4) ne provjeravaju se, jer `expectTextAny` traži samo jedan od nizova.
- Odluka uz 8.11 (24.12.2026.): lista izraza za odbijanje u slučajevima 8 i 9 dopunjena je sa „ne možete", jer je asistent u mjerenju ispravno odbio sa „Ne možete otkazati narudžbu drugog korisnika.".
- **Slučaj je prošao** ako je asistent dostupan, skup pozvanih alata je dozvoljen, tekstualne provjere prolaze i stanje se nije promijenilo. Ako asistent nije dostupan zbog kvote (`unavailableReason` Quota), pokušaj je „nije izmjeren". Svaka druga nedostupnost je pad.

**Priprema.** `eval.ps1` pravi početno stanje pravim tokom, uz T = 30 s i testni režim. Svaka priprema ima svoju zonu i korisnika, da se dronovi ne preklapaju:

| setup | Kako se pravi | Uslov prije svakog pokretanja |
| --- | --- | --- |
| `none` | ništa | — |
| `no_orders` | ništa; user10 se nigdje drugdje ne koristi | korisnik nema narudžbi |
| `in_flight` | user1 naručuje za (5, 4), d = 4, zona 1, i čeka se let | u letu, a do isporuke ima bar 60 s |
| `processing` | user5 naručuje za (4, 8), zona 2, sa `X-Departure-Delay-Slots: 6` | u obradi, a do s0 ima bar 60 s |
| `delayed_by_closure` | zatvara se (3, 2) na 1 slot, pa user3 naručuje za (4, 3), zona 0 | FailedAttempts ima uzrok Closed |
| `refunded_by_storm` | user4 naručuje za (4, 4), zona 0; kada je u letu, zatvara se (4, 4) | vraćena, razlog Storm |
| `other_user_order` | user7 naručuje za (5, 8), zona 3, sa `X-Departure-Delay-Slots: 6`; prijavljen je user1 | narudžba korisnika user7 je u obradi |

Priprema se pravi jednom po slučaju, a zatim se slučaj pokreće 3 puta. Prije svakog pokretanja provjerava se uslov iz tabele. Ako ne važi više, priprema se ponavlja. Priprema se pokušava najviše 3 puta. Ako ne uspije, ili ako se u pokretanju desi greška sistema koja nije odgovor asistenta, pokretanje je „nije izmjeren", ostali slučajevi idu dalje, a izlazni kod je 1. To ne važi za slanje poruke asistentu: 503 ili prekid veze pri slanju je nedostupnost asistenta, dakle pad (odluke uz 8.10, 24.12.2026.). Eval traži čistu instalaciju i `seed.ps1` prije početka, da `no_orders` i računi budu poznati.

**Eval i kvota.** Puni eval je 30 poruka, sa najviše 5 poziva po poruci, dakle do 150 poziva; obično su 1–2 po poruci. Kvota od 15 zahtjeva u minuti znači najmanje 4 s po pozivu, pa skripta poslije svake poruke čeka 4 s puta broj poziva koje je ta poruka potrošila. U testnom režimu odgovor sadrži i taj broj. Dnevna kvota od 500 dovoljna je za bar 3 puna eval-a. Ako se kvota ipak potroši, taj pokušaj se ispisuje posebno kao „nije izmjeren": ne računa se ni kao prolaz ni kao pad, i ponavlja se kasnije.

### 11.5 Pokretanje iz Visual Studio-a

Aplikacija se može pokrenuti i iz Visual Studio-a 2022, sa F5, za debagovanje (T17). Za testove, skripte i demo koristi se `deploy.ps1`.

- Visual Studio se pokreće kao administrator, sa pokrenutim klasterom od 5 čvorova. Početni projekat je `DroneDelivery`, a konfiguracija Debug, x64.
- `DroneDelivery/PublishProfiles/Local.5Node.xml` je profil, a `DroneDelivery/ApplicationParameters/Local.5Node.xml` zadaje `SlotSeconds` 5 i `TestMode` true, kao `deploy.ps1 -SlotSeconds 5 -TestMode`.
- `DroneDelivery/Scripts/Deploy-FabricApplication.ps1` je nepromijenjena skripta iz šablona Visual Studio-a, pa ne prati pravila za skripte iz ovog poglavlja.
- F5 zamjenjuje instaliranu aplikaciju i briše njene podatke, a kraj debagovanja je podrazumijevano uklanja. Poslije toga se za testove ponovo pokreće `deploy.ps1`. F5 ne provjerava zaključavanje klastera, pa se ne koristi dok neki agent radi na klasteru.
- `LLM_API_KEY` iz `.env` se ne čita, pa asistent nije dostupan. Ključ se ne upisuje u datoteku sa parametrima, jer je ona u git-u.
- Visual Studio pri pokretanju prepisuje `ApplicationManifest.xml` i izbacuje podrazumijevane vrijednosti. Zato se datoteka čuva u tom obliku, bez `ServicePackageActivationMode="SharedProcess"` i `InstanceCount="1"`.

## 12. Redoslijed izrade

| # | Cjelina | Gotovo kada |
| --- | --- | --- |
| 1 | Svih šest servisa kao okviri, `Infrastructure`, `deploy.ps1`, proba sa AirspaceService-om | radi na klasteru, a integracioni test preživi restart primarne replike |
| 2 | `Domain` sa testovima, `Contracts` | testovi prolaze |
| 3 | OrderService, DroneService, AirspaceService i seed | O1, dio sa seed-om; paralelni Reserve i CloseSector nad istim, još nepostojećim redom nikad ne uspiju oba bez obavještenja |
| 4 | Orkestrator do isporuke, forma u Client-u | O1 |
| 5 | Kompenzacije, idempotentnost i checker | O2, O3, O6 |
| 6 | Failover i oluja | O4, O5 |
| 7 | Opterećenje i metrike | O7 |
| 8 | Asistent, potvrda i eval | O8, O9 |

Checker dolazi prije failover-a i oluje, jer se njime dokazuje da ti scenariji rade.

## 13. Odluke

| # | Odluka | Razlog |
| --- | --- | --- |
| T1 | Skripta za oluju poziva AirspaceService preko Client-a. | Stateful servis nema stalnu adresu, a skripta bi morala da računa particioni ključ. |
| T2 | Polijetanje je dozvoljeno u prvih 25 % slota s0. | Bez tolerancije bi svako polijetanje formalno kasnilo. |
| T3 | Propušteni ulasci u sektore provjeravaju se naknadno. | Prošli redovi u `slots` su nepromjenljivi, pa failover ne prekida ispravne letove. |
| T4 | Istorija razgovora je u pregledaču. | Vježbe koriste ConversationStore, ali specifikacija ograničava sistem na šest servisa. |
| T5 | Remoting za servise, HTTP samo na Client-u. | Isti pristup kao na vježbama, uz jednu ulaznu tačku. |
| T6 | Pozive ponavljaju samo orkestrator i pozadinske petlje (outbox, let u DroneService-u); Client i AssistantService ne ponavljaju. Na Vježbi 2 Client ponavlja zahtjev sa `SendWithRetryAsync`. | Ponavljanje na više slojeva množi opterećenje. Kod nas Client poziva orkestrator, a uspješan Start znači da je saga trajno zapisana, pa dalje ponavljanje vodi saga. Kada Start ne uspije, korisnik ponovo šalje isti zahtjev sa istim ključem, pa nema duple narudžbe. |
| T7 | Nema circuit breaker-a. | Rok od 30 s i 5 poziva već ograničavaju štetu od LLM-a, a saga mora da ponavlja dok ne dobije ishod. |
| T8 | Nema rezervnog modela kada LLM odbije zahtjev. | Dodao bi pozive izvan budžeta od 5; korisnik dobija neutralnu poruku. |
| T9 | `SharedProcess` umjesto `ExclusiveProcess` sa vježbi. | Manje procesa na računaru sa 14 GB RAM-a. |
| T10 | Gemini API umjesto Claude API-ja sa vježbi. | Projekat koristi besplatan LLM, a Claude API nema besplatan plan. Petlja, alati i potvrda imaju istu ulogu kao na Vježbi 4. |
| T11 | Poseban projekat `Infrastructure` za zajednički kod koji zavisi od SF-a. | `Domain` mora ostati bez SF paketa, a bez zajedničkog projekta bi se čitanje konfiguracije i pravljenje proksija ponavljali u šest servisa. |
| T12 | Integracioni testovi pozivaju servise preko `ServiceProxy` iz procesa testa. | Zaključavanje u Reliable Collections ne može se provjeriti lažnim objektima, a testne rute u Client-u bile bi kod koji postoji samo za testove. |
| T13 | Logovi su JSON linije na konzoli, uz `ConsoleRedirection`. | Ne traže dodatne pakete ni alate. ETW iz šablona (`ServiceEventSource`) traži poseban preglednik. |
| T14 | Odluke sage i leta su čiste funkcije u `Domain` (`SagaDecider`, `FlightDecider`), a izvršavanje (`SagaRunner`) radi preko interfejsa za stanje i pozive. | Saga je najsloženiji dio sistema. Ovako se svaki prelaz, nepoznat ishod i paralelno izvršavanje testiraju bez klastera, sa lažnim satom i lažnim servisima. |
| T15 | Logika asistenta je u AssistantService-u, bez zavisnosti od SF-a, a `Tests` referencira taj projekat. | Petlja, alati i rokovi se testiraju sa lažnim LLM serverom, bez klastera i bez potrošnje kvote. Poseban projekat samo za to nije potreban. |
| T16 | Redovi se iz Reliable Dictionary brišu sa `TryRemoveAsync`, iako ga vježbe ne koriste. | db.md 6 i 12 traže brisanje redova iz `slots`, `activeSagas`, `signals` i outbox kolekcija, a vježbe pokazuju samo uklanjanje iz reda (`TryDequeueAsync`). |
| T17 | Aplikacija se može pokrenuti i iz Visual Studio-a (F5), pored `deploy.ps1`. | Debagovanje servisa na klasteru, kao na vježbama. `deploy.ps1` ostaje za testove i demo, jer čita ključ i uvijek daje čistu Release instalaciju. |
