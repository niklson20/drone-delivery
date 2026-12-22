<#
.SYNOPSIS
    Šalje istu narudžbu 100 puta istovremeno, sa istim ključem, i provjerava da postoji jedna narudžba i jedna naplata (O3, tech.md 11).

.DESCRIPTION
    Naručuje za (4, 3) kao user2. Izlazni kod je 0 samo ako svi odgovori 202 imaju isti orderId, lista korisnika ima
    tačno jednu narudžbu više, narudžba je isporučena i stanje računa je manje tačno za njenu cijenu.
    Odgovori 503 su dozvoljeni, jer Client ne ponavlja poziv (T6), ali se ispisuju.
    Prije pokretanja: deploy.ps1 -SlotSeconds 5, pa seed.ps1.

.EXAMPLE
    .\skripte\dupli-klik.ps1
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')
Add-Type -AssemblyName System.Net.Http

$userId = 'user2'
$destination = @{ x = 4; y = 3 }
$requestCount = 100
$finalStatuses = 'Delivered', 'Rejected', 'Cancelled', 'Refunded'
$finalTimeout = [TimeSpan]::FromSeconds(60)
$callTimeout = [TimeSpan]::FromSeconds(30)

$session = New-Object Microsoft.PowerShell.Commands.WebRequestSession
$problems = New-Object System.Collections.Generic.List[string]

# Čita sa API-ja i ponavlja čitanje dok ne uspije, jer Client može kratko vraćati 503.
function Get-Api {
    param([Parameter(Mandatory)] [string] $Path)

    # Uslov u Wait-Until ima svoj opseg, pa odgovor upisuje u ovu tabelu.
    $read = @{ Response = $null }
    $done = Wait-Until -Timeout $callTimeout -Description "GET /api/$Path" -Condition {
        $read.Response = Invoke-RestMethod -Method Get -Uri "$api/$Path" -WebSession $session -UseBasicParsing
        $true
    }
    if (-not $done) { throw "GET /api/$Path nije uspio." }
    return $read.Response
}

function Get-Balance {
    $account = (Get-Api 'admin/state').accounts | Where-Object { $_.userId -eq $userId }
    if (-not $account) { throw "Račun $userId ne postoji. Prvo pokreni seed.ps1." }
    return [long] $account.balanceCents
}

function Get-OrderIds {
    return @(Get-Api 'orders' | ForEach-Object { $_ } | ForEach-Object { $_.orderId })
}

<#
    Šalje sve zahtjeve odjednom i vraća po jedan red za svaki: status i orderId iz odgovora 202.
    PowerShell 5.1 nema ForEach-Object -Parallel, pa se koristi HttpClient, a na kraju se čekaju svi zadaci.
#>
function Send-Orders {
    param([Parameter(Mandatory)] [string] $Key)

    # .NET Framework podrazumijevano otvara samo 2 veze po adresi, pa zahtjevi ne bi bili istovremeni.
    [System.Net.ServicePointManager]::DefaultConnectionLimit = $requestCount
    [System.Net.ServicePointManager]::Expect100Continue = $false

    $handler = New-Object System.Net.Http.HttpClientHandler
    $handler.CookieContainer = $session.Cookies
    $handler.UseProxy = $false
    $client = New-Object System.Net.Http.HttpClient $handler
    try {
        $client.Timeout = $callTimeout
        $client.DefaultRequestHeaders.Add('Idempotency-Key', $Key)
        $json = $destination | ConvertTo-Json -Compress
        $contents = @(1..$requestCount | ForEach-Object {
            New-Object System.Net.Http.StringContent $json, ([System.Text.Encoding]::UTF8), 'application/json'
        })

        $tasks = [System.Threading.Tasks.Task[]] @($contents | ForEach-Object { $client.PostAsync("$api/orders", $_) })
        # WaitAll baca izuzetak ako bar jedan zahtjev ne uspije; ishod svakog se čita ispod.
        try { [System.Threading.Tasks.Task]::WaitAll($tasks) } catch [System.AggregateException] { }

        foreach ($task in $tasks) {
            if ($task.Status -ne 'RanToCompletion') {
                [pscustomobject] @{ Status = 'bez odgovora'; OrderId = $null }
                continue
            }

            $status = [int] $task.Result.StatusCode
            $orderId = $null
            if ($status -eq 202) {
                $orderId = ($task.Result.Content.ReadAsStringAsync().Result | ConvertFrom-Json).orderId
            }
            [pscustomobject] @{ Status = "$status"; OrderId = $orderId }
        }
    }
    finally {
        $client.Dispose()
    }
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
    $signedIn = Wait-Until -Timeout $callTimeout -Description 'prijava' -Condition {
        Invoke-RestMethod -Method Post -Uri "$api/session" -Body (@{ userId = $userId } | ConvertTo-Json -Compress) `
            -ContentType 'application/json' -WebSession $session -UseBasicParsing | Out-Null
        $true
    }
    if (-not $signedIn) { throw "Prijava kao $userId nije uspjela." }

    # Bez slobodnog drona narudžba bi bila odbijena, pa se čeka da se bar jedan vrati iz ranijih isporuka.
    $free = Wait-Until -Timeout $finalTimeout -Description 'zona 0 ima slobodan dron' -Condition {
        @((Get-Api 'admin/state').drones | Where-Object { $_.droneId -like 'z0-*' -and $_.status -eq 'Free' }).Count -gt 0
    }
    if (-not $free) { throw 'Zona 0 nema slobodan dron.' }

    $balanceBefore = Get-Balance
    $ordersBefore = @(Get-OrderIds)

    $key = [guid]::NewGuid().ToString()
    Write-Host "Šaljem $requestCount istovremenih zahtjeva kao $userId, sa ključem $key..."
    $responses = @(Send-Orders -Key $key)

    Write-Host ''
    Write-Host 'Odgovori po statusu:'
    $responses | Group-Object Status | Sort-Object Name | ForEach-Object { Write-Host "  $($_.Name): $($_.Count)" }
    $orderIds = @($responses | Where-Object { $_.Status -eq '202' } | ForEach-Object { $_.OrderId } | Sort-Object -Unique)
    Write-Host "Različitih orderId-jeva u odgovorima 202: $($orderIds.Count)"

    # Čeka se konačno stanje svake narudžbe iz odgovora, da se i uz grešku vidi šta je naplaćeno.
    $orders = @(foreach ($orderId in $orderIds) {
        $read = @{ Order = $null }
        $final = Wait-Until -Timeout $finalTimeout -Description "narudžba $orderId je u konačnom stanju" -Condition {
            $read.Order = Invoke-RestMethod -Method Get -Uri "$api/orders/$orderId" -WebSession $session -UseBasicParsing
            $finalStatuses -contains $read.Order.status
        }
        if ($final) {
            $reason = if ($read.Order.reasonText) { ", razlog: $($read.Order.reasonText)" } else { '' }
            Write-Host "Narudžba ${orderId}: $($read.Order.statusText)$reason"
            $read.Order
        }
    })

    $balanceAfter = Get-Balance
    $newOrders = @(Get-OrderIds | Where-Object { $ordersBefore -notcontains $_ })
    $charged = $balanceBefore - $balanceAfter
    $other = @($responses | Where-Object { '202', '503' -notcontains $_.Status })

    Write-Host "Račun: prije $(Format-Cents $balanceBefore), poslije $(Format-Cents $balanceAfter)"
    Write-Host ''
    Write-Host 'Provjere:'
    Assert-Check "svi odgovori su 202 ili 503 (drugih: $($other.Count))" ($other.Count -eq 0)
    Assert-Check "tačno jedan orderId u odgovorima 202 (ima ih $($orderIds.Count))" ($orderIds.Count -eq 1)
    Assert-Check "tačno jedna narudžba više u listi korisnika (novih: $($newOrders.Count))" (
        $newOrders.Count -eq 1 -and $orderIds -contains $newOrders[0])

    $delivered = $orders.Count -eq 1 -and $orders[0].status -eq 'Delivered'
    Assert-Check 'narudžba je isporučena' $delivered
    $price = if ($orders.Count -eq 1) { [long] $orders[0].priceCents } else { $null }
    $priceText = if ($null -ne $price) { Format-Cents $price } else { 'nepoznata' }
    Assert-Check "stanje računa je manje tačno za cijenu (cijena $priceText, naplaćeno $(Format-Cents $charged))" (
        $null -ne $price -and $charged -eq $price)

    Write-Host ''
    if ($problems.Count -gt 0) {
        Write-Host "Provjera duplog klika nije prošla (neispunjenih provjera: $($problems.Count))." -ForegroundColor Red
        exit 1
    }

    Write-Host 'Sve provjere su prošle.' -ForegroundColor Green
    exit 0
}
catch {
    Write-Host "Provjera duplog klika nije uspjela: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
