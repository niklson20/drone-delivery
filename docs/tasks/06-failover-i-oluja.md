# 6. Failover i oluja

**Cilj:** sistem ostaje ispravan kada padne replika i kada oluja zatvori sektor.

**Zavisi od:** 5. **Dokumenti:** [prd.md](../prd.md) 6 i 9 (O4, O5); [db.md](../db.md) 5–7 i 9; [tech.md](../tech.md) 5.4, 5.5, 6.3, 7 i 11.

## Kako se provjerava

Kao u cjelinama 4 i 5. Integracioni testovi koji obaraju repliku koriste `FabricClient.FaultManager` (tech.md 11.2). Poslije testa sačekaju da sve particije budu zdrave, prije nego što počne sljedeći test.

Redoslijed i paralelan rad:

- 6.1 i 6.2 mogu paralelno: 6.1 je u AirspaceService-u i orkestratoru, 6.2 u `Domain`.
- 6.3 zavisi od 6.1, 6.2 i 4.4, a 6.4 od 6.3.
- 6.5 zavisi samo od 3.8, pa može odmah.
- 6.6 dolazi poslije 6.1–6.5.
- 6.7 i 6.8 mogu odmah poslije cjeline 5.

## Zadaci

### Oluja

- [x] **6.1 Slanje iz stormOutbox.** Petlja u AirspaceService-u i `NotifyStormAsync` u orkestratoru (tech.md 7), sa pauzom u testnom režimu.
  Zavisi od: 3.8 i 4.3.
  Testovi iz 3.8 i 3.9 čitaju redove iz `stormOutbox`, koje petlja sada briše. Zato prije zatvaranja pauziraju slanje sa `SetStormOutboxPausedAsync`, a na kraju ga ponovo uključe.
  Provjera (int.):
  - Zatvaranje sektora sa rezervacijom dovodi do signala u orkestratoru, a poruka nestaje iz `stormOutbox`.
  - Primarna replika AirspaceService-a oboreno odmah poslije CloseSector: obavještenje ipak stigne, i to jednom.
  - Poruka poslata dva puta daje jedan signal. Za završenu sagu ishod je Ignored.
- [x] **6.2 Oluja u SagaDecider-u.** Tabela „Obrada u sagi" i StormReturning iz tech.md 7.
  Zavisi od: 5.1.
  Provjera (`Tests`):
  - obavještenje u svakom stanju sage vodi u ishod iz tabele
  - obavještenje za par koji saga ne drži, ili za raniji pokušaj, se zanemaruje
  - u TakingOff odluka čeka ishod polijetanja, u oba smjera
  - StormReturning poziva Abort, zatim Release samo za parove iza k, obrnutim redom, pa StormRefund
  - Abort AlreadyDelivered vodi u isporučenu, bez povrata
  - signal Aborted vodi istim putem
- [x] **6.3 Oluja na klasteru.** Abort u DroneService-u po tech.md 7, sa EnterSector koji ne upisuje sektor dvaput.
  Zavisi od: 6.1, 6.2 i 4.4.
  Provjera (int.):
  - **Prije polijetanja:** zatvaranje sektora na ruti narudžbe u WaitingTakeoff vodi u otkazanu sa razlogom Storm. Novac je vraćen kroz `refund`, a dron i svi slotovi su oslobođeni.
  - **U letu:** narudžba za (4, 4), a sektor (4, 4) se zatvara dok je dron u k-tom sektoru. Narudžba postaje vraćena sa razlogom Storm, u `ledger` postoji `storm-refund`, parovi iza k su oslobođeni, a parovi do k ostaju. Dron je slobodan na početku slota s0 + 2k.
  - **Pomjeren polazak:** (3, 2) se zatvara na 1 slot, pa narudžba za (4, 3) polazi slot kasnije i biva isporučena. FailedAttempts ima uzrok Closed i closureId. Ovo stanje koristi i eval, slučaj 3.
- [x] **6.4 Prekid bez obavještenja.** Slanje iz `stormOutbox` se pauzira (POST `/api/admin/storm-outbox`), pa se zatvara sektor ispred drona.
  Zavisi od: 6.3.
  Provjera (int.):
  - ConfirmEntry prekida let, a DroneService šalje događaj Aborted
  - narudžba postaje vraćena
  - nijedan par iz `Visited` nije zatvoren (invarijanta 4)
  - poslije nastavka slanja obavještenje stiže i zanemaruje se, a stanje se ne mijenja
- [x] **6.5 Granica slota.** `Domain.ClosureWindow.Plan` i njegova upotreba u CloseSector (tech.md 7).
  Zavisi od: 3.8.
  Provjera:
  - (`Tests`) ako je F počeo između dva čitanja sata, Plan traži ponavljanje, a novo zatvaranje počinje od F + 1; ako nije, interval je [F, F + Slots − 1]
  - (int.) bar 50 puta: rezervacija za slot F, zatim CloseSector za taj sektor poslat u slučajnom trenutku od 50 ms prije do 50 ms poslije početka slota F, i ConfirmEntry za F čim F počne. Ako je zatvaranje zaključalo red prije početka F, ono obuhvata F; inače počinje od F + 1. Svaki put: ako red za F ima ClosureId, ConfirmEntry vraća Closed; ako nema, zatvaranje počinje od F + 1. Oba slučaja su se desila bar 10 puta. Na jednoj granici slota provjerava se više sektora odjednom, npr. 10, svaki sa svojom rezervacijom i svojim slučajnim trenutkom. Svaki sektor ima svoj red, pa se pokušaji ne smetaju, a 50 pokušaja traje oko 5 slotova umjesto 50.
- [x] **6.6 Ruta `/api/admin/closures` i oluja.ps1.** Ruta po tech.md 3 (Slots od 1 do 100, closureId GUID). Skripta za scenario iz O5, uz T = 15 s:
  - Provjerava da su sva 3 drona zone 0 slobodna.
  - Istovremeno šalje tri narudžbe za (4, 4), kao user4, user5 i user6, koje dobijaju s0, s0 + 1 i s0 + 2 (4.7).
  - Čeka da druga narudžba bude u letu, pa zatvara (4, 4) na 10 slotova.
  - Čeka konačna stanja i povratak sva 3 drona.
  - Ispisuje stanje i razlog za svaku narudžbu, stanje računa i stanje dronova.
  - Na kraju pokreće `invarijante.ps1`.
  - Izlazni kod je 0 samo ako su prve dvije narudžbe vraćene sa Storm, treća otkazana sa Storm, sva tri računa kao prije, svi dronovi slobodni i 0 kršenja.
  - txId povrata (`storm-refund` i `refund`) skripta ne ispisuje, jer to specifikacija ne traži, a nijedna ruta ne vraća `ledger`. Sopstveni txId provjeravaju testovi iz 6.3, a iznose iz `ledger` checker (odluka uz 6.6, 22.12.2026.).

  Zavisi od: 6.1–6.5.

### Failover

- [x] **6.7 Pad replike tokom sage.** Pad primarne replike DroneService-a tokom leta, i orkestratora, OrderService-a i DroneService-a prije polijetanja. Rezervacija se produži sa `X-Reserve-Delay-Ms`, da pad pogodi željeni korak.
  Zavisi od: 4.4 i 5.2.
  Provjera (int.):
  - **Let:** DroneService (`zone-0`) oboren tokom leta za (4, 4), po jednom dok je dron u sektoru k = 1, 2, 3 i 4. Let nastavlja bez prekida, `Visited` je jednak ruti, svaki sektor sa svojim slotom, i narudžba je isporučena. Pad u sektoru 4 provjerava i nadoknadu isporuke.
  - orkestrator oboren tokom Reserving
  - OrderService oboren tokom Reserving, pa Charge stiže za vrijeme failover-a
  - DroneService oboren tokom WaitingTakeoff

  U posljednja tri slučaja saga stiže do konačnog stanja, u `ledger` je najviše jedna stavka Charge, a checker vraća 0 kršenja. Ako failover traje duže od prozora za polijetanje, ishod MissedDeparture je ispravan.
- [x] **6.8 failover.ps1.** Uz T = 60 s:
  - Čeka početak slota, pa naručuje za (4, 4) kao user7, sa `X-Reserve-Delay-Ms: 3000`.
  - Preko `/api/admin/sagas/{orderId}` čeka da prvi par bude Reserved.
  - Obara primarnu repliku AirspaceService-a za particiju sektora (4, 4), ključem iz `/api/admin/partition-key` (tech.md 11).
  - Čeka konačno stanje bez ikakve ručne intervencije.
  - Ispisuje stanje narudžbe, pokušaje i parove.
  - Na kraju pokreće `invarijante.ps1`.
  - Izlazni kod je 0 samo ako je narudžba u konačnom stanju i ima 0 kršenja. To pokriva i O4: nijedan slot nije zauzet dvaput i nijedan nije ostao viseći.

  Zavisi od: 5.4 i 5.6. Jedno pokretanje traje oko 5 minuta, jer se čeka isporuka (d = 4).

## Gotovo kada

- Prolaze kriterijumi za O4 i O5 iz prd.md 9, i O6 za te skripte.
- `failover.ps1` i `oluja.ps1` prolaze po 5 puta zaredom. Greške u vremenu se često ne vide iz jednog pokretanja.
- `dotnet test Tests` i svi integracioni testovi prolaze 3 puta zaredom.
