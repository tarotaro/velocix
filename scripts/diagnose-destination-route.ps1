<#
.SYNOPSIS
    Compare Windows' route selection for an IP literal with an expected ifIndex.
.DESCRIPTION
    Find-NetRoute reads the selected source and route without sending traffic.
    Status is Match, Mismatch or LookupFailed. A match observes route selection
    only. Packet traversal and throughput require separate measurements.
.EXAMPLE
    ./diagnose-destination-route.ps1 -Destination 192.0.2.1 -ExpectedIfIndex 7
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Destination,
    [Parameter(Mandatory)][ValidateRange(1, 2147483647)][int]$ExpectedIfIndex
)

# TryParse also accepts abbreviated, octal and integer IPv4 forms. Require
# dotted decimal for IPv4 and an unbracketed literal for IPv6.
$address = $null
if ($Destination -notmatch '^[0-9a-fA-F:.]+(%[0-9]+)?\z' -or
    -not [ipaddress]::TryParse($Destination, [ref]$address) -or
    ($address.AddressFamily -eq 'InterNetwork' -and $address.ToString() -cne $Destination)) {
    throw 'Destination must be an IPv4 or IPv6 address literal.'
}

$family = if ($address.AddressFamily -eq 'InterNetwork') { 'IPv4' } else { 'IPv6' }
$result = [ordered]@{
    Destination = $address.ToString()
    AddressFamily = $family
    ExpectedIfIndex = $ExpectedIfIndex
    SourceAddress = $null
    IfIndex = $null
    NextHop = $null
    Status = 'LookupFailed'
    ErrorMessage = $null
}
try {
    # Supplying InterfaceIndex here would constrain the very choice we measure.
    $selection = @(Find-NetRoute -RemoteIPAddress $result.Destination -ErrorAction Stop)
    $sources = @($selection | Where-Object { $_.IPAddress })
    $routes = @($selection | Where-Object { $_.NextHop })
    if ($sources.Count -ne 1 -or $routes.Count -ne 1 -or
        $routes[0].InterfaceIndex -le 0 -or $routes[0].InterfaceIndex -ne $sources[0].InterfaceIndex -or
        $sources[0].AddressFamily -ne $family -or $routes[0].AddressFamily -ne $family) {
        throw 'Windows returned an incomplete or inconsistent source/route pair.'
    }
    $result.SourceAddress = $sources[0].IPAddress
    $result.IfIndex = $routes[0].InterfaceIndex
    $result.NextHop = $routes[0].NextHop
    $result.Status = if ($result.IfIndex -eq $ExpectedIfIndex) { 'Match' } else { 'Mismatch' }
}
catch {
    $result.ErrorMessage = $_.Exception.Message
}
[pscustomobject]$result
