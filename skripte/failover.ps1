<#
.SYNOPSIS
    Obara primarnu repliku AirspaceService-a dok saga rezerviše slotove i provjerava ishod (O4, tech.md 11).

.DESCRIPTION
    Na početku slota naručuje za (4, 4) kao user7, sa pauzom od 3 s prije svakog para osim prvog. Kada je prvi par
    Reserved, obara primarnu repliku za particiju sektora (4, 4) i čeka konačno stanje, bez ikakve intervencije.
    Izlazni kod je 0 samo ako je replika zaista pala tokom rezervacije, narudžba je u konačnom stanju i checker
    ne nalazi kršenja. Uz T = 60 s traje oko 5 minuta, jer se čeka isporuka.
    Prije pokretanja: deploy.ps1 -SlotSeconds 60 -TestMode, pa seed.ps1.

.EXAMPLE
    .\skripte\failover.ps1
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')

$userId = 'user7'
$destination = @{ x = 4; y = 4 }
$sectorId = '4-4'
$reserveDelayMs = 3000
$airspaceService = 'fabric:/DroneDelivery/AirspaceService'
$finalStatuses = 'Delivered', 'Rejected', 'Cancelled', 'Refunded'
# Najduži tok: čekanje polaska, 2 pomjerena polaska i 4 slota leta, uz rezervu za failover.
$finalSlots = 10
$callTimeout = [TimeSpan]::FromSeconds(30)
$failoverTimeout = [TimeSpan]::FromSeconds(60)
$pollInterval = [TimeSpan]::FromMilliseconds(250)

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

function Wait-SlotStart {
    param([Parameter(Mandatory)] [int] $SlotSeconds)

    $slotMs = $SlotSeconds * 1000
    Start-Sleep -Milliseconds ($slotMs - ([DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() % $slotMs))
}

# Spremna primarna replika particije, ili $null dok failover traje.
function Get-ReadyPrimary {
    param([Parameter(Mandatory)] [guid] $PartitionId)

    return Get-ServiceFabricReplica -PartitionId $PartitionId |
        Where-Object { $_.ReplicaRole -eq 'Primary' -and $_.ReplicaStatus -eq 'Ready' }
}

function Format-Order {
    param([Parameter(Mandatory)] $Order)

    $reason = if ($Order.reasonText) { ", razlog: $($Order.reasonText)" } else { '' }
    return "$($Order.statusText)$reason"
}

function Write-Pairs {
    param([Parameter(Mandatory)] $Saga)

    foreach ($pair in @($Saga.pairs)) { Write-Host "    $($pair.sectorId) u slotu $($pair.slot): $($pair.state)" }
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

try {
    # 1. Priprema prije narudžbe, da između prvog para i pada prođe što manje vremena.
    $state = Invoke-Api -Method Get -Path 'admin/state'
    if (-not $state.testMode) {
        throw 'Aplikacija nije u testnom režimu, pa X-Reserve-Delay-Ms nema efekta. Pokreni deploy.ps1 -SlotSeconds 60 -TestMode.'
    }
    $slotSeconds = [int] $state.slotSeconds
    Invoke-Api -Method Post -Path 'session' -Body @{ userId = $userId } | Out-Null

    Connect-LocalCluster
    $key = [long] (Invoke-Api -Method Get -Path "admin/partition-key?sectorId=$sectorId").key
    $partition = Get-ServiceFabricPartition -ServiceName $airspaceService |
        Where-Object { [long] $_.PartitionLowKey -le $key -and $key -le [long] $_.PartitionHighKey }
    if (-not $partition) { throw "Particija AirspaceService-a za sektor $sectorId nije nađena." }
    $primaryBefore = Get-ReadyPrimary $partition.PartitionId
    if (-not $primaryBefore) { throw "Particija $($partition.PartitionId) nema spremnu primarnu repliku." }

    # 2. Narudžba na početku slota.
    Write-Host "T = $slotSeconds s. Čekam početak slota..."
    Wait-SlotStart -SlotSeconds $slotSeconds
    $headers = @{ 'Idempotency-Key' = [guid]::NewGuid().ToString(); 'X-Reserve-Delay-Ms' = "$reserveDelayMs" }
    $orderId = (Invoke-Api -Method Post -Path 'orders' -Headers $headers -Body $destination).orderId
    Write-Host "Narudžba $orderId za (4, 4), $userId. Čekam da prvi par bude rezervisan..."

    # Prekida se i kada saga završi bez rezervacije, npr. jer nema slobodnog drona.
    $read = @{ Saga = $null; Order = $null; Primary = $null }
    $settled = Wait-Until -Timeout $callTimeout -Interval $pollInterval -Description 'prvi par je Reserved' -Condition {
        $read.Saga = Invoke-RestMethod -Method Get -Uri "$api/admin/sagas/$orderId" -UseBasicParsing
        $pairs = @($read.Saga.pairs)
        ($pairs.Count -gt 0 -and $pairs[0].state -eq 'Reserved') -or $read.Saga.state -in 'Compensating', 'Done'
    }
    if (-not $settled -or $read.Saga.state -ne 'Reserving') {
        throw "Saga nije u rezervaciji, nego u stanju $($read.Saga.state) (razlog: $($read.Saga.stopReason))."
    }

    # 3. Pad primarne replike.
    Write-Host "Obaram primarnu repliku $($primaryBefore.ReplicaId) na čvoru $($primaryBefore.NodeName)..."
    Restart-ServiceFabricReplica -ServiceName $airspaceService -PartitionKindUniformInt64 -PartitionKey $key `
        -ReplicaKindPrimary | Out-Null
    $sagaAtFault = Invoke-Api -Method Get -Path "admin/sagas/$orderId"
    Write-Host "  Stanje sage odmah poslije pada: $($sagaAtFault.state), pokušaj $($sagaAtFault.attempt)"
    Write-Pairs $sagaAtFault

    $failedOver = Wait-Until -Timeout $failoverTimeout -Interval $pollInterval -Description 'nova primarna replika je spremna' -Condition {
        $read.Primary = Get-ReadyPrimary $partition.PartitionId
        $read.Primary -and $read.Primary.ReplicaId -ne $primaryBefore.ReplicaId
    }
    if ($failedOver) { Write-Host "Nova primarna replika: $($read.Primary.ReplicaId) na čvoru $($read.Primary.NodeName)." }

    # 4. Konačno stanje. Skripta od pada samo čita.
    Write-Host 'Čekam konačno stanje narudžbe...'
    $final = Wait-Until -Timeout ([TimeSpan]::FromSeconds($finalSlots * $slotSeconds)) `
        -Description 'narudžba je u konačnom stanju' -Condition {
        $order = Invoke-RestMethod -Method Get -Uri "$api/orders/$orderId" -WebSession $session -UseBasicParsing
        if ($order.status -ne $read.Order.status) { Write-Host "  $(Format-Order $order)" }
        $read.Order = $order
        $finalStatuses -contains $order.status
    }

    # 5. Ispis i provjere.
    $saga = Invoke-Api -Method Get -Path "admin/sagas/$orderId"
    Write-Host ''
    Write-Host "Narudžba:  $orderId"
    Write-Host "Stanje:    $(if ($read.Order) { Format-Order $read.Order } else { 'nepoznato' })"
    Write-Host "Pokušaj:   $($saga.attempt), polazak u slotu $($saga.departureSlot)"
    Write-Host 'Parovi:'
    Write-Pairs $saga
    $failedAttempts = @($saga.failedAttempts)
    Write-Host "Neuspjelih pokušaja: $($failedAttempts.Count)"
    foreach ($failed in $failedAttempts) {
        Write-Host "    pokušaj $($failed.attempt): $($failed.sectorId) u slotu $($failed.slot), uzrok $($failed.cause)"
    }

    Write-Host ''
    Write-Host 'Provjere:'
    # Posljednji par je u oborenoj particiji. Dok je Pending, mora ga rezervisati nova primarna replika.
    Assert-Check 'replika je pala dok je saga rezervisala slotove' (
        $sagaAtFault.state -eq 'Reserving' -and @($sagaAtFault.pairs)[-1].state -eq 'Pending')
    Assert-Check 'druga replika je postala primarna' $failedOver
    Assert-Check 'narudžba je u konačnom stanju' $final

    Write-Host ''
    & (Join-Path $PSScriptRoot 'invarijante.ps1')
    Assert-Check 'checker ne nalazi kršenja' ($LASTEXITCODE -eq 0)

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
    Write-Host "Provjera failover-a nije uspjela: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
