<#
.SYNOPSIS
  VELO-29 real-machine check for the local proxy (multilan proxy): compares N parallel
  HTTPS downloads made direct (normal Windows routing) vs through the VELOCIX local proxy,
  and records per-NIC receive counters (Get-NetAdapterStatistics) for each run.

.DESCRIPTION
  Read-only with respect to Windows: no proxy setting, route, DNS or adapter is changed.
  The proxy must already be running (multilan proxy --port <ProxyPort> --log <file>).
  The path of every curl.exe is set on its command line only: direct never uses a proxy, and
  proxy / proxy-1nic always use their own SOCKS endpoint. curl config files (.curlrc) and the
  proxy variables (HTTP_PROXY, HTTPS_PROXY, ALL_PROXY, NO_PROXY) are ignored, not changed.

  Results are application-level wall-clock aggregates for MULTIPLE connections. They are
  bounded by the Internet uplink, the router and the remote server; a result here is not a
  guarantee of browser acceleration. Use a server you are allowed to download from and keep
  volumes modest.

  Every connection must end with curl exit code 0, an HTTP 2xx status and a non-zero size.
  Otherwise the whole repeat is kept with Valid=false, Mbps=null and the reasons in Failures,
  and is left out of the speed statistics. Summary.Runs counts valid repeats only; when there
  are none, the averages are null (not 0).

  Every connection has a transfer limit (-TransferTimeoutSec, default 600 seconds, covering
  connect to last byte). A server that stops responding ends as curl exit code 28 in Failures,
  that repeat is invalid, and the remaining modes and repeats still run. Raise the limit when a
  healthy download of the chosen file can take longer.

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
    [string] $OutDir = "artifacts/velo29",
    # Whole-transfer limit per connection (curl --max-time), in whole seconds. It is a string because
    # [int] would round 1.5 to 2 before any validation could reject it. The upper bound is the largest number of
    # seconds curl accepts on Windows (its milliseconds must fit in 32 bits). Keep this parameter last:
    # the ones above are also used by position.
    [ValidateScript({
        if ($_ -match '^[0-9]{1,7}\z' -and [int]$_ -ge 1 -and [int]$_ -le 2147483) { return $true }
        throw "'$_' is not a whole number of seconds from 1 to 2147483."
    })]
    [string] $TransferTimeoutSec = '600'
)

$ErrorActionPreference = "Stop"
New-Item -ItemType Directory -Force $OutDir | Out-Null

# Scratch for curl's stdout: a directory unique to this run, outside OutDir. File names inside
# OutDir belong to the user's artifacts: a predictable name there can overwrite an existing
# file, and a bulk delete of curl-*.txt removes files this run did not create. This run writes
# only inside its own directory and removes exactly that directory again - after the last
# repeat and also when the run fails partway (the try/finally around the measurement loop).
# No -Force on create: fail loudly instead of reusing a path this run did not create.
$scratchDir = Join-Path ([System.IO.Path]::GetTempPath()) ("velocix-browser-proxy-scratch-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $scratchDir | Out-Null

# Curl children this run starts, recorded immediately after each start (see Invoke-Run). A start
# later in the loop can throw before the transfer array is assigned; this list is what the finally
# block reaps, so no child keeps transferring after the scratch directory is removed.
$script:RunChildren = New-Object System.Collections.Generic.List[object]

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
    elseif ($ExitCode -eq 28) { $reasons += "curl exit code 28 (timed out; transfer limit $TransferTimeoutSec s)" }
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

# Arguments that fix the path of one mode, whatever the caller's curl settings are.
# -q (skip .curlrc) only works as the first argument. --noproxy overrides NO_PROXY: "*" means
# no proxy for any host, "" means no exceptions. The launcher joins the arguments with spaces
# without quoting them, so the quotes are part of the values: they keep the empty value, and
# stop curl builds that expand wildcards from replacing * with file names.
function Get-CurlRouteArgs([string] $Mode) {
    switch ($Mode) {
        'direct'     { return @('-q', '--noproxy', '"*"') }
        'proxy'      { $port = $ProxyPort }
        'proxy-1nic' { $port = $SingleNicProxyPort }
        default      { throw "unknown mode '$Mode'" }
    }
    return @('-q', '-x', "socks5h://127.0.0.1:$port", '--noproxy', '""')
}

function Start-CurlProcess([string] $FilePath, [string[]] $ArgumentList, [string] $OutputPath) {
    # Keep the original process handle. Windows PowerShell 5.1 Start-Process can return
    # a process whose exit code is already lost when a short-lived child exits.
    $info = [Diagnostics.ProcessStartInfo]::new($FilePath, ($ArgumentList -join ' '))
    $info.WorkingDirectory = (Get-Location -PSProvider FileSystem).ProviderPath
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $proc = [Diagnostics.Process]::Start($info)
    [pscustomobject]@{ Process = $proc; Id = $proc.Id; OutputPath = $OutputPath; Output = $null; ExitCode = $null }
}

function Invoke-Run([string] $Mode) {
    $before = Get-PhysicalRx
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $transfers = @(1..$Connections | ForEach-Object {
        $curlArgs = @(Get-CurlRouteArgs $Mode) + @('--max-time', $TransferTimeoutSec, '-s', '-o', 'NUL', '-w', '%{http_code},%{size_download}', $Url)
        $out = Join-Path $scratchDir "curl-$Mode-$_.txt"
        $transfer = Start-CurlProcess -FilePath curl.exe -ArgumentList $curlArgs -OutputPath $out
        # Register the child before starting the asynchronous drain so cleanup also covers
        # a failure during pipe setup or during the launch of a later connection.
        $script:RunChildren.Add($transfer.Process)
        $transfer.Output = $transfer.Process.StandardOutput.ReadToEndAsync()
        $transfer
    })
    # Join each already-running transfer before sampling counters or reading output.
    # --max-time makes every curl exit by itself, so this wait is finite.
    foreach ($transfer in $transfers) { $transfer.Process.WaitForExit() }
    $sw.Stop()
    $after = Get-PhysicalRx

    $downloads = @(foreach ($i in 1..$Connections) {
        $transfer = $transfers[$i - 1]
        $transfer.ExitCode = $transfer.Process.ExitCode
        [IO.File]::WriteAllText($transfer.OutputPath, $transfer.Output.GetAwaiter().GetResult())
        Get-CurlResult $i $transfer.ExitCode (Get-Content $transfer.OutputPath -Raw)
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

try {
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
}
finally {
    # Reap the children this run started before removing the scratch directory. When a start
    # threw mid-loop, earlier curls may still be transferring with their stdout pipes open.
    # Stop only children that are still alive, then wait for every recorded child to exit.
    # Cleanup problems are warnings on purpose: they appear alongside the original failure, never replace it.
    # Every warning below passes -WarningAction Continue: with a caller's $WarningPreference =
    # 'Stop', a plain Write-Warning would escalate to a terminating error from the finally block
    # and replace the original failure (and skip the remaining cleanup steps).
    foreach ($proc in $script:RunChildren) {
        $alive = $false
        try { $alive = -not $proc.HasExited } catch { }
        if ($alive) {
            try { Stop-Process -Id $proc.Id -Force -ErrorAction Stop }
            catch { Write-Warning -WarningAction Continue "cleanup: could not stop curl process $($proc.Id): $($_.Exception.Message)" }
        }
    }
    foreach ($proc in $script:RunChildren) {
        try {
            if (-not $proc.WaitForExit(30000)) { Write-Warning -WarningAction Continue "cleanup: curl process $($proc.Id) is still alive after 30s" }
        }
        catch { Write-Warning -WarningAction Continue "cleanup: could not wait for curl process $($proc.Id): $($_.Exception.Message)" }
        finally { $proc.Dispose() }
    }
    # Remove only the scratch directory this run created. Nothing inside OutDir is touched here,
    # so existing user files (including any curl-*.txt) survive both success and failure.
    try { Remove-Item -LiteralPath $scratchDir -Recurse -Force -ErrorAction Stop }
    catch { Write-Warning -WarningAction Continue "cleanup: could not remove scratch directory '$scratchDir': $($_.Exception.Message)" }
}


