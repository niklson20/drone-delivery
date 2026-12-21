<#
.SYNOPSIS
    Zajednički dio svih skripti (tech.md 11): adresa API-ja, povezivanje sa klasterom i čekanje na uslov sa rokom.

.DESCRIPTION
    Skripta se učitava sa  . (Join-Path $PSScriptRoot 'common.ps1'), poslije $ErrorActionPreference = 'Stop'.
#>

# Adresa API-ja Client-a na lokalnom klasteru.
$api = 'http://localhost:8080/api'

# Adresa lokalnog klastera za Service Fabric cmdlet-e.
$clusterEndpoint = 'localhost:19000'

<#
    Povezuje sesiju sa lokalnim klasterom; poslije toga rade Service Fabric cmdlet-i.
    Cmdlet upisuje vezu u $clusterConnection opsega funkcije, pa se ona prenosi u globalni opseg,
    kao u ServiceFabricSDK modulu. Inače bi sljedeći cmdlet javio „Cluster connection instance is null".
#>
function Connect-LocalCluster {
    Connect-ServiceFabricCluster -ConnectionEndpoint $clusterEndpoint | Out-Null
    $global:clusterConnection = $clusterConnection
}

<#
    Ponavlja $Condition dok ne vrati $true ili rok ne istekne, i vraća $true ili $false.
    Izuzetak iz uslova znači da uslov još nije ispunjen; posljednji se ispisuje ako rok istekne.
#>
function Wait-Until {
    param(
        [Parameter(Mandatory)] [scriptblock] $Condition,
        [Parameter(Mandatory)] [TimeSpan] $Timeout,
        [TimeSpan] $Interval = [TimeSpan]::FromSeconds(1),
        [string] $Description = 'uslov'
    )

    $deadline = (Get-Date).Add($Timeout)
    $lastError = $null
    while ($true) {
        try {
            if (& $Condition) { return $true }
            $lastError = $null
        }
        catch {
            $lastError = $_.Exception.Message
        }

        if ((Get-Date).Add($Interval) -gt $deadline) { break }
        Start-Sleep -Milliseconds ([int] $Interval.TotalMilliseconds)
    }

    Write-Host "Rok od $([int] $Timeout.TotalSeconds) s je istekao: $Description nije ispunjen." -ForegroundColor Red
    if ($lastError) { Write-Host "Posljednja greška: $lastError" -ForegroundColor Red }
    return $false
}

# Novac je u centima; ispisuje se u evrima sa zarezom, npr. 390 -> 3,90 €.
function Format-Cents {
    param([Parameter(Mandatory)] [long] $Cents)

    $sign = if ($Cents -lt 0) { '-' } else { '' }
    $abs = [math]::Abs($Cents)
    return ('{0}{1},{2:D2} €' -f $sign, [math]::Floor($abs / 100), ($abs % 100))
}
