# Run the normal JSON entry point with synthetic NetTCPIP cmdlets in caller scope.
$ErrorActionPreference = 'Stop'
$diagnostic = Join-Path $PSScriptRoot '../diagnose-gateway-neighbors.ps1'
function Get-NetRoute {
    param($AddressFamily, $DestinationPrefix, $PolicyStore, $ErrorAction)
    if ($PolicyStore -ne 'ActiveStore') { throw 'Wrong store' }
    if ($scenario -eq 'failure' -and $AddressFamily -eq 'IPv6') { throw 'route read failed' }
    if ($scenario -eq 'empty') { return }
    if ($AddressFamily -eq 'IPv4' -and $DestinationPrefix -eq '0.0.0.0/0') {
        foreach ($index in 2, 3, 4) {
            [pscustomobject]@{ InterfaceIndex = $index; NextHop = '192.0.2.1' }
        }
        [pscustomobject]@{ InterfaceIndex = 3; NextHop = '0.0.0.0' }
    }
    if ($AddressFamily -eq 'IPv6' -and $DestinationPrefix -eq '::/0') {
        [pscustomobject]@{ InterfaceIndex = 3; NextHop = 'fe80::1%3' }
        [pscustomobject]@{ InterfaceIndex = 2; NextHop = '::' }
    }
}
function Get-NetNeighbor {
    param($AddressFamily, $PolicyStore, $ErrorAction)
    if ($scenario -eq 'failure' -or $PolicyStore -ne 'ActiveStore') { throw 'neighbor read failed' }
    if ($AddressFamily -eq 'IPv4') {
        [pscustomobject]@{ InterfaceIndex = 3; IPAddress = '192.0.2.1'; State = 'Stale' }
        [pscustomobject]@{ InterfaceIndex = 2; IPAddress = '192.0.2.1'; State = 'Reachable' }
        [pscustomobject]@{ InterfaceIndex = 4; IPAddress = '192.0.2.2'; State = 'Permanent' }
    } else {
        [pscustomobject]@{ InterfaceIndex = 3; IPAddress = 'fe80:0:0:0:0:0:0:1'; State = 'Unreachable' }
    }
}
function Assert-Observations($expected) {
    $actual = @((& $diagnostic | ConvertFrom-Json) | ForEach-Object {
        "$($_.AddressFamily)|$($_.InterfaceIndex)|$($_.NextHop)|$($_.Result)|$($_.NeighborState)"
    })
    if (($actual -join ';') -cne ($expected -join ';')) { throw "Unexpected observations: $actual" }
}
$scenario = 'normal'
Assert-Observations @(
    'IPv4|2|192.0.2.1|Cached|Reachable', 'IPv4|3|192.0.2.1|Cached|Stale',
    'IPv4|4|192.0.2.1|NotCached|', 'IPv4|3|0.0.0.0|OnLink|',
    'IPv6|3|fe80::1%3|Cached|Unreachable', 'IPv6|2|::|OnLink|'
)
$scenario = 'empty'
Assert-Observations @('IPv4|||NoDefaultRoute|', 'IPv6|||NoDefaultRoute|')
$scenario = 'failure'
Assert-Observations @(
    'IPv4|2|192.0.2.1|NeighborReadFailed|', 'IPv4|3|192.0.2.1|NeighborReadFailed|',
    'IPv4|4|192.0.2.1|NeighborReadFailed|', 'IPv4|3|0.0.0.0|OnLink|', 'IPv6|||RouteReadFailed|'
)
'Passed all 3 gateway neighbor scenarios.'
