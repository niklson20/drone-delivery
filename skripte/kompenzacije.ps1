<#
.SYNOPSIS
    Izaziva otkaz koraka 1–4 redom i ispisuje stanje poslije kompenzacija (O2, tech.md 11).

.DESCRIPTION
    Za svako k naručuje za (4, 3) kao user1, sa X-Fail-Step: k, i poredi stanje prije i poslije: raspoloživi
    iznos je isti, sva 3 drona zone 0 su slobodna i narudžba ne drži nijedan slot.
    Van testnog režima šalje jednu narudžbu sa X-Fail-Step: 2 i provjerava da je isporučena, jer zaglavlje
    tada nema efekta. Izlazni kod je 0 samo ako su sve provjere prošle.
    Prije pokretanja: deploy.ps1 -SlotSeconds 5 (sa -TestMode ili bez njega), pa seed.ps1.

.EXAMPLE
    .\skripte\kompenzacije.ps1
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')

$userId = 'user1'
$destination = @{ x = 4; y = 3 }
$zoneDroneCount = 3
$finalStatuses = 'Delivered', 'Rejected', 'Cancelled', 'Refunded'
$finalTimeout = [TimeSpan]::FromSeconds(60)
$callTimeout = [TimeSpan]::FromSeconds(30)

$session = New-Object Microsoft.PowerShell.Commands.WebRequestSession
$problems = New-Object System.Collections.Generic.List[string]

# Šalje zahtjev i ponavlja ga dok ne uspije, jer Client može kratko vraćati 503. Svi zahtjevi skripte se smiju ponoviti.
function Invoke-Api {
    param(
        [Parameter(Mandatory)] [string] $Method,
        [Parameter(Mandatory)] [string] $Path,
        [hashtable] $Headers = @{},
        [object] $Body
    )

    $request = @{ Method = $Method; Uri = "$api/$Path"; Headers = $Headers; WebSession = $session; UseBasicParsing = $true }
    if ($Body) {
        $request.Body = $Body | ConvertTo-Json -Compress
        $request.ContentType = 'application/json'
    }

    # Uslov u Wait-Until ima svoj opseg, pa odgovor upisuje u ovu tabelu.
    $read = @{ Response = $null }
    $sent = Wait-Until -Timeout $callTimeout -Description "$Method /api/$Path" -Condition {
        $read.Response = Invoke-RestMethod @request
        $true
    }
    if (-not $sent) { throw "$Method /api/$Path nije uspio." }
    return $read.Response
}

# Dio stanja sistema koji se poredi: račun korisnika, dronovi zone 0 i zauzeti slotovi.
function Get-Summary {
    $state = Invoke-Api -Method Get -Path 'admin/state'
    $account = $state.accounts | Where-Object { $_.userId -eq $userId }
    if (-not $account) { throw "Račun $userId ne postoji. Prvo pokreni seed.ps1." }

    return [pscustomobject] @{
        Balance   = [long] $account.balanceCents
        Held      = [long] $account.heldCents
        Available = [long] $account.balanceCents - [long] $account.heldCents
        Drones    = @($state.drones | Where-Object { $_.droneId -like 'z0-*' })
        Slots     = @($state.activeSlots)
        TestMode  = [bool] $state.testMode
    }
}

function Test-ZoneFree {
    param([Parameter(Mandatory)] $Summary)

    $free = @($Summary.Drones | Where-Object { $_.status -eq 'Free' })
    return $Summary.Drones.Count -eq $zoneDroneCount -and $free.Count -eq $zoneDroneCount
}

# Dron se poslije ranije isporuke još vraća u bazu, pa se prije narudžbe čeka da zona bude slobodna.
function Wait-ZoneFree {
    $read = @{ Summary = $null }
    $free = Wait-Until -Timeout $finalTimeout -Description "sva $zoneDroneCount drona zone 0 su slobodna" -Condition {
        $read.Summary = Get-Summary
        Test-ZoneFree $read.Summary
    }
    if (-not $free) { throw 'Zona 0 nije slobodna prije narudžbe.' }
    return $read.Summary
}

# Naručuje sa novim ključem i vraća narudžbu u konačnom stanju, ili $null ako rok istekne.
function Invoke-Order {
    param([Parameter(Mandatory)] [int] $FailStep)

    $headers = @{ 'Idempotency-Key' = [guid]::NewGuid().ToString(); 'X-Fail-Step' = "$FailStep" }
    $orderId = (Invoke-Api -Method Post -Path 'orders' -Headers $headers -Body $destination).orderId
    Write-Host "  Narudžba:  $orderId"

    $read = @{ Order = $null }
    $final = Wait-Until -Timeout $finalTimeout -Description "narudžba $orderId je u konačnom stanju" -Condition {
        $read.Order = Invoke-RestMethod -Method Get -Uri "$api/orders/$orderId" -WebSession $session -UseBasicParsing
        $finalStatuses -contains $read.Order.status
    }
    if (-not $final) { return $null }

    $reason = if ($read.Order.reasonText) { ", razlog: $($read.Order.reasonText)" } else { '' }
    Write-Host "  Stanje:    $($read.Order.statusText)$reason"
    return $read.Order
}

# Ispisuje rezultat jedne provjere i pamti one koje nisu prošle.
function Assert-Check {
    param(
        [Parameter(Mandatory)] [string] $Name,
        [Parameter(Mandatory)] [bool] $Passed
    )

    if ($Passed) {
        Write-Host "  [u redu]   $Name" -ForegroundColor Green
    }
    else {
        Write-Host "  [greška]   $Name" -ForegroundColor Red
        $problems.Add($Name)
    }
}

function Test-FailStep {
    param([Parameter(Mandatory)] [int] $Step)

    Write-Host ''
    Write-Host "Otkaz koraka ${Step}:"
    $before = Wait-ZoneFree
    $order = Invoke-Order -FailStep $Step
    if (-not $order) {
        $problems.Add("Korak ${Step}: narudžba nije u konačnom stanju za $([int] $finalTimeout.TotalSeconds) s.")
        return
    }

    $after = Get-Summary
    $held = @($after.Slots | Where-Object { $_.orderId -eq $order.orderId })
    $slotText = if ($held.Count -eq 0) { 'nijedan' } else { ($held | ForEach-Object { "$($_.sectorId) u slotu $($_.slot)" }) -join ', ' }
    Write-Host "  Račun:     stanje $(Format-Cents $after.Balance), blokirano $(Format-Cents $after.Held)"
    Write-Host "  Dronovi:   $(($after.Drones | ForEach-Object { "$($_.droneId) $($_.status)" }) -join ', ')"
    Write-Host "  Slotovi:   $slotText"

    Assert-Check "Korak ${Step}: narudžba je odbijena zbog testnog otkaza koraka $Step" (
        $order.status -eq 'Rejected' -and $order.reason -eq 'TestFailure' -and $order.reasonText -eq "testni otkaz koraka $Step")
    Assert-Check ("Korak ${Step}: raspoloživo je isto, prije $(Format-Cents $before.Available), " +
        "poslije $(Format-Cents $after.Available)") ($after.Available -eq $before.Available)
    Assert-Check "Korak ${Step}: sva $zoneDroneCount drona zone 0 su slobodna" (Test-ZoneFree $after)
    Assert-Check "Korak ${Step}: narudžba ne drži nijedan slot" ($held.Count -eq 0)

    if ($Step -eq 3) { Test-MidRouteFailure -OrderId $order.orderId }
}

<#
    Otkaz na sredini rute. Saga sa otkazom koraka 3 staje tek kada su svi parovi osim posljednjeg Reserved,
    a posljednji se ne rezerviše (tech.md 9). Zato Released uz posljednji Pending znači da su ti parovi bili
    zauzeti, pa oslobođeni.
#>
function Test-MidRouteFailure {
    param([Parameter(Mandatory)] [string] $OrderId)

    $saga = Invoke-Api -Method Get -Path "admin/sagas/$OrderId"
    $pairs = @($saga.pairs)
    $last = $pairs.Count - 1

    Write-Host "  Parovi (pokušaj $($saga.attempt)):"
    for ($i = 0; $i -lt $pairs.Count; $i++) {
        $history = if ($i -lt $last) { 'bio Reserved, sada' } else { 'nije rezervisan,' }
        Write-Host "    $($pairs[$i].sectorId) u slotu $($pairs[$i].slot): $history $($pairs[$i].state)"
    }

    $released = @($pairs | Select-Object -First $last | Where-Object { $_.state -eq 'Released' })
    Assert-Check "Korak 3: prvih $last od $($pairs.Count) parova je bilo zauzeto, a sada su oslobođeni" (
        $pairs.Count -eq 3 -and $released.Count -eq $last -and $pairs[$last].state -eq 'Pending')
}

function Test-HeaderIgnored {
    Write-Host ''
    Write-Host 'Aplikacija nije u testnom režimu, pa X-Fail-Step: 2 ne smije imati efekta:'
    Wait-ZoneFree | Out-Null
    $order = Invoke-Order -FailStep 2
    Assert-Check 'Van testnog režima: narudžba sa X-Fail-Step: 2 je isporučena' ($null -ne $order -and $order.status -eq 'Delivered')
}

try {
    Invoke-Api -Method Post -Path 'session' -Body @{ userId = $userId } | Out-Null

    if ((Get-Summary).TestMode) {
        foreach ($step in 1..4) { Test-FailStep -Step $step }
    }
    else {
        Test-HeaderIgnored
    }

    Write-Host ''
    if ($problems.Count -gt 0) {
        Write-Host 'Provjere koje nisu prošle:' -ForegroundColor Red
        $problems | ForEach-Object { Write-Host "  $_" -ForegroundColor Red }
        exit 1
    }

    Write-Host 'Sve provjere su prošle.' -ForegroundColor Green
    exit 0
}
catch {
    Write-Host "Provjera kompenzacija nije uspjela: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
