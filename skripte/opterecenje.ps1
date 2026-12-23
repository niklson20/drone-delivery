<#
.SYNOPSIS
    Šalje jednu narudžbu na svake 3 s, 100 puta, ka vrućoj tački (4, 3) i ispisuje metrike (O7, tech.md 10 i 11).

.DESCRIPTION
    Naručuje redom kao user1–user10, svaku narudžbu sa novim ključem, i ne čeka odgovor prethodne prije sljedeće.
    Odgovor 503 ili prekid veze ponavlja sa istim ključem, pa ne može nastati druga narudžba. Zatim čeka konačna
    stanja, ispisuje metrike za interval od početka do kraja i pokreće checker. Izlazni kod je 0 samo ako su sve
    narudžbe u konačnom stanju i nema kršenja. Odbijena narudžba nije greška: baza ima samo 3 drona (prd.md 9).
    Prije pokretanja: deploy.ps1 -SlotSeconds 5 ili 60, pa seed.ps1.

.PARAMETER Count
    Broj narudžbi.

.PARAMETER IntervalSeconds
    Razmak između dvije narudžbe.

.PARAMETER X
    Kolona odredišta, od 0 do 9.

.PARAMETER Y
    Red odredišta, od 0 do 9.

.EXAMPLE
    .\skripte\opterecenje.ps1
#>
[CmdletBinding()]
param(
    [ValidateRange(1, 1000)]
    [int] $Count = 100,

    [ValidateRange(1, 3600)]
    [int] $IntervalSeconds = 3,

    [ValidateRange(0, 9)]
    [int] $X = 4,

    [ValidateRange(0, 9)]
    [int] $Y = 3
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')
Add-Type -AssemblyName System.Net.Http

$userIds = @(1..10 | ForEach-Object { "user$_" })
$finalStatuses = 'Delivered', 'Rejected', 'Cancelled', 'Refunded'
# Rezerva za najduži tok poslije posljednje narudžbe: čekanje polaska, pomjereni polasci i let.
$finalSlots = 20
$callTimeout = [TimeSpan]::FromSeconds(30)
# Koliko dugo se jedna narudžba ponovo šalje poslije 503 ili prekida veze.
$resendTimeout = [TimeSpan]::FromSeconds(60)
$pollInterval = [TimeSpan]::FromMilliseconds(100)

$json = @{ x = $X; y = $Y } | ConvertTo-Json -Compress
$sessions = @{}
$clients = @{}
$problems = New-Object System.Collections.Generic.List[string]

# Šalje zahtjev i ponavlja ga dok ne uspije, jer Client može kratko vraćati 503. Svi zahtjevi se smiju ponoviti.
function Invoke-Api {
    param(
        [Parameter(Mandatory)] [string] $Method,
        [Parameter(Mandatory)] [string] $Path,
        [string] $UserId,
        [object] $Body
    )

    $request = @{ Method = $Method; Uri = "$api/$Path"; UseBasicParsing = $true }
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

# Šalje narudžbu, prvi put ili ponovo sa istim ključem, i ne čeka odgovor.
function Send-Order {
    param([Parameter(Mandatory)] $Order)

    $message = New-Object System.Net.Http.HttpRequestMessage ([System.Net.Http.HttpMethod]::Post), "$api/orders"
    $message.Headers.Add('Idempotency-Key', $Order.Key)
    $message.Content = New-Object System.Net.Http.StringContent $json, ([System.Text.Encoding]::UTF8), 'application/json'
    $Order.Task = $clients[$Order.UserId].SendAsync($message)
    $Order.SentAt = Get-Date
}

# Čita odgovore koji su stigli. Narudžba bez odgovora 202 šalje se ponovo, najranije 1 s poslije prethodnog slanja.
function Update-Orders {
    param([Parameter(Mandatory)] [AllowEmptyCollection()] $Orders)

    foreach ($order in $Orders) {
        if ($order.OrderId -or $order.Failed -or -not $order.Task.IsCompleted) { continue }

        $status = 'bez odgovora'
        if ($order.Task.Status -eq 'RanToCompletion') {
            $status = [int] $order.Task.Result.StatusCode
            $text = $order.Task.Result.Content.ReadAsStringAsync().Result
            if ($status -eq 202) {
                $order.OrderId = ($text | ConvertFrom-Json).orderId
                continue
            }
            # Greška u zahtjevu bi se ponovila za svaku narudžbu, pa nema smisla nastaviti.
            if ($status -lt 500) { throw "Narudžba $($order.Number) ($($order.UserId)) nije prihvaćena: $status $text" }
        }

        if ((Get-Date) -gt $order.FirstSentAt.Add($resendTimeout)) {
            Write-Host "  Narudžba $($order.Number) ($($order.UserId)) nije prihvaćena ni poslije ponavljanja: $status" -ForegroundColor Red
            $order.Failed = $true
        }
        elseif ((Get-Date) -ge $order.SentAt.AddSeconds(1)) {
            Write-Host "  Narudžba $($order.Number) ($($order.UserId)): $status, šaljem ponovo sa istim ključem." -ForegroundColor Yellow
            $order.Resent++
            Send-Order $order
        }
    }
}

# Broj narudžbi iz ovog pokretanja koje su u konačnom stanju.
function Get-FinalCount {
    param([Parameter(Mandatory)] $Orders)

    $finalIds = @{}
    foreach ($userId in $userIds) {
        # Invoke-RestMethod u PowerShell-u 5.1 vraća niz kao jedan objekat, pa se prvo razdvaja.
        Invoke-RestMethod -Method Get -Uri "$api/orders" -WebSession $sessions[$userId] -UseBasicParsing |
            ForEach-Object { $_ } |
            Where-Object { $finalStatuses -contains $_.status } |
            ForEach-Object { $finalIds[$_.orderId] = $true }
    }
    return @($Orders | Where-Object { $_.OrderId -and $finalIds.ContainsKey($_.OrderId) }).Count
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
    # 1. Priprema: T, računi i prijava svih korisnika.
    $state = Invoke-Api -Method Get -Path 'admin/state'
    $slotSeconds = [int] $state.slotSeconds
    $missing = @($userIds | Where-Object { @($state.accounts.userId) -notcontains $_ })
    if ($missing.Count -gt 0) { throw "Nema računa: $($missing -join ', '). Prvo pokreni seed.ps1." }

    # .NET Framework podrazumijevano otvara samo 2 veze po adresi, pa bi spori odgovori zadržavali sljedeće narudžbe.
    [System.Net.ServicePointManager]::DefaultConnectionLimit = 100
    [System.Net.ServicePointManager]::Expect100Continue = $false
    foreach ($userId in $userIds) {
        $sessions[$userId] = New-Object Microsoft.PowerShell.Commands.WebRequestSession
        Invoke-Api -Method Post -Path 'session' -UserId $userId -Body @{ userId = $userId } | Out-Null

        $handler = New-Object System.Net.Http.HttpClientHandler
        $handler.CookieContainer = $sessions[$userId].Cookies
        $handler.UseProxy = $false
        $clients[$userId] = New-Object System.Net.Http.HttpClient $handler
        $clients[$userId].Timeout = $callTimeout
    }

    # 2. Slanje. Vrijeme svake narudžbe se računa od početka, pa se kašnjenja ne sabiraju.
    Write-Host "T = $slotSeconds s. Šaljem $Count narudžbi za ($X, $Y), jednu na svakih $IntervalSeconds s..."
    $orders = New-Object System.Collections.Generic.List[object]
    $from = [DateTime]::UtcNow
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    for ($i = 0; $i -lt $Count; $i++) {
        while ($watch.Elapsed.TotalSeconds -lt $i * $IntervalSeconds) {
            Update-Orders $orders
            $remainingMs = $i * $IntervalSeconds * 1000 - $watch.Elapsed.TotalMilliseconds
            if ($remainingMs -gt 0) { Start-Sleep -Milliseconds ([math]::Min($remainingMs, $pollInterval.TotalMilliseconds)) }
        }

        $order = [pscustomobject] @{
            Number = $i + 1; UserId = $userIds[$i % $userIds.Count]; Key = [guid]::NewGuid().ToString()
            Task = $null; FirstSentAt = Get-Date; SentAt = $null; Resent = 0; OrderId = $null; Failed = $false
        }
        Send-Order $order
        $orders.Add($order)
        if ($order.Number % 10 -eq 0) { Write-Host "  poslato $($order.Number) od $Count, poslije $([int] $watch.Elapsed.TotalSeconds) s" }
    }

    # Odgovori posljednjih narudžbi. Svaka stiže do orderId-ja ili do Failed, jer i HttpClient i ponavljanje imaju rok.
    while (@($orders | Where-Object { -not $_.OrderId -and -not $_.Failed }).Count -gt 0) {
        Update-Orders $orders
        Start-Sleep -Milliseconds $pollInterval.TotalMilliseconds
    }
    $accepted = @($orders | Where-Object { $_.OrderId })
    $resent = ($orders | Measure-Object -Property Resent -Sum).Sum
    Write-Host "Prihvaćeno (202): $($accepted.Count) od $Count, ponovljenih slanja: $resent"

    # 3. Konačna stanja. Ako rok istekne, metrike i checker se ipak ispisuju, da se vidi šta nije završeno.
    Write-Host 'Čekam da nema aktivnih saga i da sve narudžbe budu u konačnom stanju...'
    $read = @{ FinalCount = 0 }
    $finalTimeout = [TimeSpan]::FromSeconds([math]::Max(60, $finalSlots * $slotSeconds))
    $final = Wait-Until -Timeout $finalTimeout -Description 'sve prihvaćene narudžbe su u konačnom stanju' -Condition {
        $active = [int] (Invoke-RestMethod -Method Get -Uri "$api/admin/state" -UseBasicParsing).activeSagaCount
        $read.FinalCount = Get-FinalCount $orders
        $active -eq 0 -and $read.FinalCount -eq $accepted.Count
    }
    $to = [DateTime]::UtcNow

    # 4. Metrike za interval od početka do kraja (tech.md 10).
    $metrics = Invoke-Api -Method Get -Path "admin/metrics?from=$($from.ToString('o'))&to=$($to.ToString('o'))"
    $rejected = @($metrics.rejectedByReason.PSObject.Properties)
    $rejectedCount = [int] ($rejected | Measure-Object -Property Value -Sum).Sum
    $p95 = if ($null -ne $metrics.p95Ms) { '{0:0.##} ms' -f $metrics.p95Ms } else { 'nema odlučenih narudžbi' }
    $throughput = if ($null -ne $metrics.throughputPerMinute) {
        '{0:0.##} odlučenih narudžbi u minuti' -f $metrics.throughputPerMinute
    } else { 'nema odlučenih narudžbi' }

    Write-Host ''
    Write-Host "Metrike za interval od $($from.ToString('yyyy-MM-dd HH:mm:ss')) do $($to.ToString('yyyy-MM-dd HH:mm:ss')) UTC:"
    Write-Host "  T:           $($metrics.slotSeconds) s"
    Write-Host "  Poslato:     $Count"
    Write-Host "  Isporučeno:  $($metrics.delivered)"
    Write-Host "  Odbijeno:    $rejectedCount"
    $rejected | ForEach-Object { Write-Host "    $($_.Name): $($_.Value)" }
    Write-Host "  Otkazano:    $($metrics.cancelled)"
    # Vraćena narudžba nastaje samo uz oluju, pa se u ovom scenariju ne očekuje.
    if ($metrics.refunded -gt 0) { Write-Host "  Vraćeno:     $($metrics.refunded)" }
    if ($metrics.active -gt 0) { Write-Host "  Nezavršeno:  $($metrics.active)" }
    Write-Host "  p95:         $p95"
    Write-Host "  Propusnost:  $throughput"
    if ($metrics.total -ne $accepted.Count) {
        Write-Host ("  Upozorenje: u intervalu je $($metrics.total) narudžbi, a skripta ima $($accepted.Count) prihvaćenih, " +
            'pa metrike nisu samo za ovo mjerenje.') -ForegroundColor Yellow
    }

    # 5. Provjere.
    Write-Host ''
    & (Join-Path $PSScriptRoot 'invarijante.ps1')
    $checkerPassed = $LASTEXITCODE -eq 0

    Write-Host ''
    Write-Host 'Provjere:'
    Assert-Check "svih $Count narudžbi je u konačnom stanju (konačnih: $($read.FinalCount))" ($final -and $read.FinalCount -eq $Count)
    Assert-Check 'checker ne nalazi kršenja' $checkerPassed

    Write-Host ''
    if ($problems.Count -gt 0) {
        Write-Host "Provjera opterećenja nije prošla (neispunjenih provjera: $($problems.Count))." -ForegroundColor Red
        exit 1
    }

    Write-Host 'Sve provjere su prošle.' -ForegroundColor Green
    exit 0
}
catch {
    Write-Host "Provjera opterećenja nije uspjela: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
finally {
    $clients.Values | ForEach-Object { $_.Dispose() }
}
