# 5. Kompenzacije, idempotentnost i checker

**Cilj:** svaki neuspjeh ostavlja čisto stanje, i to može da se dokaže.

**Zavisi od:** 4. **Dokumenti:** [prd.md](../prd.md) 5.4–5.6, 7 i 9 (O2, O3, O6); [db.md](../db.md) 4, 7 i 11; [tech.md](../tech.md) 3, 5.3, 5.5, 9, 10 i 11.

## Kako se provjerava

Kao u cjelini 4: logika sage u `Tests`, a ostalo u `Tests.Integration` uz `deploy.ps1 -SlotSeconds 5 -TestMode`. Testovi koji traže aplikaciju bez testnog režima imaju xUnit oznaku `[Trait("Category", "TestModeOff")]`. Pokreću se posebno, poslije `deploy.ps1 -SlotSeconds 5`, sa `dotnet test Tests.Integration --filter Category=TestModeOff`. U običnom pokretanju se preskaču, sa `--filter Category!=TestModeOff`.

Redoslijed i paralelan rad:

- 5.1 je u `Domain` i ne traži klaster.
- 5.3 i 5.4 mogu paralelno sa 5.1, jer su u orkestratoru i Client-u.
- 5.2 zavisi od 5.1, 5.3 i 5.4.
- 5.5 može odmah, jer koristi samo `SnapshotCollector` i checker iz cjeline 2.
- Skripte 5.6–5.8 dolaze na kraju.

## Zadaci

- [x] **5.1 Kompenzacije u SagaDecider-u.** Stanje Compensating po tech.md 5.3, sa `CompensationStep` iz db.md 7.
  Zavisi od: 4.1.
  Provjera (`Tests`):
  - Za FailStep 1–4 pozivi i njihov redoslijed odgovaraju tabelama iz tech.md 9 i 5.3. Za FailStep 3 i d = 3: Reserve za parove 1 i 2, Release za parove 2 i 1, Release drona, FinishUnflown sa Rejected, TestFailure i korakom 3.
  - Otkazivanje u WaitingTakeoff počinje sa RefundCharge, a narudžba završava kao otkazana sa UserCancelled.
  - Otkazivanje u Creating čeka ishod CreateAndHold. Uz Held kompenzacija poziva Release drona (bez dodjele ostavlja trag) i FinishUnflown sa UserCancelled, bez povrata novca i bez slotova. Uz NoFunds ili TestFailure saga završava kao odbijena sa tim razlogom, a otkazivanje se zanemaruje.
  - Signal otkazivanja u svakom stanju od Creating do WaitingTakeoff vodi u Compensating, a u TakingOff i kasnije se zanemaruje.
  - Nepoznat ishod u bilo kom koraku kompenzacije ponavlja isti korak.
  - NotAllowed u kompenzaciji ne pomjera sagu.
  - Signal koji stigne tokom kompenzacije ne mijenja StopStatus ni StopReason.
  - Svaka saga koja dođe do Done ima StopStatus i StopReason koje `Reasons` dozvoljava (prd.md 5.5).
  - Napomena iz 4.3: integracioni testovi `HundredConcurrentStartsGiveOneSagaAndOneActiveSaga` i `NotifyFlightTwiceGivesOneSignal` (`OrchestratorTests`) drže sagu aktivnom sa `FailStep` 2, koja do 5.1 čeka u Compensating. Poslije 5.1 ta saga brzo dolazi do Done, pa se testovi prilagođavaju da koriste sagu koja duže ostaje aktivna (npr. `X-Reserve-Delay-Ms`), bez dronova zona koje provjerava test iz 3.6 dok saga traje.
- [x] **5.2 Konačna stanja na klasteru.** Po jedna narudžba za svaki razlog koji se može izazvati bez oluje.
  Zavisi od: 5.1, 5.3 i 5.4.
  Provjera (int.):
  - InsufficientFunds: user0
  - NoDrone: četvrta narudžba u zoni čija su 3 drona zauzeta
  - NoSlot: (3, 2) se zatvara na 10 slotova, zatim narudžba za (4, 3), pa sva 3 pokušaja nailaze na zatvoren sektor
  - TestFailure za k = 1–4
  - UserCancelled: otkazivanje u WaitingTakeoff

  Za svaku narudžbu GET vraća očekivani status, razlog i tekst razloga. Poslije svih, checker nad računima iz seed-a, njihovim narudžbama i svim dronovima vraća 0 kršenja, a rezultat je konačan. Ne provjerava se cijeli snimak, jer testovi iz cjeline 3 na istoj instalaciji ostavljaju rezervacije bez sage (odluka uz 5.2, 22.12.2026.). MissedDeparture se provjerava samo u 5.1, jer se na klasteru ne može pouzdano izazvati.
- [x] **5.3 Otkazivanje.** `RequestCancelAsync` po tabeli iz db.md 7, atomičan početak polijetanja iz 4.3, i ruta POST `/api/orders/{id}/cancel` (tech.md 3).
  Zavisi od: 4.3 i 4.5.
  Provjera (int.):
  - Otkazivanje u WaitingTakeoff: 202, a narudžba je otkazana sa UserCancelled. U `ledger` postoji Refund, iznosi narudžbe su 0, C i C, stanje računa je kao prije narudžbe, dron je Free, a narudžba nema zauzetih slotova.
  - Ponovljeno otkazivanje vraća 202 i ne dodaje drugi signal.
  - Otkazivanje u letu vraća 409 `too_late`, a narudžba stiže do isporučene.
  - Otkazivanje završene narudžbe vraća 409 `already_finished`, a tuđe 404.
  - **Trka sa polijetanjem**, bar 100 narudžbi:
    - Koriste se odredišta sa d = 1 u sve 4 zone, najviše 12 narudžbi istovremeno, po jedna za svaki dron.
    - Otkazivanje se šalje u slučajnom trenutku od 300 ms prije do 300 ms poslije početka slota s0.
    - Svaka narudžba završava ili kao otkazana, uz odgovor 202, ili kao isporučena, uz odgovor 409 `too_late`. Nijedna ne završava drugačije, i nijedna nema oba ishoda.
    - Svaki ishod se desio bar 10 puta, pa je trka zaista isprobana.
    - Checker nad podacima trke (njeni korisnici i narudžbe, i svi dronovi) na kraju vraća 0 kršenja, jer testovi iz cjeline 3 na istoj instalaciji ostavljaju rezervacije bez sage (odluka uz 5.3, 22.12.2026.).
    - Oko polovine narudžbi u trci bude isporučeno i naplaćeno, pa bi trka sa user0–user10 poslije nekoliko pokretanja na istoj instalaciji potrošila njihove račune. Zato svaka traka ima svog `test-{guid}` korisnika (cjelina 3, „Kako se provjerava"), a otkazivanje ide direktno na orkestrator (`RequestCancelAsync`), jer Client prima samo user0–user10. Provjeravaju se ishodi Accepted i TooLate, koje Client vraća kao 202 i 409 `too_late`. Odgovore rute provjeravaju ostali testovi ovog zadatka (odluka uz 5.3, 22.12.2026.).
- [x] **5.4 Testni režim.** `X-Fail-Step`, `X-Reserve-Delay-Ms` i `X-Departure-Delay-Slots` u Client-u i orkestratoru, i ruta POST `/api/admin/storm-outbox`, po tech.md 9 (odluka uz 5.4, 22.12.2026.).
  Zavisi od: 4.3 i 4.5.
  Provjera:
  - (int.) U testnom režimu `X-Fail-Step: 5` i `X-Reserve-Delay-Ms: -1` daju 400 `invalid_test_header`.
  - (int.) U testnom režimu `X-Reserve-Delay-Ms: 1000` produžava rezervaciju za (4, 3) za bar 2 s.
  - (int., TestModeOff) Narudžba sa `X-Fail-Step: 2` je isporučena, a `/api/admin/storm-outbox` vraća 409.
- [x] **5.5 Checker kao ruta.** GET `/api/admin/invariants` po tech.md 3 i 10: broj aktivnih saga prije i poslije snimka, `SnapshotCollector` i `InvariantChecker`.
  Zavisi od: 2.8b, 2.8c i 4.3.
  Provjera (int.): dok je saga u toku, `final` je false. Poslije njenog kraja `final` je true i nema kršenja. Test gleda samo kršenja svoje narudžbe, svog korisnika i svih dronova, jer testovi iz cjeline 3 na istoj instalaciji ostavljaju rezervacije bez sage; ruta uvijek vraća kršenja cijelog snimka (odluka uz 5.5, 22.12.2026.).
- [x] **5.6 invarijante.ps1.**
  - Parametar `-TimeoutSeconds`, podrazumijevano 600.
  - Svake sekunde čita `/api/admin/state` dok `activeSagaCount` ne bude 0, zatim poziva `/api/admin/invariants`. Ako `final` nije true, ponovo čeka, najviše 3 puta.
  - Ispisuje „Kršenja: 0" ili tabelu sa pravilom, subjektom i detaljima.
  - Izlazni kod je 0 samo za konačan rezultat bez kršenja.

  Zavisi od: 5.5.
  Provjera: na stanju poslije 5.2 ispisuje 0 kršenja. Pokrenuta dok je narudžba u toku, čeka njen kraj, pa ispisuje 0 kršenja.
- [x] **5.7 kompenzacije.ps1.** Za k = 1–4, uz T = 5 s:
  - Naručuje za (4, 3) kao user1, sa novim ključem i `X-Fail-Step: k`.
  - Čeka konačno stanje, najviše 60 s.
  - Ispisuje stanje i razlog narudžbe, Balance i Held računa, stanja tri drona zone 0 i slotove koje narudžba drži.
  - Prije i poslije svake narudžbe poredi raspoloživi iznos i provjerava da su sva 3 drona zone 0 Free i da narudžba ne drži nijedan slot.
  - Za k = 3 iz `/api/admin/sagas/{orderId}` ispisuje i parove: prvih d − 1 bili su Reserved, a sada su Released. To pokazuje otkaz na sredini rute (O2).
  - Ako aplikacija nije u testnom režimu, umjesto toga šalje jednu narudžbu sa `X-Fail-Step: 2` i provjerava da je isporučena (O2, posljednji kriterijum).
  - Izlazni kod je 0 samo ako su sve provjere prošle.

  Zavisi od: 5.2 i 5.6.
  Provjera: skripta prolazi i u testnom režimu i bez njega, a `invarijante.ps1` poslije nje ispisuje 0 kršenja.
- [ ] **5.8 dupli-klik.ps1.**
  - Kao user2 šalje 100 istovremenih POST zahtjeva sa istim ključem i istim odredištem (4, 3). Koristi `System.Net.Http.HttpClient` iz PowerShell-a i čeka sve zadatke, jer PowerShell 5.1 nema `ForEach-Object -Parallel`.
  - Prije slanja provjerava da zona 0 ima slobodan dron.
  - Ispisuje broj odgovora po statusu i broj različitih orderId-jeva u odgovorima 202. Odgovori 503 su dozvoljeni, ali se ispisuju.
  - Čeka konačno stanje.
  - Provjerava: tačno jedan orderId; tačno jedna narudžba više u listi korisnika; narudžba je isporučena; stanje računa je manje tačno za C.
  - Izlazni kod je 0 samo ako sve vrijedi.

  Zavisi od: 4.5 i 5.6.
  Provjera: skripta prolazi 3 puta zaredom, a `invarijante.ps1` poslije nje ispisuje 0 kršenja.

## Gotovo kada

- Prolaze kriterijumi za O2 i O3 iz prd.md 9, i kriterijumi za O6 koji se odnose na O2 i O3. Za O4, O5 i O7 provjeravaju se u cjelinama 6 i 7.
- `invarijante.ps1` ispisuje 0 kršenja poslije `kompenzacije.ps1` i poslije `dupli-klik.ps1`.
- `dotnet test Tests` i svi integracioni testovi prolaze 3 puta zaredom, a testovi TestModeOff jednom.

## Napomena

Otkaz koraka 4 ne isprobava povrat novca, jer tada naplata nije ni uspjela. Povrat prije polijetanja se provjerava otkazivanjem narudžbe koja čeka polijetanje (5.3) i olujom (cjelina 6).
