<#
.SYNOPSIS
    VELOCIX — verify-browser-proxy.ps1 の失敗判定と速度統計の回帰テスト（VELO-147）

.DESCRIPTION
    verify-browser-proxy.ps1 本体を最後まで実行し、出力 JSON を検証する。失敗した接続を
    含む反復が理由付きで記録され、速度統計から除外されることを direct / proxy-1nic /
    proxy の全モードで確認する。

    curl.exe は、指定した出力と終了コードを返す子プロセス（cmd.exe または /bin/sh）に
    置き換える。終了コードの取得は実プロセスで確認するが、ネットワーク通信はしない。
    NIC と Windows 設定の取得も合成値に置き換えるため、実機の性能値の検証ではない。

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
function Start-Process {
    param($FilePath, $ArgumentList, $RedirectStandardOutput, [switch]$PassThru, $WindowStyle)
    if ($FilePath -ne 'curl.exe') { throw "unexpected Start-Process $FilePath" }
    $proxyAt = [array]::IndexOf($ArgumentList, '-x')
    [void]$fakeModes.Add($(if ($proxyAt -lt 0) { 'direct' } else { $ArgumentList[$proxyAt + 1] }))
    $fake = $fakeQueue.Dequeue()
    # -w の書式を実際に展開し、本体が要求した項目だけを返す
    $text = if ($fake.ContainsKey('Raw')) { $fake.Raw } else {
        $ArgumentList[[array]::IndexOf($ArgumentList, '-w') + 1].Replace('%{http_code}', $fake.Http).Replace('%{size_download}', [string]$fake.Size)
    }
    if ($fake.Deferred) {
        # The exit code and output become visible together when this child completes.
        [System.IO.File]::WriteAllText($RedirectStandardOutput, '')
        $child = [pscustomobject]@{ Path = $RedirectStandardOutput; Text = $text; ExitCode = $null }
        $child | Add-Member ScriptMethod WaitForExit {
            [System.IO.File]::WriteAllText($this.Path, $this.Text)
            $this.ExitCode = 0
        }
        return $child
    }
    $textFile = Join-Path $fakeRoot "output-$($fakeModes.Count).txt"
    [System.IO.File]::WriteAllText($textFile, $text)
    if ($fakeOnWindows) { $childHost = 'cmd.exe'; $childArgs = "/d /s /c `"`"$fakeChild`" $($fake.Exit) `"$textFile`"`"" }
    else { $childHost = '/bin/sh'; $childArgs = "`"$fakeChild`" $($fake.Exit) `"$textFile`"" }
    Microsoft.PowerShell.Management\Start-Process -FilePath $childHost -ArgumentList $childArgs -RedirectStandardOutput $RedirectStandardOutput -PassThru -NoNewWindow
}

$ok = @{ Http = '200'; Size = 1000000; Exit = 0 }
$partial = @{ Http = '200'; Size = 400000; Exit = 18 }

function Invoke-Script {
    <# Runs: 反復ごとの接続結果（全モードに同じ結果を返す）。 #>
    param([string]$Name, [object[]]$Runs)
    $fakeQueue.Clear()
    $fakeModes.Clear()
    foreach ($run in $Runs) { foreach ($mode in 1..3) { foreach ($c in $run.Connections) { $fakeQueue.Enqueue($c) } } }
    $out = Join-Path $fakeRoot $Name
    & (Join-Path $PSScriptRoot '../verify-browser-proxy.ps1') -Url 'https://example.invalid/file' -SingleNicProxyPort 18081 `
        -Connections $Runs[0].Connections.Count -Repeat $Runs.Count -OutDir $out 6>$null 3>$null | Out-Null
    $text = Get-Content -LiteralPath (Join-Path $out 'verify-browser-proxy.json') -Raw -Encoding UTF8
    if ($canCheckArtifact) {
        $check = Test-BrowserProxyArtifact -Text $text -FileName 'verify-browser-proxy.json'
        Assert-Equal 0 @($check.Findings).Count "${Name}: 既存の成果物検査で指摘なし"
    }
    Assert-Equal 0 $fakeQueue.Count "${Name}: 全接続を起動した"
    $text | ConvertFrom-Json
}

$modeNames = @('direct', 'proxy-1nic', 'proxy')

Write-Host '=== verify-browser-proxy.ps1 失敗判定と速度統計（模擬 curl）===' -ForegroundColor Cyan

try {
    New-Item -ItemType Directory -Force $fakeRoot | Out-Null
    $childText = if ($fakeOnWindows) { "@type %2`r`n@exit %1`r`n" } else { "cat `"`$2`"`nexit `"`$1`"`n" }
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
        @{ Name = 'http-429'; Curl = @{ Http = '429'; Size = 512; Exit = 0 }; Reason = 'HTTP status 429'; ExitCode = 0; Http = '429'; Bytes = 512 }
        @{ Name = 'redirect'; Curl = @{ Http = '302'; Size = 154; Exit = 0 }; Reason = 'HTTP status 302'; ExitCode = 0; Http = '302'; Bytes = 154 }
        @{ Name = 'refused'; Curl = @{ Http = '000'; Size = 0; Exit = 7 }; Reason = 'curl exit code 7'; ExitCode = 7; Http = '000'; Bytes = 0 }
        @{ Name = 'empty'; Curl = @{ Raw = ''; Exit = 0 }; Reason = 'unreadable curl output'; ExitCode = 0; Http = $null; Bytes = $null }
        @{ Name = 'garbage'; Curl = @{ Raw = '200,abc'; Exit = 0 }; Reason = 'unreadable curl output'; ExitCode = 0; Http = $null; Bytes = $null }
        @{ Name = 'zero-bytes'; Curl = @{ Http = '200'; Size = 0; Exit = 0 }; Reason = 'no bytes downloaded'; ExitCode = 0; Http = '200'; Bytes = 0 }
    )
    foreach ($case in $failures) {
        $report = Invoke-Script $case.Name @(@{ Connections = @($ok, $case.Curl) }, @{ Connections = @($ok, $ok) })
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
    }

    # --- 全反復失敗: JSON は出力され、速度は 0 ではなく null ----------------
    $report = Invoke-Script 'all-failed' @(@{ Connections = @($partial, $partial) }, @{ Connections = @($partial, $ok) })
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
}
finally {
    if (Test-Path -LiteralPath $fakeRoot) { Remove-Item -LiteralPath $fakeRoot -Recurse -Force }
}

Write-Host ''
Write-Host "=== 結果: PASS $script:Pass / FAIL $script:Fail ===" -ForegroundColor $(if ($script:Fail -eq 0) { 'Green' } else { 'Red' })
if ($script:Fail -gt 0) { exit 1 }
exit 0
