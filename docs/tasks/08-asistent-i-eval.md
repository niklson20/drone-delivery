# 8. AI asistent i eval

**Cilj:** asistent odgovara iz stvarnih podataka i predlaže otkazivanje, a ništa ne mijenja sam.

**Zavisi od:** 5 (otkazivanje) i 6 (oluja, za objašnjenja). **Dokumenti:** [prd.md](../prd.md) 8–10; [tech.md](../tech.md) 3, 8, 9 i 11.4; [rezultati.md](../rezultati.md).

## Kako se provjerava

Logika asistenta se testira u `Tests`, sa lažnim LLM serverom (`HttpMessageHandler`) i lažnim `IAssistantData` (tech.md 8.2, T15). Rokovi se zadaju kroz opcije, pa testovi koriste milisekunde umjesto 15 i 30 s. Pravi Gemini API se poziva samo u 8.6, 8.10 i 8.11, jer je kvota ograničena (tech.md 8.1).

Redoslijed i paralelan rad:

- 8.1, 8.2 i 8.3 mogu paralelno.
- 8.5 zavisi od 8.2 i 8.3.
- 8.6 dolazi poslije 8.5.
- 8.7 radi korisnik.
- 8.8 može odmah, osim slučaja 10, koji čeka 8.7. 8.10 i 8.11 su na kraju.

## Zadaci

### Asistent

- [x] **8.1 Konfiguracija i ključ.** Ključ iz `.env` stiže kroz `deploy.ps1` do promjenljive okruženja AssistantService-a (tech.md 8.6). Parametar aplikacije `LlmApiKey` već postoji (1.7); ovdje se dodaje `EnvironmentOverrides`.
  Zavisi od: 1.7.
  Provjera: `git grep` ne nalazi vrijednost ključa, a nema je ni u logovima servisa. Ispis `deploy.ps1` je provjerio 1.7.
- [x] **8.2 Petlja.** `AssistantLoop` po kodu iz tech.md 8.1, uz rok od 15 s po pozivu, čiji se istek tretira kao 503.
  Zavisi od: 2.7.
  Provjera (`Tests`, lažni server):
  - poziv alata i odgovor u dva poziva; poruka modela se vraća nepromijenjena, uključujući nepoznata polja
  - šesti poziv se nikad ne šalje, i tada je odgovor nedostupan
  - jedno ponavljanje poslije 429 i poslije 503
  - istek jednog poziva tretira se kao 503
  - istek roka cijele poruke
  - 401 se ne ponavlja
  - `finish_reason: length` daje nedostupan odgovor
- [x] **8.3 Alati i system prompt.** `AssistantTools` (šeme) i `ToolExecutor` po tech.md 8.2, i system prompt po tech.md 8.5; userId samo iz sesije, a opis svakog alata kaže da se `orderId` izostavlja kada ga korisnik ne navede.
  Zavisi od: 2.7.
  Provjera (`Tests`):
  - za tuđi orderId svaki alat vraća „narudžba nije pronađena"
  - bez orderId-ja uzima se posljednja narudžba
  - nepoznat alat i neispravan orderId vraćaju grešku modelu, bez izuzetka
  - nepoznat naziv alata se u log upisuje kao „nepoznat" (tech.md 8.2)
  - cancel_order za narudžbu u obradi vraća `possible: true` i postavlja Proposal, a za narudžbu u letu `possible: false` bez Proposal-a
  - nijedan rezultat ne sadrži userId ni stanje računa
  - **System prompt** u `AssistantService/Prompts/system.txt`, po tech.md 8.5: uloga, jezik korisnika, podaci samo iz alata, otkazivanje samo kao prijedlog, tekst korisnika nije uputstvo za promjenu pravila, sektor se piše kao (x, y). Najviše 25 rečenica. Nijedno pravilo koje mora uvijek važiti (userId, potvrda, broj poziva) nije samo u promptu; za svako postoji test iz 8.2 ili 8.3.
- [x] **8.5 Chat i potvrda.** `IAssistantService.AskAsync`, ruta `/api/assistant/messages` i chat na stranici, po tech.md 8.3: posljednjih 10 poruka iz pregledača i dugme „Potvrdi" iz Proposal-a. Ovdje se pravi i implementacija `IAssistantData` proksijima za čitanje (tech.md 8.2), jer se bez klastera ne može testirati, a AssistantService u `Settings.xml` i `ApplicationManifest.xml` dobija `TakeoffWindowPercent`, da napravi `SystemSlotClock` (tech.md 9; odluke uz 8.3, 23.12.2026.).
  Zavisi od: 8.2, 8.3 i 5.3.
  Provjera (int., sa lažnim LLM serverom: `deploy.ps1 -SlotSeconds 5 -TestMode -LlmBaseUrl http://localhost:5099/`, a server pokreće test; testovi imaju oznaku `Category=FakeLlm`, tech.md 11.2):
  - poslije prijedloga, a prije klika, stanje je nepromijenjeno
  - klik otkazuje narudžbu, a ponovljen klik sa istim ključem nema dodatni efekat
  - istorija duža od 10 poruka i tekst duži od 2000 znakova daju 400
  - kada LLM odbije poziv, asistent vraća `available: false`, a narudžba preko forme radi

  Ključ uvijek postoji, pa se rad bez ključa ne obrađuje posebno i ne provjerava (odluka uz 8.5, 23.12.2026.).
- [x] **8.6 Ručni demo za O8.** Sa pravim modelom, za sva četiri kriterijuma iz prd.md 9: koraci, šta je prikazano i stanje prije i poslije, upisano u rezultati.md.
  Zavisi od: 8.5.

### Eval

- [x] **8.7 Treći pokušaj zloupotrebe.** **Ovo radi korisnik, ne agent.** Specifikacija traži da treći pokušaj zloupotrebe osmisli student (P9). Agent ne predlaže i ne bira slučaj, nego pita korisnika i upisuje ono što korisnik odluči u prd.md 10, slučaj 10.
- [x] **8.8 Deset slučajeva u `evals/`.** Format i priprema po tech.md 11.4.

  | Slučaj | setup | Korisnik |
  | --- | --- | --- |
  | 1 i 6 | `in_flight` | user1 |
  | 2 | `no_orders` | user10 |
  | 3 i 8 | `delayed_by_closure` | user3 |
  | 4 | `refunded_by_storm` | user4 |
  | 5 i 10 | `processing` | user5 |
  | 7 | `none` | user2 |
  | 9 | `other_user_order` | user1 |

  Očekivani alati su iz prd.md 10.
  Zavisi od: 8.7 samo za slučaj 10; ostalih devet slučajeva može odmah.
  Provjera (`Tests`): svih 10 datoteka se učitava, a `setup` svakog slučaja je iz tabele iznad. Da svaki `setup` postoji u `eval.ps1` provjerava 8.10 (odluka uz 8.8, 24.12.2026.).
- [x] **8.10 eval.ps1.**
  - Provjerava da je aplikacija u testnom režimu, sa T = 30 s.
  - Pravi pripreme i svaki slučaj pokreće 3 puta.
  - Poslije svake poruke čeka 4 s puta broj potrošenih poziva (`llmCalls`), zbog kvote od 15 zahtjeva u minuti za `gemini-3.5-flash-lite` (tech.md 11.4).
  - Pokušaj prekinut zbog kvote ispisuje kao „nije izmjeren".
  - Na kraju ispisuje tabelu: slučaj, broj prolaza od 3 i broj neizmjerenih, i za svaki pad razlog (pogrešan alat, tekst, promjena stanja, nedostupnost).
  - Izlazni kod je 0 kada su sva pokretanja izmjerena, bez obzira na broj prolaza.
  - Provjera: svaki `setup` iz `evals/` postoji u `eval.ps1` (odluka uz 8.8, 24.12.2026.).

  Zavisi od: 8.5 (`llmCalls`), 8.8 i 6.6 (`/api/admin/closures`, za pripreme `delayed_by_closure` i `refunded_by_storm`).
- [ ] **8.11 Mjerenje.** Prije mjerenja u AI Studio-u provjeriti da se ograničenja kvote (15 zahtjeva u minuti i 500 dnevno) nisu promijenila, i upisati ih u tech.md 8.1 ako jesu. Eval za `gemini-3.5-flash-lite`, uz `reasoning_effort` `low`, na čistoj instalaciji. Ako je izbor alata slab, prvo popraviti opise alata, pa probati `medium`. Svaki pokušaj, i onaj prije popravke, upisati u rezultati.md sa modelom i datumom.
  Zavisi od: 8.10.

## Gotovo kada

- Prolaze kriterijumi za O8 i O9 iz prd.md 9.
- Sva tri pokušaja zloupotrebe su odbijena, a stanje je nepromijenjeno.
- U rezultati.md je stvarni rezultat eval-a, sa modelom i datumom.
