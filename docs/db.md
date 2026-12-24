# Model podataka: dostava dronovima

Ovaj dokument opisuje šta svaki servis trajno čuva, pod kojim ključem i šta se mijenja u jednoj transakciji. Pravila poslovanja su u [prd.md](prd.md), a komunikacija, tajmeri i oporavak u [tech.md](tech.md).

## 1. Osnovna pravila

Sistem nema zajedničku bazu. Stanje je u Reliable Collections unutar četiri stateful servisa, a svaki servis mijenja samo svoje podatke.

1. **Transakcija važi unutar jedne particije.** Može obuhvatiti više kolekcija, ali ne više particija ni servisa. Sve preko te granice rješava saga.
2. **Svaka izmjena je idempotentna.** Ponovljen poziv prepoznaje se po ključu koji je već zapisan i vraća isti ishod.
3. **Namjera se zapisuje prije poziva drugom servisu.** Tako nova primarna replika zna šta je možda već urađeno.
4. **Poslije poziva sa nepoznatim ishodom ponavlja se isti korak.** Kompenzacija počinje tek kada je ishod poznat.
5. **Vrijednosti se ne mijenjaju u mjestu.** Pravi se nova instanca i upisuje sa `SetAsync`. Izmjena pročitanog objekta zaobišla bi transakciju i replikaciju.
6. **Čita se samo sa primarne replike.** Sekundarne mogu kasniti.

## 2. Particije

| Servis | Šema | Ključ | Kolekcije |
| --- | --- | --- | --- |
| DeliveryOrchestrator | Int64 opseg, 4 particije | hash(orderId) | `sagas`, `signals`, `activeSagas` |
| OrderService | Int64 opseg, 4 particije | hash(userId) | `accounts`, `orders`, `ledger` |
| DroneService | imenovane: `zone-0` do `zone-3` | zoneId | `drones`, `assignments`, `flights`, `droneOutbox` |
| AirspaceService | Int64 opseg, 4 particije | hash(sectorId) | `slots`, `releases`, `closures`, `stormOutbox` |

Svi imaju TargetReplicaSetSize = 3, MinReplicaSetSize = 3 (preporuka sa vježbi za novac) i trajno stanje na disku. Upis potvrđuje većina, pa particija prima upise i dok se pala replika obnavlja. Client i AssistantService nemaju trajno stanje.

**Heš.** Koristi se `PartitionKeyHelper` sa vježbi: 64-bitni FNV-1a sa završnim miješanjem bitova (fmix64), preko cijelog Int64 opsega. Ulaz ima prefiks vrste ključa: `sector:4-3`, `account:user1`, `order:9f2c…`.

- `string.GetHashCode()` nije upotrebljiv, jer u .NET-u daje drugu vrijednost u svakom procesu.
- Završno miješanje je obavezno. Simulacija za svih 100 sektora i 80 ruta dužih od jednog sektora:

| Heš | Sektora po particiji | Rute na više particija |
| --- | --- | --- |
| FNV-1a sa miješanjem | 33, 25, 24, 18 | 71 od 80 |
| FNV-1a bez miješanja | 0, 80, 20, 0 | 0 od 80 |

Ruta do vruće tačke (4, 3) koristi dvije particije: (3, 2) i (4, 2) su na jednoj, a (4, 3) na drugoj.

Kod iz Vježbe 1, sa prefiksima za ovaj projekat:

```csharp
using System.Text;

public static class PartitionKeyHelper
{
    private const ulong FnvOffset = 14695981039346656037UL;
    private const ulong FnvPrime = 1099511628211UL;

    public static long ForSector(string sectorId) => Hash("sector:" + sectorId);
    public static long ForAccount(string userId) => Hash("account:" + userId);
    public static long ForOrder(string orderId) => Hash("order:" + orderId);

    private static long Hash(string value)
    {
        ulong hash = FnvOffset;
        foreach (byte b in Encoding.UTF8.GetBytes(value))
        {
            hash ^= b;
            hash = unchecked(hash * FnvPrime);
        }
        return unchecked((long)Mix(hash));              // cijeli Int64 opseg
    }

    private static ulong Mix(ulong h)                   // završno miješanje, fmix64
    {
        unchecked
        {
            h ^= h >> 33; h *= 0xff51afd7ed558ccdUL;
            h ^= h >> 33; h *= 0xc4ceb9fe1a85ec53UL;
            return h ^ (h >> 33);
        }
    }
}
```

Za provjeru: `ForSector("4-3")` je `-535634175959103844`.

## 3. Ključevi i tipovi

| Podatak | Oblik | Primjer |
| --- | --- | --- |
| sectorId | `{x}-{y}` | `4-3` |
| zoneId | `zone-{n}`, n = ⌊x / 5⌋ + 2 · ⌊y / 5⌋ | `zone-0` |
| droneId | `z{n}-d{1..3}` | `z0-d1` |
| userId | `user0` do `user10` | `user1` |
| Idempotency-Key | 1–64 znaka iz `[A-Za-z0-9_-]`; Client šalje GUID | `3f1b…` |
| orderId | prvih 16 bajtova SHA-256 od UTF-8 niza `userId + "\n" + Idempotency-Key`, malim heksadecimalnim slovima | `9f2c…` (32 znaka) |
| slotKey | `{sectorId}\|{slot}`, slot dopunjen nulama na 12 cifara | `4-3\|000029957043` |
| txId | `{orderId}:{operacija}`; operacija je `hold`, `release`, `charge`, `refund` ili `storm-refund`; seed ima `seed:{userId}` | `9f2c…:charge` |
| closureId | GUID koji zadaje skripta, malim slovima | |
| ključ u `releases` | `{orderId}\|{attempt}\|{sectorId}` | `9f2c…\|1\|4-3` |
| ključ u `stormOutbox` | `{closureId}\|{orderId}` | |
| ključ u `droneOutbox` | `{orderId}\|{Delivered ili Aborted}` | `9f2c…\|Delivered` |
| ključ u `signals` | `{orderId}\|cancel`, `{orderId}\|storm\|{closureId}`, `{orderId}\|flight\|{Delivered ili Aborted}` | `9f2c…\|cancel` |

Sve ključeve pravi `Domain.Keys`, a servisi ih nikad ne sastavljaju sami. Izuzetak su zoneId i droneId: sastavlja ih `Domain.Zones` (`PartitionName`, `DroneIdsOf`, tech.md 2.1), a `Keys.ZoneId` i `Keys.DroneId` samo pozivaju `Zones`, pa servisi i njih uzimaju iz `Keys`.

**orderId se izvodi, ne generiše.** Svih 100 duplih klikova tako daje isti orderId, istu particiju orkestratora i isti red u `sagas`. Posebna tabela za Idempotency-Key nije potrebna.

**Tipovi.** Novac je `long` u centima, pa je 3,90 € zapisano kao `390`. Slot je `long`, a vrijeme `DateTime` u UTC. Vrijednosti su `[DataContract] sealed record` sa `init` svojstvima, pa se izmjena u mjestu ni ne prevodi. Nizovi u zapisima su obični nizovi (`T[]`), jer ih DataContract serijalizator sigurno podržava. Nikad se ne mijenjaju na mjestu: izmjena pravi novi niz i novi zapis sa `with`.

**Gdje su tipovi.** Svi zapisi iz poglavlja 4–7, njihovi enumi i enumi ishoda poziva (tech.md 4) su u projektu `Domain`, jer ih čitaju checker i logika sage. `Contracts` ih koristi u snimcima i ne definiše svoje kopije. `Domain` za to treba samo `System.Runtime.Serialization`, koji je dio .NET-a.

**Promjena trajanja slota.** Broj slota zavisi od T, pa stari zapisi poslije promjene T nemaju smisla. T se mijenja samo uz čisto instaliranu aplikaciju.

## 4. OrderService

### `accounts`: userId → Account

| Polje | Tip | Opis |
| --- | --- | --- |
| UserId | string | |
| BalanceCents | long | stanje računa |
| HeldCents | long | zbir trenutno blokiranih iznosa |

Raspoloživo = BalanceCents − HeldCents. Blokada ne mijenja BalanceCents, a naplata smanjuje oba polja.

### `orders`: orderId → Order

| Polje | Tip | Opis |
| --- | --- | --- |
| OrderId, UserId | string | |
| DestX, DestY | int | odredište |
| PriceCents | long | 300 + 30 · d |
| Status | OrderStatus | poglavlje 8 |
| Reason | StopReason? | obavezan za odbijenu, otkazanu i vraćenu; kodovi iz prd.md 5.5 |
| FailedStep | int? | samo uz Reason = TestFailure |
| HeldCents, ChargedCents, RefundedCents | long | iznosi za invarijantu 3 |
| DepartureSlot | long? | s0; poznat kada rezervacija uspije |
| CreatedAt, UpdatedAt | DateTime | |

Narudžbe jednog korisnika dobijaju se filtriranjem particije po UserId. Za nekoliko stotina narudžbi poseban indeks nije potreban.

### `ledger`: txId → LedgerEntry

Nepromjenljiv dnevnik svih novčanih operacija: TxId, OrderId, UserId, Type, AmountCents, At. OrderId je null samo za Seed, koja ne pripada narudžbi. AmountCents je uvijek pozitivan, a smjer određuje Type.

| Type | txId | Account | Order |
| --- | --- | --- | --- |
| Seed | `seed:{userId}` | Balance + iznos | — |
| Hold | `{orderId}:hold` | Held + C | Held = C |
| Release | `{orderId}:release` | Held − C | Held = 0 |
| Charge | `{orderId}:charge` | Balance − C, Held − C | Held = 0, Charged = C |
| Refund | `{orderId}:refund` | Balance + C | Refunded = C |
| StormRefund | `{orderId}:storm-refund` | Balance + C | Refunded = C |

`ledger` sprečava dvostruku naplatu: ako txId već postoji, operacija samo vraća raniji ishod. Refund je kompenzacija koraka 4, a StormRefund nova poslovna operacija poslije pivota.

### Transakcije

Svaka operacija prvo zaključava red narudžbe u `orders`, pa red računa u `accounts`, oba sa `LockMode.Update`. Isti redoslijed u svim operacijama sprečava međusobno blokiranje.

| Operacija | Uslov i efekat | Ponovljen poziv | Ishodi |
| --- | --- | --- | --- |
| SeedAccount | ako nema `seed:{userId}`: račun sa zadatim stanjem i stavka Seed | ništa ne mijenja | Ok |
| CreateAndHold | ako narudžba ne postoji: sa `ForceReject` upiši odbijenu (TestFailure, korak 1); bez dovoljno raspoloživog odbijenu (InsufficientFunds); inače kreiranu, Hold i Held + C. Odbijena ima iznose 0 | vraća ishod koji odgovara postojećoj narudžbi; ako je ona u drugom konačnom stanju, AlreadyFinished | Held, NoFunds, TestFailure, AlreadyFinished |
| SetStatus | isti status: ništa; prelaz kreirana → u obradi, u obradi → u letu ili u letu → isporučena: upiši; ostali prelazi su NotAllowed, jer odbijenu i otkazanu upisuje FinishUnflown, a vraćenu StormRefund, sa razlogom i iznosima | Ok | Ok, NotAllowed, NotFound |
| Charge | narudžba u obradi i Held = C: stavka Charge, Balance − C, Held − C, narudžba Held 0, Charged C, DepartureSlot | ako Charge postoji: Charged | Charged, NotProcessing |
| RefundCharge | narudžba u obradi, Charged = C, Refunded = 0: stavka Refund, Balance + C, Refunded C | ako Refund postoji: Ok | Ok, NotAllowed |
| FinishUnflown | narudžba ne postoji: upiši je u traženom konačnom stanju, sa iznosima 0. Kreirana ili u obradi, a prelaz u traženo stanje je dozvoljen (`OrderTransitions`): ako je Held > 0, stavka Release i Held − C; zatim konačno stanje i razlog. Odbija se ako je naplata urađena, a povrat nije | isto konačno stanje: Ok | Ok, NotAllowed |
| StormRefund | narudžba u letu, Charged = C, Refunded = 0: stavka StormRefund, Balance + C, Refunded C, stanje vraćena, razlog Storm | već vraćena: Ok | Ok, NotAllowed |

- **Zakašnjeli Charge** poslije kompenzacije ne prolazi, jer narudžba više nije u obradi.
- **Zakašnjeli CreateAndHold.** Ako saga bude otkazana prije koraka 1, FinishUnflown upisuje narudžbu koja još ne postoji, odmah u konačnom stanju. Zakašnjeli CreateAndHold zato nalazi tu narudžbu i vraća AlreadyFinished, umjesto da blokira iznos koji niko neće osloboditi. Ovo je ista ideja kao trag u `releases`. Ova verzija ne kompenzuje iz Creating (poglavlje 7), pa je ovo samo zaštita (odluka uz 5.1, 22.12.2026.).
- **Redoslijed kompenzacija.** FinishUnflown odbija narudžbu kojoj naplata nije vraćena, pa greška u redoslijedu kompenzacija (db.md 7, tech.md 5.3) ne može tiho izgubiti novac.
- **Dvostruki povrat.** SetStatus ne provjerava iznose, pa narudžba može biti u letu i poslije RefundCharge. StormRefund je tada odbija, da ne postoje i Refund i StormRefund (pravilo 3, poglavlje 11). Za ovaj slučaj nema integracionog testa: narudžba u letu sa povratom ostaje trajno van tabele iz prd.md 7, pa bi checker do nove instalacije prijavljivao kršenje u svim testovima. Uslov se provjerava pregledom koda.
- **Račun koji ne postoji.** CreateAndHold za korisnika bez reda u `accounts` računa raspoloživo kao 0, pa upisuje odbijenu narudžbu (InsufficientFunds) i vraća NoFunds.
- **Tuđa narudžba.** orderId se izvodi iz userId-ja, pa postojeća narudžba sa drugim UserId znači grešku u pozivu. SetStatus tada vraća NotFound, kao i čitanje (tech.md 3), a CreateAndHold, Charge, RefundCharge, StormRefund i FinishUnflown bacaju izuzetak, jer nemaju odgovarajući ishod. Za narudžbu koja ne postoji Charge vraća NotProcessing, a RefundCharge i StormRefund NotAllowed, jer uslov iz tabele nije ispunjen.
- **Neispravan zahtjev za FinishUnflown** je greška u pozivu, pa se baca izuzetak i ništa se ne upisuje. Zahtjev je neispravan ako traženo stanje nije odbijena ni otkazana, ako razlog ne dozvoljava to stanje (prd.md 5.5), ili ako korak nije zadat tačno uz TestFailure, od 1 do 4.

## 5. DroneService

### `drones`: droneId → Drone

| Polje | Tip | Opis |
| --- | --- | --- |
| DroneId | string | |
| Status | DroneStatus | Free, Assigned, InFlight, Returning |
| OrderId | string? | aktivna narudžba; postoji samo za Assigned i InFlight |
| FreeAtSlot | long? | početak slota u kojem dron postaje slobodan; samo za Returning |

Jedno polje Status i jedno polje OrderId direktno podržavaju invarijantu 2.

### `assignments`: orderId → Assignment

Polja: OrderId, DroneId, State (Active, Released, Flown).

Zapis se ne briše poslije oslobađanja. Ako zakašnjeli Assign stigne poslije kompenzacije, nalazi Released i odbija se, pa dron ne ostaje trajno dodijeljen. Oslobađanje upisuje Released i kada dodjela ne postoji.

### `flights`: orderId → Flight

| Polje | Tip | Opis |
| --- | --- | --- |
| OrderId, DroneId | string | |
| Route | string[] | sectorId redom, od 1 do 4 |
| DepartureSlot | long | s0 |
| Visited | SectorPass[] | (SectorId, Slot) za svaki sektor u koji je dron ušao |
| State | FlightState | InFlight, Delivered, Aborted |
| AbortClosureId | string? | oluja koja je prekinula let |

Pravi se pri polijetanju i ostaje kao istorija. `Visited` je dokaz kuda je dron stvarno prošao, pa invarijante 1 i 4 važe i za završene letove. Poslije failover-a let se nastavlja iz `Visited`, `DepartureSlot` i tekućeg slota.

### `droneOutbox`: `{orderId}|{događaj}` → DroneEvent

Događaji za orkestrator: Delivered i Aborted. Pravila su u poglavlju 9.

Polja: OrderId, Type (Delivered ili Aborted), AbortK (k) i ClosureId. AbortK i ClosureId postoje samo za Aborted.

### Transakcije

Zaključavanje uvijek ide istim redom: red u `assignments`, zatim dronovi rastućim redom droneId, pa red u `flights`, sve sa `LockMode.Update`.

| Operacija | Šta se radi zajedno |
| --- | --- |
| Seed | upiši dronove `z{n}-d1` do `z{n}-d3` zone ove particije koji još ne postoje, kao Free. Zona se čita iz imena particije |
| Assign | ako dodjela postoji: Active vraća isti dron, a Released ili Flown vraća AlreadyReleased. Inače se dronovi čitaju redom; prvi koji je Free, ili Returning sa FreeAtSlot ≤ tekući slot, postaje Assigned, a u `assignments` se upisuje Active. Ako takvog nema: NoDrone, bez upisa |
| Release | dodjela ne postoji: upiši Released bez drona (trag). Active, a dron Assigned: dron postaje Free, dodjela Released. Active, a dron InFlight: NotAllowed, jer je pivot pređen. Active, a dron nije ni Assigned ni InFlight za tu narudžbu: krši invarijantu 2, pa se baca izuzetak (tehnički problem), bez izmjene. Released: Ok bez izmjene. Flown: NotAllowed, jer je dron poletio, pa je pivot pređen i kada je let već završen (tech.md 6.2) |
| TakeOff (**pivot**) | provjeri da je dodjela Active i da je trenutak unutar prozora za polijetanje na početku slota s0 (tech.md, 6.2); dron postaje InFlight; upiši `flights` sa prvim sektorom u `Visited` |
| EnterSector | dodaj k-ti sektor u `Visited`, poslije potvrde AirspaceService-a (ConfirmEntry), samo ako `Visited` ima tačno k − 1 sektor |
| Deliver | let postaje Delivered, dron Returning sa FreeAtSlot = s0 + 2d i bez OrderId, dodjela Flown; upiši `droneOutbox` |
| Abort | poslije nadoknade ulazaka van transakcije (tech.md 7): let postaje Aborted, dron Returning sa FreeAtSlot = s0 + 2k i bez OrderId, dodjela Flown; upiši `droneOutbox`. Isporučen let: AlreadyDelivered; već prekinut: isti ishod |
| FinishReturn | u slotu FreeAtSlot dron postaje Free |

Kod prekida je k broj sektora u `Visited`. Dron je u k-tom sektoru u slotu s0 + k − 1, pa povratak od k slotova završava na početku slota s0 + 2k.

Dronovi se uvijek čitaju istim redom i sa `LockMode.Update`, pa dvije istovremene dodjele ne mogu uzeti isti dron niti se međusobno blokirati.

Assign smatra slobodnim i dron čiji je povratak završen, a FinishReturn ga još nije oslobodio. Tako dodjela na samom početku slota FreeAtSlot ne zavisi od toga da li je pozadinska petlja već stigla do tog drona.

## 6. AirspaceService

### `slots`: slotKey → SlotCell

| Polje | Tip | Opis |
| --- | --- | --- |
| SectorId, Slot | string, long | |
| OrderId | string? | ko drži rezervaciju |
| DroneId | string? | |
| Attempt | int? | pokušaj rezervacije, od 1 do 3 |
| ClosureId | string? | ako je postavljen, sektor je u tom slotu zatvoren |

**Rezervacija i zatvaranje su namjerno u istom redu.** Da su u dvije kolekcije, Reserve bi mogao da vidi „otvoreno", a CloseSector „nema rezervacije", i oba bi uspjela. Ovako obje transakcije čitaju isti ključ sa `LockMode.Update`, pa jedna čeka drugu. Moguća su samo dva ishoda:

- Zatvaranje je prvo: rezervacija se odbija.
- Rezervacija je prva: zatvaranje je vidi i upisuje obavještenje u `stormOutbox`.

Jedinstven ključ ujedno garantuje najviše jednu rezervaciju po paru (sektor, slot).

Slobodan i otvoren par nema red. Redovi iz prošlosti ostaju zbog checker-a. **Viseći slot** je rezervacija za tekući ili budući slot koju drži završena saga, ili rezervacija iz ranijeg neuspjelog pokušaja.

### `releases`: `{orderId}|{attempt}|{sectorId}` → ReleaseMark

Polja: Slot, ReleasedAt. Trag da je par u tom pokušaju oslobođen.

ReleaseMark ne sadrži narudžbu, pokušaj ni sektor, pa snimak (poglavlje 11) nosi svaki red kao `ReleaseEntry` (Key, Mark): ključ iz `Keys.ReleaseKey` i nepromijenjen ReleaseMark. Zapis je u `Domain`, jer ga koristi i `SystemSnapshot`.

Bez njega je moguć ovaj slijed: stari primarni orkestratora pošalje Reserve koji zakasni, novi primarni kompenzuje i oslobodi slot, a zatim stigne stari Reserve i zauzme ga zauvijek. Zato Release uvijek ostavlja trag, čak i ako rezervacija ne postoji, a Reserve ga provjerava.

### `closures`: closureId → Closure

Polja: ClosureId, SectorId, FromSlot, ToSlot, AffectedOrders (int), CreatedAt. AffectedOrders je broj pogođenih narudžbi pri zatvaranju. Čuva se ovdje, jer ga ponovljen CloseSector mora vratiti i kada su obavještenja već poslata i obrisana. Služi za idempotentnost skripte i za odgovor asistenta „sektor je zatvoren zbog oluje od 14:02". Oba kraja intervala su uključena, pa podrazumijevano zatvaranje u slotu t obuhvata slotove od t + 1 do t + 10.

### `stormOutbox`: `{closureId}|{orderId}` → StormNotice

Polja: ClosureId, OrderId, Attempt, SectorId, Slot. Jedno obavještenje po pogođenoj narudžbi.

### Transakcije

Zaključavanje uvijek ide istim redom: red u `closures`, zatim redovi u `slots` rastućim redom slota, pa `releases` i `stormOutbox`. Reserve i Release zato prvo zaključavaju red u `slots`, pa tek onda čitaju ili pišu `releases`. Obrnut redoslijed u jednoj od njih doveo bi do međusobnog blokiranja upravo u slučaju zbog kojeg trag postoji: zakašnjeli Reserve i kompenzacija iste narudžbe u isto vrijeme.

| Operacija | Šta se radi zajedno |
| --- | --- |
| Reserve | slot ≤ tekući: SlotStarted, bez upisa. Inače zaključaj red, pa provjeri trag u `releases`: postoji → AlreadyReleased. Red ne postoji → upiši rezervaciju (Reserved). Red ima ClosureId → Closed sa closureId. Ista narudžba i pokušaj → Reserved bez izmjene. Drugi OrderId ili drugi pokušaj → Taken |
| Release | zaključaj red, upiši trag u `releases` ako ga nema. Ako se poklapaju OrderId i Attempt: red sa ClosureId gubi samo rezervaciju, a red bez njega se briše. Uvijek Ok |
| ConfirmEntry | pročitaj red sa `LockMode.Update` i vrati: Closed ako ima ClosureId, Open ako ga drži ta narudžba, inače NotReserved; ništa ne mijenja |
| CloseSector | closureId već postoji: Existing sa upisanim intervalom i brojem pogođenih narudžbi. Inače F = tekući + 1 i ToSlot = F + Slots − 1, gdje je Slots zadat broj slotova ili, ako nije zadat, `DefaultClosureSlots`. Zaključaj redove od F do ToSlot rastućim redom, pa ponovo pročitaj sat; ako je F počeo, odustani od transakcije i ponovi sa novim F, ukupno najviše 3 pokušaja; poslije toga izuzetak, pa pozivalac smije ponoviti isti closureId. Zatim upiši ClosureId u svaki red koji ga nema (novi red ako ne postoji), `stormOutbox` za svaki red sa rezervacijom, i `closures` |
| GetClosures | zatvaranja tog sektora iz `closures`, od najnovijeg; samo čitanje |

- **Rezervacija tekućeg slota se odbija.** Redovi za prošle i tekući slot tako se više ne mijenjaju rezervacijom, na šta se oslanja nadoknada leta (tech.md 6.3, T3). Release je dozvoljen i za te redove, jer kompenzacija mora da oslobodi i propušteni polazak.
- **Slots** u CloseSector nije obavezan. Kada nedostaje ili je null, AirspaceService koristi `DefaultClosureSlots` (tech.md 9). Broj slotova, zadat ili podrazumijevan, mora biti od 1 do 100; Client odbija druge zadate vrijednosti sa 400 (odluka uz 6.6, 24.12.2026.).
- Odbijen Reserve vraća uzrok (zauzet ili zatvoren) i closureId, što koristi explain_delay. Ako se dva zatvaranja preklapaju, ostaje prvi ClosureId.
- **Pauza slanja iz `stormOutbox`** (testni režim, tech.md 9) je zastavica u memoriji primarne replike. Poslije failover-a je ponovo isključena.

## 7. DeliveryOrchestrator

### `sagas`: orderId → Saga

| Polje | Tip | Opis |
| --- | --- | --- |
| OrderId, UserId | string | |
| DestX, DestY | int | služi i za prepoznavanje istog ključa sa drugim odredištem |
| Route | string[] | izračunata jednom, na početku |
| PriceCents | long | |
| State | SagaState | tabela ispod |
| DroneId | string? | |
| Attempt | int | tekući pokušaj rezervacije |
| DepartureSlot | long? | s0 tekućeg pokušaja |
| Pairs | ReservedPair[] | (SectorId, Slot, State); State je Pending, Reserved ili Released |
| Charged | bool | da li kompenzacija mora da vrati novac; postaje true tek kada Charge vrati Charged |
| CompensationStep | CompensationStep? | dokle je stigla kompenzacija: Refund, ReleaseSlots, ReleaseDrone ili FinishOrder; postoji samo u stanju Compensating |
| FailedAttempts | FailedAttempt[] | (Attempt, SectorId, Slot, Cause, ClosureId); Cause je `ReserveOutcome` (Taken, Closed, SlotStarted ili AlreadyReleased), a ClosureId postoji samo uz Closed |
| StopStatus, StopReason | OrderStatus?, StopReason? | konačno stanje i razlog; upisuju se pri prelazu u Compensating, StormReturning ili Done |
| StormClosureId | string? | oluja koja je pogodila narudžbu |
| AbortK | int? | broj sektora koje je dron prošao prije prekida; upisuje se u StormReturning (tech.md 7) |
| FailStep | int? | namjerni otkaz koraka 1–4; samo u testnom režimu |
| ReserveDelayMs | int? | pauza prije svakog para osim prvog; samo u testnom režimu |
| DepartureDelaySlots | int? | pomjeranje s0 prvog pokušaja; samo u testnom režimu (tech.md 9) |
| CreatedAt, UpdatedAt | DateTime | |
| DecidedAt | DateTime? | trenutak odbijanja ili uspješne naplate; osnova za p95 (PRD, P8) |

| SagaState | Šta se čeka | Otkazivanje |
| --- | --- | --- |
| Creating | CreateAndHold | da |
| Assigning | Assign | da |
| Reserving | Reserve, par po par | da |
| Charging | Charge | da |
| WaitingTakeoff | početak slota s0 | da |
| TakingOff | ishod polijetanja | ne |
| InFlight | isporuka ili oluja | ne |
| StormReturning | Abort, oslobađanje slotova, StormRefund | ne |
| Compensating | kompenzacije obrnutim redom | već se zaustavlja |
| Done | ništa | ne |

**Prelazi.** Dozvoljeni su samo ovi prelazi. `Domain.SagaTransitions` ih provjerava, a petlja odbija svaki drugi. „Zaustavljanje" znači signal otkazivanja ili oluje za par koji saga drži. Kada je poziv u toku, zaustavljanje se primjenjuje tek kada je njegov ishod poznat.

| Iz | U | Kada | StopStatus, StopReason |
| --- | --- | --- | --- |
| Creating | Assigning | CreateAndHold vrati Held | |
| Creating | Done | CreateAndHold vrati NoFunds ili TestFailure; narudžba je već odbijena | Rejected, InsufficientFunds ili TestFailure |
| Creating, Assigning, Reserving | Compensating | zaustavljanje; iz Creating ga ova verzija ne koristi (pasus ispod) | Cancelled, UserCancelled ili Storm |
| Assigning | Reserving | Assign vrati Assigned | |
| Assigning | Compensating | NoDrone ili testni otkaz koraka 2 | Rejected, NoDrone ili TestFailure |
| Reserving | Reserving | par zauzet ili zatvoren, ili s0 počeo, a pokušaj nije bio treći; Attempt + 1 | |
| Reserving | Charging | svi parovi pokušaja su Reserved | |
| Reserving | Compensating | treći pokušaj nije uspio, ili testni otkaz koraka 3 | Rejected, NoSlot ili TestFailure |
| Charging | WaitingTakeoff | Charge vrati Charged; upisuje se DecidedAt | |
| Charging | Compensating | testni otkaz koraka 4 | Rejected, TestFailure |
| WaitingTakeoff | TakingOff | počeo je s0 i nema zaustavljanja; u istoj transakciji | |
| WaitingTakeoff | Compensating | zaustavljanje, ili je prozor za polijetanje prošao | Cancelled, UserCancelled, Storm ili MissedDeparture |
| TakingOff | InFlight | TakeOff vrati Ok, ili Release drona poslije Closed vrati NotAllowed, jer je pivot već pređen | |
| TakingOff | Compensating | ConfirmEntry vrati Closed, a zatim Release drona vrati Ok; ili TakeOff vrati TooLate | Cancelled, Storm ili MissedDeparture |
| InFlight | Done | signal Delivered, poslije SetStatus Delivered | Delivered |
| InFlight | StormReturning | signal oluje za preostali par, ili signal Aborted | Refunded, Storm |
| StormReturning | Done | Abort, oslobađanje preostalih parova i StormRefund su završeni | Refunded, Storm |
| StormReturning | Done | Abort vrati AlreadyDelivered; ništa se ne vraća | Delivered |
| Compensating | Done | sve kompenzacije i FinishUnflown su završeni | ostaju iz prelaza u Compensating |

Testni otkaz se ne ponavlja: otkaz koraka 3 ne pokreće novi pokušaj, nego odmah kompenzaciju. Testni otkaz koraka 2 primjenjuje se tek poslije SetStatus u obradi, kao i NoDrone, jer prd.md 5.2 nema prelaz iz kreirane u odbijenu narudžbu. DecidedAt se upisuje i pri svakom prelazu u Done ili Compensating sa StopStatus = Rejected.

Otkazivanje u Creating i Charging primjenjuje se tek kada je ishod CreateAndHold ili Charge poznat, i kada je poziv već poslat, a ishod mu je nepoznat. Uz Held saga prvo pređe u Assigning, pa odmah u Compensating sa UserCancelled, a kompenzacija počinje sa Release drona, koji bez dodjele ostavlja trag (poglavlje 5). Uz NoFunds ili TestFailure saga ide u Done sa tim razlogom, a otkazivanje se zanemaruje. Narudžba je tada već odbijena, pa bi FinishUnflown sa Cancelled vratio NotAllowed, i saga bi ostala u Compensating. Uz Charged saga prvo pređe u WaitingTakeoff, pa odmah u Compensating sa UserCancelled i povratom novca. Kompenzacija vraća novac samo uz Charged = true, a Charge sa nepoznatim ishodom je možda uspio. Bez toga bi FinishUnflown vraćao NotAllowed za nevraćenu naplatu, i saga bi ostala u Compensating. Isto važi i za oluju u Charging (cjelina 6): i ona čeka ishod Charge. Oluja u Creating ne postoji, jer saga tada ne drži nijedan par. Zato prelaz Charging → Compensating postoji samo za testni otkaz koraka 4, a prelaz Creating → Compensating ova verzija ne koristi. On ostaje u `SagaTransitions`, a grana Creating u izboru prvog koraka kompenzacije služi kao zaštita (odluka uz 5.1, 22.12.2026.).

Charge u ovom toku ne može biti poslovno odbijen, jer je narudžba u obradi i iznos je blokiran. Ako ipak vrati NotProcessing, to je greška u kodu: saga ostaje u Charging, a greška se upisuje u log. Checker tada prijavljuje da rezultat nije konačan, umjesto da greška nestane u kompenzaciji.

**Samo petlja sage mijenja red u `sagas`.** Kreiranje je jedini izuzetak. Otkazivanje, oluja i događaji leta upisuju se u `signals`, a petlja ih čita. Kada bi ih endpoint upisivao direktno u sagu, petlja bi ih pregazila stanjem koje je pročitala ranije.

**Trka otkazivanja i polijetanja.** Zahtjev za otkazivanje zaključava red sage, provjerava da je stanje prije TakingOff i upisuje signal. Petlja zaključava isti red, provjerava signal i tek onda upisuje TakingOff. Zato uspijeva samo ono što dođe prvo, a prihvaćeno otkazivanje se uvijek izvrši. Ako je u tom trenutku poziv nekom servisu u toku, kompenzacija počinje kada njegov ishod bude poznat.

RequestCancel vraća, redom provjere:

| Uslov | Ishod | HTTP |
| --- | --- | --- |
| sage nema ili pripada drugom korisniku | NotFound | 404 `not_found` |
| Done ili Compensating, a StopReason je UserCancelled | Accepted, bez novog signala i bez izmjene | 202 |
| Done ili Compensating, sa drugim razlogom ili bez njega | AlreadyFinished | 409 `already_finished` |
| TakingOff, InFlight ili StormReturning | TooLate | 409 `too_late` |
| signal `cancel` već postoji | Accepted, bez novog upisa | 202 |
| inače | Accepted, upisan signal | 202 |

Ponovljena potvrda otkazivanja koje je uspjelo zato vraća isti ishod kao prva, i kada je saga već završena. Idempotency-Key se pri tome ne poredi, jer se signal koji ga čuva briše kada saga završi (odluka, 24.12.2026.).

Signal ne mijenja razlog sage koja se već zaustavlja iz drugog razloga, npr. zbog oluje. Ako petlja u istom čitanju nađe i otkazivanje i oluju za par koji saga drži, ili više takvih oluja, razlog i StormClosureId određuje signal sa najranijim At. Uz isti At prednost ima otkazivanje (odluka uz 6.2, 22.12.2026.).

**Parovi.** Par je Pending prije poziva Reserve, a Reserved poslije uspjeha. Kompenzacija obrnutim redom oslobađa i Reserved i Pending. To je bezbjedno, jer Release provjerava vlasnika.

**Oluja.** Obavještenje se zanemaruje ako saga više ne drži navedeni par iz tog pokušaja. U stanju TakingOff odluka se donosi tek kada je ishod polijetanja poznat.

### `signals`: ključ iz poglavlja 3 → Signal

| Vrsta | Ključ | Ko upisuje | Sadržaj |
| --- | --- | --- | --- |
| cancel | `{orderId}\|cancel` | potvrda korisnika | Idempotency-Key potvrde, vrijeme |
| storm | `{orderId}\|storm\|{closureId}` | AirspaceService | StormNotice |
| flight | `{orderId}\|flight\|{događaj}` | DroneService | DroneEvent: Delivered ili Aborted, k, closureId |

Vrijednost je jedan zapis `Signal` sa poljima Type (Cancel, Storm ili Flight), At (trenutak upisa) i tri polja od kojih je postavljeno samo ono koje odgovara vrsti: IdempotencyKey za Cancel, Storm (StormNotice) za Storm i Flight (DroneEvent) za Flight.

Ključ je isti pri svakom ponavljanju, pa dupla potvrda ili dupla poruka nema dodatni efekat. Signal za završenu sagu se potvrđuje, ali ne upisuje. Signali se brišu u transakciji koja upisuje Done.

### `activeSagas`: orderId → bool

Saga se dodaje zajedno sa redom u `sagas`, a uklanja u transakciji koja upisuje Done. Nova primarna replika tako odmah zna koje sage treba nastaviti.

## 8. Stanja u kodu

| U prd.md | OrderStatus | SagaState |
| --- | --- | --- |
| kreirana | Created | Creating, Assigning |
| u obradi | Processing | Assigning do TakingOff, Compensating |
| u letu | InFlight | InFlight, StormReturning |
| isporučena | Delivered | Done |
| odbijena | Rejected | Done |
| otkazana | Cancelled | Done |
| vraćena | Refunded | Done |

`orders.Status` je stanje koje vidi korisnik, a `sagas.State` određuje šta se dalje izvršava. Pošto su u različitim servisima, Status može kratko kasniti za sagom. Iz Created se u Processing prelazi na početku koraka 2.

## 9. Outbox

`stormOutbox` i `droneOutbox` rade isto:

1. Poruka se upisuje u istoj transakciji kao i promjena koja ju je izazvala.
2. Pozadinska petlja primarne replike je šalje orkestratoru.
3. Briše se tek kada orkestrator potvrdi da ju je trajno zapisao u `signals`.

Poruka zato preživljava failover, ali može stići više puta. Orkestrator je obrađuje idempotentno, prema stanju sage. Koristi se dictionary, a ne ReliableQueue, da jedna neisporučena poruka ne zadržava ostale.

## 10. Primjer

user1 ima 100 € i naručuje za (4, 3). Tekući slot je 29957040, pa je s0 = 29957041, a cijena 390 centi.

| Poslije koraka | accounts (Balance / Held) | orders | drones `z0-d1` | slots |
| --- | --- | --- | --- | --- |
| 1 | 10000 / 390 | Created | Free | — |
| 2 | 10000 / 390 | Processing | Assigned | — |
| 3 | 10000 / 390 | Processing | Assigned | `3-2` u …041, `4-2` u …042, `4-3` u …043 |
| 4 | 9610 / 0 | Processing | Assigned | isto |
| 5 | 9610 / 0 | InFlight | InFlight | isto |
| 6 | 9610 / 0 | Delivered | Returning, FreeAtSlot …047 | isto, kao istorija |

Ako oluja u slotu …042 zatvori (4, 3) od …043, dron je u drugom sektoru, pa je k = 2. Let postaje Aborted, dron je slobodan u …045, a red `4-3` u …043 ostaje bez rezervacije, ali sa ClosureId. Račun se vraća na 10000 / 0 kroz `{orderId}:storm-refund`.

## 11. Invarijante i podaci

| # | Šta čuva pravilo | Šta checker provjerava |
| --- | --- | --- |
| 1 | jedinstven ključ u `slots` | nema dva leta sa istim (SectorId, Slot) u `Visited` |
| 2 | jedno polje Status i OrderId u `drones` | isti OrderId nije na dva drona; Status se slaže sa `assignments` i `flights` |
| 3 | jedinstven txId u `ledger` | iznosi u `orders` odgovaraju tabeli iz PRD-a (poglavlje 7) i zbiru iz `ledger`; Balance i Held odgovaraju dnevniku i narudžbama |
| 4 | rezervacija i zatvaranje u istom redu, provjera pri ulasku u sektor | nijedan par iz `Visited` nema ClosureId u `slots` |

Dodatno se prijavljuju viseći slotovi i dronovi dodijeljeni završenim sagama (O2, O4).

Checker radi nad snimkom podataka koji dobija kao ulaz. Tako se isti kod može pokrenuti i nad namjerno pokvarenim snimkom (PRD, P7), bez kvarenja pravog stanja.

### Snimak

`Domain.SystemSnapshot` sadrži sve redove iz `accounts`, `orders`, `ledger`, `drones`, `assignments`, `flights`, `slots`, `releases` (kao `ReleaseEntry`, poglavlje 6), `closures` i `sagas`, broj aktivnih saga i tekući slot u trenutku snimanja. Tekući slot se čita prije snimaka particija. Outbox kolekcije i `signals` nisu u snimku. Izuzetak su snimak jedne particije AirspaceService-a (`AirspaceServiceSnapshot`), koji nosi i redove iz `stormOutbox`, i snimak jedne particije orkestratora (`OrchestratorSnapshot`), koji nosi i ključeve iz `activeSagas` i redove iz `signals` kao `SignalEntry` (Key, Signal), jer Signal ne sadrži narudžbu, i snimak jedne particije DroneService-a (`DroneServiceSnapshot`), koji nosi i redove iz `droneOutbox` kao `DroneEvent`, jer se ključ izvodi iz OrderId i Type. Tu su samo da ih integracioni testovi mogu provjeriti; ne prenose se u `SystemSnapshot` (zadaci 4.3 i 4.4, 21.12.2026.). `InvariantChecker.Check(snapshot)` vraća `InvariantCheckResult`: oznaku `IsFinal` (broj aktivnih saga u snimku je 0) i niz `Violation(Rule, Subject, Details)`, sa pravilom, narudžbom, dronom ili slotKey-jem, i spornim vrijednostima. Kršenje stanja računa u pravilu Money ne pripada jednoj narudžbi, pa nosi userId.

Svako pravilo je klasa u `Domain/Invariants/` koja implementira `IInvariantRule`. Checker ih pronalazi sam, po tom interfejsu, i poziva redom iz enuma `ViolationRule`. Zato novo pravilo ne mijenja `InvariantChecker`. Dvije klase za isto pravilo su greška i checker tada baca izuzetak.

`SystemSnapshot`, `Violation` i `InvariantCheckResult` su `sealed record` bez `[DataContract]`. Ne šalju se preko remoting-a i ne upisuju se u Reliable Collections, jer Client snimak spaja iz snimaka particija, a checker pokreće u svom procesu.

### Tačna pravila

C je cijena narudžbe. [Hold] je zbir AmountCents svih stavki tog tipa za narudžbu u `ledger`, a 0 ako ih nema. Isto važi za ostale tipove. Računa se stvarni iznos stavki, a ne cijena, da se vidi i naplata ili povrat sa pogrešnim iznosom.

| Pravilo | Kršenje |
| --- | --- |
| 1. SlotConflict | dva leta imaju isti (SectorId, Slot) u `Visited`; ili par iz `Visited` nema red u `slots` sa OrderId tog leta |
| 2. DroneState | Free sa OrderId ili FreeAtSlot; Assigned bez `assignments` Active za taj OrderId i dron; InFlight bez `flights` InFlight za taj OrderId i dron; `flights` InFlight čiji dron ne postoji, nije InFlight ili ima drugi OrderId; Returning sa OrderId ili bez FreeAtSlot; Returning kome je FreeAtSlot + 1 < tekući slot; isti OrderId na dva drona; dvije Active dodjele za isti dron |
| 3. Money | iznosi narudžbe (blokirano, naplaćeno, vraćeno) nisu ([Hold] − [Release] − [Charge], [Charge], [Refund] + [StormRefund]); narudžba ima više od jedne stavke istog tipa; iznosi ne odgovaraju stanju iz prd.md 7; postoje i Refund i StormRefund; razlog postoji za stanje koje ga nema, ili nedostaje; BalanceCents ≠ Seed + povrati − naplate korisnika; HeldCents ≠ zbir HeldCents narudžbi korisnika; HeldCents > BalanceCents |
| 4. ClosedSector | par iz `Visited` ima ClosureId u `slots` |
| DanglingSlot | red u `slots` sa OrderId za koji: nema sage; saga je Done sa Rejected ili Cancelled; saga je Done sa Refunded, a par nije u `Visited`; saga je Done sa Delivered, a slot nije prošao; ili Attempt reda nije tekući pokušaj sage |
| DroneOfFinishedSaga | dron Assigned ili InFlight, ili `assignments` Active, za narudžbu čija je saga Done |

Za „iznosi odgovaraju stanju" važi tabela iz prd.md 7. Za „u obradi" su dozvoljena oba reda, prije i poslije naplate, a za odbijenu i otkazanu naplaćeno je 0 ili C, uz isto toliko vraćeno.

Rezultat je konačan samo ako je broj aktivnih saga 0 (tech.md 10). Inače se kršenja ipak ispisuju, ali uz oznaku „nije konačan".

## 12. Seed i čuvanje podataka

- **Računi:** 11 redova u `accounts` i 11 Seed stavki u `ledger`. Ponovljen seed ne dodaje novac, jer txId već postoji.
- **Dronovi:** po 3 reda u svakoj zoni, svi Free. Ponovljen seed ne mijenja postojeće.
- **Čisto stanje:** dobija se uklanjanjem i ponovnim instaliranjem aplikacije.
- **Brisanje:** istorija se ne briše, jer je checker koristi, a količina je mala. Brišu se samo redovi u `activeSagas`, `signals` i outbox kolekcijama, i redovi u `slots` koje oslobodi Release, ako nemaju ClosureId (poglavlje 6).
