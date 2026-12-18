# 1. Osnova i klaster

**Cilj:** dokazati da izabrane verzije rade na lokalnom klasteru i postaviti zajednički kod i alate koje koriste sve ostale cjeline, prije pisanja pravog koda.

**Dokumenti:** [tech.md](../tech.md) 1, 2, 4, 9 i 11; [db.md](../db.md) 2.

## Preduslovi

- Visual Studio 2022 sa radnim opterećenjem „Azure development", u kojem su alati za Service Fabric.
- .NET 8 SDK, Service Fabric SDK 8.8.121 i runtime 11.8.121.
- Windows PowerShell 5.1. Jednom pokrenuti `Set-ExecutionPolicy -Scope CurrentUser RemoteSigned`. Podešavanje klastera traži administratorska prava.

## Zadaci

- [x] **1.1 Git.** `git init`, `.gitattributes` i priprema prvog commit-a sa `docs/`, specifikacijom, `CLAUDE.md`, `.gitignore` i `.gitattributes`. `.claude/` i `.vscode/` ostaju van git-a. Sam commit se pravi tek kada korisnik to kaže (CLAUDE.md). U `.gitattributes` staviti `* text=auto` i `*.ps1 text eol=crlf`.
  Provjera: `git status` ne prikazuje `.env`, a `git check-ignore .env` ga ispisuje.
- [x] **1.2 Klaster.** Lokalni klaster sa 5 čvorova: u Service Fabric Local Cluster Manager-u izabrati „Switch Cluster Mode → 5 Node", ili pokrenuti `DevClusterSetup.ps1` iz SDK-a.
  Provjera: Service Fabric Explorer na `http://localhost:19080` prikazuje 5 zdravih čvorova, a `Connect-ServiceFabricCluster localhost:19000` uspijeva.
- [x] **1.3 Rješenje.** `DroneDelivery.sln` sa svim projektima iz tech.md 2, uključujući `Infrastructure` i `Tests.Integration`. Svih šest servisa postoje kao prazni okviri, ali već sa konačnim particijama, brojem replika i instanci iz tech.md 2.2. Tako je mjerenje memorije u 1.9 stvarno. Svi projekti ciljaju `net8.0` i `win-x64`, koriste SF pakete 8.8.121 i imaju `<Nullable>enable</Nullable>`.
  Provjera: rješenje se prevodi MSBuild-om iz Visual Studio-a bez grešaka, a `dotnet test Tests` se izvršava, i sa 0 testova.
- [x] **1.4 Infrastructure.** Zajednički kod koji zavisi od Service Fabric-a (tech.md 2.1 i 4):
  - `AppSettings` čita sekciju `App` iz konfiguracionog paketa `Config` u tipizovana svojstva iz tech.md 9. Vrijednost koja nedostaje ili je neispravna zaustavlja servis pri pokretanju. Jedini izuzetak je `LlmApiKey`, koji može biti prazan.
  - `Proxies` pravi `ServiceProxyFactory` sa `OperationTimeout` iz `CallTimeoutMs` i ima metode za ključ particije: Int64 za orkestrator, OrderService i AirspaceService, a ime particije za DroneService.
  - `Logging` podešava `ILogger` sa JSON izlazom na konzolu (tech.md 10).
  - Sekcije `App` u `Settings.xml` servisa i `ConfigOverrides` u `ApplicationManifest.xml` (tech.md 2.2). Parametre aplikacije je dodao 1.7.
  Provjera: pri pokretanju svaki servis upiše u log vrijednosti svih svojih parametara iz tech.md 9, sa `SlotSeconds` i `TestMode` dobijenim iz `deploy.ps1`. OrderService i DroneService nemaju `TestMode` (tech.md 9), pa upišu samo `SlotSeconds` i ostale svoje parametre.
- [x] **1.5 AirspaceService kao proba.** Privremeni interfejs `IProbeService` u `Contracts`, sa metodama `PutAsync(name, value)` i `GetAsync(name)` nad Reliable Dictionary-jem `probe`. Ključ particije bira pozivalac.
  Provjera: servis je zdrav i ima 12 replika.
- [x] **1.6 Client kao proba.** Kestrel na portu 8080, sa `ServiceFabricIntegrationOptions.None`, da adresa nema sufiks. Privremene rute `PUT` i `GET /api/probe/{partitionKey}/{name}` pozivaju `IProbeService`.
  Provjera: `Invoke-RestMethod` vraća upisanu vrijednost, za ključeve iz bar dvije različite particije.
- [x] **1.7 deploy.ps1.** Koraci su u tech.md 11.1. Parametri su `-SlotSeconds` (podrazumijevano 60), `-TestMode` (prekidač) i opcioni `-LlmBaseUrl`.
  Zadatak dodaje i `<Parameters>` u `ApplicationManifest.xml`: sve parametre iz tech.md 9 i `LlmApiKey`, sa podrazumijevanim vrijednostima, jer bez njih `New-ServiceFabricApplication` ne prima parametre. `ConfigOverrides` dodaje 1.4, a `EnvironmentOverrides` za ključ 8.1. Skripta je samostalna i ne učitava `common.ps1`, jer njega pravi tek 3.12.
  Provjera:
  - Dva uzastopna pokretanja uspijevaju, a podaci iz prvog su nestali.
  - Vrijednost ključa se ne pojavljuje u ispisu skripte, ni sa `-Verbose`.
  - Bez `.env` instalacija uspijeva, sa praznim `LlmApiKey`.
- [x] **1.8 Prvi integracioni test.** `Tests.Integration` (tech.md 11.2) upisuje vrijednost preko `ServiceProxy`, obara primarnu repliku te particije preko `FabricClient.FaultManager.RestartReplicaAsync` i čita vrijednost ponovo, sa ponavljanjem dok particija ne postane dostupna, najviše 30 s. Pad provjeriti i ručno, komandom iz tech.md 11.
  Provjera: test prolazi 3 puta zaredom. Vrijednost je sačuvana, a primarna replika je promijenjena ili obnovljena.
- [x] **1.9 Mjerenje memorije.** Kada je instalirana cijela aplikacija (48 replika i 3 instance), zabilježiti u tech.md 2.2 ukupno zauzetu i slobodnu memoriju i memoriju procesa `Fabric*` i servisa.

## Gotovo kada

- `deploy.ps1` od čistog klastera dovodi do zdrave aplikacije sa svih šest servisa.
- Integracioni test iz 1.8 prolazi, pa podatak preživljava pad primarne replike.
- Zabilježena je memorija, da se vidi koliko rezerve ostaje.

## Napomena

`IProbeService` i rute `/api/probe` su privremeni. Uklanjaju se u cjelini 3, kada AirspaceService dobije pravi interfejs.

## Rizik

- Ako šabloni Visual Studio-a ne podržavaju `net8.0` sa ovim SDK-om, to se rješava ovdje. Sve ostale cjeline zavise od toga.
- Ako `ServiceProxy` ne radi iz procesa testa (x64, runtime na istom računaru), integracioni testovi prelaze na testne rute u Client-u, dostupne samo u testnom režimu. Tada ažurirati tech.md 11.2 i T12.
