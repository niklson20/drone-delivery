# 3. Servisi učesnici i seed

**Cilj:** OrderService, DroneService i AirspaceService sa svim transakcijama koje ne zavise od leta, bez orkestratora.

**Zavisi od:** 2. **Dokumenti:** [db.md](../db.md) 1, 4, 5, 6 i 12; [tech.md](../tech.md) 2.1, 3, 4, 7 i 11.2.

## Kako se provjerava

Provjere označene sa „(int.)" su testovi u `Tests.Integration` (tech.md 11.2), nad aplikacijom instaliranom sa `deploy.ps1 -SlotSeconds 5 -TestMode`. Da se testovi međusobno ne ometaju:

- Svaki test pravi svoje orderId-jeve iz novog GUID-a, a ne koristi korisnike iz seed-a: koristi `test-{guid}` korisnike sa sopstvenim `SeedAccount`. Servisi ne provjeravaju oblik userId-ja; to radi samo Client (tech.md 3). Zato `seed.ps1` u 3.12 očekuje tačno 11 računa samo na čistoj aplikaciji.
- Rezervacije koriste slotove daleko u budućnosti, tekući slot + 1000 i više, osim kada test baš provjerava granicu tekućeg slota.
- Testovi zatvaranja koriste sektore koje drugi testovi ne koriste. Ti sektori su navedeni u jednoj konstanti u `Tests.Integration`.
- Testovi dodjele dronova na kraju oslobode sve svoje dodjele, a na početku provjere da zona ima 3 slobodna drona.

Svaki test se pokreće 3 puta zaredom bez ponovne instalacije i mora proći svaki put.

## Zadaci

- [x] **3.1 Uklanjanje probe.** Ukloniti `IProbeService` i rute `/api/probe`. AirspaceService implementira `IAirspaceService`: Reserve tačno po db.md 6 i GetSnapshot. Ostale metode bacaju `NotImplementedException` do zadatka u kojem dolaze (3.7, 3.8, 6.4). Integracioni test iz 1.8 prepisati tako da upisuje rezervaciju u dalekom budućem slotu, obori primarnu repliku te particije i provjeri rezervaciju u snimku.
  Provjera: test iz 1.8 prolazi u novom obliku (int.).

### OrderService

- [x] **3.2 Računi, seed i čitanje.** `SeedAccount`, `GetSnapshot`, i `IOrderQueries` sa `ExpectedDeliveryAt` (tech.md 4). Tekst stanja iz prd.md 5.1 se dodaje u `Domain.Reasons`, jer ga `OrderView` nosi (tech.md 2.1).
  Provjera (int.):
  - dva uzastopna seed-a ne mijenjaju stanje računa
  - svaki račun je u particiji koju daje `ForAccount`
  - poziv preko `IOrderQueries` radi na istom listener-u kao `IOrderService`, čime se potvrđuje pretpostavka iz cjeline 2
Zadaci 3.3a i 3.3b mijenjaju isti servis, pa se rade redom, a ne paralelno.

- [x] **3.3a Narudžba.** CreateAndHold, SetStatus i FinishUnflown, tačno po tabeli u db.md 4.
  Zavisi od: 3.2 i 2.8c (checker za pravilo 3).
  Provjera (int.):
  - svaka operacija pozvana dva puta ima isti ishod i efekat kao jednom
  - korisnik sa 1 € dobija NoFunds, a stanje računa ostaje isto
  - `ForceReject` daje odbijenu narudžbu sa TestFailure i korakom 1
  - SetStatus za prelaz koji nije u prd.md 5.2 vraća NotAllowed i ne mijenja narudžbu
  - kreirana, SetStatus u obradi, pa FinishUnflown (odbijena): Held narudžbe i računa je 0, a u `ledger` postoje Hold i Release
  - FinishUnflown iz kreirane u odbijenu vraća NotAllowed, jer taj prelaz nije u prd.md 5.2
  - FinishUnflown prije CreateAndHold, pa zakašnjeli CreateAndHold: AlreadyFinished, i Held računa se ne mijenja
  - GetOrder sa drugim korisnikom vraća null
  - poslije svakog scenarija checker nad snimkom OrderService-a ne prijavljuje kršenje pravila 3
- [x] **3.3b Novac.** Charge, RefundCharge i StormRefund, tačno po tabeli u db.md 4.
  Zavisi od: 3.3a.
  Provjera (int.):
  - svaka operacija pozvana dva puta ima isti ishod i efekat kao jednom
  - naplata, povrat i FinishUnflown (otkazana): iznosi narudžbe su 0, C i C, a stanje računa je kao prije narudžbe
  - naplata, SetStatus u letu i StormRefund: narudžba je vraćena sa razlogom Storm, iznosi su 0, C i C, a u `ledger` postoji `storm-refund`
  - Charge poslije FinishUnflown vraća NotProcessing
  - FinishUnflown poslije naplate bez povrata vraća NotAllowed
  - StormRefund za narudžbu koja nije u letu vraća NotAllowed
  - poslije svakog scenarija checker nad snimkom OrderService-a ne prijavljuje kršenje pravila 3
- [x] **3.4 Istovremene naplate.** 20 istovremenih Charge za istu narudžbu. Zavisi od: 3.3b.
  Provjera (int.): tačno jedna stavka Charge u `ledger`, a stanje računa je umanjeno tačno za C.

### DroneService

- [x] **3.5 Imenovane particije i seed.** `Seed` i `GetSnapshot`; zona se čita iz imena particije.
  Provjera (int.): snimak pokazuje 12 slobodnih dronova, i to `z{n}-d1` do `z{n}-d3` u particiji `zone-{n}`. Ponovljen seed ne mijenja ništa.
- [x] **3.6 Dodjela i oslobađanje.** Assign i Release po db.md 5.
  Provjera (int.):
  - od 10 istovremenih dodjela u jednoj zoni uspijevaju tačno 3, sa različitim dronovima, a ostalih 7 vraća NoDrone
  - ponovljen Assign vraća isti dron
  - Assign poslije Release vraća AlreadyReleased, a dron ostaje slobodan
  - Release prije Assign ostavlja trag, pa kasniji Assign vraća AlreadyReleased
  Dodjela drona čiji je povratak završen provjerava se u 4.4, jer tek tada postoje letovi.

### AirspaceService

- [x] **3.7 Reserve i Release** po db.md 6. Reserve je urađen u 3.1; ovdje se dodaje Release i provjerava oboje.
  Provjera (int.):
  - od 50 istovremenih rezervacija istog para, za različite narudžbe, uspijeva tačno jedna, a ostale vraćaju Taken
  - ponovljen Reserve iste narudžbe i pokušaja vraća Reserved bez izmjene
  - Reserve poslije Release za isti pokušaj vraća AlreadyReleased, i to i kada je Release stigao prije Reserve
  - Release sa drugim Attempt ne briše rezervaciju
  - Reserve za tekući slot vraća SlotStarted
  - 20 parova istovremenih Reserve i Release iste narudžbe i pokušaja završava bez `TimeoutException`, a svaki put bez rezervacije na kraju
- [x] **3.8 CloseSector, ConfirmEntry i GetClosures** po db.md 6.
  Provjera (int.):
  - zatvaranje na 3 slota obuhvata tekući + 1 do tekući + 3
  - rezervacija u tom intervalu dobija obavještenje u `stormOutbox`, a rezervacija van njega ne dobija
  - isti closureId dva puta vraća Existing sa istim intervalom i ne dodaje obavještenja
  - kod dva zatvaranja koja se preklapaju ostaje prvi ClosureId
  - ConfirmEntry vraća Open, Closed i NotReserved u odgovarajućim slučajevima
  - Release reda sa ClosureId ostavlja zatvaranje
  - GetClosures vraća zatvaranja sektora od najnovijeg
- [x] **3.9 Trka rezervacije i zatvaranja.** Bar 200 puta istovremeno Reserve i CloseSector nad parom koji još nema red, svaki put za drugi sektor ili tekući slot.
  Provjera (int.): svaki put je ili Reserve vratio Closed, ili postoji obavještenje u `stormOutbox` za tu narudžbu. Nijednom nisu oba uspjela bez obavještenja.
  Poziv koji baci izuzetak ima nepoznat ishod (tech.md 4). Zato se ne ponavlja: ponovljen CloseSector vratio bi Existing, a ponovljen Reserve SlotStarted. Takva trka se ne broji u 200, a njen ishod se provjerava kroz stanje na kraju: zatvoren red sa rezervacijom te narudžbe mora imati obavještenje. Test ispisuje svaku takvu trku sa tipom izuzetka.

### Client i skripte

- [x] **3.10 Snimci svih particija.** `SnapshotCollector` u `Infrastructure` skuplja snimke tri servisa sa svih particija, preko liste particija iz `Infrastructure.Proxies`, i spaja ih u `SystemSnapshot`. Isti kod koriste Client i integracioni testovi. Od cjeline 4 uključuje i orkestrator.
  Provjera (int.): spojeni snimak sadrži svih 11 računa iz seed-a i 12 dronova, a nijedan red se ne pojavljuje dva puta. Računi testnih korisnika su dozvoljeni.
- [x] **3.11 Admin rute.** `/api/admin/seed`, `/api/admin/state` i `/api/admin/partition-key`, po tech.md 3. Do cjeline 4 `activeSagaCount` je 0, bez poziva orkestratoru.
  Provjera: `partition-key?sectorId=4-3` vraća `-535634175959103844`.
- [x] **3.12 common.ps1 i seed.ps1.** Pravila za skripte iz tech.md 11. `seed.ps1` poziva seed, čita stanje i ispisuje račune, dronove i broj narudžbi. Izlazni kod je 0 samo ako je stanje kao u O1. `deploy.ps1` iz 1.7 je samostalan; ovdje i on prelazi na povezivanje sa klasterom iz `common.ps1`.
  Provjera: na čistoj aplikaciji skripta ispisuje 11 računa sa zadatim stanjem, 12 slobodnih dronova i 0 narudžbi. Isti ispis i izlazni kod 0 daje i drugo pokretanje.
- [ ] **3.13 Client ostaje na svom čvoru.** Klaster ponekad premješta jedinu instancu Client-a na drugi čvor. Nova instanca se otvara prije nego što se stara zatvori, a svih 5 čvorova je na istom računaru, pa je port 8080 zauzet („address already in use"). Client i dalje radi, ali su i on i aplikacija u stanju Warning. Treba spriječiti ili otežati to premještanje. Prijedlog je `DefaultMoveCost` za Client u `ApplicationManifest.xml`; način potvrditi sa korisnikom i upisati u tech.md 2.2.
  Zavisi od: 1.6 i 1.7.
  Provjera: poslije `deploy.ps1 -SlotSeconds 5 -TestMode`, 10 minuta bez ikakvih izmjena, Client stalno ima tačno jednu instancu, na istom čvoru, a zdravlje aplikacije je `Ok`. Ponoviti 3 puta.

## Gotovo kada

- `seed.ps1` na čistoj aplikaciji daje očekivano početno stanje (O1, prvi kriterijum).
- Svi integracioni testovi prolaze 3 puta zaredom, uključujući trku iz 3.9.
- `dotnet test Tests` i dalje prolazi.

## Rizik

- Zadatak 3.9 provjerava pretpostavku da `LockMode.Update` zaključava i ključ koji još ne postoji. Ako padne, Reserve i CloseSector prvo upisuju prazan red, pa tek onda odlučuju. Tada ažurirati db.md 6.
- Ako `IOrderQueries` ne radi na istom listener-u (3.2), interfejsi za čitanje dobijaju poseban listener sa imenom `query`, kao na Vježbi 5. Tada ažurirati tech.md 4.
