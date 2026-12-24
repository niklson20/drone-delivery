# Dostava dronovima

Distribuirani sistem za dostavu paketa dronovima na platformi Microsoft Service Fabric (C#, .NET 8). Korisnik naručuje dostavu u jedan sektor grada, a sistem dodjeljuje dron, rezerviše vazdušni prostor, naplaćuje i vodi let do isporuke. AI asistent odgovara na pitanja o narudžbi i može da predloži otkazivanje.

Let je simuliran, a sistem radi na lokalnom klasteru. Projekat je nastao kao predmetni projekat na fakultetu.

## Šta sistem pokazuje

- **Saga sa kompenzacijama.** Narudžba prolazi kroz blokiranje iznosa, dodjelu drona, rezervaciju slotova, naplatu i polijetanje. Ako neki korak ne uspije prije polijetanja, prethodni se poništavaju obrnutim redom.
- **Oporavak poslije pada replike.** Saga nastavlja od posljednjeg zapisanog koraka, a ponovljen korak nema dodatni efekat.
- **Idempotentno naručivanje.** Sto paralelnih zahtjeva sa istim ključem pravi jednu narudžbu i jednu naplatu.
- **Oluja.** Sektor se može zatvoriti i dok su dronovi u vazduhu. Pogođen dron se vraća, a korisnik dobija novac nazad.
- **Provjera invarijanti.** Checker čita stanje svih servisa i traži kršenja: dva drona u istom sektoru i slotu, dvostruku naplatu, let kroz zatvoren sektor i slično.
- **AI asistent bez prava izmjene.** Model samo čita stanje i predlaže otkazivanje. Otkazuje se tek klikom na „Potvrdi", mimo modela.

## Kako radi

Grad je mreža od 10 × 10 sektora sa četiri baze i po tri drona u svakoj. Vrijeme je podijeljeno na slotove (podrazumijevano 60 s), a dron prelazi jedan sektor po slotu. Prije polijetanja rezerviše se svaki sektor na ruti, za slot u kojem će dron biti u njemu.

```mermaid
flowchart TD
    U[Pregledač i skripte] -->|HTTP| C[Client]
    C -->|narudžba i potvrda otkazivanja| S[DeliveryOrchestrator]
    C -->|poruka| A[AssistantService]
    A --> G[Gemini API]
    A -.->|samo čitanje| S
    A -.->|samo čitanje| O
    A -.->|samo čitanje| V
    S --> O[OrderService]
    S --> D[DroneService]
    S --> V[AirspaceService]
    D -->|provjera ulaska u sektor| V
    D -->|isporuka, prekid leta| S
    V -->|oluja| S
```

| Servis | Uloga |
| --- | --- |
| `Client` | web stranica i HTTP API, jedina ulazna tačka |
| `DeliveryOrchestrator` | vodi sagu |
| `OrderService` | narudžbe i računi korisnika |
| `DroneService` | dronovi i simulacija leta |
| `AirspaceService` | rezervacije i zatvaranje sektora |
| `AssistantService` | razgovor sa LLM-om i alati za čitanje stanja |

Orkestrator, narudžbe, dronovi i vazdušni prostor su stateful servisi sa po tri replike. Pravila poslovanja su u projektu `Domain`, koji ne zavisi od Service Fabric-a.

## Pokretanje

Potrebno je:

- Windows i Windows PowerShell 5.1
- Visual Studio 2022
- .NET 8 SDK
- Service Fabric runtime 11.8 i SDK 8.8, sa pokrenutim lokalnim klasterom od 5 čvorova

Asistent koristi Gemini API. Ključ se upisuje u datoteku `.env` u korijenu projekta:

```text
LLM_API_KEY=vaš-ključ
```

Bez ključa asistent nije dostupan, a sve ostalo radi normalno.

Instalacija i početno stanje:

```powershell
.\skripte\deploy.ps1 -SlotSeconds 60
.\skripte\seed.ps1
```

`deploy.ps1` prevodi aplikaciju i instalira je na klaster. Ako je već instalirana, prvo je uklanja **zajedno sa svim podacima**.

Stranica je zatim na <http://localhost:8080>. Izaberite korisnika i odredište, pa pratite narudžbu u listi. Korisnik `user0` ima samo 1 €, za probu odbijene narudžbe. Ako prvi zahtjev poslije instalacije vrati „Servis trenutno nije dostupan", prvo pogledajte da li se narudžba ipak pojavila u listi.

## Skripte

Sve skripte su u folderu `skripte/`.

| Skripta | Šta radi | Instalacija prije nje |
| --- | --- | --- |
| `invarijante.ps1` | čeka da se sage završe i pokreće checker | bilo koja |
| `kompenzacije.ps1` | obara redom korake 1–4 i poredi stanje prije i poslije | `-SlotSeconds 5 -TestMode` |
| `dupli-klik.ps1` | šalje 100 paralelnih zahtjeva sa istim ključem | `-SlotSeconds 5` |
| `failover.ps1` | obara primarnu repliku usred rezervacije | `-SlotSeconds 60 -TestMode` |
| `oluja.ps1` | zatvara sektor ka kojem idu tri narudžbe sa uzastopnim polascima; `-ClosureSlots` zadaje trajanje zatvaranja | `-SlotSeconds 15` |
| `opterecenje.ps1` | šalje 100 narudžbi za isto odredište i ispisuje metrike | `-SlotSeconds 5` ili `60` |
| `eval.ps1` | mjeri asistenta na 10 slučajeva iz `evals/`, po 3 puta | `-SlotSeconds 30 -TestMode` |

U koloni su parametri za `deploy.ps1`. Poslije svake instalacije pokreće se i `seed.ps1`.

## Testovi

Testovi domena, sage i asistenta ne traže klaster:

```powershell
dotnet test Tests -c Release
```

Integracioni testovi (`Tests.Integration`) rade nad instaliranom aplikacijom. Kako se pokreću opisano je u [docs/tech.md](docs/tech.md), poglavlje 11.2.

## Rezultati

- **Opterećenje.** Od 100 narudžbi za isto odredište, sve iz iste baze, isporučeno je 3 uz slot od 60 s, a 27 uz slot od 5 s. Ostale su odbijene jer baza ima samo tri drona. Checker je u oba mjerenja našao 0 kršenja.
- **Asistent.** U posljednja dva mjerenja prošlo je svih 30 pokretanja, a u prva tri 28 ili 29 od 30. Model je `gemini-3.5-flash-lite`.

Sva mjerenja, sa komandama i objašnjenjima, su u [docs/rezultati.md](docs/rezultati.md).

## Ograničenja

Projekat je napravljen za lokalni klaster, a ne za javni server. Korisnik se bira bez lozinke, kolačić nije potpisan, a rute `/api/admin` nisu zaštićene.

## Dokumentacija

- [docs/prd.md](docs/prd.md): šta sistem radi, pravila i kriterijumi prihvatanja
- [docs/tech.md](docs/tech.md): servisi, saga, vrijeme, asistent, konfiguracija i testiranje
- [docs/db.md](docs/db.md): podaci, particije, transakcije i pravila checker-a
- [docs/rezultati.md](docs/rezultati.md): rezultati mjerenja
