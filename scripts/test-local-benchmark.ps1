#requires -Version 7.0
<#
.SYNOPSIS
    Smoke-test one local Windows IPv4 binding in both CLI benchmark directions.
.EXAMPLE
    dotnet build src/MultiLAN.Cli -c Release
    .\src\MultiLAN.Cli\bin\Release\net10.0\multilan.exe list --json
    .\scripts\test-local-benchmark.ps1 -NicName 'Ethernet 2' -LocalIPv4 192.168.1.10

    Substitute a candidate NIC name and its first usable IPv4 from list --json.
    Run from the repo root in ordinary PowerShell 7. Results count same-host
    application bytes. Physical bandwidth requires a separate measurement.
    Each direction also reports whether the OS accepted the NIC interface option
    on the socket. "not applied" is not a failure: the bytes were transferred with
    the local address binding only.
#>
param(
    [Parameter(Mandatory)][string]$NicName,
    [Parameter(Mandatory)][string]$LocalIPv4,
    [string]$CliPath = "$PSScriptRoot/../src/MultiLAN.Cli/bin/Release/net10.0/multilan.exe"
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

function Test-Direction($Direction, $PeerCommand, $ByteField) {
    $peer = Start-Cli @($PeerCommand, '--bind', $LocalIPv4, '--port', '0')
    try {
        $ready = $peer.StandardError.ReadLineAsync()
        if (!$ready.Wait(5000)) { throw "$PeerCommand startup timed out." }
        $line = $ready.Result
        $endpointPattern = [regex]::Escape($LocalIPv4) + ':(\d+)\b'
        if (!$line -or $line -notmatch "^TCP $PeerCommand (?:listening|streaming) on $endpointPattern") {
            throw "Unexpected $PeerCommand startup: $line"
        }
        $port = [int]$Matches[1]
        if ($port -lt 1 -or $port -gt 65535) { throw "Invalid port $port." }

        $r = Invoke-CliJson @('benchmark', '--host', $LocalIPv4, '--port', "$port",
            '--nic-exact', $nic.Id, '--connections', '1', '--duration', '1', '--direction', $Direction, '--json')
        if ($peer.HasExited) { throw "$PeerCommand exited during benchmark." }
        if ($r.Host -ne $LocalIPv4 -or $r.Port -ne $port -or $r.Direction -ne $Direction -or $r.PerNic.Count -ne 1) {
            throw "Unexpected endpoint, direction or NIC count in $Direction report."
        }
        $row = $r.PerNic[0]
        if ($row.NicName -ne $nic.Name -or $row.InterfaceIndex -ne $nic.IPv4InterfaceIndex -or
            $row.LocalAddress -ne $LocalIPv4 -or $row.Direction -ne $Direction) {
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
        Write-Output "$Direction ($($nic.Name), ${LocalIPv4}:$port): 1 connection, $($row.TransferredBytes) application bytes."
        Write-Output "$Direction NIC interface option (UnicastInterfaceApplied): $pinning."
    } finally { Close-Cli $peer }
}

try {
    if (!$IsWindows) { throw 'Windows is required.' }
    $address = [ipaddress]::Parse($LocalIPv4)
    if ($address.AddressFamily -ne 'InterNetwork' -or $address.ToString() -cne $LocalIPv4 -or
        $LocalIPv4 -eq '0.0.0.0') { throw 'Specify a local unicast IPv4 in dotted decimal.' }
    $executable = (Resolve-Path -LiteralPath $CliPath).ProviderPath
    $candidates = @(Invoke-CliJson @('list', '--json') | Where-Object { $_.IsCandidate -and $_.Name -eq $NicName })
    if ($candidates.Count -ne 1) { throw "Expected one candidate NIC named '$NicName'." }
    $nic = $candidates[0]
    # Match NicBinding.FromAdapterIPv4, which selects the first non-APIPA IPv4.
    $binding = $nic.UnicastAddresses | Where-Object {
        ([ipaddress]$_.Address).AddressFamily -eq 'InterNetwork' -and $_.Address -notlike '169.254.*'
    } | Select-Object -First 1
    if (!$binding -or $binding.Address -ne $LocalIPv4) { throw "IPv4 does not match the benchmark binding for '$NicName'." }
    Test-Direction Upload sink BytesSent
    Test-Direction Download source BytesReceived
} catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
}
exit 0
