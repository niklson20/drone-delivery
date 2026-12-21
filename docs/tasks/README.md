# Zadaci

Osam cjelina iz [tech.md](../tech.md), poglavlje 12. Svaka cjelina je u svojoj datoteci, sa opisom, provjerom i zavisnostima svakog zadatka.

| # | Cjelina | Zahtjevi | Gotovo |
| --- | --- | --- | --- |
| 1 | [Osnova i klaster](01-osnova-i-klaster.md) | — | [x] |
| 2 | [Domain i Contracts](02-domain-i-contracts.md) | — | [x] |
| 3 | [Servisi učesnici i seed](03-ucesnici-i-seed.md) | O1 (seed) | [x] |
| 4 | [Saga do isporuke i forma](04-saga-i-forma.md) | O1 | [ ] |
| 5 | [Kompenzacije, idempotentnost, checker](05-kompenzacije-i-checker.md) | O2, O3, O6 | [ ] |
| 6 | [Failover i oluja](06-failover-i-oluja.md) | O4, O5 | [ ] |
| 7 | [Opterećenje i metrike](07-opterecenje-i-metrike.md) | O7 | [ ] |
| 8 | [AI asistent i eval](08-asistent-i-eval.md) | O8, O9 | [ ] |

## Kako se koriste

- Zadatak može da počne kada su gotovi svi zadaci iz kolone „Zavisi od", i kada je iz kasnije cjeline. Redoslijed cjelina je preporuka, a zavisnosti su obavezne.
- Zadatak se označava tek kada ga korisnik provjeri i prihvati, sa `/zadatak oznaci <broj>`, i to na dva mjesta: u datoteci cjeline i u tabeli ispod. Agent ga ne označava sam.
- Cjelina je gotova kada prođe sve iz njenog odjeljka „Gotovo kada".
- Commit, push i merge rade se samo kada korisnik to kaže. Poruka commit-a je na engleskom i počinje brojem zadatka, npr. `3.3a: CreateAndHold, SetStatus and FinishUnflown`, i ne pominje AI alat.
- Svaki zadatak ima tačno jedan commit u glavnoj grani, sa kodom i oznakom `[x]` zajedno. Posebnog commit-a za oznaku nema.
- Od cjeline 5 nadalje, `invarijante.ps1` se pokreće poslije svake veće izmjene i mora ispisati 0 kršenja.
- Ako se tokom rada promijeni odluka iz `prd.md`, `db.md` ili `tech.md`, mijenja se i dokument.

## Kako se provjerava urađen zadatak

Izvještaj agenta sadrži samo ono što nije u redu i numerisane stavke koje treba potvrditi (CLAUDE.md). Tačne komande za provjeru zadatka agent daje kada ih korisnik traži. Opšti oblik:

| Vrsta provjere | Komanda | Uspjeh |
| --- | --- | --- |
| pregled koda | `git status`, `git diff` | izmjene su samo u datotekama koje zadatak traži |
| bez klastera | `dotnet test Tests --filter Zadatak=2.3` | svi testovi prolaze, i ima ih više od 0 |
| sve bez klastera | `dotnet test Tests` | ništa ranije nije pokvareno |
| sa klasterom | `.\skripte\deploy.ps1 -SlotSeconds 5 -TestMode`, pa `dotnet test Tests.Integration --filter Zadatak=3.7` | svi testovi prolaze |
| skripta | npr. `.\skripte\seed.ps1` | ispis kao u zadatku i izlazni kod 0 (`$LASTEXITCODE`) |
| ručno | koraci iz zadatka, npr. forma na `http://localhost:8080` | ponašanje kao u zadatku |
| stanje klastera | Service Fabric Explorer na `http://localhost:19080` | aplikacija i svi servisi su zdravi |

- Svaki test nosi oznaku svog zadatka (`[Trait("Zadatak", "...")]`), pa filter pokreće tačno provjere tog zadatka. Ako filter ne nađe nijedan test, provjera nije napravljena.
- Instalacija briše sve podatke na klasteru, pa provjeru sa klasterom ne pokretati dok agent radi na zadatku koji koristi klaster (`/sledeci` pokazuje da li je klaster zauzet).
- **Nezavisna provjera:** `/provjeri <broj>` radi u novom chatu ili, ako chat već ima kontekst, u agentu koji ne vidi rad na zadatku. Kontrolor za svaku stavku iz „Provjera" traži test, pokreće testove i skripte, pregleda izmjene prema pravilima iz CLAUDE.md i daje ocjenu PROŠAO, NIJE PROŠAO ili NEPOTPUN. Ništa ne mijenja i ne pravi commit.
- Kada je sve u redu: `/zadatak oznaci <broj>`, pa jedan commit sa kodom i oznakom zajedno.

## Kako se delegira

- **Šta je sljedeće:** `/sledeci` ispisuje napredak, zadatke u toku, stanje klastera, spremne zadatke i šta od njih može paralelno. Ništa ne mijenja.
- **Jedan agent, u glavnom folderu:** `/zadatak 2.1`. Komanda provjerava zavisnosti, čita samo potrebna poglavlja, radi zadatak, pokreće provjeru i piše kako da je ponoviš. Ne pravi commit i ne označava zadatak.
- **Više agenata paralelno:**
  - Za svakog agenta napraviti worktree na grani `zadatak/<broj>`, npr. `git worktree add ../dd-2.1 -b zadatak/2.1`, pa u tom folderu pokrenuti `/zadatak 2.1`.
  - Paralelno idu samo zadaci koji ne zavise jedan od drugog i ne mijenjaju iste datoteke.
  - Kada provjeriš zadatak u worktree-ju, kažeš agentu da napravi commit na grani. U glavnom folderu zatim `git merge --squash zadatak/2.1`, pa `/zadatak oznaci 2.1`, pa jedan commit sa kodom i oznakom. Zbog `--squash` commit-i sa grane ne ulaze u glavnu granu. Oznaka se ne stavlja na grani, jer bi susjedni redovi tabele kod paralelnih grana dali konflikt. Grane se spajaju jedna po jedna, a brišu sa `git branch -D`, jer ih git poslije `--squash` ne vidi kao spojene.
- **Provjera:** `/provjeri <broj>`, u istom folderu u kojem je zadatak rađen, prije `/zadatak oznaci`.
- Sve tri komande su u [.claude/commands/](../../.claude/commands/).
- **Klaster** je zajednički i za sve worktree-je. Zadatke sa „da" ili „dio" u koloni „Klaster" štiti zaključavanje iz [CLAUDE.md](../../CLAUDE.md), pa mogu čekati jedan na drugog. `.env` nije u git-u; za instalaciju iz worktree-ja treba ga kopirati u taj folder.

## Svi zadaci

„Klaster": **da** znači da provjera traži instaliranu aplikaciju; **dio** da se dio provjere radi bez klastera, a dio sa njim; **ne** da je dovoljan `dotnet test Tests`.

| Zadatak | Naziv | Zavisi od | Klaster | Gotovo |
| --- | --- | --- | --- | --- |
| 1.1 | Git | — | ne | [x] |
| 1.2 | Klaster sa 5 čvorova | — | da | [x] |
| 1.3 | Rješenje i projekti | 1.1 | ne | [x] |
| 1.4 | Infrastructure | 1.3, 1.7 | da | [x] |
| 1.5 | AirspaceService kao proba | 1.2, 1.4 | da | [x] |
| 1.6 | Client kao proba | 1.5 | da | [x] |
| 1.7 | deploy.ps1 | 1.2, 1.3 | da | [x] |
| 1.8 | Prvi integracioni test | 1.6, 1.7 | da | [x] |
| 1.9 | Mjerenje memorije | 1.7 | da | [x] |
| 2.1 | Svijet i sektori | 1.3 | ne | [x] |
| 2.2 | Slot i sat | 1.3 | ne | [x] |
| 2.3 | Ruta, cijena i let | 2.1 | ne | [x] |
| 2.4 | Ključevi | 2.1 | ne | [x] |
| 2.5 | Zapisi i enumi | 2.1 | ne | [x] |
| 2.6 | Prelazi i razlozi | 2.5 | ne | [x] |
| 2.7 | Contracts | 2.5 | ne | [x] |
| 2.8a | Snimak i builder | 2.3, 2.4, 2.5 | ne | [x] |
| 2.8b | Pravila 1, 2 i 4 | 2.8a | ne | [x] |
| 2.8c | Pravilo 3 i dodatna pravila | 2.8a | ne | [x] |
| 3.1 | Uklanjanje probe | 1.8, 2.7 | da | [x] |
| 3.2 | Računi, seed i čitanje | 3.1 | da | [x] |
| 3.3a | Narudžba | 3.2, 2.8c | da | [x] |
| 3.3b | Novac | 3.3a | da | [x] |
| 3.4 | Istovremene naplate | 3.3b | da | [x] |
| 3.5 | Imenovane particije i seed | 3.1 | da | [x] |
| 3.6 | Dodjela i oslobađanje | 3.5 | da | [x] |
| 3.7 | Reserve i Release | 3.1 | da | [x] |
| 3.8 | CloseSector, ConfirmEntry, GetClosures | 3.7 | da | [x] |
| 3.9 | Trka rezervacije i zatvaranja | 3.8 | da | [x] |
| 3.10 | Snimci svih particija | 3.2, 3.5, 3.7, 2.8a | da | [x] |
| 3.11 | Admin rute | 3.10 | da | [x] |
| 3.12 | common.ps1 i seed.ps1 | 3.11 | da | [x] |
| 3.13 | Client ostaje na svom čvoru | 1.6, 1.7 | da | [x] |
| 4.1 | SagaDecider | 2.6, 2.7 | ne | [x] |
| 4.2 | SagaRunner | 4.1 | ne | [x] |
| 4.3 | Orkestrator | 4.2, 3.11 | da | [x] |
| 4.4 | Let u DroneService-u | 3.6, 3.8, 4.3 | dio | [x] |
| 4.5 | Sesija i API | 4.3 | da | [x] |
| 4.6 | Forma | 4.5 | da | [ ] |
| 4.7 | Osnovni tok (O1) | 4.4, 4.6, 3.12 | da | [ ] |
| 5.1 | Kompenzacije u SagaDecider-u | 4.1 | ne | [ ] |
| 5.2 | Konačna stanja na klasteru | 5.1, 5.3, 5.4 | da | [ ] |
| 5.3 | Otkazivanje | 4.3, 4.5 | da | [ ] |
| 5.4 | Testni režim | 4.3, 4.5 | da | [ ] |
| 5.5 | Checker kao ruta | 2.8b, 2.8c, 4.3 | da | [ ] |
| 5.6 | invarijante.ps1 | 5.5 | da | [ ] |
| 5.7 | kompenzacije.ps1 | 5.2, 5.6 | da | [ ] |
| 5.8 | dupli-klik.ps1 | 4.5, 5.6 | da | [ ] |
| 6.1 | Slanje iz stormOutbox | 3.8, 4.3 | da | [ ] |
| 6.2 | Oluja u SagaDecider-u | 5.1 | ne | [ ] |
| 6.3 | Oluja na klasteru | 6.1, 6.2, 4.4 | da | [ ] |
| 6.4 | Prekid bez obavještenja | 6.3 | da | [ ] |
| 6.5 | Granica slota | 3.8 | dio | [ ] |
| 6.6 | /api/admin/closures i oluja.ps1 | 6.1–6.5, 5.6 | da | [ ] |
| 6.7 | Nadoknada leta | 4.4 | da | [ ] |
| 6.8 | failover.ps1 | 6.9 | da | [ ] |
| 6.9 | Pad ostalih servisa | 5.2 | da | [ ] |
| 7.1 | Metrike | 4.3 | dio | [ ] |
| 7.2 | opterecenje.ps1 | 7.1, 5.6 | da | [ ] |
| 7.3 | Mjerenje uz T = 60 s | 7.2 | da | [ ] |
| 7.4 | Mjerenje uz T = 5 s | 7.2 | da | [ ] |
| 7.5 | Objašnjenje | 7.3, 7.4 | ne | [ ] |
| 8.1 | Konfiguracija i ključ | 1.7 | da | [ ] |
| 8.2 | Petlja asistenta | 2.7 | ne | [ ] |
| 8.3 | Alati | 2.7 | ne | [ ] |
| 8.4 | System prompt | 8.3 | ne | [ ] |
| 8.5 | Chat i potvrda | 8.2, 8.3, 5.3 | da | [ ] |
| 8.6 | Ručni demo za O8 | 8.5 | da | [ ] |
| 8.7 | Treći pokušaj zloupotrebe (radi korisnik) | — | ne | [ ] |
| 8.8 | Deset slučajeva u evals/ | 8.7 | ne | [ ] |
| 8.9 | Kvota | 8.5 | ne | [ ] |
| 8.10 | eval.ps1 | 8.8, 8.9, 6.3 | da | [ ] |
| 8.11 | Mjerenje eval-a | 8.10 | da | [ ] |

Zadaci na kojima čeka najviše drugih: 1.3, 2.5, 3.1, 4.3 i 5.6. Kada je jedan od njih gotov, obično se otvara više zadataka odjednom.

## Redoslijed

Jedan redoslijed koji poštuje sve zavisnosti iz tabele iznad. Obavezne su samo zavisnosti, pa nije jedini mogući.

| Cjelina | Redoslijed |
| --- | --- |
| 1 | 1.1 → 1.2 → 1.3 → 1.7 → 1.4 → 1.5 → 1.6 → 1.8 → 1.9 |
| 2 | 2.1 → 2.2 → 2.3 → 2.4 → 2.5 → 2.6 → 2.7 → 2.8a → 2.8b → 2.8c |
| 3 | 3.1 → 3.2 → 3.3a → 3.3b → 3.4 → 3.5 → 3.6 → 3.7 → 3.8 → 3.9 → 3.10 → 3.11 → 3.12 → 3.13 |
| 4 | 4.1 → 4.2 → 4.3 → 4.4 → 4.5 → 4.6 → 4.7 |
| 5 | 5.1 → 5.3 → 5.4 → 5.2 → 5.5 → 5.6 → 5.7 → 5.8 |
| 6 | 6.1 → 6.2 → 6.3 → 6.4 → 6.5 → 6.6 → 6.7 → 6.9 → 6.8 |
| 7 | 7.1 → 7.2 → 7.3 → 7.4 → 7.5 |
| 8 | 8.1 → 8.2 → 8.3 → 8.4 → 8.5 → 8.6 → 8.7 → 8.8 → 8.9 → 8.10 → 8.11 |

- Nijedan zadatak ne zavisi od kasnije cjeline, pa se cjeline rade redom 1 → 8. Od numeracije odstupaju samo 1.7 prije 1.4, 5.2 poslije 5.3 i 5.4, i 6.8 poslije 6.9.
- Cjelina 2 ne traži klaster i zavisi samo od 1.3, pa ide paralelno sa 1.6, 1.8 i 1.9. Tako 3.1, koji čeka i 1.8 i 2.7, ne čeka dugo.
- Ranije se mogu raditi i 8.1 (zavisi samo od 1.7), 8.7 (radi korisnik, bez zavisnosti) i zadaci bez klastera čije su zavisnosti gotove: 4.1, 4.2, 5.1, 6.2, 8.2, 8.3 i 8.4.
- Šta je u datom trenutku spremno za rad pokazuje `/sledeci`.
