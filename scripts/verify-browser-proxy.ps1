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

function Invoke-Run([string] $Mode) {
    $before = Get-PhysicalRx
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $procs = 1..$Connections | ForEach-Object {
        $curlArgs = @('-s', '-o', 'NUL', '-w', '%{size_download}', $Url)
        if ($Mode -eq 'proxy') { $curlArgs = @('-x', "socks5h://127.0.0.1:$ProxyPort") + $curlArgs }
        if ($Mode -eq 'proxy-1nic') { $curlArgs = @('-x', "socks5h://127.0.0.1:$SingleNicProxyPort") + $curlArgs }
        $out = Join-Path $OutDir "curl-$Mode-$_.txt"
        Start-Process -FilePath curl.exe -ArgumentList $curlArgs -RedirectStandardOutput $out -PassThru -WindowStyle Hidden
    }
    $procs | Wait-Process
    $sw.Stop()
    $after = Get-PhysicalRx

    $bytes = 0L
    foreach ($i in 1..$Connections) {
        $t = Get-Content (Join-Path $OutDir "curl-$Mode-$i.txt") -Raw
        if ($t) { $bytes += [int64][double]$t }
    }
    $perNic = foreach ($k in $after.Keys) {
        [pscustomobject]@{ Nic = $k; RxBytes = $after[$k].Rx - $before[$k].Rx; TxBytes = $after[$k].Tx - $before[$k].Tx }
    }
    [pscustomobject]@{
        Mode        = $Mode
        Connections = $Connections
        Seconds     = [math]::Round($sw.Elapsed.TotalSeconds, 2)
        AppBytes    = $bytes
        Mbps        = [math]::Round($bytes * 8 / $sw.Elapsed.TotalSeconds / 1e6, 1)
        PerNic      = $perNic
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
        Write-Host ("[{0}] {1,-6} {2,7} Mbps  {3,6}s  app={4:N0} B  {5}" -f $r, $mode, $res.Mbps, $res.Seconds, $res.AppBytes, $nics)
    }
}
$settingsAfter = Get-SettingsSnapshot

$summary = $modes | ForEach-Object {
    $m = $_
    $v = @($results | Where-Object Mode -eq $m | ForEach-Object Mbps | Sort-Object)
    $avg = ($v | Measure-Object -Average).Average
    $median = if ($v.Count % 2) { $v[[int][math]::Floor($v.Count / 2)] } else { ($v[$v.Count / 2 - 1] + $v[$v.Count / 2]) / 2 }
    $sd = [math]::Sqrt((($v | ForEach-Object { ($_ - $avg) * ($_ - $avg) }) | Measure-Object -Sum).Sum / [math]::Max(1, $v.Count))
    [pscustomobject]@{ Mode = $m; Runs = $v.Count; AvgMbps = [math]::Round($avg, 1); MedianMbps = $median; StdDevMbps = [math]::Round($sd, 1) }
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


