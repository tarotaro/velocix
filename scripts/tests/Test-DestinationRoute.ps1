$ErrorActionPreference = 'Stop'
$diagnostic = Join-Path $PSScriptRoot '../diagnose-destination-route.ps1'

function Find-NetRoute {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$RemoteIPAddress)
    if ($RemoteIPAddress -ne $destination) { throw 'Unexpected destination' }
    if ($failLookup) { throw 'Simulated route lookup failure' }
    $fixture
}

function Assert-Result([bool]$condition, [string]$label) {
    if (-not $condition) { throw "Failed: $label" }
}

$failLookup = $false
foreach ($case in @(
    @('192.0.2.50', '192.0.2.10', '192.0.2.1', 'IPv4'),
    @('2001:db8::50', '2001:db8::10', '::', 'IPv6')
)) {
    $destination, $source, $hop, $family = $case
    $fixture = @(
        [pscustomobject]@{ NextHop = $hop; InterfaceIndex = 7; AddressFamily = $family }
        [pscustomobject]@{ IPAddress = $source; InterfaceIndex = 7; AddressFamily = $family }
    )
    foreach ($expected in 7, 8) {
        $result = & $diagnostic $destination $expected
        $status = if ($expected -eq 7) { 'Match' } else { 'Mismatch' }
        Assert-Result ($result.Status -eq $status -and $result.IfIndex -eq 7 -and
            $result.ExpectedIfIndex -eq $expected -and $result.SourceAddress -eq $source -and
            $result.NextHop -eq $hop -and $result.AddressFamily -eq $family -and
            $result.Destination -eq $destination) "$family $status"
    }
}

$fixture = @($fixture[0])
foreach ($failLookup in $false, $true) {
    $result = & $diagnostic $destination 7
    Assert-Result ($result.Status -eq 'LookupFailed' -and $result.ErrorMessage -and
        $null -eq $result.IfIndex -and $null -eq $result.NextHop -and
        $null -eq $result.SourceAddress) "Incomplete or failed lookup"
}
foreach ($invalid in 'localhost', '127.1', '010.0.0.1', '192.0.2.1/24', '[::1]') {
    $rejected = $false
    try { $null = & $diagnostic $invalid 7 }
    catch { $rejected = $_.Exception.Message -like 'Destination must be*' }
    Assert-Result $rejected "Reject $invalid"
}
'Destination route tests passed.'
