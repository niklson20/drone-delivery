<#
.SYNOPSIS
    Uklanja aplikaciju DroneDelivery sa lokalnog klastera, zajedno sa svim podacima, i instalira je čistu (tech.md 11.1).

.EXAMPLE
    .\skripte\deploy.ps1 -SlotSeconds 5 -TestMode
#>
[CmdletBinding()]
param(
    [ValidateRange(1, 86400)]
    [int] $SlotSeconds = 60,

    [switch] $TestMode,

    [string] $LlmBaseUrl
)

$ErrorActionPreference = 'Stop'

$root = Split-Path $PSScriptRoot -Parent
$appName = 'fabric:/DroneDelivery'
$appType = 'DroneDeliveryType'
$appVersion = '1.0.0'
$imageStorePath = 'DroneDelivery'
$healthTimeout = [TimeSpan]::FromMinutes(3)

try {
    # 1. Paket aplikacije, MSBuild-om iz Visual Studio-a.
    Write-Host 'Pakujem aplikaciju...'
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    if (-not (Test-Path $vswhere)) { throw "Nije pronađen vswhere.exe ($vswhere). Da li je instaliran Visual Studio 2022?" }
    $msbuild = & $vswhere -latest -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
    if (-not $msbuild) { throw 'vswhere nije pronašao MSBuild.exe.' }

    & $msbuild (Join-Path $root 'DroneDelivery\DroneDelivery.sfproj') /restore /p:RestorePackagesConfig=true `
        /t:Package /p:Configuration=Release /nologo /verbosity:minimal
    if ($LASTEXITCODE -ne 0) { throw "MSBuild nije uspio (izlazni kod $LASTEXITCODE)." }

    $pkg = Join-Path $root 'DroneDelivery\pkg\Release'
    if (-not (Test-Path (Join-Path $pkg 'ApplicationManifest.xml'))) { throw "Paket nije pronađen u $pkg." }

    # 2. Ključ iz .env. Vrijednost se nikad ne ispisuje.
    $llmApiKey = ''
    $envFile = Join-Path $root '.env'
    if (Test-Path $envFile) {
        $line = Get-Content $envFile | Where-Object { $_ -match '^\s*LLM_API_KEY\s*=' } | Select-Object -First 1
        if ($line) {
            $llmApiKey = ($line -replace '^\s*LLM_API_KEY\s*=', '').Trim().Trim('"', "'").Trim()
        }
    }
    if (-not $llmApiKey) {
        Write-Warning 'LLM_API_KEY nije postavljen u .env. Asistent neće biti dostupan, a ostatak sistema radi normalno.'
    }

    # 3. Povezivanje sa lokalnim klasterom.
    Connect-ServiceFabricCluster -ConnectionEndpoint 'localhost:19000' | Out-Null

    # 4. Uklanjanje stare aplikacije i svih verzija tipa. Time se briše i stanje svih replika.
    $existing = Get-ServiceFabricApplication | Where-Object { $_.ApplicationName -eq $appName }
    if ($existing) {
        Write-Host "Uklanjam $appName i sve njene podatke..."
        Remove-ServiceFabricApplication -ApplicationName $appName -Force | Out-Null
    }
    Get-ServiceFabricApplicationType -ApplicationTypeName $appType | ForEach-Object {
        Write-Host "Uklanjam registraciju tipa $appType $($_.ApplicationTypeVersion)..."
        Unregister-ServiceFabricApplicationType -ApplicationTypeName $appType `
            -ApplicationTypeVersion $_.ApplicationTypeVersion -Force | Out-Null
    }

    # 5. Kopiranje u image store, registracija tipa i brisanje kopije, da image store ne raste.
    Write-Host 'Kopiram paket i registrujem tip...'
    Copy-ServiceFabricApplicationPackage -ApplicationPackagePath $pkg `
        -ApplicationPackagePathInImageStore $imageStorePath | Out-Null
    Register-ServiceFabricApplicationType -ApplicationPathInImageStore $imageStorePath | Out-Null
    Remove-ServiceFabricApplicationPackage -ApplicationPackagePathInImageStore $imageStorePath | Out-Null

    # 6. Nova aplikacija. Parametri sadrže ključ, pa cmdlet ne dobija -Verbose, a njegov izlaz se ne ispisuje.
    $parameters = @{
        SlotSeconds = [string] $SlotSeconds
        TestMode    = if ($TestMode) { 'true' } else { 'false' }
        LlmApiKey   = $llmApiKey
    }
    if ($LlmBaseUrl) { $parameters.LlmBaseUrl = $LlmBaseUrl }

    Write-Host "Pravim $appName..."
    New-ServiceFabricApplication -ApplicationName $appName -ApplicationTypeName $appType `
        -ApplicationTypeVersion $appVersion -ApplicationParameter $parameters -Verbose:$false | Out-Null
    $parameters = $null

    # 7. Čekanje da aplikacija bude zdrava i da su sve particije spremne.
    Write-Host 'Čekam da aplikacija bude zdrava (najviše 3 minute)...'
    $deadline = (Get-Date).Add($healthTimeout)
    $healthy = $false
    $health = $null
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 5
        $notReady = $null
        $health = Get-ServiceFabricApplicationHealth -ApplicationName $appName
        if ($health.AggregatedHealthState -ne 'Ok') { continue }

        $notReady = Get-ServiceFabricService -ApplicationName $appName |
            ForEach-Object {
                $service = $_.ServiceName
                Get-ServiceFabricPartition -ServiceName $service |
                    Where-Object { $_.PartitionStatus -ne 'Ready' } |
                    ForEach-Object { "$service, particija $($_.PartitionId): $($_.PartitionStatus)" }
            }
        if (-not $notReady) { $healthy = $true; break }
    }

    if (-not $healthy) {
        Write-Host "Aplikacija nije postala zdrava za $($healthTimeout.TotalMinutes) minute." -ForegroundColor Red
        if ($health) {
            Write-Host "Zdravlje aplikacije: $($health.AggregatedHealthState)"
            $health.UnhealthyEvaluations | Out-String | Write-Host
        }
        if ($notReady) {
            Write-Host 'Particije koje nisu spremne:'
            $notReady | ForEach-Object { Write-Host "  $_" }
        }
        exit 1
    }

    Write-Host ''
    Write-Host "Aplikacija $appName je zdrava." -ForegroundColor Green
    Write-Host "T (SlotSeconds): $SlotSeconds s"
    Write-Host "Testni režim:    $(if ($TestMode) { 'uključen' } else { 'isključen' })"
    Write-Host "LLM ključ:       $(if ($llmApiKey) { 'postavljen' } else { 'nije postavljen' })"
    if ($LlmBaseUrl) { Write-Host "LlmBaseUrl:      $LlmBaseUrl" }
    exit 0
}
catch {
    Write-Host "Instalacija nije uspjela: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
