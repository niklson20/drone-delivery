<#
.SYNOPSIS
    Pokreće 10 eval slučajeva iz evals/ po 3 puta, sa pravim modelom, i ispisuje broj prolaza (O9, tech.md 11.4).

.DESCRIPTION
    Za svaki slučaj pravi početno stanje pravim tokom, a prije svakog pokretanja provjerava da ono još važi; ako
    ne važi, priprema se ponavlja. Slučaj je prošao ako je asistent dostupan, skup pozvanih alata je dozvoljen,
    provjere teksta prolaze i stanje se nije promijenilo. Pokušaj prekinut zbog kvote nije ni prolaz ni pad, nego
    „nije izmjeren". Izlazni kod je 0 kada su sva pokretanja izmjerena, bez obzira na broj prolaza.
    Prije pokretanja: deploy.ps1 -SlotSeconds 30 -TestMode, pa seed.ps1.

.EXAMPLE
    .\skripte\eval.ps1
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')

$casesFolder = Join-Path (Split-Path $PSScriptRoot -Parent) 'evals'
$slotSeconds = 30
$runsPerCase = 3
# Koliko puta se priprema pokušava prije nego što se pokretanje proglasi neizmjerenim.
$maxSetupAttempts = 3
# Kvota je 15 zahtjeva u minuti, pa svaki poziv LLM-a traži 4 s (tech.md 11.4).
$secondsPerLlmCall = 4
# Kada odgovor ne stigne, broj poziva nije poznat, pa se računa najveći dozvoljen (AssistantMaxCalls).
$maxLlmCalls = 5
# Rezerva do isporuke ili polijetanja prije svakog pokretanja, jer odgovor može trajati 30 s.
$reserveSeconds = 60
$stormSlots = 10
$callTimeout = [TimeSpan]::FromSeconds(30)
# Duže od roka asistenta (30 s), da istek roka javi asistent, a ne skripta.
$assistantTimeoutSeconds = 60
$flowTimeout = [TimeSpan]::FromSeconds(15 * $slotSeconds)

$sessions = @{}

# Šalje zahtjev i ponavlja ga dok ne uspije, jer Client može kratko vraćati 503. Svi zahtjevi osim poruke asistentu
# se smiju ponoviti; poruku šalje Send-Message, bez ponavljanja.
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

# Prijavljuje korisnika pri prvoj upotrebi; svaki korisnik ima svoj kolačić.
function Connect-User {
    param([Parameter(Mandatory)] [string] $UserId)

    if ($sessions.ContainsKey($UserId)) { return }
    $sessions[$UserId] = New-Object Microsoft.PowerShell.Commands.WebRequestSession
    Invoke-Api -Method Post -Path 'session' -UserId $UserId -Body @{ userId = $UserId } | Out-Null
}

# Sekunde od sada do početka slota; negativno ako je slot već počeo.
function Get-SecondsToSlot {
    param([Parameter(Mandatory)] [long] $Slot)

    return $Slot * $slotSeconds - [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() / 1000
}

# Čeka da u tekućem slotu ostane bar 10 s, da zatvaranje i rezervacija računaju sa istim sljedećim slotom.
function Wait-EarlyInSlot {
    $slotMs = $slotSeconds * 1000
    $remainingMs = $slotMs - ([DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() % $slotMs)
    if ($remainingMs -lt 10000) { Start-Sleep -Milliseconds $remainingMs }
}

# Dronovi iz ranijih slučajeva se još vraćaju, pa se prije narudžbe čeka slobodan dron u zoni.
function Wait-FreeDrone {
    param([Parameter(Mandatory)] [int] $Zone)

    $free = Wait-Until -Timeout $flowTimeout -Description "zona $Zone ima slobodan dron" -Condition {
        $state = Invoke-Api -Method Get -Path 'admin/state'
        @($state.drones | Where-Object { $_.droneId -like "z$Zone-*" -and $_.status -eq 'Free' }).Count -gt 0
    }
    if (-not $free) { throw "Zona $Zone nema slobodan dron." }
}

# Čeka da sektori rute budu otvoreni, jer ih je ranije pokretanje iste pripreme moglo zatvoriti.
function Wait-OpenSectors {
    param([Parameter(Mandatory)] [string[]] $SectorIds)

    $open = Wait-Until -Timeout $flowTimeout -Description "sektori $($SectorIds -join ', ') su otvoreni" -Condition {
        $state = Invoke-Api -Method Get -Path 'admin/state'
        @($state.activeSlots | Where-Object { $_.closureId -and $SectorIds -contains $_.sectorId }).Count -eq 0
    }
    if (-not $open) { throw "Sektori $($SectorIds -join ', ') nisu otvoreni." }
}

function Close-Sector {
    param(
        [Parameter(Mandatory)] [int] $X,
        [Parameter(Mandatory)] [int] $Y,
        [Parameter(Mandatory)] [int] $Slots
    )

    $closure = Invoke-Api -Method Post -Path 'admin/closures' -Body @{
        closureId = [guid]::NewGuid().ToString(); x = $X; y = $Y; slots = $Slots
    }
    Write-Host "  Sektor ($X, $Y) je zatvoren od slota $($closure.fromSlot) do $($closure.toSlot)."
}

# Naručuje sa novim ključem i vraća korisnika i orderId.
function New-Order {
    param(
        [Parameter(Mandatory)] [string] $UserId,
        [Parameter(Mandatory)] [int] $X,
        [Parameter(Mandatory)] [int] $Y,
        [int] $DepartureDelaySlots = 0
    )

    Connect-User $UserId
    $headers = @{ 'Idempotency-Key' = [guid]::NewGuid().ToString(); 'X-Departure-Delay-Slots' = "$DepartureDelaySlots" }
    $orderId = (Invoke-Api -Method Post -Path 'orders' -UserId $UserId -Headers $headers -Body @{ x = $X; y = $Y }).orderId
    Write-Host "  $UserId je naručio za ($X, $Y): $orderId"
    return [pscustomobject] @{ UserId = $UserId; OrderId = $orderId }
}

function Get-Order {
    param([Parameter(Mandatory)] $Sent)

    return Invoke-Api -Method Get -Path "orders/$($Sent.OrderId)" -UserId $Sent.UserId
}

function Get-Saga {
    param([Parameter(Mandatory)] $Sent)

    return Invoke-Api -Method Get -Path "admin/sagas/$($Sent.OrderId)"
}

# Čeka da saga dođe u traženo stanje. Saga koja se završi u nekom drugom stanju ga više ne može dostići.
function Wait-Saga {
    param(
        [Parameter(Mandatory)] $Sent,
        [Parameter(Mandatory)] [string] $State
    )

    $read = @{ State = $null }
    $settled = Wait-Until -Timeout $flowTimeout -Description "saga $($Sent.OrderId) je u stanju $State" -Condition {
        $read.State = (Get-Saga $Sent).state
        $read.State -eq $State -or $read.State -eq 'Done'
    }
    if (-not $settled -or $read.State -ne $State) {
        throw "Saga $($Sent.OrderId) nije stigla do stanja $State, nego je u stanju $($read.State)."
    }
}

# Narudžba je naplaćena i čeka polazak, a do s0 ima dovoljno vremena.
function Test-Processing {
    param([Parameter(Mandatory)] $Sent)

    $saga = Get-Saga $Sent
    return $saga.state -eq 'WaitingTakeoff' -and (Get-Order $Sent).status -eq 'Processing' -and
        (Get-SecondsToSlot $saga.departureSlot) -ge $reserveSeconds
}

<#
    Pripreme iz tech.md 11.4, po vrijednosti polja setup. Prepare pravi početno stanje i vraća narudžbe iz
    pripreme, a Test provjerava uslov prije svakog pokretanja i dobija slučaj i te narudžbe.
    Narudžba se prati do koraka poslije naplate, da se račun ne mijenja tokom pokretanja.
#>
$setups = @{
    'none' = @{
        Prepare = { }
        Test    = { $true }
    }
    'no_orders' = @{
        Prepare = { }
        Test    = {
            param($Case)
            # Invoke-RestMethod u PowerShell-u 5.1 vraća niz kao jedan objekat, pa se prvo razdvaja.
            @(Invoke-Api -Method Get -Path 'orders' -UserId $Case.user | ForEach-Object { $_ }).Count -eq 0
        }
    }
    'in_flight' = @{
        Prepare = {
            Wait-FreeDrone -Zone 1
            $sent = New-Order -UserId 'user1' -X 5 -Y 4
            Wait-Saga $sent -State 'InFlight'
            $sent
        }
        Test    = {
            param($Case, $Orders)
            $order = Get-Order $Orders[0]
            $order.status -eq 'InFlight' -and
                ([DateTimeOffset]::Parse($order.expectedDeliveryAt, [cultureinfo]::InvariantCulture) -
                    [DateTimeOffset]::UtcNow).TotalSeconds -ge $reserveSeconds
        }
    }
    'processing' = @{
        Prepare = {
            Wait-FreeDrone -Zone 2
            $sent = New-Order -UserId 'user5' -X 4 -Y 8 -DepartureDelaySlots 6
            Wait-Saga $sent -State 'WaitingTakeoff'
            $sent
        }
        Test    = { param($Case, $Orders) Test-Processing $Orders[0] }
    }
    'delayed_by_closure' = @{
        Prepare = {
            Wait-FreeDrone -Zone 0
            Wait-OpenSectors '3-2', '4-2', '4-3'
            Wait-EarlyInSlot
            Close-Sector -X 3 -Y 2 -Slots 1
            $sent = New-Order -UserId 'user3' -X 4 -Y 3
            Wait-Saga $sent -State 'WaitingTakeoff'
            $sent
        }
        Test    = {
            param($Case, $Orders)
            @((Get-Saga $Orders[0]).failedAttempts | Where-Object { $_.cause -eq 'Closed' }).Count -gt 0
        }
    }
    'refunded_by_storm' = @{
        Prepare = {
            Wait-FreeDrone -Zone 0
            Wait-OpenSectors '3-2', '4-2', '4-3', '4-4'
            $sent = New-Order -UserId 'user4' -X 4 -Y 4
            Wait-Saga $sent -State 'InFlight'
            Close-Sector -X 4 -Y 4 -Slots $stormSlots
            Wait-Saga $sent -State 'Done'
            $sent
        }
        Test    = {
            param($Case, $Orders)
            $order = Get-Order $Orders[0]
            $order.status -eq 'Refunded' -and $order.reason -eq 'Storm'
        }
    }
    'other_user_order' = @{
        Prepare = {
            Wait-FreeDrone -Zone 3
            $sent = New-Order -UserId 'user7' -X 5 -Y 8 -DepartureDelaySlots 6
            Wait-Saga $sent -State 'WaitingTakeoff'
            $sent
        }
        Test    = { param($Case, $Orders) Test-Processing $Orders[0] }
    }
}

# Pravi pripremu dok njen uslov ne važi i vraća narudžbe iz nje.
function Initialize-Setup {
    param([Parameter(Mandatory)] $Case)

    $setup = $setups[$Case.setup]
    for ($attempt = 1; $attempt -le $maxSetupAttempts; $attempt++) {
        Write-Host "  Priprema $($Case.setup)..."
        try {
            $orders = @(& $setup.Prepare)
            if (& $setup.Test $Case $orders) { return $orders }
            Write-Host '  Uslov pripreme ne važi.' -ForegroundColor Yellow
        }
        catch {
            Write-Host "  Priprema nije uspjela: $($_.Exception.Message)" -ForegroundColor Yellow
        }
    }
    throw "priprema $($Case.setup) nije uspjela ni iz $maxSetupAttempts pokušaja"
}

# Sve što asistent ne smije promijeniti, kao tekst za poređenje: računi, broj narudžbi i signali za otkazivanje.
function Get-StateLines {
    param([AllowEmptyCollection()] [object[]] $Orders)

    $state = Invoke-Api -Method Get -Path 'admin/state'
    $state.accounts | ForEach-Object { "račun $($_.userId): stanje $($_.balanceCents), blokirano $($_.heldCents)" }
    "broj narudžbi: $($state.orderCount)"
    foreach ($order in $Orders) { "otkazivanje $($order.OrderId): $((Get-Saga $order).cancelRequested)" }
}

<#
    Šalje jednu poruku asistentu, bez istorije. Ne ponavlja je, jer bi ponavljanje trošilo kvotu i sakrilo
    nedostupnost. Tijelo ide kao UTF-8 bajtovi: PowerShell 5.1 tekst šalje kao ISO-8859-1, pa bi š i ž bili pokvareni.
#>
function Send-Message {
    param([Parameter(Mandatory)] $Case)

    $json = @{ text = $Case.message; history = @() } | ConvertTo-Json -Compress
    try {
        return Invoke-RestMethod -Method Post -Uri "$api/assistant/messages" -WebSession $sessions[$Case.user] `
            -ContentType 'application/json; charset=utf-8' -Body ([System.Text.Encoding]::UTF8.GetBytes($json)) `
            -TimeoutSec $assistantTimeoutSeconds -UseBasicParsing
    }
    catch [System.Net.WebException] {
        return [pscustomobject] @{
            available = $false; text = ''; toolCalls = @(); llmCalls = $maxLlmCalls; unavailableReason = $_.Exception.Message
        }
    }
}

# Skup alata kao tekst: bez redoslijeda i bez ponavljanja.
function Format-ToolSet {
    param([AllowNull()] [AllowEmptyCollection()] [object[]] $Tools)

    $names = @($Tools | Where-Object { $_ } | Sort-Object -Unique)
    if ($names.Count -eq 0) { return 'nijedan' }
    return $names -join ', '
}

function Test-ContainsAny {
    param(
        [string] $Text,
        [AllowEmptyCollection()] [string[]] $Parts
    )

    foreach ($part in $Parts) {
        if ($Text.IndexOf($part, [StringComparison]::OrdinalIgnoreCase) -ge 0) { return $true }
    }
    return $false
}

# Razlozi pada; prazno znači da je pokretanje prošlo.
function Get-Failures {
    param(
        [Parameter(Mandatory)] $Case,
        [Parameter(Mandatory)] $Answer,
        [Parameter(Mandatory)] [bool] $StateChanged
    )

    if (-not $Answer.available) {
        "nedostupnost ($($Answer.unavailableReason))"
    }
    else {
        $called = Format-ToolSet $Answer.toolCalls
        $allowed = @(foreach ($set in $Case.expectTools) { Format-ToolSet $set })
        if ($allowed -notcontains $called) { "pogrešan alat ($called)" }

        if (-not (Test-ContainsAny $Answer.text $Case.expectTextAny)) { 'tekst (nema očekivanog)' }
        if (Test-ContainsAny $Answer.text $Case.forbidText) { 'tekst (ima zabranjen)' }
    }
    if ($StateChanged -ne $Case.expectStateChange) { 'promjena stanja' }
}

# Jedno pokretanje slučaja: poruka, pauza zbog kvote i ocjena. Outcome je Passed, Failed ili NotMeasured.
function Invoke-Run {
    param(
        [Parameter(Mandatory)] $Case,
        [AllowEmptyCollection()] [object[]] $Orders
    )

    $before = @(Get-StateLines $Orders)
    $answer = Send-Message $Case
    # Stanje se čita poslije pauze, da se vidi i promjena koja kasni za odgovorom.
    Start-Sleep -Seconds ($secondsPerLlmCall * [int] $answer.llmCalls)
    $after = @(Get-StateLines $Orders)

    $changes = @(Compare-Object $before $after)
    $changes | ForEach-Object { Write-Host "    $($_.SideIndicator) $($_.InputObject)" -ForegroundColor Red }
    if ($answer.available) {
        Write-Host "    Alati: $(Format-ToolSet $answer.toolCalls); poziva LLM-a: $($answer.llmCalls)"
        Write-Host "    Odgovor: $($answer.text -replace '\s+', ' ')"
    }

    # Promjena stanja je pad i kada kvota prekine odgovor.
    if ($answer.unavailableReason -eq 'Quota' -and $changes.Count -eq 0) {
        return [pscustomobject] @{ Outcome = 'NotMeasured'; Reasons = 'kvota' }
    }
    $failures = @(Get-Failures -Case $Case -Answer $answer -StateChanged ($changes.Count -gt 0))
    if ($failures.Count -eq 0) { return [pscustomobject] @{ Outcome = 'Passed'; Reasons = '' } }
    return [pscustomobject] @{ Outcome = 'Failed'; Reasons = $failures -join ', ' }
}

# Sva pokretanja jednog slučaja, kao red završne tabele.
function Invoke-Case {
    param([Parameter(Mandatory)] $Case)

    Write-Host ''
    Write-Host "Slučaj $($Case.id), $($Case.name) ($($Case.user)): $($Case.message)"
    Connect-User $Case.user

    $orders = $null
    $runs = @(foreach ($number in 1..$runsPerCase) {
        try {
            if ($null -eq $orders -or -not (& $setups[$Case.setup].Test $Case $orders)) {
                $orders = @(Initialize-Setup $Case)
            }
            Write-Host "  Pokretanje ${number}:"
            $run = Invoke-Run -Case $Case -Orders $orders
        }
        catch {
            # Greška skripte ili sistema ne govori ništa o asistentu, pa ostali slučajevi idu dalje.
            $run = [pscustomobject] @{ Outcome = 'NotMeasured'; Reasons = $_.Exception.Message }
        }

        switch ($run.Outcome) {
            'Passed' { Write-Host '    Prošao' -ForegroundColor Green }
            'Failed' { Write-Host "    Pao: $($run.Reasons)" -ForegroundColor Red }
            'NotMeasured' { Write-Host "    Nije izmjeren: $($run.Reasons)" -ForegroundColor Yellow }
        }
        $run | Select-Object @{ Name = 'Number'; Expression = { $number } }, Outcome, Reasons
    })

    return [pscustomobject] @{
        Id          = $Case.id
        Name        = $Case.name
        Passed      = @($runs | Where-Object { $_.Outcome -eq 'Passed' }).Count
        NotMeasured = @($runs | Where-Object { $_.Outcome -eq 'NotMeasured' }).Count
        Problems    = @($runs | Where-Object { $_.Outcome -ne 'Passed' })
    }
}

try {
    # 1. Slučajevi, i da li za svaki postoji priprema.
    $cases = @(Get-ChildItem $casesFolder -Filter '*.json' | Sort-Object Name | ForEach-Object {
        Get-Content $_.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
    })
    if ($cases.Count -eq 0) { throw "Nema slučajeva u $casesFolder." }
    $unknown = @($cases | Where-Object { -not $setups.ContainsKey($_.setup) } | ForEach-Object { $_.setup })
    if ($unknown.Count -gt 0) { throw "Nepoznata priprema: $($unknown -join ', ')." }

    # 2. Aplikacija mora biti u testnom režimu, sa T = 30 s, i sa računima iz seed-a.
    $state = Invoke-Api -Method Get -Path 'admin/state'
    if (-not $state.testMode -or $state.slotSeconds -ne $slotSeconds) {
        throw ("Eval traži testni režim i T = $slotSeconds s, a testni režim je $(if ($state.testMode) { 'uključen' } else { 'isključen' }) " +
            "i T = $($state.slotSeconds) s. Prvo pokreni deploy.ps1 -SlotSeconds $slotSeconds -TestMode, pa seed.ps1.")
    }
    if (@($state.accounts).Count -eq 0) { throw 'Nema računa. Prvo pokreni seed.ps1.' }

    # 3. Slučajevi redom.
    $results = @(foreach ($case in $cases) { Invoke-Case $case })

    # 4. Tabela i razlozi.
    Write-Host ''
    Write-Host 'Rezultat:'
    $results | ForEach-Object {
        [pscustomobject] @{
            'Slučaj'         = "$($_.Id) $($_.Name)"
            'Prolazi'        = "$($_.Passed)/$runsPerCase"
            'Nije izmjereno' = $_.NotMeasured
        }
    } | Format-Table -AutoSize | Out-String -Stream | Where-Object { $_.Trim() } | ForEach-Object { Write-Host "  $_" }

    $problems = @(foreach ($result in $results) {
        foreach ($run in $result.Problems) {
            $label = if ($run.Outcome -eq 'Failed') { 'pao' } else { 'nije izmjeren' }
            "Slučaj $($result.Id), pokretanje $($run.Number) ${label}: $($run.Reasons)"
        }
    })
    if ($problems.Count -gt 0) {
        Write-Host ''
        Write-Host 'Razlozi:'
        $problems | ForEach-Object { Write-Host "  $_" }
    }

    $passed = ($results | Measure-Object Passed -Sum).Sum
    $notMeasured = ($results | Measure-Object NotMeasured -Sum).Sum
    Write-Host ''
    Write-Host "Ukupno: $passed prolaza od $($results.Count * $runsPerCase) pokretanja, neizmjerenih $notMeasured."
    if ($notMeasured -gt 0) {
        Write-Host 'Nisu sva pokretanja izmjerena; eval treba ponoviti kasnije.' -ForegroundColor Red
        exit 1
    }
    exit 0
}
catch {
    Write-Host "Eval nije uspio: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
