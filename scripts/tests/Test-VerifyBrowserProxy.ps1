<#
.SYNOPSIS
    VELOCIX — verify-browser-proxy.ps1 の失敗判定・速度統計・測定経路の回帰テスト（VELO-147 / VELO-149）

.DESCRIPTION
    verify-browser-proxy.ps1 本体を最後まで実行し、出力 JSON を検証する。失敗した接続を
    含む反復が理由付きで記録され、速度統計から除外されることを direct / proxy-1nic /
    proxy の全モードで確認する。

    curl.exe は、指定した出力と終了コードを返す子プロセス（cmd.exe または /bin/sh）に
    置き換える。終了コードの取得は実プロセスで確認するが、ネットワーク通信はしない。
    NIC と Windows 設定の取得も合成値に置き換えるため、実機の性能値の検証ではない。

    測定経路の試験だけは実際の curl を使い、ループバック上の観測用エンドポイントで各モードの
    接続先を確認する（外部通信なし）。プロキシ環境変数、NO_PROXY、curl の既定設定ファイルは
    このプロセスの環境変数で与え、終了時に元へ戻す。

    転送期限（VELO-273）は、模擬 curl で引数・不正値・集計を確認し、応答を止めるループバックの
    エンドポイントと実際の curl で、有限時間での終了と後続の反復を確認する。

.EXAMPLE
    pwsh -File scripts/tests/Test-VerifyBrowserProxy.ps1

.NOTES
    終了コード: 0 = 全パス / 1 = 失敗あり。
    エンコーディング: UTF-8 (BOM 付き) / LF — Windows PowerShell 5.1 でも実行するため。
#>

[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$script:Pass = 0
$script:Fail = 0

function Assert-Equal {
    param($Expected, $Actual, [string]$Name)
    # $null は $null とだけ一致する（0 や '' と同一視しない）
    $eq = if ($null -eq $Expected -or $null -eq $Actual) { $null -eq $Expected -and $null -eq $Actual } else { $Expected -eq $Actual }
    if ($eq) {
        $script:Pass++
        Write-Verbose "PASS: $Name"
    }
    else {
        $script:Fail++
        Write-Host "FAIL: $Name (期待: '$Expected' / 実際: '$Actual')" -ForegroundColor Red
    }
}

# 成果物検査のライブラリは BOM なし UTF-8 で 5.1 では読み込めないため、その互換確認は pwsh だけで行う
$canCheckArtifact = $PSVersionTable.PSVersion.Major -ge 6
if ($canCheckArtifact) { . (Join-Path $PSScriptRoot '../lib/VelocixArtifactCheck.ps1') }

$fakeRoot = Join-Path ([System.IO.Path]::GetTempPath()) "velocix-browser-proxy-$([guid]::NewGuid().ToString('N'))"
$fakeOnWindows = $env:OS -eq 'Windows_NT'
$fakeChild = Join-Path $fakeRoot $(if ($fakeOnWindows) { 'fake-curl.cmd' } else { 'fake-curl.sh' })
$fakeQueue = New-Object System.Collections.Queue
$fakeModes = New-Object System.Collections.ArrayList
$fakeTimeouts = New-Object System.Collections.ArrayList
$fakeUseRealCurl = $false
$realCurl = if ($fakeOnWindows) { 'curl.exe' } else { 'curl' }
$nullDevice = if ($fakeOnWindows) { 'NUL' } else { '/dev/null' }

# --- 実行環境の置き換え（関数はコマンドレットより優先される）---------------
function Get-NetAdapter {
    [CmdletBinding()] param([switch]$Physical)
    [PSCustomObject]@{ Name = 'nic-a'; InterfaceDescription = 'Synthetic A'; Status = 'Up' }
}
function Get-CimInstance {
    [CmdletBinding()] param($ClassName)
    [PSCustomObject]@{ Name = 'Synthetic A'; BytesReceivedPersec = 100; BytesSentPersec = 10 }
}
function Get-ItemProperty {
    [CmdletBinding()] param($Path)
    [PSCustomObject]@{ ProxyEnable = 0; ProxyServer = $null; AutoConfigURL = $null }
}
function Get-NetRoute { [CmdletBinding()] param($DestinationPrefix) }
function Get-DnsClientServerAddress { [CmdletBinding()] param() }
function Start-TestCurlProcess {
    param($FilePath, $ArgumentList, $OutputPath)
    if ($FilePath -ne 'curl.exe') { throw "unexpected curl executable $FilePath" }
    $launch = Get-Command Start-CurlProcess -CommandType Function
    $timeoutAt = [array]::IndexOf($ArgumentList, '--max-time')
    [void]$fakeTimeouts.Add($(if ($timeoutAt -lt 0) { 'none' } else { $ArgumentList[$timeoutAt + 1] }))
    if ($fakeUseRealCurl) {
        $realArgs = @($ArgumentList | ForEach-Object { if ($_ -eq 'NUL') { $nullDevice } else { $_ } })
        $transfer = & $launch -FilePath $realCurl -ArgumentList $realArgs -OutputPath $OutputPath
        [void]$fakeProcs.Add($transfer)
        return $transfer
    }
    $proxyAt = [array]::IndexOf($ArgumentList, '-x')
    [void]$fakeModes.Add($(if ($proxyAt -lt 0) { 'direct' } else { $ArgumentList[$proxyAt + 1] }))
    $fake = $fakeQueue.Dequeue()
    # -w の書式を実際に展開し、本体が要求した項目だけを返す
    $text = if ($fake.ContainsKey('Raw')) { $fake.Raw } else {
        $ArgumentList[[array]::IndexOf($ArgumentList, '-w') + 1].Replace('%{http_code}', $fake.Http).Replace('%{size_download}', [string]$fake.Size)
    }
    [void]$fakeRedirects.Add($OutputPath)
    # ThrowLaunch: 決定論的なメッセージでの起動失敗の模擬（VELO-151 の二重障害試験で使用）。
    if ($fake.ContainsKey('ThrowLaunch')) { throw $fake.ThrowLaunch }
    if ($fake.Deferred) {
        # The exit code and output become visible together when this child completes.
        $stdout = [pscustomobject]@{ Result = $null }
        $stdout | Add-Member ScriptMethod ReadToEndAsync { $this }
        $stdout | Add-Member ScriptMethod GetAwaiter { $this }
        $stdout | Add-Member ScriptMethod GetResult {
            if ($null -eq $this.Result) { throw 'synthetic curl output read before the child exited' }
            $this.Result
        }
        $child = [pscustomobject]@{ StandardOutput = $stdout; Text = $text; ExitCode = $null; HasExited = $false }
        $child | Add-Member ScriptMethod WaitForExit {
            if ($this.HasExited) { return $true }
            $this.StandardOutput.Result = $this.Text
            $this.ExitCode = 0
            $this.HasExited = $true
        }
        $child | Add-Member ScriptMethod Dispose {}
        return [pscustomobject]@{ Process = $child; OutputPath = $OutputPath; Output = $null; ExitCode = $null }
    }
    $textFile = Join-Path $fakeRoot "output-$($fakeModes.Count).txt"
    [System.IO.File]::WriteAllText($textFile, $text)
    # DelaySec（秒）を指定すると子プロセスが出力の前に待機する（VELO-151: 起動中に生存している
    # 子プロセスを再現するため）。
    $delaySec = if ($fake.ContainsKey('DelaySec')) { [int]$fake.DelaySec } else { 0 }
    # Windows で待機が必要なときは単一プロセスにする（cmd + ping では孫プロセスの ping が標準出力の
    # ハンドルを握り続け、親だけを停止してもスクラッチの削除がブロックされる）。
    if ($fakeOnWindows -and $delaySec -gt 0) {
        $childHost = 'powershell.exe'
        $childArgs = "-NoProfile -NonInteractive -Command `"Start-Sleep -Seconds $delaySec; [Console]::Out.Write([System.IO.File]::ReadAllText('$textFile')); exit $($fake.Exit)`""
    }
    elseif ($fakeOnWindows) { $childHost = 'cmd.exe'; $childArgs = "/d /s /c `"`"$fakeChild`" $($fake.Exit) `"$textFile`" $($delaySec + 1)`"" }
    else { $childHost = '/bin/sh'; $childArgs = "`"$fakeChild`" $($fake.Exit) `"$textFile`" $delaySec" }
    $transfer = & $launch -FilePath $childHost -ArgumentList $childArgs -OutputPath $OutputPath
    [void]$fakeProcs.Add($transfer)
    if ($fake.ExitBeforeCollection) {
        # Observe by PID without touching the process object returned to the measurement.
        Wait-Process -Id $transfer.Id -Timeout 10 -ErrorAction SilentlyContinue
        if (Get-Process -Id $transfer.Id -ErrorAction SilentlyContinue) {
            throw "synthetic curl process $($transfer.Id) did not exit before collection"
        }
    }
    $transfer
}
Set-Alias -Name Start-CurlProcess -Value Start-TestCurlProcess -Scope Script

# 模擬で実際に起動した子プロセスと、本体が指定したリダイレクト先。
# VELO-151 の試験が「起動中の子プロセスの回収」と「リダイレクト先の probe 内検査」に使う。
$fakeProcs = New-Object System.Collections.ArrayList
$fakeRedirects = New-Object System.Collections.ArrayList

# スクラッチ削除失敗の模擬（VELO-151 の二重障害試験）: $failScratchDelete が true のあいだ
# だけ本体のスクラッチディレクトリに対する Remove-Item を失敗させ、それ以外は本物の Remove-Item に
# 委ねる。モックは常に有効だが素の変数のトグルで制御するため、他の試験への影響はない。
# 変数は素名（他の模擬と同じスコープ辿り）でなければならない——本体実行中に $script: と書くと
# 本体スクリプトのスクリプトスコープに解決されてしまい、トグルが参照できないため。
$failScratchDelete = $false
function Remove-Item {
    param([string]$LiteralPath, [switch]$Recurse, [switch]$Force, $ErrorAction = 'Continue')
    if ($failScratchDelete -and $LiteralPath -like '*velocix-browser-proxy-scratch-*') {
        throw 'simulated scratch deletion failure (test)'
    }
    Microsoft.PowerShell.Management\Remove-Item -LiteralPath $LiteralPath -Recurse:$Recurse -Force:$Force -ErrorAction $ErrorAction
}

$ok = @{ Http = '200'; Size = 1000000; Exit = 0 }
$partial = @{ Http = '200'; Size = 400000; Exit = 18 }

function Invoke-Script {
    <# Runs: 反復ごとの接続結果（全モードに同じ結果を返す）。
       Finding: 成果物検査が全モードに 1 件ずつ出すべき診断（省略時は指摘なし — VELO-148）。 #>
    param(
        [string]$Name,
        [object[]]$Runs,
        [string]$Url = 'https://example.invalid/file',
        [int]$ProxyPort = 18080,
        [int]$SingleNicProxyPort = 18081,
        [string]$Finding,
        # 0 は指定なし（本体の既定値を使う）
        [int]$TransferTimeoutSec = 0,
        $CurlReads
    )
    if ($null -ne $CurlReads) {
        # Capture the exact output read by the calculation before it removes or reuses the files.
        function Get-Content {
            param([string]$Path, [string]$LiteralPath, [string]$Encoding, [switch]$Raw)

            $content = Microsoft.PowerShell.Management\Get-Content @PSBoundParameters
            if ($Raw -and $Path -and (Split-Path -Leaf $Path) -like 'curl-*.txt') {
                # An empty file returns null with -Raw. Keep it distinct from a read that never happened.
                $CurlReads.Add([pscustomobject]@{ Path = $Path; Output = "$content" })
            }
            $content
        }
    }
    $fakeQueue.Clear()
    $fakeModes.Clear()
    $fakeTimeouts.Clear()
    $limit = if ($TransferTimeoutSec) { @{ TransferTimeoutSec = $TransferTimeoutSec } } else { @{} }
    if (-not $fakeUseRealCurl) { foreach ($run in $Runs) { foreach ($mode in 1..3) { foreach ($c in $run.Connections) { $fakeQueue.Enqueue($c) } } } }
    $out = Join-Path $fakeRoot $Name
    & (Join-Path $PSScriptRoot '../verify-browser-proxy.ps1') -Url $Url -ProxyPort $ProxyPort -SingleNicProxyPort $SingleNicProxyPort `
        -Connections $Runs[0].Connections.Count -Repeat $Runs.Count -OutDir $out @limit 6>$null 3>$null | Out-Null
    $text = Get-Content -LiteralPath (Join-Path $out 'verify-browser-proxy.json') -Raw -Encoding UTF8
    if ($canCheckArtifact) {
        $check = Test-BrowserProxyArtifact -Text $text -FileName 'verify-browser-proxy.json'
        $expected = if ($Finding) { @($Finding) * 3 -join ',' } else { '' }
        Assert-Equal $expected (@($check.Findings | ForEach-Object { "$($_.Level) $($_.Code)" }) -join ',') "${Name}: 成果物検査の診断"
    }
    Assert-Equal 0 $fakeQueue.Count "${Name}: 全接続を起動した"
    $text | ConvertFrom-Json
}

function Write-SyntheticCurlDiagnostics {
    param([string]$Name, [int]$ConnectionCount, $CurlReads, $Report)

    Write-Host "Synthetic curl diagnostics for $Name (PowerShell $($PSVersionTable.PSVersion))"
    for ($i = 0; $i -lt $fakeRedirects.Count; $i++) {
        # Launch and collection order is repeat, mode, then connection.
        $runIndex = [int][math]::Floor($i / $ConnectionCount)
        $repeat = 1 + [int][math]::Floor($runIndex / $modeNames.Count)
        $mode = $modeNames[$runIndex % $modeNames.Count]
        $connection = 1 + ($i % $ConnectionCount)
        $row = @($Report.Results | Where-Object { $_.Mode -eq $mode -and $_.Repeat -eq $repeat })[0]
        $failure = @($row.Failures | Where-Object Connection -eq $connection)[0]

        $entry = [ordered]@{
            Repeat = $repeat; Mode = $mode; Connection = $connection
            ExitCode = $null; HttpStatus = $null; Bytes = $null; Reason = $null; Output = $null
        }
        if ($i -lt $CurlReads.Count -and $CurlReads[$i].Path -eq $fakeRedirects[$i]) {
            $entry.Output = $CurlReads[$i].Output
            if ($entry.Output -match '^\s*([0-9]{3}),([0-9]{1,18})\s*$') {
                $entry.HttpStatus = $Matches[1]
                $entry.Bytes = [int64]$Matches[2]
            }
        }
        if ($null -ne $failure) {
            $entry.ExitCode = $failure.ExitCode
            $entry.HttpStatus = $failure.HttpStatus
            $entry.Bytes = $failure.Bytes
            $entry.Reason = $failure.Reason
        }
        elseif ($null -ne $row) {
            # The report includes only failed connections. Successful ones have exit code zero.
            $entry.ExitCode = 0
        }
        elseif ($i -lt $fakeProcs.Count) {
            # If the script threw before writing a report, the child may still have an exit code.
            try { $entry.ExitCode = $fakeProcs[$i].ExitCode } catch { }
        }
        Write-Host "  connection $($entry | ConvertTo-Json -Compress)"
    }
    if ($null -eq $Report) {
        Write-Host '  results null'
        Write-Host '  summary null'
    }
    else {
        Write-Host "  results $(ConvertTo-Json -InputObject $Report.Results -Depth 6 -Compress)"
        Write-Host "  summary $(ConvertTo-Json -InputObject $Report.Summary -Depth 6 -Compress)"
    }
}

# --- 観測用エンドポイント（ループバックのみ）--------------------------------
# 接続を受けた場所と要求の種類を Log に残し、中継せずその場で HTTP 200 を返す。
$observerCode = {
    param($Listener, $Name, $Log, $HoldSeconds)
    function Read-Bytes($Stream, [int]$Count) {
        $buffer = New-Object byte[] $Count
        $read = 0
        while ($read -lt $Count) {
            $n = $Stream.Read($buffer, $read, $Count - $read)
            if ($n -le 0) { throw 'connection closed' }
            $read += $n
        }
        , $buffer
    }
    $stalled = @{}
    $held = New-Object System.Collections.Queue
    while ($true) {
        # 止めた接続は HoldSeconds 秒後にこちらから閉じる。curl の期限が効かなくても試験は終了する。
        try {
            while ($held.Count -and -not $Listener.Pending()) {
                if ($held.Peek().Clock.Elapsed.TotalSeconds -ge $HoldSeconds) { $held.Dequeue().Client.Close() }
                else { Start-Sleep -Milliseconds 20 }
            }
        }
        catch { return }
        try { $client = $Listener.AcceptTcpClient() } catch { return }
        $hold = $false
        try {
            $client.ReceiveTimeout = 5000
            $stream = $client.GetStream()
            $first = (Read-Bytes $stream 1)[0]
            $via = 'http'
            if ($first -eq 5) {
                $methodCount = (Read-Bytes $stream 1)[0]
                $null = Read-Bytes $stream $methodCount
                $stream.Write([byte[]](5, 0), 0, 2)
                $head = Read-Bytes $stream 4
                $destination = switch ($head[3]) {
                    1 { (Read-Bytes $stream 4) -join '.' }
                    3 { $length = (Read-Bytes $stream 1)[0]; [Text.Encoding]::ASCII.GetString((Read-Bytes $stream $length)) }
                    default { throw 'unsupported address type' }
                }
                $port = Read-Bytes $stream 2
                $via = "socks5 ${destination}:$([int]$port[0] * 256 + $port[1])"
                $stream.Write([byte[]](5, 0, 0, 1, 0, 0, 0, 0, 0, 0), 0, 10)
                $first = (Read-Bytes $stream 1)[0]
            }
            $request = [string][char]$first
            while (-not $request.EndsWith("`r`n`r`n")) { $request += [char](Read-Bytes $stream 1)[0] }
            $Log.Enqueue("$Name $via $(($request -split "`r`n")[0])")
            $body = 'x' * 1000
            # /stall-*: このエンドポイントへの最初の要求だけ、接続を開いたまま送信を止める。
            if ($request -match '^GET \S*/stall-(headers|body) ' -and -not $stalled.ContainsKey($Matches[1])) {
                $stalled[$Matches[1]] = $true
                $held.Enqueue(@{ Client = $client; Clock = [Diagnostics.Stopwatch]::StartNew() })
                $hold = $true
                if ($Matches[1] -eq 'body') {
                    $part = [Text.Encoding]::ASCII.GetBytes("HTTP/1.1 200 OK`r`nContent-Length: 1000`r`n`r`n" + 'x' * 400)
                    $stream.Write($part, 0, $part.Length)
                }
                continue
            }
            $reply = [Text.Encoding]::ASCII.GetBytes("HTTP/1.1 200 OK`r`nContent-Length: $($body.Length)`r`nConnection: close`r`n`r`n$body")
            $stream.Write($reply, 0, $reply.Length)
        }
        catch { $Log.Enqueue("$Name error $($_.Exception.Message)") }
        finally { if (-not $hold) { $client.Close() } }
    }
}

function Start-Observer {
    param([string]$Name)
    $listener = New-Object System.Net.Sockets.TcpListener ([System.Net.IPAddress]::Loopback, 0)
    $listener.Start()
    $shell = [powershell]::Create()
    [void]$shell.AddScript($observerCode.ToString()).AddArgument($listener).AddArgument($Name).AddArgument($observed).AddArgument($stallGuard)
    [void]$shell.BeginInvoke()
    [PSCustomObject]@{ Name = $Name; Port = $listener.LocalEndpoint.Port; Listener = $listener; Shell = $shell }
}

function Read-Observed {
    $line = $null
    $lines = @(while ($observed.TryDequeue([ref]$line)) { $line })
    , $lines
}

$modeNames = @('direct', 'proxy-1nic', 'proxy')

# 応答停止の試験（秒）: 本体に渡す期限と、それとは独立に観測用エンドポイントが接続を閉じる時間
$stallLimit = 3
$stallGuard = 20

# curl が読むプロキシ関係の環境変数と、既定の設定ファイルの場所
$routeVariables = @('http_proxy', 'https_proxy', 'all_proxy', 'no_proxy', 'HTTP_PROXY', 'HTTPS_PROXY', 'ALL_PROXY', 'NO_PROXY', 'CURL_HOME')
# Unix では大文字・小文字の環境変数が共存するため、それぞれの元の値を保存する。
$savedEnv = [System.Collections.Hashtable]::new([StringComparer]::Ordinal)
$observers = @{}
$observed = New-Object 'System.Collections.Concurrent.ConcurrentQueue[string]'

Write-Host '=== verify-browser-proxy.ps1 失敗判定・速度統計（模擬 curl）と測定経路（実 curl・ループバック）===' -ForegroundColor Cyan

try {
    New-Item -ItemType Directory -Force $fakeRoot | Out-Null
    $childText = if ($fakeOnWindows) { "@ping -n %3 127.0.0.1 >nul`r`n@type %2`r`n@exit %1`r`n" } else { "sleep `"`${3:-0}`"`ncat `"`$2`"`nexit `"`$1`"`n" }
    [System.IO.File]::WriteAllText($fakeChild, $childText)

    # --- 正常な複数接続: 既存フィールドの名前・順序・値を維持 ---------------
    $report = Invoke-Script 'success' @(@{ Connections = @($ok, $ok) }, @{ Connections = @($ok, $ok) })
    Assert-Equal 'Url,Connections,Repeat,Results,Summary,SettingsUnchanged,SettingsBefore,SettingsAfter' (@($report.PSObject.Properties.Name) -join ',') '正常: 最上位フィールドは変更なし'
    Assert-Equal 'direct,direct,socks5h://127.0.0.1:18081,socks5h://127.0.0.1:18081,socks5h://127.0.0.1:18080,socks5h://127.0.0.1:18080' (@($fakeModes)[0..5] -join ',') '正常: モードごとの接続先'
    Assert-Equal 6 @($report.Results).Count '正常: 結果行数（3 モード x 2 反復）'
    foreach ($row in $report.Results) {
        $label = "正常 $($row.Mode)#$($row.Repeat)"
        foreach ($field in 'Mode', 'Connections', 'Seconds', 'AppBytes', 'Mbps', 'PerNic', 'Repeat') {
            Assert-Equal $true (@($row.PSObject.Properties.Name) -contains $field) "${label}: 既存フィールド $field"
        }
        Assert-Equal 2000000 $row.AppBytes "${label}: AppBytes は全接続の合計"
        Assert-Equal $true ($row.Mbps -gt 0) "${label}: Mbps を記録"
        Assert-Equal $true $row.Valid "${label}: Valid"
        Assert-Equal 0 @($row.Failures).Count "${label}: Failures は空"
    }
    foreach ($s in $report.Summary) {
        $speeds = @($report.Results | Where-Object { $_.Mode -eq $s.Mode } | ForEach-Object { $_.Mbps })
        Assert-Equal 'Mode,Runs,AvgMbps,MedianMbps,StdDevMbps' (@($s.PSObject.Properties.Name)[0..4] -join ',') "正常 $($s.Mode): 要約の既存フィールド"
        Assert-Equal 2 $s.Runs "正常 $($s.Mode): Runs"
        Assert-Equal 0 $s.FailedRuns "正常 $($s.Mode): FailedRuns"
        Assert-Equal $true ([math]::Abs($s.AvgMbps - ($speeds[0] + $speeds[1]) / 2) -le 0.1) "正常 $($s.Mode): 平均"
    }

    # --- 転送期限（VELO-273）: 全モードの全接続に渡し、不正値は起動前に拒否する ---
    Assert-Equal (@('600') * 12 -join ',') ($fakeTimeouts -join ',') '期限: 既定値を全接続に渡す'
    $null = Invoke-Script 'timeout-option' @(@{ Connections = @($ok, $ok) }) -TransferTimeoutSec 7
    Assert-Equal (@('7') * 6 -join ',') ($fakeTimeouts -join ',') '期限: 指定値を全接続に渡す'

    $script = Join-Path $PSScriptRoot '../verify-browser-proxy.ps1'
    $positionalOut = Join-Path $fakeRoot 'timeout-positional'
    $fakeModes.Clear()
    $fakeTimeouts.Clear()
    1..3 | ForEach-Object { $fakeQueue.Enqueue($ok) }
    & $script 'https://example.invalid/file' 18090 18091 1 1 $positionalOut 9 6>$null 3>$null | Out-Null
    Assert-Equal 'direct,socks5h://127.0.0.1:18091,socks5h://127.0.0.1:18090' ($fakeModes -join ',') '期限: 既存の位置引数の順序を維持'
    Assert-Equal '9,9,9' ($fakeTimeouts -join ',') '期限: 位置引数では OutDir の次'
    Assert-Equal $true (Test-Path -LiteralPath (Join-Path $positionalOut 'verify-browser-proxy.json')) '期限: 位置引数の OutDir に出力'

    foreach ($bad in 0, -1, 2147484, 0.6, 1.5, '1.5', '600.0', '99999999999', '', 'abc', 'NaN') {
        $badOut = Join-Path $fakeRoot 'timeout-invalid'
        $fakeModes.Clear()
        $fakeQueue.Clear()
        1..3 | ForEach-Object { $fakeQueue.Enqueue($ok) }
        $badError = $null
        try { & $script -Url 'https://example.invalid/file' -SingleNicProxyPort 18081 -Connections 1 -Repeat 1 -OutDir $badOut -TransferTimeoutSec $bad 6>$null 3>$null | Out-Null }
        catch { $badError = $_ }
        Assert-Equal $true ("$badError".Contains('TransferTimeoutSec')) "期限 '$bad': 引数エラーで拒否（実際: $badError）"
        Assert-Equal 0 $fakeModes.Count "期限 '$bad': 子プロセスを起動しない"
        Assert-Equal $false (Test-Path -LiteralPath $badOut) "期限 '$bad': OutDir を作らない"
    }
    $fakeQueue.Clear()

    # Model the early bulk-wait return observed on Windows, without relying on timing.
    $delayed = @{ Http = '200'; Size = 1000000; Exit = 0; Deferred = $true }
    $report = & {
        function Wait-Process { process { } }
        Invoke-Script 'deferred' @(@{ Connections = @($delayed, $delayed) })
    }
    foreach ($row in $report.Results) {
        Assert-Equal $true $row.Valid "deferred $($row.Mode): both children completed"
        Assert-Equal 2000000 $row.AppBytes "deferred $($row.Mode): both outputs collected"
    }

    # --- 1 接続だけ失敗しても、その反復は無効。有効な反復だけを集計する -----
    # Reason は失敗理由に含まれるべき文字列、Bytes は受信済みサイズ（読めなければ null）
    $failures = @(
        @{ Name = 'partial'; Curl = $partial; Reason = 'curl exit code 18'; ExitCode = 18; Http = '200'; Bytes = 400000 }
        @{ Name = 'timeout-body'; Curl = @{ Http = '200'; Size = 400000; Exit = 28 }; Reason = 'curl exit code 28 (timed out; transfer limit 600 s)'; ExitCode = 28; Http = '200'; Bytes = 400000 }
        @{ Name = 'timeout-headers'; Curl = @{ Http = '000'; Size = 0; Exit = 28 }; Reason = 'curl exit code 28 (timed out; transfer limit 600 s)'; ExitCode = 28; Http = '000'; Bytes = 0 }
        @{ Name = 'http-429'; Curl = @{ Http = '429'; Size = 512; Exit = 0 }; Reason = 'HTTP status 429'; ExitCode = 0; Http = '429'; Bytes = 512 }
        @{ Name = 'redirect'; Curl = @{ Http = '302'; Size = 154; Exit = 0 }; Reason = 'HTTP status 302'; ExitCode = 0; Http = '302'; Bytes = 154 }
        @{ Name = 'refused'; Curl = @{ Http = '000'; Size = 0; Exit = 7 }; Reason = 'curl exit code 7'; ExitCode = 7; Http = '000'; Bytes = 0 }
        @{ Name = 'empty'; Curl = @{ Raw = ''; Exit = 0 }; Reason = 'unreadable curl output'; ExitCode = 0; Http = $null; Bytes = $null }
        @{ Name = 'garbage'; Curl = @{ Raw = '200,abc'; Exit = 0 }; Reason = 'unreadable curl output'; ExitCode = 0; Http = $null; Bytes = $null }
        @{ Name = 'zero-bytes'; Curl = @{ Http = '200'; Size = 0; Exit = 0 }; Reason = 'no bytes downloaded'; ExitCode = 0; Http = '200'; Bytes = 0 }
    )
    foreach ($case in $failures) {
        $caseRuns = @(@{ Connections = @($ok, $case.Curl) }, @{ Connections = @($ok, $ok) })
        $curlReads = New-Object 'System.Collections.Generic.List[object]'
        $fakeRedirects.Clear()
        $fakeProcs.Clear()
        $report = $null
        $failuresBefore = $script:Fail
        $completed = $false
        try {
            $report = Invoke-Script $case.Name $caseRuns -Finding 'WARN FAILED_RUNS' -CurlReads $curlReads
            foreach ($mode in $modeNames) {
                $label = "$($case.Name) $mode"
                $rows = @($report.Results | Where-Object { $_.Mode -eq $mode })
                Assert-Equal $false $rows[0].Valid "${label}: 失敗反復は Valid=false"
                Assert-Equal $null $rows[0].Mbps "${label}: 失敗反復の Mbps は null"
                Assert-Equal (1000000 + [int64]$case.Bytes) $rows[0].AppBytes "${label}: 受信済みバイトは残す"
                Assert-Equal 1 @($rows[0].Failures).Count "${label}: 失敗は 1 接続"
                $f = @($rows[0].Failures)[0]
                Assert-Equal 2 $f.Connection "${label}: 失敗した接続の番号"
                Assert-Equal $case.ExitCode $f.ExitCode "${label}: 終了コード"
                Assert-Equal $case.Http $f.HttpStatus "${label}: HTTP ステータス"
                Assert-Equal $case.Bytes $f.Bytes "${label}: 接続の受信バイト"
                Assert-Equal $true ("$($f.Reason)".Contains($case.Reason)) "${label}: 理由に '$($case.Reason)' を含む（実際: $($f.Reason)）"
                Assert-Equal $true $rows[1].Valid "${label}: 次の反復は有効"

                $s = @($report.Summary | Where-Object { $_.Mode -eq $mode })[0]
                Assert-Equal 1 $s.Runs "${label}: Runs は有効反復だけ"
                Assert-Equal 1 $s.FailedRuns "${label}: FailedRuns"
                Assert-Equal $rows[1].Mbps $s.AvgMbps "${label}: 平均は有効反復の値"
                Assert-Equal $rows[1].Mbps $s.MedianMbps "${label}: 中央値は有効反復の値"
                Assert-Equal 0 $s.StdDevMbps "${label}: 標準偏差は有効反復の値"
            }
            $completed = $true
        }
        finally {
            if (-not $completed -or $script:Fail -gt $failuresBefore) {
                Write-SyntheticCurlDiagnostics $case.Name $caseRuns[0].Connections.Count $curlReads $report
            }
        }
    }

    # Force the child to exit before the measurement can inspect its process handle.
    $fastOk = @{ Http = '200'; Size = 1000000; Exit = 0; ExitBeforeCollection = $true }
    $fastRefused = @{ Http = '000'; Size = 0; Exit = 7; ExitBeforeCollection = $true }
    $fastReport = Invoke-Script 'already-exited' @(
        @{ Connections = @($fastOk, $fastRefused) }
        @{ Connections = @($fastOk, $fastOk) }
    ) -Finding 'WARN FAILED_RUNS'
    foreach ($mode in $modeNames) {
        $rows = @($fastReport.Results | Where-Object Mode -eq $mode)
        $summary = @($fastReport.Summary | Where-Object Mode -eq $mode)[0]
        Assert-Equal 1 @($rows[0].Failures).Count "$mode / 終了済みの正常接続は失敗に含めない"
        Assert-Equal 7 @($rows[0].Failures)[0].ExitCode "$mode / 終了済みの拒否接続は終了コード 7"
        Assert-Equal $true $rows[1].Valid "$mode / 終了済みの正常接続だけなら有効"
        Assert-Equal 2000000 $rows[1].AppBytes "$mode / 終了済みの2接続の標準出力を回収"
        Assert-Equal 1 $summary.Runs "$mode / 終了済みの接続の集計"
        Assert-Equal 1 $summary.FailedRuns "$mode / 拒否を含む反復だけが無効"
    }

    # --- 一時ファイルの安全（VELO-151）: 実行ごとの一時ディレクトリと後始末 -------
    # curl の出力先は OutDir の外の実行固有ディレクトリであること。OutDir に既存の
    # curl-*.txt（利用者のファイルとみなす）があってもバイト単位で保全され、この実行が
    # 作ったものだけが片付けられること——正常終了・起動途中失敗（生存中の子プロセスの
    # 回収）・反復境界失敗・二重障害（WarningPreference=Stop での起動失敗と削除失敗）の
    # 4 通りで確認する。
    # 後始末の走査は、この試験のあいだだけ TMPDIR/TMP/TEMP を実行ごとの専用の probe
    # ディレクトリへ向けて行う（.NET の GetTempPath は呼び出しごとに環境変数を読む）。
    # 同じマシンで他のテスト実行が併行しても、この試験が見る一時ディレクトリは
    # この実行専用になる。環境変数は finally で元へ戻す（未設定だったものは削除）。
    $scratchProbe = Join-Path $fakeRoot 'scratch-probe'
    New-Item -ItemType Directory -Force $scratchProbe | Out-Null
    $savedTempVars = @{}
    foreach ($v in 'TMPDIR', 'TMP', 'TEMP') { $savedTempVars[$v] = [Environment]::GetEnvironmentVariable($v) }
    foreach ($v in 'TMPDIR', 'TMP', 'TEMP') { [Environment]::SetEnvironmentVariable($v, $scratchProbe) }
    # 切り替えが実効があることをその場で確認する（無効なら後続の保全検査が空洞化する）
    Assert-Equal $true ([System.IO.Path]::GetTempPath().TrimEnd([System.IO.Path]::DirectorySeparatorChar) -eq $scratchProbe) `
        '一時ファイル: GetTempPath が probe を返す（環境変数切り替えの実効性）'
    try {
        $userFiles = [ordered]@{
            'curl-direct-1.txt' = "user data 1: the predictable name the old script wrote and deleted`n"
            'curl-direct-9.txt' = "user data 2: unrelated curl-*.txt`n"
            'curl-proxy-2.txt'  = "user data 3: unrelated curl-*.txt`n"
            'notes.txt'         = "user data 4: not a curl file`n"
        }

        function Get-RunScratchDirs {
            @(Get-ChildItem -LiteralPath $scratchProbe -Directory -Filter 'velocix-browser-proxy-scratch-*' -ErrorAction SilentlyContinue |
                ForEach-Object { $_.FullName } | Sort-Object)
        }
        function Set-UserFiles([string]$Dir) {
            New-Item -ItemType Directory -Force $Dir | Out-Null
            foreach ($name in $userFiles.Keys) { [System.IO.File]::WriteAllText((Join-Path $Dir $name), $userFiles[$name]) }
        }
        function Assert-UserFiles([string]$Dir, [string]$Name) {
            foreach ($name in $userFiles.Keys) {
                $path = Join-Path $Dir $name
                $actual = if (Test-Path -LiteralPath $path) { [System.IO.File]::ReadAllBytes($path) } else { @() }
                $expected = [System.Text.Encoding]::UTF8.GetBytes($userFiles[$name])
                $same = $actual.Count -eq $expected.Count
                for ($i = 0; $same -and $i -lt $actual.Count; $i++) { if ($actual[$i] -ne $expected[$i]) { $same = $false } }
                Assert-Equal $true $same "${Name}: $name はバイト単位で保全される"
            }
        }
        function Assert-OutDirListing([string]$Dir, [string[]]$Extra, [string]$Name) {
            $expected = ((@($userFiles.Keys) + $Extra) | Sort-Object) -join ','
            $actual = @(Get-ChildItem -LiteralPath $Dir -File | ForEach-Object { $_.Name } | Sort-Object) -join ','
            Assert-Equal $expected $actual "${Name}: OutDir の内容（この実行の追加: $($Extra -join ',')）"
        }
        function Assert-RedirectsUnderProbe([string]$Name) {
            # 本体が指定したリダイレクト先はすべて専用 probe の配下でなければならない。
            # この検査により、名前フィルターが何も拾わなくても（「削除済み」検査が空洞に
            # なっても）合格にならない。
            $prefix = $scratchProbe + [System.IO.Path]::DirectorySeparatorChar
            $outside = @(@($fakeRedirects) | Where-Object { -not $_.StartsWith($prefix) })
            Assert-Equal 0 $outside.Count "${Name}: リダイレクト先はすべて専用 probe 配下（外: $($outside -join ', ')）"
        }

        # 正常終了: 1 反復（3 モード x 2 接続）を完了し、JSON が書かれる。
        $safeOut = Join-Path $fakeRoot 'scratch-normal'
        Set-UserFiles $safeOut
        $fakeQueue.Clear()
        $fakeModes.Clear()
        $fakeProcs.Clear()
        $fakeRedirects.Clear()
        1..6 | ForEach-Object { $fakeQueue.Enqueue($ok) }
        $scratchBefore = Get-RunScratchDirs
        & (Join-Path $PSScriptRoot '../verify-browser-proxy.ps1') -Url 'https://example.invalid/file' -SingleNicProxyPort 18081 `
            -Connections 2 -Repeat 1 -OutDir $safeOut 6>$null 3>$null | Out-Null
        Assert-Equal 0 $fakeQueue.Count '一時ファイル 正常: 全接続を起動した'
        Assert-Equal 6 @($fakeProcs).Count '一時ファイル 正常: 子プロセスは 6 個起動した'
        $safeReport = Get-Content -LiteralPath (Join-Path $safeOut 'verify-browser-proxy.json') -Raw -Encoding UTF8 | ConvertFrom-Json
        Assert-Equal 3 @($safeReport.Results).Count '一時ファイル 正常: 結果は 3 行（模擬 curl の出力を読めた）'
        Assert-Equal 3 @(@($safeReport.Results) | Where-Object Valid).Count '一時ファイル 正常: 全行が有効'
        Assert-RedirectsUnderProbe '一時ファイル 正常'
        Assert-UserFiles $safeOut '一時ファイル 正常'
        Assert-OutDirListing $safeOut @('verify-browser-proxy.json') '一時ファイル 正常'
        Assert-Equal ($scratchBefore -join ',') ((Get-RunScratchDirs) -join ',') '一時ファイル 正常: 今回の一時ディレクトリは削除済み'

        # 反復境界での失敗: 1 反復目だけ成功し、2 反復目の起動で失敗する（キューを空にする）。
        # 1 反復目の子プロセスは終了待ち済みのため、後始末の検証が決定論的になる。
        $failOut = Join-Path $fakeRoot 'scratch-fail'
        Set-UserFiles $failOut
        $fakeQueue.Clear()
        $fakeModes.Clear()
        $fakeProcs.Clear()
        $fakeRedirects.Clear()
        1..6 | ForEach-Object { $fakeQueue.Enqueue($ok) }
        $scratchBefore = Get-RunScratchDirs
        $threw = $false
        try {
            & (Join-Path $PSScriptRoot '../verify-browser-proxy.ps1') -Url 'https://example.invalid/file' -SingleNicProxyPort 18081 `
                -Connections 2 -Repeat 2 -OutDir $failOut 6>$null 3>$null | Out-Null
        }
        catch { $threw = $true }
        Assert-Equal $true $threw '一時ファイル 反復境界失敗: スクリプトは例外で終了する'
        Assert-Equal 0 $fakeQueue.Count '一時ファイル 反復境界失敗: 1 反復目（6 接続）まで完了'
        Assert-RedirectsUnderProbe '一時ファイル 反復境界失敗'
        Assert-UserFiles $failOut '一時ファイル 反復境界失敗'
        Assert-OutDirListing $failOut @() '一時ファイル 反復境界失敗'
        Assert-Equal ($scratchBefore -join ',') ((Get-RunScratchDirs) -join ',') '一時ファイル 反復境界失敗: 今回の一時ディレクトリは削除済み'

        # 起動途中の失敗: 1 本目が生きている（模擬の遅い転送 DelaySec=8）うちに 2 本目の起動
        # が失敗する。例外が戻った時点で、生存中の子プロセスは停止・終了待ちされており、
        # 標準出力に使った実際のディレクトリは消えていて、既存ファイルはバイト単位で保全
        # されていること。1 本目の Start-Process が成功していること自体が、本体がスクラッチ
        # ディレクトリを作成済みであることの証明になる（存在しなければリダイレクト先の
        # 実 Start-Process が失敗する）。
        $midOut = Join-Path $fakeRoot 'scratch-midfail'
        Set-UserFiles $midOut
        $fakeQueue.Clear()
        $fakeModes.Clear()
        $fakeProcs.Clear()
        $fakeRedirects.Clear()
        $fakeQueue.Enqueue(@{ Http = '200'; Size = 1000000; Exit = 0; DelaySec = 8 })
        $scratchBefore = Get-RunScratchDirs
        $threw = $false
        try {
            & (Join-Path $PSScriptRoot '../verify-browser-proxy.ps1') -Url 'https://example.invalid/file' -SingleNicProxyPort 18081 `
                -Connections 2 -Repeat 1 -OutDir $midOut 6>$null 3>$null | Out-Null
        }
        catch { $threw = $true }
        Assert-Equal $true $threw '一時ファイル 起動途中失敗: スクリプトは例外で終了する'
        Assert-Equal 'direct,direct' (@($fakeModes) -join ',') '一時ファイル 起動途中失敗: 2 本目の起動が試行された'
        Assert-Equal 1 @($fakeProcs).Count '一時ファイル 起動途中失敗: 起動した子プロセスは 1 本目だけ'
        Assert-Equal 0 @(@($fakeProcs) | Where-Object { Get-Process -Id $_.Id -ErrorAction SilentlyContinue }).Count '一時ファイル 起動途中失敗: 生存中の子プロセスは停止・終了待ち済み'
        Assert-RedirectsUnderProbe '一時ファイル 起動途中失敗'
        Assert-Equal $false (Test-Path -LiteralPath (Split-Path -Parent $fakeRedirects[0])) '一時ファイル 起動途中失敗: 標準出力に使った実際のディレクトリは削除済み'
        Assert-UserFiles $midOut '一時ファイル 起動途中失敗'
        Assert-OutDirListing $midOut @() '一時ファイル 起動途中失敗'
        Assert-Equal ($scratchBefore -join ',') ((Get-RunScratchDirs) -join ',') '一時ファイル 起動途中失敗: 今回の一時ディレクトリは削除済み'

        # 二重障害: 呼び出し側の $WarningPreference = 'Stop' の下で、起動失敗とスクラッチ削除
        # 失敗が同時に起きる。後始末の警告は元の起動例外を置き換えてはならない——呼び出し元は
        # 起動例外を捕捉し、削除失敗は警告として記録され、子プロセスの回収と OutDir の保全は
        # 引き続き成立する（削除に失敗するためスクラッチディレクトリは probe に残留する）。
        $dblOut = Join-Path $fakeRoot 'scratch-doublefail'
        Set-UserFiles $dblOut
        $fakeQueue.Clear()
        $fakeModes.Clear()
        $fakeProcs.Clear()
        $fakeRedirects.Clear()
        $fakeQueue.Enqueue(@{ Http = '200'; Size = 1000000; Exit = 0; DelaySec = 8 })
        $fakeQueue.Enqueue(@{ Http = '200'; Size = 1000000; Exit = 0; ThrowLaunch = 'simulated launch failure (test)' })
        $dblWarn = Join-Path $fakeRoot 'scratch-doublefail-warnings.txt'
        $savedWarningPreference = $WarningPreference
        $WarningPreference = 'Stop'
        $failScratchDelete = $true
        $threw = $false
        $caught = $null
        try {
            & (Join-Path $PSScriptRoot '../verify-browser-proxy.ps1') -Url 'https://example.invalid/file' -SingleNicProxyPort 18081 `
                -Connections 2 -Repeat 1 -OutDir $dblOut 6>$null 3>$dblWarn | Out-Null
        }
        catch { $threw = $true; $caught = $_ }
        finally {
            $failScratchDelete = $false
            $WarningPreference = $savedWarningPreference
        }
        Assert-Equal $true $threw '一時ファイル 二重障害: スクリプトは例外で終了する'
        Assert-Equal 'direct,direct' (@($fakeModes) -join ',') '一時ファイル 二重障害: 2 本目の起動が試行された'
        Assert-Equal 1 @($fakeProcs).Count '一時ファイル 二重障害: 起動した子プロセスは 1 本目だけ'
        Assert-RedirectsUnderProbe '一時ファイル 二重障害'
        Assert-Equal 'simulated launch failure (test)' $caught.Exception.Message '一時ファイル 二重障害: 呼び出し元が捕捉するのは元の起動例外（削除警告の停止例外ではない）'
        $dblWarnText = if (Test-Path -LiteralPath $dblWarn) { Get-Content -LiteralPath $dblWarn -Raw } else { '' }
        # Windows PowerShell 5.1 は 3> のリダイレクト先で長い警告を端末幅で折り返すため、空白を除いて比較する。
        $dblWarnFlat = "$dblWarnText" -replace '\s', ''
        Assert-Equal $true ($dblWarnFlat.Contains('couldnotremovescratchdirectory')) '一時ファイル 二重障害: 削除失敗は警告として記録される'
        Assert-Equal $true ($dblWarnFlat.Contains('simulatedscratchdeletionfailure')) '一時ファイル 二重障害: 警告に削除失敗の理由を含む'
        Assert-Equal 0 @(@($fakeProcs) | Where-Object { Get-Process -Id $_.Id -ErrorAction SilentlyContinue }).Count '一時ファイル 二重障害: 削除前に生存中の子プロセスが停止・終了待ち済み'
        Assert-Equal $true (Test-Path -LiteralPath (Split-Path -Parent $fakeRedirects[0])) '一時ファイル 二重障害: 削除失敗のためスクラッチディレクトリは残留（模擬が有効）'
        Assert-UserFiles $dblOut '一時ファイル 二重障害'
        Assert-OutDirListing $dblOut @() '一時ファイル 二重障害'
    }
    finally {
        foreach ($v in 'TMPDIR', 'TMP', 'TEMP') { [Environment]::SetEnvironmentVariable($v, $savedTempVars[$v]) }
    }

    # --- 全反復失敗: JSON は出力され、速度は 0 ではなく null ----------------
    $report = Invoke-Script 'all-failed' @(@{ Connections = @($partial, $partial) }, @{ Connections = @($partial, $ok) }) -Finding 'ERROR NO_VALID_RUNS'
    Assert-Equal 6 @($report.Results).Count '全失敗: 全反復を記録'
    Assert-Equal 2 @(@($report.Results)[0].Failures).Count '全失敗: 接続ごとに理由を記録'
    foreach ($mode in $modeNames) {
        $s = @($report.Summary | Where-Object { $_.Mode -eq $mode })[0]
        Assert-Equal 0 $s.Runs "全失敗 ${mode}: Runs"
        Assert-Equal 2 $s.FailedRuns "全失敗 ${mode}: FailedRuns"
        foreach ($field in 'AvgMbps', 'MedianMbps', 'StdDevMbps') {
            Assert-Equal $true (@($s.PSObject.Properties.Name) -contains $field) "全失敗 ${mode}: $field を出力"
            Assert-Equal $null $s.$field "全失敗 ${mode}: $field は null"
        }
    }

    # --- 測定経路: 利用者の curl 設定があっても、各モードは表示どおりの接続先を使う ---
    foreach ($name in $routeVariables) { $savedEnv[$name] = [Environment]::GetEnvironmentVariable($name) }
    foreach ($name in 'target', 'nic1', 'multi', 'trap') { $observers[$name] = Start-Observer $name }
    $target = "127.0.0.1:$($observers.target.Port)"
    $trap = "http://127.0.0.1:$($observers.trap.Port)"
    $url = "http://$target/file"
    $viaTarget = 'target http GET /file HTTP/1.1'
    $viaTrap = "trap http GET $url HTTP/1.1"
    $viaSocks = "socks5 $target GET /file HTTP/1.1"
    $expected = @($viaTarget, $viaTarget, "nic1 $viaSocks", "nic1 $viaSocks", "multi $viaSocks", "multi $viaSocks") -join ' | '

    # Plain / PlainSocks: 経路を固定しない curl（引数なし / -x だけ）の接続先。その設定が実際に効くことの対照。
    $viaMulti = "multi $viaSocks"
    $routes = @(
        @{ Name = 'route-none'; Env = @{}; Plain = $viaTarget; PlainSocks = $viaMulti }
        @{ Name = 'route-http-proxy'; Env = @{ http_proxy = $trap }; Plain = $viaTrap; PlainSocks = $viaMulti }
        @{ Name = 'route-all-proxy'; Env = @{ all_proxy = $trap }; Plain = $viaTrap; PlainSocks = $viaMulti }
        @{ Name = 'route-no-proxy-all'; Env = @{ no_proxy = '*' }; Plain = $viaTarget; PlainSocks = $viaTarget }
        @{ Name = 'route-no-proxy-host'; Env = @{ http_proxy = $trap; no_proxy = '127.0.0.1' }; Plain = $viaTarget; PlainSocks = $viaTarget }
        @{ Name = 'route-curlrc-proxy'; Env = @{}; Config = "proxy = `"$trap`""; Plain = $viaTrap; PlainSocks = $viaMulti }
        @{ Name = 'route-curlrc-noproxy'; Env = @{}; Config = 'noproxy = "*"'; Plain = $viaTarget; PlainSocks = $viaTarget }
        @{ Name = 'route-curlrc-connect-to'; Env = @{}; Config = "connect-to = `"::127.0.0.1:$($observers.trap.Port)`""; Plain = 'trap http GET /file HTTP/1.1'; PlainSocks = $null }
        @{ Name = 'route-combined'; Env = @{ http_proxy = $trap; all_proxy = $trap; no_proxy = '*' }; Config = "proxy = `"$trap`"`nnoproxy = `"`""; Plain = $viaTrap; PlainSocks = $viaMulti }
    )
    $fakeUseRealCurl = $true
    foreach ($route in $routes) {
        # 実行者自身の設定が混ざらないよう、毎回すべて消してから与える
        foreach ($name in $routeVariables) { [Environment]::SetEnvironmentVariable($name, [NullString]::Value) }
        $curlHome = Join-Path $fakeRoot "$($route.Name)-home"
        New-Item -ItemType Directory -Force $curlHome | Out-Null
        [System.IO.File]::WriteAllText((Join-Path $curlHome '.curlrc'), "$($route.Config)`n")
        $env:CURL_HOME = $curlHome
        foreach ($name in $route.Env.Keys) { [Environment]::SetEnvironmentVariable($name, $route.Env[$name]) }

        $null = Read-Observed
        $null = & $realCurl -s -o $nullDevice --max-time 20 $url
        Assert-Equal $route.Plain ((Read-Observed) -join ' | ') "$($route.Name): 対照（引数なしの curl）"
        if ($route.PlainSocks) {
            $null = & $realCurl -x "socks5h://127.0.0.1:$($observers.multi.Port)" -s -o $nullDevice --max-time 20 $url
            Assert-Equal $route.PlainSocks ((Read-Observed) -join ' | ') "$($route.Name): 対照（-x だけの curl）"
        }

        $report = Invoke-Script $route.Name @(@{ Connections = @($ok, $ok) }) -Url $url -ProxyPort $observers.multi.Port -SingleNicProxyPort $observers.nic1.Port -TransferTimeoutSec 20
        Assert-Equal $expected ((Read-Observed) -join ' | ') "$($route.Name): direct / proxy-1nic / proxy の接続先"
        foreach ($row in $report.Results) {
            Assert-Equal $true $row.Valid "$($route.Name) $($row.Mode): Valid（$(@($row.Failures | ForEach-Object { $_.Reason }) -join '; ')）"
            Assert-Equal 2000 $row.AppBytes "$($route.Name) $($row.Mode): AppBytes"
        }
        foreach ($name in $route.Env.Keys) {
            Assert-Equal $route.Env[$name] ([Environment]::GetEnvironmentVariable($name)) "$($route.Name): 本体は環境変数 $name を変更しない"
        }
    }

    # --- 応答停止（VELO-273）: 実際の curl が期限で終了し、後続のモードと反復を測定する ---
    # 各モードの最初の接続だけが止まる。body は 1000 バイト中 400 バイトを送った後に止まる。
    # 期限が効かなければ、$stallGuard 秒後に接続が閉じて終了コード 28 以外になり、下の検査が失敗する。
    foreach ($case in @(
            @{ Name = 'stall-headers'; Http = '000'; Bytes = 0 }
            @{ Name = 'stall-body'; Http = '200'; Bytes = 400 }
        )) {
        $fakeProcs.Clear()
        $report = Invoke-Script $case.Name @(@{ Connections = @($ok, $ok) }, @{ Connections = @($ok, $ok) }) -Url "http://$target/$($case.Name)" `
            -ProxyPort $observers.multi.Port -SingleNicProxyPort $observers.nic1.Port -TransferTimeoutSec $stallLimit -Finding 'WARN FAILED_RUNS'
        Assert-Equal 12 $fakeProcs.Count "$($case.Name): 全モード・全反復の curl を起動"
        Assert-Equal 0 @($fakeProcs | Where-Object { Get-Process -Id $_.Id -ErrorAction SilentlyContinue }).Count "$($case.Name): 子プロセスが残らない"
        foreach ($mode in $modeNames) {
            $label = "$($case.Name) $mode"
            $rows = @($report.Results | Where-Object { $_.Mode -eq $mode })
            Assert-Equal $false $rows[0].Valid "${label}: 停止した反復は無効"
            Assert-Equal $null $rows[0].Mbps "${label}: 停止した反復の Mbps は null"
            Assert-Equal $true ($rows[0].Seconds -ge ($stallLimit - 0.5) -and $rows[0].Seconds -lt $stallGuard) "${label}: 期限で終了（実際: $($rows[0].Seconds) 秒）"
            Assert-Equal 1 @($rows[0].Failures).Count "${label}: 失敗は停止した接続だけ"
            $f = @($rows[0].Failures)[0]
            Assert-Equal 28 $f.ExitCode "${label}: 終了コード"
            Assert-Equal $case.Http $f.HttpStatus "${label}: HTTP ステータス"
            Assert-Equal $case.Bytes $f.Bytes "${label}: 受信済みバイト"
            Assert-Equal $true ("$($f.Reason)".Contains("curl exit code 28 (timed out; transfer limit $stallLimit s)")) "${label}: 理由（実際: $($f.Reason)）"
            Assert-Equal $true $rows[1].Valid "${label}: 次の反復は有効"
            $s = @($report.Summary | Where-Object { $_.Mode -eq $mode })[0]
            Assert-Equal '1,1' "$($s.Runs),$($s.FailedRuns)" "${label}: 有効・除外の反復数"
            Assert-Equal $rows[1].Mbps $s.AvgMbps "${label}: 平均は有効反復の値"
        }
    }
}
finally {
    foreach ($name in @($savedEnv.Keys)) {
        # 未設定だった変数は空文字にせず削除する
        $value = if ($null -eq $savedEnv[$name]) { [NullString]::Value } else { $savedEnv[$name] }
        [Environment]::SetEnvironmentVariable($name, $value)
    }
    foreach ($o in $observers.Values) { $o.Listener.Stop(); $o.Shell.Dispose() }
    if (Test-Path -LiteralPath $fakeRoot) { Remove-Item -LiteralPath $fakeRoot -Recurse -Force }
}

Write-Host ''
Write-Host "=== 結果: PASS $script:Pass / FAIL $script:Fail ===" -ForegroundColor $(if ($script:Fail -eq 0) { 'Green' } else { 'Red' })
if ($script:Fail -gt 0) { exit 1 }
exit 0
