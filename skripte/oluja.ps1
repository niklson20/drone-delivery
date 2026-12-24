<#
.SYNOPSIS
    Zatvara sektor (4, 4) dok dva drona lete kroz njega, a treći još nije poletio, i provjerava ishod (O5, tech.md 11).

.DESCRIPTION
    Istovremeno naručuje za (4, 4) kao user4, user5 i user6, pa narudžbe polaze u tri uzastopna slota. Kada je
    druga u letu, zatvara (4, 4) na broj slotova iz -ClosureSlots, a bez tog parametra na podrazumijevano trajanje
    sa servera (DefaultClosureSlots, 10). Izlazni kod je 0 samo ako su prve dvije narudžbe vraćene, a treća
    otkazana, sve tri zbog oluje, sva tri računa su kao prije, svi dronovi su slobodni i checker ne nalazi
    kršenja. Ako je sektor još zatvoren iz ranijeg pokretanja, skripta prvo čeka da se otvori,
    ali najviše 5 slotova duže od trajanja novog zatvaranja, koje se pri tome računa kao najmanje 10 slotova.
    Poslije dužeg zatvaranja zato treba sačekati da se sektor otvori ili ponovo pokrenuti deploy.ps1 i seed.ps1.
    Prije pokretanja: deploy.ps1 -SlotSeconds 15, pa seed.ps1.

.PARAMETER ClosureSlots
    Broj slotova zatvaranja, od 4 do 100. Najmanje 4 je potrebno da zatvaranje obuhvati prolazak sve tri narudžbe
    kroz (4, 4). Kada nije zadat, skripta ne šalje trajanje, pa važi vrijednost sa servera.

.EXAMPLE
    .\skripte\oluja.ps1

.EXAMPLE
    .\skripte\oluja.ps1 -ClosureSlots 6
#>
[CmdletBinding()]
param(
    [ValidateRange(4, 100)]
    [int] $ClosureSlots
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')
Add-Type -AssemblyName System.Net.Http

$userIds = 'user4', 'user5', 'user6'
$destination = @{ x = 4; y = 4 }
$routeSectors = '3-2', '4-2', '4-3', '4-4'
$zoneDroneCount = 3
$finalStatuses = 'Delivered', 'Rejected', 'Cancelled', 'Refunded'
$callTimeout = [TimeSpan]::FromSeconds(30)
$pollInterval = [TimeSpan]::FromMilliseconds(250)

$sessions = @{}
$problems = New-Object System.Collections.Generic.List[string]

# Šalje zahtjev i ponavlja ga dok ne uspije, jer Client može kratko vraćati 503. Svi zahtjevi skripte se smiju ponoviti.
function Invoke-Api {
    param(
        [Parameter(Mandatory)] [string] $Method,
        [Parameter(Mandatory)] [string] $Path,
        [string] $UserId,
        [hashtable] $Headers = @{},
        [object] $Body
    )

    $request = @{ Method = $Method; Uri = "$api/$Path"; Headers = $Headers; UseBasicParsing = $true }
    if ($UserId) { $request.WebSession = $sessions[$UserId] }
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

# Dio stanja sistema koji skripta koristi: računi tri korisnika, dronovi zone 0 i zatvoreni sektori rute.
function Get-Summary {
    $state = Invoke-Api -Method Get -Path 'admin/state'
    $accounts = @{}
    foreach ($userId in $userIds) {
        $account = $state.accounts | Where-Object { $_.userId -eq $userId }
        if (-not $account) { throw "Račun $userId ne postoji. Prvo pokreni seed.ps1." }
        $accounts[$userId] = $account
    }

    return [pscustomobject] @{
        SlotSeconds = [int] $state.slotSeconds
        Accounts    = $accounts
        Drones      = @($state.drones | Where-Object { $_.droneId -like 'z0-*' })
        Closed      = @($state.activeSlots | Where-Object { $_.closureId -and $routeSectors -contains $_.sectorId })
    }
}

function Test-ZoneFree {
    param([Parameter(Mandatory)] $Summary)

    $free = @($Summary.Drones | Where-Object { $_.status -eq 'Free' })
    return $Summary.Drones.Count -eq $zoneDroneCount -and $free.Count -eq $zoneDroneCount
}

# Čeka da u tekućem slotu ostane bar pola slota (najviše 5 s), da sve tri rezervacije stanu u njega.
function Wait-EarlyInSlot {
    param([Parameter(Mandatory)] [int] $SlotSeconds)

    $slotMs = $SlotSeconds * 1000
    $remainingMs = $slotMs - ([DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() % $slotMs)
    if ($remainingMs -lt [math]::Min($slotMs / 2, 5000)) { Start-Sleep -Milliseconds $remainingMs }
}

<#
    Šalje sve tri narudžbe odjednom i vraća po jedan red za svaku: korisnik i orderId.
    PowerShell 5.1 nema ForEach-Object -Parallel, pa se koristi HttpClient, po jedan za kolačić svakog korisnika.
#>
function Send-Orders {
    [System.Net.ServicePointManager]::DefaultConnectionLimit = 10
    [System.Net.ServicePointManager]::Expect100Continue = $false

    $json = $destination | ConvertTo-Json -Compress
    $requests = @(foreach ($userId in $userIds) {
        $handler = New-Object System.Net.Http.HttpClientHandler
        $handler.CookieContainer = $sessions[$userId].Cookies
        $handler.UseProxy = $false
        $client = New-Object System.Net.Http.HttpClient $handler
        $client.Timeout = $callTimeout
        $key = [guid]::NewGuid().ToString()
        $client.DefaultRequestHeaders.Add('Idempotency-Key', $key)
        [pscustomobject] @{ UserId = $userId; Key = $key; Client = $client; Task = $null }
    })
    try {
        foreach ($request in $requests) {
            $content = New-Object System.Net.Http.StringContent $json, ([System.Text.Encoding]::UTF8), 'application/json'
            $request.Task = $request.Client.PostAsync("$api/orders", $content)
        }
        # WaitAll baca izuzetak ako bar jedan zahtjev ne uspije; ishod svakog se čita ispod.
        try { [System.Threading.Tasks.Task]::WaitAll([System.Threading.Tasks.Task[]] @($requests.Task)) } catch [System.AggregateException] { }

        foreach ($request in $requests) {
            if ($request.Task.Status -eq 'RanToCompletion' -and [int] $request.Task.Result.StatusCode -eq 202) {
                $orderId = ($request.Task.Result.Content.ReadAsStringAsync().Result | ConvertFrom-Json).orderId
            }
            else {
                # Isti ključ ne pravi drugu narudžbu, pa se zahtjev smije ponoviti.
                $orderId = (Invoke-Api -Method Post -Path 'orders' -UserId $request.UserId `
                    -Headers @{ 'Idempotency-Key' = $request.Key } -Body $destination).orderId
            }
            [pscustomobject] @{ UserId = $request.UserId; OrderId = $orderId }
        }
    }
    finally {
        $requests | ForEach-Object { $_.Client.Dispose() }
    }
}

function Get-Order {
    param([Parameter(Mandatory)] $Sent)

    return Invoke-Api -Method Get -Path "orders/$($Sent.OrderId)" -UserId $Sent.UserId
}

function Format-Order {
    param([Parameter(Mandatory)] $Order)

    $reason = if ($Order.reasonText) { ", razlog: $($Order.reasonText)" } else { '' }
    return "$($Order.statusText)$reason"
}

# Čeka da sve tri narudžbe dobiju polazni slot i vraća ih po redu polaska.
function Wait-Departures {
    param([Parameter(Mandatory)] $Sent)

    $read = @{ Rows = $null }
    $known = Wait-Until -Timeout $callTimeout -Interval $pollInterval -Description 'sve tri narudžbe imaju polazni slot' -Condition {
        $read.Rows = @($Sent | ForEach-Object {
            [pscustomobject] @{ UserId = $_.UserId; OrderId = $_.OrderId; DepartureSlot = (Get-Order $_).departureSlot }
        })
        @($read.Rows | Where-Object { $null -eq $_.DepartureSlot }).Count -eq 0
    }
    if (-not $known) {
        $Sent | ForEach-Object { Write-Host "  $($_.UserId), $($_.OrderId): $(Format-Order (Get-Order $_))" }
        throw 'Nisu sve tri narudžbe dobile termin.'
    }
    return $read.Rows | Sort-Object DepartureSlot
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
    foreach ($userId in $userIds) {
        $sessions[$userId] = New-Object Microsoft.PowerShell.Commands.WebRequestSession
        Invoke-Api -Method Post -Path 'session' -UserId $userId -Body @{ userId = $userId } | Out-Null
    }

    # 1. Početno stanje: sva 3 drona zone 0 slobodna i nijedan sektor rute zatvoren.
    $slotSeconds = (Get-Summary).SlotSeconds
    # Trajanje sa servera se zna tek poslije zatvaranja; do tada se rok računa sa najmanje 10 slotova, jer dron
    # iz ranije narudžbe može biti zauzet do oko 11 slotova, a sektor još zatvoren iz ranijeg pokretanja.
    $slotsGiven = $PSBoundParameters.ContainsKey('ClosureSlots')
    $durationSlots = if ($slotsGiven) { $ClosureSlots } else { 10 }
    $flowTimeout = [TimeSpan]::FromSeconds(([math]::Max($durationSlots, 10) + 5) * $slotSeconds)
    $read = @{ Before = $null }
    Write-Host "T = $slotSeconds s. Čekam da sva $zoneDroneCount drona zone 0 budu slobodna i da ruta bude otvorena..."
    $ready = Wait-Until -Timeout $flowTimeout -Description 'dronovi zone 0 su slobodni, a ruta otvorena' -Condition {
        $read.Before = Get-Summary
        (Test-ZoneFree $read.Before) -and $read.Before.Closed.Count -eq 0
    }
    if (-not $ready) { throw 'Zona 0 nije spremna za scenario.' }
    $before = $read.Before

    # 2. Tri istovremene narudžbe.
    Wait-EarlyInSlot -SlotSeconds $slotSeconds
    Write-Host "Šaljem tri istovremene narudžbe za (4, 4): $($userIds -join ', ')..."
    $orders = @(Wait-Departures -Sent @(Send-Orders))
    $orders | ForEach-Object { Write-Host "  $($_.UserId), $($_.OrderId): polazak u slotu $($_.DepartureSlot)" }

    # 3. Oluja kada je druga narudžba u letu.
    Write-Host 'Čekam da druga narudžba bude u letu...'
    $seen = @{ Order = $null }
    $settled = Wait-Until -Timeout $flowTimeout -Interval $pollInterval -Description 'druga narudžba je u letu' -Condition {
        $seen.Order = Get-Order $orders[1]
        $seen.Order.status -eq 'InFlight' -or $finalStatuses -contains $seen.Order.status
    }
    if (-not $settled -or $seen.Order.status -ne 'InFlight') {
        throw "Druga narudžba nije u letu, nego: $(Format-Order $seen.Order)."
    }

    $closureBody = @{ closureId = [guid]::NewGuid().ToString(); x = $destination.x; y = $destination.y }
    if ($slotsGiven) { $closureBody.slots = $ClosureSlots }
    $closure = Invoke-Api -Method Post -Path 'admin/closures' -Body $closureBody
    $durationSlots = $closure.toSlot - $closure.fromSlot + 1
    $flowTimeout = [TimeSpan]::FromSeconds(($durationSlots + 5) * $slotSeconds)
    Write-Host ("Sektor (4, 4) je zatvoren od slota $($closure.fromSlot) do $($closure.toSlot), " +
        "broj slotova: $durationSlots, pogođenih narudžbi: $($closure.affectedOrders).")

    # 4. Konačna stanja i povratak dronova. Ako rok istekne, provjere ispod pokazuju šta nije ispunjeno.
    Write-Host 'Čekam konačna stanja i povratak dronova...'
    Wait-Until -Timeout $flowTimeout -Description 'sve tri narudžbe su u konačnom stanju' -Condition {
        @($orders | Where-Object { $finalStatuses -notcontains (Get-Order $_).status }).Count -eq 0
    } | Out-Null
    Wait-Until -Timeout $flowTimeout -Description "sva $zoneDroneCount drona zone 0 su slobodna" -Condition {
        Test-ZoneFree (Get-Summary)
    } | Out-Null

    # 5. Ispis i provjere.
    $after = Get-Summary
    $results = @($orders | ForEach-Object { Get-Order $_ })
    Write-Host ''
    Write-Host 'Narudžbe:'
    for ($i = 0; $i -lt $orders.Count; $i++) {
        Write-Host "  $($orders[$i].UserId), $($orders[$i].OrderId): $(Format-Order $results[$i])"
    }
    Write-Host 'Računi:'
    foreach ($userId in $userIds) {
        $account = $after.Accounts[$userId]
        Write-Host "  ${userId}: stanje $(Format-Cents $account.balanceCents), blokirano $(Format-Cents $account.heldCents)"
    }
    Write-Host "Dronovi: $(($after.Drones | ForEach-Object { "$($_.droneId) $($_.status)" }) -join ', ')"

    Write-Host ''
    Write-Host 'Provjere:'
    Assert-Check 'prva narudžba je vraćena zbog oluje' ($results[0].status -eq 'Refunded' -and $results[0].reason -eq 'Storm')
    Assert-Check 'druga narudžba je vraćena zbog oluje' ($results[1].status -eq 'Refunded' -and $results[1].reason -eq 'Storm')
    Assert-Check 'treća narudžba je otkazana zbog oluje' ($results[2].status -eq 'Cancelled' -and $results[2].reason -eq 'Storm')
    foreach ($userId in $userIds) {
        $old = $before.Accounts[$userId]
        $new = $after.Accounts[$userId]
        Assert-Check "račun $userId je kao prije ($(Format-Cents $old.balanceCents), blokirano $(Format-Cents $old.heldCents))" (
            [long] $new.balanceCents -eq [long] $old.balanceCents -and [long] $new.heldCents -eq [long] $old.heldCents)
    }
    Assert-Check "sva $zoneDroneCount drona zone 0 su slobodna" (Test-ZoneFree $after)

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
    Write-Host "Provjera oluje nije uspjela: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
