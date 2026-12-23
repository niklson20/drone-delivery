# 7. Opterećenje i metrike

**Cilj:** izmjeriti ponašanje na vrućoj tački i objasniti rezultat.

**Zavisi od:** 7.1 i 7.2 od cjeline 5, a mjerenja (7.3) od cjeline 6, da se mjeri konačan kod. Dio 7.1 koji se provjerava u `Tests` ne traži klaster, pa ide paralelno sa cjelinom 6. **Dokumenti:** [prd.md](../prd.md) 9 (O7) i 11 (P8); [tech.md](../tech.md) 10 i 11; [rezultati.md](../rezultati.md).

## Zadaci

- [x] **7.1 Metrike.** `Domain.Metrics.Compute` i ruta `/api/admin/metrics` po tech.md 10.
  Zavisi od: 4.3.
  Provjera:
  - (`Tests`) nad 20 saga sa poznatim vremenima p95 je jednak ručno izračunatom, metodom najbližeg ranga
  - (`Tests`) propusnost, broj po stanju i broj odbijenih po razlogu odgovaraju ulazu; sage van intervala se ne broje
  - (int.) poslije 5.2 ruta vraća bar po jednu odbijenu narudžbu za InsufficientFunds, NoDrone i NoSlot
- [x] **7.2 opterecenje.ps1.**
  - Parametri: `-Count 100`, `-IntervalSeconds 3`, `-X 4`, `-Y 3`.
  - Šalje narudžbu na svake 3 s, redom kao user1–user10, svaku sa novim ključem, i ne čeka odgovor prethodne prije sljedeće. Poslije 100 narudžbi slanje traje 5 minuta.
  - Pamti vrijeme početka, pa čeka da `activeSagaCount` bude 0 i da svih 100 narudžbi bude u konačnom stanju.
  - Ispisuje metrike za interval od početka do kraja: T, poslato, isporučeno, odbijeno po razlogu, otkazano, p95 i propusnost.
  - Na kraju pokreće `invarijante.ps1`.
  - Izlazni kod je 0 samo ako su svih 100 narudžbi konačne i ima 0 kršenja.

  Zavisi od: 7.1 i 5.6.
- [ ] **7.3 Mjerenja i objašnjenje.** Dva mjerenja, svako sa čistom instalacijom bez testnog režima, zatim `seed.ps1` i `opterecenje.ps1`:
  - uz `-SlotSeconds 60` očekuje se oko 3 isporučene narudžbe
  - uz `-SlotSeconds 5` očekuje se oko 25 isporučenih

  Oba rezultata upisati u rezultati.md, a ispod njih zašto je ograničenje broj dronova, a ne AirspaceService:
  - Dron je za ovu rutu zauzet oko 7 slotova: čekanje na s0, 3 slota leta i 3 slota povratka.
  - Baza ima 3 drona.
  - Razlozi odbijanja: većina NoDrone, a NoSlot rijetko ili nikad.

  Ako se rezultat bitno razlikuje od očekivanog, prvo naći uzrok u logovima i metrikama, pa ga upisati.
  Zavisi od: 7.2 i cjelina 6.

Svako mjerenje iz 7.3 traži čistu instalaciju i drži klaster 6–7 minuta, pa ga ne raditi paralelno ni sa čim što koristi klaster.

## Gotovo kada

- Prolaze kriterijumi za O7 iz prd.md 9, i O6 za `opterecenje.ps1`.
- U rezultati.md su stvarni brojevi, uz T i datum.
