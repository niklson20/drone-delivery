<#
.SYNOPSIS
    Pravi početno stanje (POST /api/admin/seed), čita stanje sistema i ispisuje račune, dronove i broj narudžbi (tech.md 11).

.DESCRIPTION
    Izlazni kod je 0 samo ako je stanje kao u O1 (prd.md 9): 11 korisnika sa zadatim stanjem
    (user0 1 €, user1–user10 100 €), 12 slobodnih dronova i nijedna narudžba. Seed je idempotentan,
    pa se skripta smije pokretati više puta.

.EXAMPLE
    .\skripte\seed.ps1
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')

# Očekivano stanje iz O1 i prd.md 2.
$expectedBalances = [ordered] @{}
$expectedBalances['user0'] = 100
foreach ($i in 1..10) { $expectedBalances["user$i"] = 10000 }
$expectedDroneCount = 12
$seedTimeout = [TimeSpan]::FromSeconds(60)

try {
    # Seed se ponavlja dok ne uspije, jer Client poslije instalacije može kratko biti nedostupan (503).
    Write-Host 'Pravim početno stanje...'
    $seeded = Wait-Until -Timeout $seedTimeout -Interval ([TimeSpan]::FromSeconds(2)) -Description 'seed' -Condition {
        Invoke-RestMethod -Method Post -Uri "$api/admin/seed" -UseBasicParsing | Out-Null
        $true
    }
    if (-not $seeded) { exit 1 }

    $state = Invoke-RestMethod -Method Get -Uri "$api/admin/state" -UseBasicParsing
    $problems = New-Object System.Collections.Generic.List[string]

    # Računi.
    Write-Host ''
    Write-Host "Računi ($(@($state.accounts).Count)):"
    $state.accounts | ForEach-Object {
        [pscustomobject] @{
            Korisnik  = $_.userId
            Stanje    = Format-Cents $_.balanceCents
            Blokirano = Format-Cents $_.heldCents
        }
    } | Format-Table -AutoSize | Out-String -Stream | Where-Object { $_.Trim() } | ForEach-Object { Write-Host "  $_" }
    Write-Host ''

    $accountsById = @{}
    foreach ($account in @($state.accounts)) { $accountsById[$account.userId] = $account }
    foreach ($userId in $expectedBalances.Keys) {
        $account = $accountsById[$userId]
        if (-not $account) {
            $problems.Add("Račun $userId ne postoji.")
        }
        elseif ([long] $account.balanceCents -ne $expectedBalances[$userId]) {
            $problems.Add("Račun $userId ima $(Format-Cents $account.balanceCents), a očekuje se $(Format-Cents $expectedBalances[$userId]).")
        }
    }
    $unexpected = @($state.accounts | Where-Object { -not $expectedBalances.Contains($_.userId) })
    if ($unexpected.Count -gt 0) {
        $problems.Add("Postoji $($unexpected.Count) računa van user0–user10, npr. $($unexpected[0].userId). Očekuje se čista aplikacija.")
    }

    # Dronovi.
    $drones = @($state.drones)
    $free = @($drones | Where-Object { $_.status -eq 'Free' })
    Write-Host "Dronovi ($($drones.Count), slobodnih $($free.Count)):"
    $drones | ForEach-Object {
        [pscustomobject] @{
            Dron          = $_.droneId
            Stanje        = $_.status
            'Narudžba'    = $_.orderId
            'Slobodan od' = $_.freeAtSlot
        }
    } | Format-Table -AutoSize | Out-String -Stream | Where-Object { $_.Trim() } | ForEach-Object { Write-Host "  $_" }
    Write-Host ''

    if ($drones.Count -ne $expectedDroneCount) {
        $problems.Add("Postoji $($drones.Count) dronova, a očekuje se $expectedDroneCount.")
    }
    if ($free.Count -ne $drones.Count) {
        $problems.Add("Slobodno je $($free.Count) od $($drones.Count) dronova.")
    }

    # Narudžbe.
    Write-Host "Narudžbe: $($state.orderCount)"
    if ([int] $state.orderCount -ne 0) {
        $problems.Add("Postoji $($state.orderCount) narudžbi, a očekuje se 0.")
    }

    Write-Host ''
    if ($problems.Count -gt 0) {
        Write-Host 'Stanje nije kao u O1:' -ForegroundColor Red
        $problems | ForEach-Object { Write-Host "  $_" -ForegroundColor Red }
        exit 1
    }

    Write-Host 'Stanje je kao u O1: 11 računa sa zadatim stanjem, 12 slobodnih dronova i 0 narudžbi.' -ForegroundColor Green
    exit 0
}
catch {
    Write-Host "Seed nije uspio: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
