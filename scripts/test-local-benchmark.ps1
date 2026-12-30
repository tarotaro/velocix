#requires -Version 7.0
<#
.SYNOPSIS
    Smoke-test one local Windows NIC binding (IPv4 or IPv6) in both CLI benchmark directions.
.DESCRIPTION
    Verifies exactly one candidate NIC, its requested unicast address, the CLI's actual
    listening endpoint, the selected interface index, and the byte counters for Upload and
    Download. Exactly one of -LocalIPv4 or -LocalIPv6 must be supplied. The address must be
    the one the CLI itself would bind: the first usable address of that family on the NIC
    (IPv4: first non-APIPA; IPv6: first that is not IPv4-mapped, link-local, or unspecified),
    matching NicBinding.FromAdapter. An IPv6 address is canonicalized before use
    (2001:0DB8::0010 and 2001:db8::10 are the same address); link-local, IPv4-mapped,
    scoped (any '%...' suffix, including '%0'), and :: addresses are rejected before
    canonicalization, so a scope ID is never silently normalized away.
.EXAMPLE
    dotnet build src/MultiLAN.Cli -c Release
    .\src\MultiLAN.Cli\bin\Release\net10.0\multilan.exe list --json
    .\scripts\test-local-benchmark.ps1 -NicName 'Ethernet 2' -LocalIPv4 192.168.1.10
    .\scripts\test-local-benchmark.ps1 -NicName 'Ethernet 2' -LocalIPv6 fd00::10

    Substitute a candidate NIC name and one usable address of that family from list --json.
    Run from the repo root in ordinary PowerShell 7. Results count same-host
    application bytes. Physical bandwidth requires a separate measurement.
    Each direction also reports whether the OS accepted the NIC interface option
    on the socket. "not applied" is not a failure: the bytes were transferred with
    the local address binding only.
#>
param(
    [Parameter(Mandatory)][string]$NicName,
    [string]$LocalIPv4,
    # Keep -CliPath at its original position 2: legacy positional callers pass
    # NicName, LocalIPv4, CliPath. -LocalIPv6 is appended after it.
    [string]$CliPath = "$PSScriptRoot/../src/MultiLAN.Cli/bin/Release/net10.0/multilan.exe",
    [string]$LocalIPv6
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Start-Cli([string[]]$Arguments) {
    $info = [Diagnostics.ProcessStartInfo]::new($executable)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    return [Diagnostics.Process]::Start($info)
}

function Close-Cli($Process) {
    try {
        if (!$Process.HasExited) {
            try { $Process.Kill() } catch { if (!$Process.HasExited) { throw } }
        }
        if (!$Process.WaitForExit(5000)) { throw "Cleanup timed out for PID $($Process.Id)." }
        Write-Verbose "Confirmed exit of PID $($Process.Id)."
    } finally { $Process.Dispose() }
}

function Invoke-CliJson([string[]]$Arguments) {
    $child = Start-Cli $Arguments
    try {
        $stdout = $child.StandardOutput.ReadToEndAsync()
        $stderr = $child.StandardError.ReadToEndAsync()
        if (!$child.WaitForExit(15000)) { throw "$($Arguments[0]) timed out." }
        if ($child.ExitCode -ne 0) { throw "$($Arguments[0]) failed: $($stderr.GetAwaiter().GetResult())" }
        $stdout.GetAwaiter().GetResult() | ConvertFrom-Json
    } finally { Close-Cli $child }
}

function Resolve-LocalAddress($HasIPv4, $HasIPv6, $IPv4, $IPv6) {
    if ($HasIPv4 -and $HasIPv6) { throw 'Specify either -LocalIPv4 or -LocalIPv6, not both.' }
    if (!$HasIPv4 -and !$HasIPv6) { throw 'Specify -LocalIPv4 or -LocalIPv6.' }
    if ($HasIPv4) {
        $address = [ipaddress]::Parse($IPv4)
        if ($address.AddressFamily -ne 'InterNetwork' -or $address.ToString() -cne $IPv4 -or
            $IPv4 -eq '0.0.0.0') { throw 'Specify a local unicast IPv4 in dotted decimal.' }
        return [PSCustomObject]@{ Address = $IPv4; Family = 'InterNetwork'; FamilyName = 'IPv4' }
    }
    # Reject '%' in the raw input before parsing: [ipaddress]::Parse accepts a
    # scope ID of 0 ('2001:db8::10%0' parses with ScopeId 0) and ToString()
    # drops it, so a post-parse check would silently normalize the scope away.
    if ($IPv6.Contains('%')) {
        throw 'Specify a local unicast IPv6 address (not link-local, IPv4-mapped, scoped, or ::).'
    }
    try {
        $address = [ipaddress]::Parse($IPv6)
    } catch {
        throw 'Specify a local unicast IPv6 address (not link-local, IPv4-mapped, scoped, or ::).'
    }
    # Defense in depth: reject any scope form that still survives parsing.
    $canonical = $address.ToString()
    if ($address.AddressFamily -ne 'InterNetworkV6' -or $address.IsIPv4MappedToIPv6 -or
        $address.IsIPv6LinkLocal -or $canonical.Contains('%') -or
        $address.Equals([ipaddress]::IPv6Any)) {
        throw 'Specify a local unicast IPv6 address (not link-local, IPv4-mapped, scoped, or ::).'
    }
    return [PSCustomObject]@{ Address = $canonical; Family = 'InterNetworkV6'; FamilyName = 'IPv6' }
}

function Find-BindingAddress($UnicastAddresses, $Family) {
    if ($Family -eq 'InterNetworkV6') {
        # Match NicBinding.FromAdapterIPv6: the first usable IPv6 on the adapter,
        # skipping IPv4-mapped, link-local, and unspecified addresses.
        $usable = @($UnicastAddresses | Where-Object {
                $a = [ipaddress]$_.Address
                $a.AddressFamily -eq 'InterNetworkV6' -and -not $a.IsIPv4MappedToIPv6 -and
                -not $a.IsIPv6LinkLocal -and -not $a.Equals([ipaddress]::IPv6Any)
            })
        if ($usable.Count -eq 0) { return $null }
        return $usable[0]
    }
    # Match NicBinding.FromAdapterIPv4, which selects the first non-APIPA IPv4.
    $usable = @($UnicastAddresses | Where-Object {
            ([ipaddress]$_.Address).AddressFamily -eq 'InterNetwork' -and $_.Address -notlike '169.254.*'
        })
    if ($usable.Count -eq 0) { return $null }
    return $usable[0]
}

function Test-Direction($Direction, $PeerCommand, $ByteField) {
    $peer = Start-Cli @($PeerCommand, '--bind', $LocalAddress, '--port', '0')
    try {
        $ready = $peer.StandardError.ReadLineAsync()
        if (!$ready.Wait(5000)) { throw "$PeerCommand startup timed out." }
        $line = $ready.Result
        # The CLI prints the endpoint without brackets for IPv6 (e.g. fd00::10:50000);
        # anchoring on the literal local address keeps the port capture unambiguous.
        # Match through the real CLI delimiter after the port (sink: '.', source: ' (').
        # ':' is also a \b boundary, so ':(\d+)\b' would read the port of a listen line
        # whose address merely starts with the local address (e.g. 2001:db8::10:5000:50000
        # for 2001:db8::10) as port 5000; the delimiter anchor makes such a line fail to
        # match, so it is rejected below before the benchmark starts.
        $portDelimiter = if ($PeerCommand -eq 'sink') { '\.' } else { ' \(' }
        $endpointPattern = [regex]::Escape($LocalAddress) + ':' + '(\d+)' + $portDelimiter
        if (!$line -or $line -notmatch "^TCP $PeerCommand (?:listening|streaming) on $endpointPattern") {
            throw "Unexpected $PeerCommand startup: $line"
        }
        $port = [int]$Matches[1]
        if ($port -lt 1 -or $port -gt 65535) { throw "Invalid port $port." }

        $benchmarkArgs = @('benchmark', '--host', $LocalAddress, '--port', "$port")
        if ($AddressFamily -eq 'InterNetworkV6') { $benchmarkArgs += '--ipv6' }
        $benchmarkArgs += @('--nic-exact', $nic.Id, '--connections', '1', '--duration', '1', '--direction', $Direction, '--json')
        $r = Invoke-CliJson $benchmarkArgs
        if ($peer.HasExited) { throw "$PeerCommand exited during benchmark." }
        if ($r.Host -ne $LocalAddress -or $r.Port -ne $port -or $r.Direction -ne $Direction -or $r.PerNic.Count -ne 1) {
            throw "Unexpected endpoint, direction or NIC count in $Direction report."
        }
        $expectedInterfaceIndex = if ($AddressFamily -eq 'InterNetworkV6') { $nic.IPv6InterfaceIndex } else { $nic.IPv4InterfaceIndex }
        $row = $r.PerNic[0]
        if ($row.NicName -ne $nic.Name -or $row.InterfaceIndex -ne $expectedInterfaceIndex -or
            $row.LocalAddress -ne $LocalAddress -or $row.Direction -ne $Direction) {
            throw "Unexpected NIC binding in $Direction report."
        }
        if ($row.ConnectionsPlanned -ne 1 -or $row.ConnectionsEstablished -ne 1 -or
            $row.Errors.Count -gt 0 -or $r.Totals.TotalConnectionsEstablished -ne 1) {
            throw "$Direction connection failed: $($row.Errors -join ', ')"
        }
        if ($row.$ByteField -le 0 -or $row.TransferredBytes -ne $row.$ByteField) {
            throw "Invalid $Direction byte count."
        }
        foreach ($field in 'BytesSent', 'BytesReceived', 'TransferredBytes', 'MbitsPerSecond') {
            if ($row.$field -ne $r.Totals."Total$field") { throw "$Direction $field total mismatch." }
        }
        $applied = $row.PSObject.Properties['UnicastInterfaceApplied']
        if (!$applied) { throw "Invalid $Direction report format: UnicastInterfaceApplied is missing." }
        if ($applied.Value -isnot [bool]) {
            $actual = if ($null -eq $applied.Value) { 'null' } else { $applied.Value.GetType().Name }
            throw "Invalid $Direction report format: UnicastInterfaceApplied must be a JSON boolean, got $actual."
        }
        $pinning = if ($applied.Value) { 'applied' } else { 'not applied (transfer used address binding only)' }
        $display = if ($AddressFamily -eq 'InterNetworkV6') { "[$LocalAddress]" } else { $LocalAddress }
        Write-Output "$Direction ($($nic.Name), ${display}:$port): 1 connection, $($row.TransferredBytes) application bytes."
        Write-Output "$Direction NIC interface option (UnicastInterfaceApplied): $pinning."
    } finally { Close-Cli $peer }
}

try {
    if (!$IsWindows) { throw 'Windows is required.' }
    $resolved = Resolve-LocalAddress $PSBoundParameters.ContainsKey('LocalIPv4') `
        $PSBoundParameters.ContainsKey('LocalIPv6') $LocalIPv4 $LocalIPv6
    $LocalAddress = $resolved.Address
    $AddressFamily = $resolved.Family
    $executable = (Resolve-Path -LiteralPath $CliPath).ProviderPath
    $candidates = @(Invoke-CliJson @('list', '--json') | Where-Object { $_.IsCandidate -and $_.Name -eq $NicName })
    if ($candidates.Count -ne 1) { throw "Expected one candidate NIC named '$NicName'." }
    $nic = $candidates[0]
    $binding = Find-BindingAddress $nic.UnicastAddresses $AddressFamily
    if (!$binding -or $binding.Address -ne $LocalAddress) {
        throw "$($resolved.FamilyName) does not match the benchmark binding for '$NicName'."
    }
    Test-Direction Upload sink BytesSent
    Test-Direction Download source BytesReceived
} catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
}
exit 0
