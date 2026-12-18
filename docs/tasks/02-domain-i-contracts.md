# 2. Domain i Contracts

**Cilj:** sva pravila koja ne zavise od Service Fabric-a, sa testovima koji se izvršavaju bez klastera, i svi tipovi preko kojih servisi razgovaraju.

**Zavisi od:** 1. **Dokumenti:** [prd.md](../prd.md) 4, 5 i 7; [db.md](../db.md) 2, 3, 4–7 i 11; [tech.md](../tech.md) 2.1, 4 i 6.1.

## Zadaci

- [x] **2.1 Svijet i sektori.** `World`, `Sector` i `Zones` (tech.md 2.1).
  Provjera:
  - svaka zona ima 25 sektora, a baza svake zone je u toj zoni
  - `Sector.Id` i parsiranje daju isti sektor za svih 100 sektora
  - `"10-0"`, `"a-1"`, `"4_3"` i prazan niz se ne parsiraju
  - droneId-jevi zone 0 su `z0-d1`, `z0-d2` i `z0-d3`
- [ ] **2.2 Slot i sat.** `ISlotClock` i `SystemSlotClock` po tech.md 6.1. `FakeSlotClock` u `Tests` zadaje se tačnim trenutkom.
  Provjera, za T = 60 s i T = 5 s:
  - trenutak tačno na početku slota je u tom slotu, a milisekundu ranije u prethodnom
  - prozor za polijetanje obuhvata početak slota i milisekundu prije svog kraja, ali ne i sam kraj (15 s, odnosno 1,25 s)
  - `DateTime` koji nije u UTC-u baca izuzetak
- [ ] **2.3 Ruta, cijena i let.** `RoutePlanner` i `FlightMath`.
  Provjera:
  - za svih 100 odredišta: 4 su odbijena sa BaseSector, a za ostala je d od 1 do 4, ruta kreće iz susjednog sektora baze i završava na odredištu
  - (−1, 0) i (10, 3) su odbijeni sa OutOfGrid
  - (4, 3) daje zonu 0, rutu (3, 2), (4, 2), (4, 3) i 390 centi
  - za s0 = 29957041 i d = 3: posljednji slot leta je …043, slobodan od …047, a prekid u drugom sektoru daje …045, kao u db.md 10
- [ ] **2.4 Ključevi.** `Keys` i `PartitionKeyHelper` po db.md 2 i 3, uz `PartitionIndex(key, 4)` za opseg cijelog Int64.
  Provjera:
  - `ForSector("4-3")` je `-535634175959103844`
  - raspodjela 100 sektora je 33, 25, 24, 18, a rute na više particija su 71 od 80
  - (3, 2) i (4, 2) su na istoj particiji, a (4, 3) na drugoj
  - orderId ima 32 mala heksadecimalna znaka, isti ulaz uvijek daje isti orderId, a drugi korisnik sa istim ključem drugi
  - slotKey za slot 29957043 je `4-3|000029957043`
  - Idempotency-Key od 65 znakova, sa razmakom ili prazan se odbija
- [ ] **2.5 Zapisi i enumi.** Svi zapisi iz db.md 4–7 u `Domain`, kao `[DataContract] sealed record` sa `init` svojstvima i nizovima `T[]`. Enumi: OrderStatus, SagaState, DroneStatus, AssignmentState, FlightState, PairState, LedgerType, StopReason i ostali iz db.md, i svi enumi ishoda iz tech.md 4 (npr. `ReserveOutcome`), jer ih koristi `SagaDecider` (tech.md 5.5).
  Provjera: svaki zapis, popunjen vrijednostima koje nisu podrazumijevane, prolazi kroz `DataContractSerializer` i nazad. Poređenje je po vrijednosti svih svojstava, uključujući elemente nizova.
- [ ] **2.6 Prelazi i razlozi.** `OrderTransitions`, `SagaTransitions` i `Reasons`.
  Provjera:
  - za narudžbu: svi prelazi iz prd.md 5.2 su dozvoljeni, a svi ostali parovi stanja odbijeni
  - za sagu: isto, po tabeli prelaza iz db.md 7
  - svaki StopReason dozvoljava samo konačna stanja iz prd.md 5.5, a tekst za TestFailure sa korakom 3 je „testni otkaz koraka 3"
- [ ] **2.7 Contracts.** Svi interfejsi, zahtjevi, rezultati, prikazi i enumi ishoda iz tech.md 4, uključujući `ISagaQueries`, `IOrderQueries` i `IAirspaceQueries`. `IProbeService` iz cjeline 1 ostaje do cjeline 3.
  Provjera, test refleksijom nad `Contracts` i `Domain`:
  - svaki tip sa `[DataContract]` je `sealed record`, a svako njegovo javno svojstvo ima `[DataMember]`
  - svaka metoda interfejsa vraća `Task` ili `Task<T>`, ime joj završava sa `Async`, a posljednji parametar je `CancellationToken`
  - interfejsi za čitanje nemaju nijednu metodu iz glavnih interfejsa
### Checker (db.md 11)

Svako pravilo je u svojoj klasi u `Domain/Invariants/`, a `InvariantChecker` ih samo poziva redom. Zato 2.8b i 2.8c mogu da rade dva agenta istovremeno, bez izmjene iste datoteke.

- [ ] **2.8a Snimak i builder.** `SystemSnapshot`, `Violation`, `ViolationRule` i `InvariantChecker` sa listom pravila, za sada praznom, i oznakom da li je rezultat konačan. U `Tests` napraviti `SnapshotBuilder` koji pravi ispravne snimke za tipične ishode:
  - isporučena
  - odbijena u svakom od koraka 1–4
  - otkazana poslije naplate
  - vraćena poslije oluje
  - saga u toku

  Snimak je ispravan ako `ledger`, iznosi, dronovi, letovi i slotovi odgovaraju jedni drugima.
  Zavisi od: 2.3, 2.4, 2.5.
  Provjera:
  - snimak isporučene narudžbe za (4, 3) ima iste vrijednosti kao red 6 u db.md 10
  - snimak sa aktivnom sagom ima oznaku „nije konačan", a bez nje je konačan
- [ ] **2.8b Pravila 1, 2 i 4.** `SlotConflictRule`, `DroneStateRule` i `ClosedSectorRule`.
  Zavisi od: 2.8a.
  Provjera:
  - svaki ispravan snimak iz `SnapshotBuilder`-a daje 0 kršenja ovih pravila
  - za svaki uslov ovih pravila iz tabele „Tačna pravila" postoji pokvaren snimak, koji prijavljuje upravo to pravilo, sa narudžbom, dronom ili slotKey u Subject (P7)
- [ ] **2.8c Pravilo 3 i dodatna pravila.** `MoneyRule`, `DanglingSlotRule` i `DroneOfFinishedSagaRule`.
  Zavisi od: 2.8a.
  Provjera: isto kao u 2.8b, za ova tri pravila. Posebno: snimak u kojem postoje i Refund i StormRefund za istu narudžbu, i snimak sa računom čiji se Balance ne slaže sa `ledger`.

Kada su gotovi 2.8b i 2.8c, svi ispravni snimci daju 0 kršenja svih pravila zajedno.

## Gotovo kada

- `dotnet test Tests` prolazi bez pokrenutog klastera.
- `Domain` nema referencu na Service Fabric pakete.

## Napomena

Logika sage i servisa nije u ovoj cjelini. Ovdje su samo pravila koja ona koriste, da se u cjelinama 3–6 ne izmišljaju usput.
