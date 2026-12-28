<#
.SYNOPSIS
  VELO-29 real-machine check for the local proxy (multilan proxy): compares N parallel
  HTTPS downloads made direct (normal Windows routing) vs through the VELOCIX local proxy,
  and records per-NIC receive counters (Get-NetAdapterStatistics) for each run.

.DESCRIPTION
  Read-only with respect to Windows: no proxy setting, route, DNS or adapter is changed.
  The proxy must already be running (multilan proxy --port <ProxyPort> --log <file>).
  curl.exe is configured explicitly with -x for the proxied runs only.

  Results are application-level wall-clock aggregates for MULTIPLE connections. They are
  bounded by the Internet uplink, the router and the remote server; a result here is not a
  guarantee of browser acceleration. Use a server you are allowed to download from and keep
  volumes modest.

  Every connection must end with curl exit code 0, an HTTP 2xx status and a non-zero size.
  Otherwise the whole repeat is kept with Valid=false, Mbps=null and the reasons in Failures,
  and is left out of the speed statistics. Summary.Runs counts valid repeats only; when there
  are none, the averages are null (not 0).

.EXAMPLE
  .\scripts\verify-browser-proxy.ps1 -Url "https://speed.cloudflare.com/__down?bytes=50000000" -Connections 8 -Repeat 3
#>
param(
    [Parameter(Mandatory)] [string] $Url,
    [int] $ProxyPort = 18080,
    # Optional second proxy pinned to ONE NIC (multilan proxy --nic-exact <ifIndex> --port N) for a same-path single-NIC baseline.
    [int] $SingleNicProxyPort = 0,
    [int] $Connections = 8,
    [int] $Repeat = 3,
    [string] $OutDir = "artifacts/velo29"
)

$ErrorActionPreference = "Stop"
New-Item -ItemType Directory -Force $OutDir | Out-Null

# Per-NIC byte counters from the TCP/IP performance counters. Get-NetAdapterStatistics is not
# used: on the target machine it returns no data for the USB 2.5GbE adapter and lags on others.
function Get-PhysicalRx {
    $names = @{}
    Get-NetAdapter -Physical | Where-Object Status -eq 'Up' | ForEach-Object {
        $perfName = $_.InterfaceDescription -replace '\(', '[' -replace '\)', ']' -replace '#', '_' -replace '/', '_'
        $names[$perfName] = $_.Name
    }
    $stats = @{}
    Get-CimInstance -ClassName Win32_PerfRawData_Tcpip_NetworkInterface | Where-Object { $names.ContainsKey($_.Name) } | ForEach-Object {
        $stats[$names[$_.Name]] = [pscustomobject]@{ Rx = [int64]$_.BytesReceivedPersec; Tx = [int64]$_.BytesSentPersec }
    }
    return $stats
}

function Get-SettingsSnapshot {
    [pscustomobject]@{
        Proxy  = Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings' |
                 Select-Object ProxyEnable, ProxyServer, AutoConfigURL
        Routes = Get-NetRoute -DestinationPrefix '0.0.0.0/0', '::/0' -ErrorAction SilentlyContinue |
                 Sort-Object InterfaceAlias, DestinationPrefix |
                 Select-Object DestinationPrefix, InterfaceAlias, NextHop, RouteMetric
        Dns    = Get-DnsClientServerAddress | Where-Object ServerAddresses |
                 Sort-Object InterfaceAlias, AddressFamily |
                 Select-Object InterfaceAlias, AddressFamily, ServerAddresses
    } | ConvertTo-Json -Depth 5
}

# Checks one finished curl. Reason is $null only for a complete, successful download.
function Get-CurlResult([int] $Connection, $ExitCode, [string] $Output) {
    $reasons = @()
    $status = $null
    $size = $null
    if ($null -eq $ExitCode) { $reasons += 'curl exit code unavailable' }
    elseif ($ExitCode -ne 0) { $reasons += "curl exit code $ExitCode" }

    if ($Output -match '^\s*([0-9]{3}),([0-9]{1,18})\s*$') {
        $status = $Matches[1]
        $size = [int64]$Matches[2]
        if ($status -notlike '2*') { $reasons += "HTTP status $status" }
        if ($size -eq 0) { $reasons += 'no bytes downloaded' }
    }
    else { $reasons += "unreadable curl output '$Output'" }

    [pscustomobject]@{
        Connection = $Connection
        ExitCode   = $ExitCode
        HttpStatus = $status
        Bytes      = $size
        Reason     = $(if ($reasons) { $reasons -join '; ' })
    }
}

function Invoke-Run([string] $Mode) {
    $before = Get-PhysicalRx
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $procs = @(1..$Connections | ForEach-Object {
        $curlArgs = @('-s', '-o', 'NUL', '-w', '%{http_code},%{size_download}', $Url)
        if ($Mode -eq 'proxy') { $curlArgs = @('-x', "socks5h://127.0.0.1:$ProxyPort") + $curlArgs }
        if ($Mode -eq 'proxy-1nic') { $curlArgs = @('-x', "socks5h://127.0.0.1:$SingleNicProxyPort") + $curlArgs }
        $out = Join-Path $OutDir "curl-$Mode-$_.txt"
        $proc = Start-Process -FilePath curl.exe -ArgumentList $curlArgs -RedirectStandardOutput $out -PassThru -WindowStyle Hidden
        # Windows PowerShell 5.1 loses ExitCode unless the handle is opened while curl runs.
        # If that fails, the missing exit code is reported as a failure below.
        try { $null = $proc.Handle } catch { }
        $proc
    })
    # Join each already-running transfer before sampling counters or reading output.
    foreach ($proc in $procs) { $proc.WaitForExit() }
    $sw.Stop()
    $after = Get-PhysicalRx

    $downloads = @(foreach ($i in 1..$Connections) {
        Get-CurlResult $i $procs[$i - 1].ExitCode (Get-Content (Join-Path $OutDir "curl-$Mode-$i.txt") -Raw)
    })
    $bytes = 0L
    foreach ($d in $downloads) { $bytes += [int64]$d.Bytes }
    $failures = @($downloads | Where-Object Reason)
    $valid = $failures.Count -eq 0
    # Assign $null explicitly: Windows PowerShell 5.1 writes an empty $(if ...) to JSON as {}.
    $mbps = $null
    if ($valid) { $mbps = [math]::Round($bytes * 8 / $sw.Elapsed.TotalSeconds / 1e6, 1) }
    $perNic = foreach ($k in $after.Keys) {
        [pscustomobject]@{ Nic = $k; RxBytes = $after[$k].Rx - $before[$k].Rx; TxBytes = $after[$k].Tx - $before[$k].Tx }
    }
    [pscustomobject]@{
        Mode        = $Mode
        Connections = $Connections
        Seconds     = [math]::Round($sw.Elapsed.TotalSeconds, 2)
        AppBytes    = $bytes
        Mbps        = $mbps
        PerNic      = $perNic
        Valid       = $valid
        Failures    = $failures
    }
}

$modes = @('direct') + $(if ($SingleNicProxyPort -gt 0) { 'proxy-1nic' }) + @('proxy')
$settingsBefore = Get-SettingsSnapshot
$results = @()
for ($r = 1; $r -le $Repeat; $r++) {
    foreach ($mode in $modes) {
        $res = Invoke-Run $mode
        $res | Add-Member Repeat $r
        $results += $res
        $nics = ($res.PerNic | ForEach-Object { "{0}: rx={1:N0}" -f $_.Nic, $_.RxBytes }) -join '  '
        Write-Host ("[{0}] {1,-6} {2,7} Mbps  {3,6}s  app={4:N0} B  {5}" -f $r, $mode, $(if ($res.Valid) { $res.Mbps } else { 'INVALID' }), $res.Seconds, $res.AppBytes, $nics)
        foreach ($f in $res.Failures) { Write-Warning "[$r] $mode connection $($f.Connection): $($f.Reason)" }
    }
}
$settingsAfter = Get-SettingsSnapshot

$summary = $modes | ForEach-Object {
    $m = $_
    $runs = @($results | Where-Object Mode -eq $m)
    $v = @($runs | Where-Object Valid | ForEach-Object Mbps | Sort-Object)
    $failed = $runs.Count - $v.Count
    if ($v.Count -eq 0) {
        Write-Warning "${m}: all $failed repeats failed; there is no speed result."
        return [pscustomobject]@{ Mode = $m; Runs = 0; AvgMbps = $null; MedianMbps = $null; StdDevMbps = $null; FailedRuns = $failed }
    }
    $avg = ($v | Measure-Object -Average).Average
    $median = if ($v.Count % 2) { $v[[int][math]::Floor($v.Count / 2)] } else { ($v[$v.Count / 2 - 1] + $v[$v.Count / 2]) / 2 }
    $sd = [math]::Sqrt((($v | ForEach-Object { ($_ - $avg) * ($_ - $avg) }) | Measure-Object -Sum).Sum / [math]::Max(1, $v.Count))
    [pscustomobject]@{ Mode = $m; Runs = $v.Count; AvgMbps = [math]::Round($avg, 1); MedianMbps = $median; StdDevMbps = [math]::Round($sd, 1); FailedRuns = $failed }
}
$summary | Format-Table -AutoSize

$unchanged = $settingsBefore -eq $settingsAfter
Write-Host "Windows proxy/route/DNS settings unchanged: $unchanged"

[pscustomobject]@{
    Url = $Url; Connections = $Connections; Repeat = $Repeat
    Results = $results; Summary = $summary; SettingsUnchanged = $unchanged
    SettingsBefore = $settingsBefore; SettingsAfter = $settingsAfter
} | ConvertTo-Json -Depth 6 | Out-File (Join-Path $OutDir "verify-browser-proxy.json") -Encoding utf8

Remove-Item (Join-Path $OutDir "curl-*.txt") -ErrorAction SilentlyContinue


