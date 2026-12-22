<#
.SYNOPSIS
    Čeka da nema aktivnih saga, pokreće checker (GET /api/admin/invariants) i ispisuje kršenja (tech.md 10 i 11).

.DESCRIPTION
    Izlazni kod je 0 samo za konačan rezultat bez kršenja. Snimak nije atomski, pa rezultat nije konačan ako je
    saga počela dok se pravio; tada se ponovo čeka, najviše 3 puta. Skripta samo čita stanje.

.PARAMETER TimeoutSeconds
    Rok za cijelu skriptu, sa svim ponovnim čekanjima.

.EXAMPLE
    .\skripte\invarijante.ps1 -TimeoutSeconds 120
#>
[CmdletBinding()]
param(
    [ValidateRange(1, 86400)]
    [int] $TimeoutSeconds = 600
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')

$maxRepeats = 3

try {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    # Uslov u Wait-Until ima svoj opseg, pa odgovore upisuje u ovu tabelu.
    $read = @{ ActiveSagas = $null; Result = $null }

    for ($repeat = 0; $repeat -le $maxRepeats; $repeat++) {
        if ($repeat -gt 0) { Write-Host "Rezultat nije konačan, čekam ponovo ($repeat. od $maxRepeats)..." }

        # 503 iz Client-a, npr. poslije pada replike, znači samo da se čitanje ponavlja do isteka roka.
        $idle = Wait-Until -Timeout ($deadline - (Get-Date)) -Description 'broj aktivnih saga je 0' -Condition {
            $count = [int] (Invoke-RestMethod -Method Get -Uri "$api/admin/state" -UseBasicParsing).activeSagaCount
            if ($count -ne $read.ActiveSagas) {
                Write-Host "Aktivnih saga: $count"
                $read.ActiveSagas = $count
            }
            $count -eq 0
        }
        if (-not $idle) { exit 1 }

        $checked = Wait-Until -Timeout ($deadline - (Get-Date)) -Description 'checker' -Condition {
            $read.Result = Invoke-RestMethod -Method Get -Uri "$api/admin/invariants" -UseBasicParsing
            $true
        }
        if (-not $checked) { exit 1 }

        if ($read.Result.final) { break }
    }

    $result = $read.Result
    $violations = @($result.violations)
    $color = if ($violations.Count -gt 0) { 'Red' } elseif ($result.final) { 'Green' } else { 'Yellow' }

    # Kršenja se ispisuju i kada rezultat nije konačan, uz tu oznaku (db.md 11).
    Write-Host ''
    Write-Host "Kršenja: $($violations.Count)" -ForegroundColor $color
    if ($violations.Count -gt 0) {
        $violations | ForEach-Object {
            [pscustomobject] @{
                Pravilo = $_.rule
                Subjekt = $_.subject
                Detalji = $_.details
            }
        } | Format-Table -AutoSize | Out-String -Stream -Width 4096 | Where-Object { $_.Trim() } |
            ForEach-Object { Write-Host "  $($_.TrimEnd())" }
    }

    if (-not $result.final) {
        Write-Host ("Rezultat nije konačan: aktivnih saga prije snimka $($result.activeSagasBefore), " +
            "poslije $($result.activeSagasAfter).") -ForegroundColor Red
        exit 1
    }
    if ($violations.Count -gt 0) { exit 1 }
    exit 0
}
catch {
    Write-Host "Provjera invarijanti nije uspjela: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
