<#
.SYNOPSIS
    Read the active default routes and cached gateway states in the current compartment.
.DESCRIPTION
    Emits a JSON array with one observation per route, or a status row for a
    family without readable routes. The two tables are read at different times.
    A cached state describes the OS snapshot only. It cannot establish which
    interface carried a packet or whether the gateway is reachable now.
#>
[CmdletBinding()]
param()

. (Join-Path $PSScriptRoot 'lib/VelocixDefaultRoute.ps1')

function Get-GatewayObservation {
    param($Family, $Prefix, $OnLink)

    $row = [ordered]@{
        AddressFamily = $Family
        InterfaceIndex = $null
        NextHop = $null
        Result = 'NoDefaultRoute'
        NeighborState = $null
    }

    try {
        $routes = @(Get-NetRoute -AddressFamily $Family -DestinationPrefix $Prefix -PolicyStore ActiveStore -ErrorAction Stop)
    } catch {
        if (-not (Test-IsRouteNotFoundError $_)) { $row.Result = 'RouteReadFailed' }
        [pscustomobject]$row
        return
    }
    if ($routes.Count -eq 0) {
        [pscustomobject]$row
        return
    }

    $states = @{}
    $cacheFailed = $false
    try {
        foreach ($neighbor in @(Get-NetNeighbor -AddressFamily $Family -PolicyStore ActiveStore -ErrorAction Stop)) {
            # Windows may include a zone on one side of an IPv6 comparison.
            # ifIndex supplies the zone for both sides of the join.
            $ip = [ipaddress]($neighbor.IPAddress.Split('%')[0])
            $states["$($neighbor.InterfaceIndex)|$ip"] = [string]$neighbor.State
        }
    } catch {
        $cacheFailed = -not (Test-IsRouteNotFoundError $_)
    }

    foreach ($route in $routes) {
        $row.InterfaceIndex = $route.InterfaceIndex
        $row.NextHop = $route.NextHop
        $row.NeighborState = $null
        $ip = [ipaddress]($route.NextHop.Split('%')[0])
        $key = "$($route.InterfaceIndex)|$ip"
        if ($ip.ToString() -eq $OnLink) {
            $row.Result = 'OnLink'
        } elseif ($cacheFailed) {
            $row.Result = 'NeighborReadFailed'
        } elseif ($states.ContainsKey($key)) {
            $row.Result = 'Cached'
            $row.NeighborState = $states[$key]
        } else {
            $row.Result = 'NotCached'
        }
        [pscustomobject]$row
    }
}

$observations = @(
    Get-GatewayObservation IPv4 '0.0.0.0/0' '0.0.0.0'
    Get-GatewayObservation IPv6 '::/0' '::'
)
ConvertTo-Json -InputObject $observations
