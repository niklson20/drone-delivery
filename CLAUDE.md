# Dostava dronovima

Predmetni projekat: distribuirani sistem za dostavu paketa dronovima na Service Fabric-u (C#, `net8.0`), sa sagom, invariant checker-om i AI asistentom.

## Dokumenti

Čitaju se ovim redom. Prvi koji nešto odlučuje ima prednost:

1. [Predmetni projekat - Dostava dronovima.md](Predmetni%20projekat%20-%20Dostava%20dronovima.md): specifikacija sa predmeta, izvor svih zahtjeva. Ne mijenja se.
2. [docs/prd.md](docs/prd.md): šta sistem radi i kriterijumi prihvatanja O1–O9.
3. [docs/db.md](docs/db.md): kolekcije, ključevi, transakcije, redoslijed zaključavanja i pravila checker-a.
4. [docs/tech.md](docs/tech.md): servisi, interfejsi, saga, vrijeme, asistent, konfiguracija, skripte i testovi.
5. [docs/tasks/](docs/tasks/README.md): zadaci po cjelinama. Svaki zadatak navodi poglavlja koja treba pročitati.

`docs/teorija/` su materijali sa vježbi. Stil koda, interfejsa i skripti treba da im odgovara, osim gdje tech.md 13 kaže drugačije. Folder se ne commit-uje.

## Rad na zadatku

Zadatak se pokreće komandom `/zadatak <broj>`, nezavisno provjerava sa `/provjeri <broj>`, a šta je spremno za rad pokazuje `/sledeci`. Pregled svih zadataka i njihovih zavisnosti je u [docs/tasks/README.md](docs/tasks/README.md).

- Prije koda pročitati zadatak i sva poglavlja koja navodi.
- Ne izmišljati odluke. Ako dokument nešto ne kaže, ili se dva dokumenta ne slažu, stati i pitati korisnika. Ako korisnik odluči, upisati odluku u odgovarajući dokument, zajedno sa izmjenom koda.
- **Commit, push, merge i brisanje grana rade se samo kada korisnik to izričito kaže**, za taj slučaj. Završen zadatak ili prošla provjera nisu dozvola. Poruka commit-a je na engleskom i počinje brojem zadatka, npr. `3.3a: CreateAndHold, SetStatus and FinishUnflown`. Ni commit-i ni ostali sadržaj projekta ne pominju AI alat (bez `Co-Authored-By` i sličnih redova).
- Agent ne označava zadatak sa `[x]` kada ga završi. Zadatak označava `/zadatak oznaci <broj>`, tek kada korisnik potvrdi da je provjera prošla i kod u redu (docs/tasks/README.md).
- Ako provjera ne prođe, u izvještaju se navodi šta ne radi i ispis greške.
- **Izvještaj o zadatku** (poslije `/zadatak` i `/provjeri`) sadrži samo ono što nije u redu. Provjera se i dalje radi potpuno; skraćuje se samo izvještaj.
  - Kada je sve u redu, izvještaj je jedan red (npr. „Zadatak 1.8: urađeno, provjera prošla, nema problema.") i red sa sljedećim korakom.
  - „Nije u redu": šta ne radi, sa ispisom greške.
  - „Treba da potvrdiš": sve što traži odluku korisnika, numerisano 1, 2, 3…, svaka stavka sa prijedlogom. Korisnik odgovara po brojevima ili sa „slažem se sa svim", što znači da se urade svi prijedlozi.
  - „Treba da uradiš": ručne provjere koje samo korisnik može uraditi (npr. forma u pregledaču), sa koracima. Numeracija se nastavlja iz prethodnog dijela, da svaki broj bude jedinstven.
  - Komande za samostalnu provjeru („Kako da provjeriš") agent daje tek kada ih korisnik traži.
- Mijenjati samo ono što zadatak traži. Uočen problem van zadatka se prijavljuje, a ne popravlja usput.

## Prevođenje i testovi

```powershell
# rješenje i paket aplikacije: MSBuild iz Visual Studio-a 2022 (tech.md 11.1)
& (& "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -find MSBuild\**\Bin\MSBuild.exe) DroneDelivery.sln /restore /p:RestorePackagesConfig=true /p:Configuration=Release -v:minimal -nologo

dotnet test Tests -c Release --no-build --nologo -v q                              # bez klastera
.\skripte\deploy.ps1 -SlotSeconds 5 -TestMode                                      # čista instalacija; briše sve podatke
dotnet test Tests.Integration -c Release --no-build --nologo -v q --filter "Category!=CleanInstall&Category!=FakeLlm"   # nad instaliranom aplikacijom
.\skripte\deploy.ps1 -SlotSeconds 5 -TestMode; .\skripte\seed.ps1; dotnet test Tests.Integration -c Release --no-build --nologo -v q --filter "Category=CleanInstall"   # testovi koji traže čistu instalaciju (tech.md 11.2)
dotnet test Tests -c Release --no-build --nologo -v q --filter Zadatak=2.3        # samo provjere jednog zadatka
```

Testovi se pokreću nad onim što je MSBuild preveo (`-c Release --no-build`), pa se rješenje prevodi poslije svake izmjene koda, prije testova. Inače se testira stari kod. Zastavice `-v:minimal`, `-nologo` i `-v q` ostavljaju u ispisu samo greške, padove i sažetak. Uz neku drugu verziju ispisa samo se troši više tokena.

Skripte su za Windows PowerShell 5.1, ne za `pwsh`.

## Klaster je zajednički

Postoji samo jedan lokalni klaster, a `deploy.ps1` uklanja aplikaciju i sve njene podatke. Zato:

- Instalaciju, integracione testove i skripte iz `skripte/` u isto vrijeme pokreće samo jedan agent.
- Zaključavanje je datoteka `$env:TEMP\drone-delivery-cluster.lock`. Ona je van projekta, pa je ista za glavni folder i za sve git worktree-je.
- Prije prve od tih komandi napraviti je, sa svojim zadatkom i vremenom kao sadržajem: `New-Item "$env:TEMP\drone-delivery-cluster.lock" -ItemType File -Value "3.3a $(Get-Date -Format o)"`. Ako datoteka već postoji, komanda ne uspijeva, pa ne mogu dva agenta uzeti klaster istovremeno. Tada sačekati i pokušati ponovo svakih 30 s.
- Na kraju, i kada provjera ne uspije, obrisati tu datoteku.
- Ako je datoteka starija od 30 minuta, vjerovatno je ostala poslije prekinutog rada. Pitati korisnika prije nego što se obriše.
- Pisanje koda i `dotnet test Tests` ne traže klaster i mogu ići paralelno.

## Pravila koda

- **Zajednički kod.** Pravila poslovanja su samo u `Domain`, bez Service Fabric paketa. Kod koji zavisi od SF-a, a ponavljao bi se u servisima, ide u `Infrastructure` (tech.md 2.1).
- **Zapisi.** Vrijednosti su `[DataContract] sealed record` sa `init` svojstvima i `[DataMember]` na svakom svojstvu. Nizovi su `T[]`. Ništa se ne mijenja na mjestu: nova vrijednost se pravi sa `with` i upisuje sa `SetAsync` (db.md 1 i 3).
- **Ključevi i proksi.** Ključeve pravi samo `Domain.Keys` i `PartitionKeyHelper`, a proksi samo `Infrastructure.Proxies`.
- **Vrijeme** se čita samo preko `ISlotClock`, nikad direktno sa `DateTime.UtcNow`. Sva vremena su u UTC-u.
- **Novac** je `long` u centima.
- **Ishodi.** Poslovni ishod je enum u rezultatu, a izuzetak znači samo tehnički problem (tech.md 4).
- **Transakcije.** Drugi servis se nikad ne poziva unutar otvorene transakcije. Redovi se zaključavaju redoslijedom iz db.md za taj servis.
- **Idempotentnost.** Svaka operacija koja mijenja stanje mora dati isti ishod kada se ponovi (db.md 1).
- **Testovi nose broj zadatka:** `[Trait("Zadatak", "3.3a")]` na svakom testu ili klasi testova, da se provjera jednog zadatka pokreće sa `--filter Zadatak=3.3a`. Test koji pokriva više zadataka ima po jednu oznaku za svaki.
- **Logovi** su strukturirani `ILogger` pozivi sa orderId. Ne sadrže API ključ, tekst poruka korisnika ni stanje računa.
- **Jezik.** Identifikatori su na engleskom. Komentari, tekst za korisnika, ispis skripti i dokumenti su na srpskom, ijekavica, latinica.
- **Skripte** se čuvaju kao UTF-8 sa BOM-om (tech.md 11).
- Verzije paketa i SDK-a iz tech.md 1 se ne mijenjaju bez pitanja.

## Tajne

`LLM_API_KEY` je u `.env`, koji se ne commit-uje i čija se vrijednost nikad ne ispisuje: ni u logu, ni u izlazu skripte, ni u odgovoru korisniku.
