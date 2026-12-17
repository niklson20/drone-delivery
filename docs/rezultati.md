# Rezultati mjerenja

Ovdje se upisuju stvarni rezultati skripti, onako kako ih skripte ispišu. Uz svaki rezultat stoje datum, T ili model, i komanda. Rezultat se ne zaokružuje i ne popravlja; ako odstupa od očekivanog, uzrok se upisuje ispod.

## O7: vruća tačka

Komanda: `.\skripte\deploy.ps1 -SlotSeconds <T>`, `.\skripte\seed.ps1`, `.\skripte\opterecenje.ps1`

| Datum | T | Poslato | Isporučeno | Odbijeno po razlogu | Otkazano | p95 | Propusnost (u minuti) | Kršenja |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| — | 60 s | | | | | | | |
| — | 5 s | | | | | | | |

**Objašnjenje** (zadatak 7.5): —

## O8: potvrda izvan modela

Ručni demo (zadatak 8.6). Za svaki kriterijum iz prd.md 9: koraci, šta je prikazano i stanje prije i poslije.

—

## O9: eval

Komanda: `.\skripte\deploy.ps1 -SlotSeconds 30 -TestMode`, `.\skripte\seed.ps1`, `.\skripte\eval.ps1`

| Datum | Model | `reasoning_effort` | Slučaj | Prolazi | Nije izmjereno |
| --- | --- | --- | --- | --- | --- |
| — | | | | | |
