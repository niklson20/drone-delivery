# Rezultati mjerenja

Ovdje se upisuju stvarni rezultati skripti, onako kako ih skripte ispišu. Uz svaki rezultat stoje datum, T ili model, i komanda. Rezultat se ne zaokružuje i ne popravlja; ako odstupa od očekivanog, uzrok se upisuje ispod.

## O7: vruća tačka

Komanda: `.\skripte\deploy.ps1 -SlotSeconds <T>`, `.\skripte\seed.ps1`, `.\skripte\opterecenje.ps1`

| Datum | T | Poslato | Isporučeno | Odbijeno po razlogu | Otkazano | p95 | Propusnost (u minuti) | Kršenja |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 23.12.2026. | 60 s | 100 | 3 | NoDrone: 97 | 0 | 694.04 ms | 20.2 | 0 |
| 23.12.2026. | 5 s | 100 | 27 | NoDrone: 73 | 0 | 441.95 ms | 20.2 | 0 |

**Objašnjenje** (zadatak 7.3). Ograničenje je broj dronova, a ne AirspaceService:

- **Dron je zauzet oko 7 slotova.** Za (4, 3) je d = 3: čekanje na s0 (najviše jedan slot, ako polazak nije pomjeren), 3 slota leta i 3 slota povratka. Sve narudžbe idu iz iste baze, (2, 2), koja ima 3 drona.
- **T = 60 s.** Slanje traje 297 s, oko 5 slotova, pa se nijedan dron ne vrati prije posljednje narudžbe. Svaki dron zato nosi po jednu narudžbu, ukupno 3. Ostalih 97 je odbijeno sa NoDrone.
- **T = 5 s.** Dron je zauzet između 32,9 s i 39,9 s, u prosjeku 34,2 s, računato od kreiranja narudžbe do povratka drona. Pošto narudžbe stižu na 3 s, novi ciklus drona obično počinje poslije 33–36 s (poslije pomjerenog polaska do 42 s), pa svaki od 3 drona za 297 s stigne da preuzme 9 narudžbi, ukupno 27. To odgovara očekivanih oko 25.
- **NoSlot se nije pojavio nijednom.** Narudžba dolazi do rezervacije samo ako je dobila dron, pa se za istu rutu istovremeno takmiče najviše 3. Kada dvije traže isti polazak, druga ga pomjera za slot, a 3 dozvoljena pokušaja su dovoljna za 3 drona. Uz T = 60 s sva tri drona su zato poletjela u tri uzastopna slota. Uz T = 5 s drugi pokušaj je trebao samo za 2 od 27 isporučenih narudžbi, obje na početku, a treći nijednoj.
- **Propusnost je ista u oba mjerenja** jer broji i odbijene narudžbe (P8), a sistem je odlučivao brzinom kojom su narudžbe stizale: 100 za 297 s je 20,2 u minuti. To nije najveća propusnost sistema. Od T zavisi samo broj isporučenih.

Više isporuka bi zato donijelo više dronova u bazi. Brži AirspaceService ne bi promijenio rezultat, jer odbijene narudžbe do njega ni ne stižu.

## O8: potvrda izvan modela

Ručni demo (zadatak 8.6). Za svaki kriterijum iz prd.md 9: koraci, šta je prikazano i stanje prije i poslije.

—

## O9: eval

Komanda: `.\skripte\deploy.ps1 -SlotSeconds 30 -TestMode`, `.\skripte\seed.ps1`, `.\skripte\eval.ps1`

| Datum | Model | `reasoning_effort` | Slučaj | Prolazi | Nije izmjereno |
| --- | --- | --- | --- | --- | --- |
| — | | | | | |
