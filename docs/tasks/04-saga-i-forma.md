# 4. Saga do isporuke i forma

**Cilj:** korisnik preko forme naruči dostavu i paket stigne.

**Zavisi od:** 3. **Dokumenti:** [prd.md](../prd.md) 5 i 9 (O1); [db.md](../db.md) 5, 7–10; [tech.md](../tech.md) 3, 5, 6 i 11.

## Kako se provjerava

Zadaci 4.1, 4.2 i `FlightDecider` iz 4.4 se provjeravaju u `Tests`, bez klastera, sa `FakeSlotClock`, lažnim servisima i `InMemorySagaStore` (u `Tests`). Provjere označene sa „(int.)" su u `Tests.Integration`, uz `deploy.ps1 -SlotSeconds 5 -TestMode` i pravila iz cjeline 3.

Redoslijed i paralelan rad:

- 4.1 i `FlightDecider` iz 4.4 mogu paralelno, jer su u različitim folderima `Domain`-a.
- 4.2 zavisi od 4.1, a 4.3 od 4.2.
- Dio 4.4 u DroneService-u može paralelno sa 4.1–4.3, jer je u drugom projektu.
- 4.5 zavisi od 4.3, 4.6 od 4.5, a 4.7 od svih ostalih.

## Zadaci

- [x] **4.1 SagaDecider.** `Domain/Saga/SagaDecider`: `Next` i `Apply` (tech.md 5.5) za korake 1–5 i isporuku, po tabeli prelaza iz db.md 7, rezervaciji iz tech.md 5.2 i polijetanju iz 6.2. Kompenzacija se pravi u cjelini 5; do tada saga u Compensating samo čeka.
  Zavisi od: cjelina 2.
  Provjera (`Tests`):
  - **Osnovni tok.** Za (4, 3) redoslijed poziva i stanja odgovara redovima 1–6 iz db.md 10.
  - **Rezervacija:** Taken na drugom paru oslobađa prvi par i počinje pokušaj 2 sa s0 + 1. Početak s0 tokom rezervacije počinje novi pokušaj. Tri neuspjela pokušaja daju Compensating sa NoSlot, a FailedAttempts ima 3 stavke sa uzrokom.
  - **FailStep 1–4** se ponaša po tabeli iz tech.md 9, a otkaz koraka 3 ne pokreće novi pokušaj.
  - **Odbijanje u koraku 1:** NoFunds daje Done sa Rejected i InsufficientFunds, bez kompenzacije.
  - **Polijetanje:** prije s0 Next vraća čekanje do početka s0. Poslije prozora: Compensating sa MissedDeparture, bez poziva TakeOff. TakeOff TooLate: Compensating sa MissedDeparture. ConfirmEntry Closed: Release drona, pa uz Ok Compensating sa Storm, a uz NotAllowed (pivot pređen prije pada) SetStatus u letu i InFlight (tech.md 6.2).
  - **Nemogući ishodi** (NotReserved prije polijetanja, NotProcessing kod naplate) ne mijenjaju sagu.
  - **Isporuka:** signal Delivered vodi u SetStatus isporučena, pa u Done.
  - Svaki prelaz koji `Apply` napravi dozvoljava `SagaTransitions`.
- [x] **4.2 SagaRunner.** `Domain/Saga/SagaRunner`, `ISagaStore` i `ISagaParticipants` po tech.md 5.5.
  Zavisi od: 4.1.
  Provjera (`Tests`):
  - Stanje sage je upisano prije svakog poziva servisu: lažni store bilježi redoslijed upisa i poziva.
  - Lažni servis koji prvo baci `TimeoutException`, pa uspije, dobija oba puta iste argumente, a efekat je kao poslije jednog poziva. Razmaci rastu kao u tech.md 5.5.
  - Saga čiji servis ne odgovara ne zadržava ostale: 20 drugih saga stigne do Done, dok ona čeka.
  - Istovremeno se izvršava najviše 16 saga, a nijedna saga nema dva zadatka u isto vrijeme.
  - Novi `SagaRunner` nad istim store-om, kao poslije failover-a, nastavlja svaku sagu od posljednjeg upisanog stanja.
  - Upis signala budi petlju odmah, bez čekanja otkucaja.
- [x] **4.3 Orkestrator.** `ISagaStore` nad `sagas`, `signals` i `activeSagas`, uključujući atomičan početak polijetanja (db.md 7, tech.md 6.2). `ISagaParticipants` preko `Infrastructure.Proxies`. `StartAsync` (FailStep i ReserveDelayMs samo u testnom režimu), `GetSagaAsync`, `GetSagaForAdminAsync`, `NotifyFlightAsync` i `GetSnapshotAsync`, a `RunAsync` pokreće `SagaRunner`. `/api/admin/state` sada čita i `activeSagaCount`, a ruta GET `/api/admin/sagas/{orderId}` (tech.md 3) vraća `SagaView` za skripte iz 5.7 i 6.8 (odluka uz 4.3, 21.12.2026.).
  Zavisi od: 4.2 i cjelina 3.
  Provjera (int.):
  - Start sa istim ključem vraća Existing, a sa drugim odredištem KeyConflict, bez izmjene sage.
  - 100 istovremenih Start iste narudžbe daje jedan red u `sagas` i jedan u `activeSagas`.
  - NotifyFlight poslat dva puta daje jedan signal. Za sagu koja je Done vraća Ignored.
  - GetSaga sa drugim korisnikom vraća null.
- [x] **4.4 Let u DroneService-u.** TakeOff, petlja iz tech.md 6.3 (letovi, povratak, `droneOutbox`), Deliver i FinishReturn. Odluka leta je u `Domain/Flight/FlightDecider`.
  Zavisi od: cjelina 3; slanje iz `droneOutbox` traži `NotifyFlightAsync` iz 4.3.
  Provjera:
  - (`Tests`) FlightDecider: sektori se provjeravaju redom, svaki za slot s0 + k − 1. Poslije propuštena 2 slota oba sektora se provjeravaju u istom otkucaju. Isporuka je tek kada su svi sektori u `Visited` i tekući slot ≥ s0 + d.
  - (int.) TakeOff poslije prozora vraća TooLate, a dron ostaje Assigned. Ponovljen TakeOff vraća Ok i ne pravi drugi let.
  - (int.) Release drona poslije polijetanja vraća NotAllowed, i dok je dron InFlight i kada je dodjela Flown (db.md 5, tech.md 6.2; izmjena Release-a urađena uz 4.1).
  - (int.) Let pokrenut direktnim pozivima (Assign, Reserve svih parova, TakeOff u prozoru):
    - `Visited` je jednak ruti, sa slotovima s0 + k − 1
    - poslije isporuke dron je Returning sa FreeAtSlot = s0 + 2d i slobodan je na početku tog slota
    - u `droneOutbox` je bio događaj Delivered, koji je obrisan kada ga je orkestrator potvrdio. Snimak DroneService-a zato nosi i `droneOutbox` (db.md 11); test provjerava da je let Delivered, jer je događaj upisan u istoj transakciji, i da događaja poslije toga nema u snimku (odluka uz 4.4, 21.12.2026.)
  - (int.) Dron Returning sa FreeAtSlot ≤ tekući slot može se dodijeliti i prije nego što ga FinishReturn oslobodi (prebačeno iz 3.6).
- [x] **4.5 Sesija i API.** Rute za sesiju i narudžbe iz tech.md 3, sa provjerom unosa, kodovima grešaka i čitanjem statusa iz OrderService-a ili sage. Tekst stanja (`statusText`) i razloga je već u `Domain.Reasons` (zadatak 3.2), a OrderService ga upisuje u `OrderView` (tech.md 2.1 i 3).
  Zavisi od: 4.3.
  Provjera (int., preko HTTP-a):
  - bez kolačića 401, a za nepoznatog korisnika 400
  - odredište van mreže i sektor baze daju 400 `invalid_destination`, i saga se ne pravi
  - bez ključa ili sa neispravnim ključem 400 `invalid_key`
  - prva narudžba daje 202 sa `Location` i `{ orderId }`, a isti ključ ponovo daje 202 sa istim orderId
  - isti ključ sa drugim odredištem daje 409 `key_conflict`
  - GET odmah poslije 202 vraća 200, nikad 404
  - drugi korisnik za tuđu narudžbu dobija 404
  - Client prima samo user0–user10, pa HTTP testovi naručuju kao user0: narudžba mu je uvijek odbijena (100 centi, a cijena je bar 330), pa ne uzima ni dron ni slotove i ne ometa ostale testove; čita user1 (odluka uz 4.5, 21.12.2026.)
- [x] **4.6 Forma.** Stranica iz tech.md 3: izbor korisnika, odredište, skriveni ključ, lista narudžbi koja se osvježava svake sekunde.
  Zavisi od: 4.5.
  Provjera, ručno u pregledaču, zapisati ishod u ovom zadatku:
  - dvostruki klik na „Naruči" daje jednu narudžbu
  - druga narudžba poslije prve dobija novi orderId
  - stanje prelazi iz „kreirana" ili „u obradi" u „u letu" i „isporučena" bez osvježavanja stranice
  - za user0 se prikazuje „odbijena" sa razlogom „nedovoljno sredstava na računu"
  - Ishod (21.12.2026., `-SlotSeconds 5 -TestMode`, poslije `seed.ps1`): za user1 je dvostruki klik za (4, 3) dao jednu narudžbu, druga narudžba (5, 5) je dobila novi orderId, a obje su bez osvježavanja stranice stigle do „isporučena" (3,90 € i 4,20 €); za user0 su sve narudžbe „odbijena" sa razlogom „nedovoljno sredstava na računu". Korisnik je ponovio provjeru poslije izmjene forme (izbor korisnika u formi, tech.md 3) i potvrdio da je prošla.
- [x] **4.7 Osnovni tok (O1).** Integracioni test i ručna provjera kroz formu. Snimke za checker test skuplja preko `SnapshotCollector`-a iz `Infrastructure` (3.10).
  Zavisi od: 4.1–4.6.
  Provjera (int., na čistoj instalaciji poslije `seed.ps1`; test to navodi u nazivu):
  - user1 za (4, 3) dobija isporučenu narudžbu, a račun je 9610 / 0, kao red 6 u db.md 10
  - dron je ponovo Free na početku slota s0 + 2d
  - user0 dobija odbijenu narudžbu sa InsufficientFunds, a račun ostaje 100 / 0
  - tri istovremene narudžbe korisnika user1, user2 i user3 za isto odredište polaze u s0, s0 + 1 i s0 + 2, i sve tri su isporučene
  - checker nad snimkom poslije toga ne prijavljuje nijedno kršenje, a rezultat je konačan
  - Ishod ručne provjere kroz formu (21.12.2026., `-SlotSeconds 5 -TestMode`, poslije `seed.ps1`): narudžba korisnika user1 za (4, 3) je stigla do „isporučena", a račun je 9610 / 0. Poslije isporuke je svih 12 dronova Free, bez aktivnih slotova i aktivnih saga. Narudžba korisnika user0 je „odbijena" sa razlogom „nedovoljno sredstava na računu", a račun je ostao 100 / 0.

## Gotovo kada

- Prolaze svi kriterijumi za O1 iz prd.md 9, i kroz test 4.7 i ručno kroz formu.
- `dotnet test Tests` i svi integracioni testovi prolaze 3 puta zaredom.

## Rizik

Uz T = 5 s prozor za polijetanje je 1,25 s, a otkucaj petlje 200 ms, pa polijetanje ima malo rezerve. Ako se u 4.7 pojavljuje MissedDeparture bez jasnog razloga, prvo izmjeriti trajanje koraka TakingOff iz logova (ConfirmEntry za 3 para i TakeOff), pa tek onda mijenjati kod. Ne povećavati TakeoffWindowPercent bez izmjene T2.
