# Exercise the normal file exports with synthetic Windows network cmdlets.
$ErrorActionPreference = 'Stop'
$inventory = Join-Path (Split-Path $PSScriptRoot) 'nic-inventory.ps1'
function Get-NetAdapter {
    foreach ($index in 3, 7, 9) {
        [pscustomobject]@{
            ifIndex = $index
            Name = "Ethernet $index"
            InterfaceDescription = "Ethernet $index"
            Virtual = $false
            Status = 'Up'
            PhysicalMediaType = '802.3'
            LinkSpeed = '1 Gbps'
        }
    }
}
function Get-NetAdapterStatistics {} # No supported selector in this fixture.
function Get-DnsClientServerAddress {
    [pscustomobject]@{ InterfaceIndex = 7; AddressFamily = 23; ServerAddresses = @('2001:db8::53') }
}
function Get-CimInstance { param($ClassName) }
function Get-NetRoute { param($DestinationPrefix) }
function Get-NetIPInterface { param($AddressFamily) }
function Get-NetIPAddress {
    param($AddressFamily)
    $v4 = [pscustomobject]@{ InterfaceIndex = 3; AddressFamily = 'IPv4'; IPAddress = '192.0.2.8'; PrefixLength = 28 }
    $v4
    if ($AddressFamily -eq 'IPv4') { return }
    [pscustomobject]@{ InterfaceIndex = 7; AddressFamily = 'IPv6'; IPAddress = 'fe80::1'; PrefixLength = 64 }
    if ($failQuery) { throw 'Injected failure after a partial result' }
    [pscustomobject]@{ InterfaceIndex = 3; AddressFamily = 'IPv6'; IPAddress = '2001:db8::1'; PrefixLength = 96 }
    [pscustomobject]@{ InterfaceIndex = 7; AddressFamily = 'IPv6'; IPAddress = '2001:db8::7'; PrefixLength = 128 }
}

$dir = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid()))
try {
    foreach ($failQuery in $false, $true) {
        $out = Join-Path $dir.FullName ([string]$failQuery)
        & $inventory -OutputDir $out *> $null
        $rows = (Get-Content "$out/*.json" -Raw -Encoding UTF8 | ConvertFrom-Json).Adapters
        $csv = @(Import-Csv "$out/*.csv")
        if ($rows.Count -ne 3 -or $csv.Count -ne 3) { throw 'Unexpected adapter count' }
        $expected = @{ 3 = @('2001:db8::1/96'); 7 = @('fe80::1/64','2001:db8::7/128'); 9 = @() }
        foreach ($index in $expected.Keys) {
            $row = $rows | Where-Object IfIndex -eq $index
            $flat = $csv | Where-Object IfIndex -eq $index
            if ($index -eq 7 -and ($row.DnsIPv6.Count -ne 1 -or $row.DnsIPv6[0] -ne '2001:db8::53' -or
                $flat.DnsIPv6 -ne '2001:db8::53' -or $row.DnsIPv6Status -ne 'Configured' -or $flat.DnsIPv6Status -ne 'Configured')) {
                throw 'DNS export changed during IPv6 collection'
            }
            $addresses = $expected[$index]
            $status = if ($addresses.Count) { 'Assigned' } else { 'Unassigned' }
            if ($failQuery) { $addresses = @(); $status = 'QueryFailed' }
            if ($row.IPv6 -isnot [array] -or ($row.IPv6 -join ', ') -ne ($addresses -join ', ') -or
                $flat.IPv6 -ne ($addresses -join ', ') -or $flat.IPv6Status -ne $status -or $row.IPv6Status -ne $status) {
                throw "IPv6 export mismatch for fixture interface $index (failure=$failQuery)"
            }
            if ($row.Candidate -ne ($index -eq 3) -or $flat.Candidate -ne [string]$row.Candidate) {
                throw 'IPv4 candidate classification changed'
            }
            if ($index -eq 3 -and ($row.IPv4 -ne '192.0.2.8' -or $row.PrefixLength -ne 28 -or
                $flat.IPv4 -ne $row.IPv4 -or $flat.PrefixLength -ne '28')) { throw 'IPv4 export changed' }
        }
    }
    Write-Output 'PASS IPv6 inventory JSON/CSV and IPv4 compatibility'
}
finally {
    Remove-Item -LiteralPath $dir.FullName -Recurse -Force
}
