# Windows / pwsh. The only TCP connections are the receiver probes on loopback.
[CmdletBinding()]
param([string]$TestRoot = (Join-Path ([IO.Path]::GetTempPath()) ("nic-evidence-" + [guid]::NewGuid())))

$ErrorActionPreference = 'Stop'
$root = (New-Item -ItemType Directory -Path $TestRoot).FullName
$parent = Join-Path $root 'evidence'
$accept = (Resolve-Path "$PSScriptRoot/../accept-physical-nics.ps1").Path
$worker = {
    param($id, $root, $parent, $accept)
    $ErrorActionPreference = 'Stop'
    $bin = (New-Item -ItemType Directory -Path "$root/cli-$id").FullName
    $env:PATH = "$bin;$env:PATH"
    $env:NIC_TEST_ID = $id
    $nics = @(1..2 | ForEach-Object {
        @{ Name = "NIC-$id-$_"; IPv4InterfaceIndex = $_; IsCandidate = $true
           UnicastAddresses = @(@{ Address = "192.0.2.$_" }); LinkSpeedBps = 2500000000 }
    })
    ConvertTo-Json -InputObject $nics -Depth 4 | Set-Content "$bin/list.json" -Encoding ascii
    $entries = @(foreach ($nic in $nics) {
        @{ NicName = $nic.Name; InterfaceIndex = $nic.IPv4InterfaceIndex
           BytesSent = $id * 1MB; ConnectionsEstablished = 1 }
    })
    foreach ($scope in '1', '2', 'all') {
        $rows = @($entries | Where-Object { $scope -eq 'all' -or $_.InterfaceIndex -eq $scope })
        @{ PerNic = $rows; Totals = @{ Established = $rows.Count; Failed = 0
               TotalBytesSent = $rows.Count * $id * 1MB } } |
            ConvertTo-Json -Depth 4 | Set-Content "$bin/$scope.json" -Encoding ascii
    }
    @'
@echo off
echo test-%NIC_TEST_ID% 1>&2
if "%1"=="--help" (echo --nic-exact test-%NIC_TEST_ID%& exit /b 0)
if "%1"=="list" (type "%~dp0list.json"& exit /b 0)
:next
if "%1"=="" (type "%~dp0all.json"& exit /b 0)
if "%1"=="NIC-%NIC_TEST_ID%-1" (type "%~dp01.json"& exit /b 0)
if "%1"=="NIC-%NIC_TEST_ID%-2" (type "%~dp02.json"& exit /b 0)
shift /1
goto next
'@ | Set-Content "$bin/multilan.cmd" -Encoding ascii
    "@echo off`r`necho test-%NIC_TEST_ID%`r`necho test-%NIC_TEST_ID% 1>&2" |
        Set-Content "$bin/tailscale.cmd" -Encoding ascii

    function Get-NetAdapter { }
    function Get-NetRoute { }
    function Get-NetIPAddress { }
    function Get-NetAdapterStatistics { }
    function Get-CimInstance { }
    function Get-Date($Format) {
        if ($Format -eq 'yyyyMMdd_HHmmss') { return '20260101_000000' }
        Microsoft.PowerShell.Utility\Get-Date
    }
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    try {
        & $accept -ServerIp 127.0.0.1 -ServerPort $listener.LocalEndpoint.Port -CliPath "$bin/multilan.cmd" `
            -SkipBuild -ConnectionsPerNic 1 -Runs 1 -OutputDir $parent -CheckTailscale
    } finally { $listener.Stop() }
}

function Invoke-TestBatch([int[]]$Ids) {
    $jobs = @(foreach ($id in $Ids) {
        Start-Job -ScriptBlock $worker -ArgumentList $id, $root, $parent, $accept
    })
    try { $jobs | Receive-Job -Wait | Out-Null }
    finally { $jobs | Remove-Job -Force }
}

Invoke-TestBatch 1
$hashes = @(Get-ChildItem $parent -File -Recurse | Get-FileHash)
Invoke-TestBatch 2
if ($hashes.Count -ne 19) { throw "Incomplete first run: $($hashes.Count) files" }
foreach ($file in $hashes) {
    if ((Get-FileHash $file.Path).Hash -ne $file.Hash) { throw "Overwritten by second run: $($file.Path)" }
}
$hashes = @(Get-ChildItem $parent -File -Recurse | Get-FileHash)
Invoke-TestBatch @(3, 4)
foreach ($file in $hashes) {
    if ((Get-FileHash $file.Path).Hash -ne $file.Hash) { throw "Overwritten: $($file.Path)" }
}
$seen = @(foreach ($dir in Get-ChildItem $parent -Directory) {
    $report = Get-Content "$dir/acceptance_*.json" -Raw | ConvertFrom-Json
    $id = [int]($report.Candidates[0].Name.Split('-')[1])
    if ((Split-Path $report.Cli.ListJson) -ne $dir.FullName) { throw "Wrong list reference: $dir" }
    foreach ($status in $report.Tailscale.StatusBefore, $report.Tailscale.StatusAfter) {
        if ($status.Output -ne "test-$id") { throw "Wrong Tailscale status: $dir" }
    }
    $raw = @(Get-ChildItem $dir -File | Where-Object { $_.Name -match '^(cli_help|list|transfer|tailscale)' -and $_.Extension -ne '.err' })
    if ($raw.Count -ne 8) { throw "Missing raw logs: $dir" }
    foreach ($file in $raw) {
        $marker = if ($file.Extension -eq '.json') { "NIC-$id-" } else { "test-$id" }
        if ((Get-Content $file.FullName -Raw) -notmatch $marker -or
            (Get-Content "$($file.FullName).err" -Raw).Trim() -ne "test-$id") { throw "Mixed logs: $file" }
    }
    $runs = @(Import-Csv "$dir/acceptance_runs_*.csv")
    $perNic = @(Import-Csv "$dir/acceptance_pernic_*.csv")
    if ($report.Runs.Count -ne 3 -or $runs.Count -ne 3 -or $perNic.Count -ne 4) { throw "Missing rows: $dir" }
    foreach ($row in @($report.Runs) + $runs) {
        $expected = if ($row.Mode -eq 'Aggregate') { 2 * $id } else { $id }
        if ([double]$row.AppMB -ne $expected) { throw "Wrong run bytes: $dir" }
    }
    foreach ($row in $perNic) {
        if ($row.Nic -ne "NIC-$id-$($row.IfIndex)" -or [double]$row.AppMB -ne $id) { throw "Wrong NIC: $dir" }
    }
    $id
})
if (($seen | Sort-Object) -join ',' -ne '1,2,3,4') { throw "Missing or duplicated run: $seen" }
Write-Host "PASS: four distinct runs; $($hashes.Count) original SHA-256 hashes preserved. Evidence: $parent"
