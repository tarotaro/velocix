<#
.SYNOPSIS
    VELOCIX — accept-physical-nics.ps1 の合算比を未丸めの値で判定することの回帰テスト（VELO-141）

.DESCRIPTION
    受入スクリプト本体を最後まで実行し、合成した転送バイト数と経過時間から、チェック一覧・
    総合判定・終了コード・JSON / CSV までを検証する。

    本体は一時ディレクトリへコピーし、経過時間の計測（Stopwatch の開始）1 か所だけを
    合成値に置き換える。CLI・NIC カウンタ・NIC 検出・TCP 接続は代替に差し替えるため、
    ネットワーク通信はなく、実機の帯域や NIC カウンタの検証ではない（OS 中立）。

.PARAMETER ScriptPath
    検証する受入スクリプト。既定はリポジトリの scripts/accept-physical-nics.ps1
    （修正前の版と比較するときに指定する）。

.EXAMPLE
    pwsh -File scripts/tests/Test-AcceptPhysicalNicsRatio.ps1

.NOTES
    終了コード: 0 = 全パス / 1 = 失敗あり。
    エンコーディング: UTF-8 (BOM 付き) / LF — 日本語 Windows の PowerShell 5.1 で必要 (VELO-119)。
#>

[CmdletBinding()]
param(
    [string]$ScriptPath
)

$ErrorActionPreference = 'Stop'

# PowerShell 5.1 の -File 起動では param の既定値を評価する時点で $PSScriptRoot が空のため、ここで決める
if (-not $ScriptPath) { $ScriptPath = Join-Path $PSScriptRoot '../accept-physical-nics.ps1' }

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

# --- 合成測定 ---------------------------------------------------------------
# 1 run の観測値。Gbps は 1 秒間のバイト数に換算する（1 Gbps = 125,000,000 バイト/秒）
function New-Run {
    param([double]$Gbps, [double]$Seconds = 1, [int]$ExitCode = 0)
    @{ Bytes = [long][math]::Round($Gbps * 125000000); Seconds = $Seconds; ExitCode = $ExitCode }
}

# A / B = 単独測定の run、Agg = 同時測定の run（転送量は 2 NIC に等分）。
# NoCounter = NIC カウンタ取得不能、Duplicate = 同名アダプターありの NIC（単独測定は BLOCKED）。
# Ratio = JSON の丸め値、Raw = 未丸めの比、Check = 合算比チェックの Pass（$null = チェックなし）。
$cases = @(
    @{ Name = '直下（比の丸め）'; A = @(New-Run 2.5); B = @(New-Run 2.4); Agg = @(New-Run 4.499)
        Best = 'nic-a'; Ratio = 1.8; Raw = 1.7996; Check = $false; Verdict = 'FAIL' }
    @{ Name = '直下（run の Gbps の丸め）'; A = @(New-Run 2.5004); B = @(New-Run 2.4); Agg = @(New-Run 4.5)
        Best = 'nic-a'; Ratio = 1.8; Raw = (4.5 / 2.5004); Check = $false; Verdict = 'FAIL' }
    @{ Name = '直下（経過時間の丸め）'; A = @(New-Run 2.5); B = @(New-Run 2.4); Agg = @(New-Run 4.5 -Seconds 1.0004)
        Best = 'nic-a'; Ratio = 1.799; Raw = (1.8 / 1.0004); Check = $false; Verdict = 'FAIL' }
    @{ Name = '直下（平均の丸め）'; A = @((New-Run 2.5), (New-Run 2.5)); B = @((New-Run 2.4), (New-Run 2.4)); Agg = @((New-Run 4.4992), (New-Run 4.5))
        Best = 'nic-a'; Ratio = 1.8; Raw = (4.4996 / 2.5); Check = $false; Verdict = 'FAIL' }
    @{ Name = '一致'; A = @(New-Run 2.5); B = @(New-Run 2.4); Agg = @(New-Run 4.5)
        Best = 'nic-a'; Ratio = 1.8; Raw = 1.8; Check = $true; Verdict = 'PASS' }
    @{ Name = '一致（3 run）'; A = @((New-Run 2.4), (New-Run 2.5), (New-Run 2.6)); B = @((New-Run 2.4), (New-Run 2.4), (New-Run 2.4)); Agg = @((New-Run 4.4), (New-Run 4.5), (New-Run 4.6))
        Best = 'nic-a'; Ratio = 1.8; Raw = 1.8; Check = $true; Verdict = 'PASS' }
    @{ Name = '直上'; A = @(New-Run 2.5); B = @(New-Run 2.4); Agg = @(New-Run 4.500001)
        Best = 'nic-a'; Ratio = 1.8; Raw = 1.8000004; Check = $true; Verdict = 'PASS' }
    @{ Name = '直上（丸めると不合格に見える）'; A = @(New-Run 0.0106); B = @(New-Run 0.0100); Agg = @(New-Run 0.0191)
        Best = 'nic-a'; Ratio = 1.802; Raw = (0.0191 / 0.0106); Check = $true; Verdict = 'PASS' }
    # 丸めると同じ 2.5 Gbps。遅い方を基準にすると 1.8 倍を超えてしまう
    @{ Name = '最速 NIC の選択（B が最速）'; A = @(New-Run 2.5001); B = @(New-Run 2.5004); Agg = @(New-Run 4.5005)
        Best = 'nic-b'; Ratio = 1.8; Raw = (4.5005 / 2.5004); Check = $false; Verdict = 'FAIL' }
    @{ Name = '最速 NIC の選択（A が最速）'; A = @(New-Run 2.5004); B = @(New-Run 2.5001); Agg = @(New-Run 4.5005)
        Best = 'nic-a'; Ratio = 1.8; Raw = (4.5005 / 2.5004); Check = $false; Verdict = 'FAIL' }
    # 基準ゼロ: 比は算出しない。転送 0 は送出検証で FAIL（カウンタ取得不能なら PARTIAL）
    @{ Name = '基準ゼロ'; A = @(New-Run 0); B = @(New-Run 0); Agg = @(New-Run 4.5)
        Ratio = $null; Raw = $null; Check = $null; Verdict = 'FAIL' }
    @{ Name = '基準ゼロ + カウンタ取得不能'; A = @(New-Run 0); B = @(New-Run 0); Agg = @(New-Run 4.5); NoCounter = $true
        Ratio = $null; Raw = $null; Check = $null; Verdict = 'PARTIAL' }
    @{ Name = '表示だけ 0 になる基準'; A = @(New-Run 0.0004); B = @(New-Run 0.0002); Agg = @(New-Run 0.0004)
        Best = 'nic-a'; Ratio = 1; Raw = 1; Check = $false; Verdict = 'FAIL' }
    # 欠測・BLOCKED の扱い
    @{ Name = 'カウンタ取得不能 + 一致'; A = @(New-Run 2.5); B = @(New-Run 2.4); Agg = @(New-Run 4.5); NoCounter = $true
        Best = 'nic-a'; Ratio = 1.8; Raw = 1.8; Check = $true; Verdict = 'PARTIAL' }
    @{ Name = 'カウンタ取得不能 + 直下'; A = @(New-Run 2.5); B = @(New-Run 2.4); Agg = @(New-Run 4.499); NoCounter = $true
        Best = 'nic-a'; Ratio = 1.8; Raw = 1.7996; Check = $false; Verdict = 'FAIL' }
    @{ Name = '失敗した run は平均に含めない'; A = @((New-Run 9 -ExitCode 1), (New-Run 2.5)); B = @((New-Run 2.4), (New-Run 2.4)); Agg = @((New-Run 9 -ExitCode 1), (New-Run 4.5))
        Best = 'nic-a'; Ratio = 1.8; Raw = 1.8; Check = $true; Verdict = 'FAIL' }
    @{ Name = '同時測定がすべて失敗'; A = @(New-Run 2.5); B = @(New-Run 2.4); Agg = @(New-Run 4.5 -ExitCode 1)
        Ratio = $null; Raw = $null; Check = $null; Verdict = 'FAIL' }
    @{ Name = '一部 BLOCKED + 一致'; A = @(New-Run 2.5); B = @(New-Run 9); Agg = @(New-Run 4.5); Duplicate = @('nic-b')
        Best = 'nic-a'; Ratio = 1.8; Raw = 1.8; Check = $true; Verdict = 'PARTIAL' }
    @{ Name = '一部 BLOCKED + 直下'; A = @(New-Run 2.5); B = @(New-Run 9); Agg = @(New-Run 4.499); Duplicate = @('nic-b')
        Best = 'nic-a'; Ratio = 1.8; Raw = 1.7996; Check = $false; Verdict = 'FAIL' }
    @{ Name = 'すべて BLOCKED'; A = @(New-Run 2.5); B = @(New-Run 2.4); Agg = @(New-Run 4.5); Duplicate = @('nic-a', 'nic-b')
        Ratio = $null; Raw = $null; Check = $null; Verdict = 'PARTIAL' }
)

# --- 実行環境の置き換え -----------------------------------------------------
# 受入スクリプト・代替 CLI は子スコープで動くため、この状態を動的スコープで参照できる
$fake = @{ Case = $null; Seconds = 0.0; Sent = @{}; Calls = @{} }
$nics = @(@{ Name = 'nic-a'; IfIndex = 9001; Ip = '192.0.2.1' }, @{ Name = 'nic-b'; IfIndex = 9002; Ip = '192.0.2.2' })

function Get-NetAdapter {
    [CmdletBinding()] param()
    foreach ($n in $nics) {
        [PSCustomObject]@{ Name = $n.Name; InterfaceDescription = "Synthetic $($n.Name)"; ifIndex = $n.IfIndex; Status = 'Up'; Virtual = $false; PhysicalMediaType = '802.3' }
    }
}
function Get-NetIPAddress {
    [CmdletBinding()] param($AddressFamily)
    foreach ($n in $nics) { [PSCustomObject]@{ IPAddress = $n.Ip; InterfaceIndex = $n.IfIndex } }
}
function Get-NetRoute { [CmdletBinding()] param($DestinationPrefix) }
function Get-NetIPInterface { [CmdletBinding()] param($AddressFamily) }
function Get-NetAdapterStatistics { param($Name) throw 'must not be executed' }
function Get-CimInstance { [CmdletBinding()] param($ClassName) }
function New-Object {
    param([string]$TypeName, $ArgumentList)
    if ($TypeName -eq 'byte[]') { return , [byte[]]::new([int]$ArgumentList) }
    if ($TypeName -ne 'System.Net.Sockets.TcpClient') { throw "unexpected New-Object $TypeName" }
    $wait = [PSCustomObject]@{} | Add-Member -PassThru ScriptMethod WaitOne { $true }
    $client = [PSCustomObject]@{ Connected = $true; Wait = $wait }
    $client | Add-Member ScriptMethod BeginConnect { [PSCustomObject]@{ AsyncWaitHandle = $this.Wait } }
    $client | Add-Member ScriptMethod GetStream { [System.IO.MemoryStream]::new() }
    $client | Add-Member -PassThru ScriptMethod Close { }
}

$fakeCli = @'
if ($args[0] -eq '--help') { '--nic-exact'; exit 0 }
if ($args[0] -eq 'list') {
    $rows = @($nics | ForEach-Object {
            @{ Name = $_.Name; IsCandidate = $true; IPv4InterfaceIndex = $_.IfIndex; LinkSpeedBps = 2500000000; UnicastAddresses = @(@{ Address = $_.Ip }) }
        })
    if ($args -contains '--all') {
        foreach ($d in @($fake.Case.Duplicate | Where-Object { $_ })) { $rows += @{ Name = $d; IsCandidate = $false } }
    }
    ConvertTo-Json -InputObject $rows -Depth 5
    exit 0
}
$at = [array]::IndexOf($args, '--nic-exact')
$wanted = if ($at -lt 0) { '*' } else { $args[$at + 1] }
$key = @{ '*' = 'Agg'; 'nic-a' = 'A'; 'nic-b' = 'B' }[$wanted]
$targets = @($nics | Where-Object { $_.Name -like $wanted })
$run = @($fake.Case[$key])[[int]$fake.Calls[$key]]
$fake.Calls[$key] = [int]$fake.Calls[$key] + 1
$fake.Seconds = $run.Seconds
if ($run.ExitCode -ne 0) { exit $run.ExitCode }
$perNic = @(foreach ($n in $targets) {
        $bytes = [long]($run.Bytes / $targets.Count)
        $fake.Sent[$n.IfIndex] = [long]$fake.Sent[$n.IfIndex] + $bytes
        @{ NicName = $n.Name; InterfaceIndex = $n.IfIndex; BytesSent = $bytes; ConnectionsClosed = 4 }
    })
@{ Totals = @{ TotalBytesSent = $run.Bytes; Established = 0; Closed = 4 * $targets.Count; Failed = 0 }; PerNic = $perNic } | ConvertTo-Json -Depth 5
exit 0
'@

# 本体が読み込む lib のコピーへ追記する代替（lib の定義より後に置いて上書きする）
$fakeLib = @'

function New-FakeStopwatch {
    [PSCustomObject]@{ Elapsed = [timespan]::Zero } |
        Add-Member -PassThru ScriptMethod Stop { $this.Elapsed = [timespan]::FromTicks([long][math]::Round($fake.Seconds * 1e7)) }
}
function Invoke-AdapterStatisticsSnapshot {
    param($Adapters, $StatisticsGetterText, $SelectorName, $TimeoutSec)
    foreach ($a in $Adapters) {
        [PSCustomObject]@{
            IfIndex = $a.ifIndex; Ok = (-not $fake.Case.NoCounter); SentBytes = [long]$fake.Sent[$a.ifIndex]; ReceivedBytes = 0
            Source = 'synthetic'; Failure = 'NoData'; Detail = 'synthetic: no counter'
        }
    }
}
'@

$runColumns = 'Timestamp,Mode,Scope,Run,ElapsedSeconds,Connections,AppMB,TotalGbps,Established,Failed,Verified,SendCheck,RealFailure,Note'
$comparisonFields = 'BestNic,BestSingleMeanGbps,SumSingleMeanGbps,AggregateMeanGbps,AggregationRatioVsBest,AggregationEfficiency'

Write-Host '=== accept-physical-nics.ps1 合算比の判定精度（合成測定）===' -ForegroundColor Cyan

$root = Join-Path ([System.IO.Path]::GetTempPath()) "velocix-ratio-$([guid]::NewGuid().ToString('N'))"
try {
    $utf8Bom = [System.Text.UTF8Encoding]::new($true)
    $null = New-Item -ItemType Directory -Path (Join-Path $root 'lib') -Force
    foreach ($lib in 'VelocixAcceptance.ps1', 'VelocixDefaultRoute.ps1') {
        $text = Get-Content -LiteralPath (Join-Path $PSScriptRoot "../lib/$lib") -Raw -Encoding UTF8
        if ($lib -eq 'VelocixAcceptance.ps1') { $text += $fakeLib }
        [System.IO.File]::WriteAllText((Join-Path $root "lib/$lib"), $text, $utf8Bom)
    }
    $stopwatch = '[System.Diagnostics.Stopwatch]::StartNew()'
    $source = Get-Content -LiteralPath $ScriptPath -Raw -Encoding UTF8
    Assert-Equal 2 ($source -split [regex]::Escape($stopwatch)).Count '前提: 経過時間の計測は 1 か所'
    $target = Join-Path $root 'accept-physical-nics.ps1'
    [System.IO.File]::WriteAllText($target, $source.Replace($stopwatch, '(New-FakeStopwatch)'), $utf8Bom)
    $cliPath = Join-Path $root 'fake-multilan.ps1'
    [System.IO.File]::WriteAllText($cliPath, $fakeCli, $utf8Bom)

    for ($i = 0; $i -lt $cases.Count; $i++) {
        $case = $cases[$i]
        $n = $case.Name
        $fake.Case = $case
        $fake.Sent = @{}
        $fake.Calls = @{}
        $out = Join-Path $root "out$i"

        $console = @(& $target -ServerIp '192.0.2.100' -CliPath $cliPath -Runs @($case.Agg).Count -OutputDir $out 6>&1 3>$null) -join "`n"
        $exitCode = $LASTEXITCODE

        $runDirs = @(Get-ChildItem -LiteralPath $out -Directory)
        if ($runDirs.Count -ne 1) { throw "Expected one evidence directory for $n, found $($runDirs.Count)" }
        $runDir = $runDirs[0].FullName
        $report = Get-Content -Path (Join-Path $runDir 'acceptance_2*.json') -Raw -Encoding UTF8 | ConvertFrom-Json
        $cmp = $report.Statistics.Comparison
        $check = @($report.Checks | Where-Object { $_.Item -like 'Aggregate 平均 >=*' })
        $rawProp = $cmp.PSObject.Properties['AggregationRatioVsBestUnrounded']
        $raw = if ($rawProp) { $rawProp.Value } else { '項目なし' }
        Write-Host ("  {0}: 比 {1} / チェック {2} / 総合 {3}" -f $n, $(if ($null -eq $cmp.AggregationRatioVsBest) { 'null' } else { $cmp.AggregationRatioVsBest }),
            $(if ($check.Count -eq 0) { 'なし' } elseif ($check[0].Pass) { 'PASS' } else { 'FAIL' }), $report.Verdict)

        Assert-Equal $case.Verdict $report.Verdict "${n}: 総合判定"
        Assert-Equal $(if ($case.Verdict -eq 'FAIL') { 1 } else { 0 }) $exitCode "${n}: 終了コード"
        Assert-Equal $case.Check $(if ($check.Count -gt 0) { $check[0].Pass } else { $null }) "${n}: 合算比チェック"
        Assert-Equal $case.Ratio $cmp.AggregationRatioVsBest "${n}: JSON の比は小数第 3 位の丸め値"
        if ($null -eq $case.Raw -or $raw -is [string]) { Assert-Equal $case.Raw $raw "${n}: JSON の未丸めの比" }
        else { Assert-Equal $true ([math]::Abs($raw - $case.Raw) -lt 1e-7) "${n}: JSON の未丸めの比 ($raw)" }
        if ($case.Best) { Assert-Equal $case.Best $cmp.BestNic "${n}: 最速単独 NIC" }

        # 丸めた比だけでは FAIL の理由が分からない場合に限り、未丸めの値を表示する
        $needsRaw = ($case.Check -eq $false) -and ($case.Ratio -ge 1.8)
        Assert-Equal $needsRaw $console.Contains('（未丸め 1.79') "${n}: 未丸めの値の併記"

        # 出力形式の互換性
        $csv = @(Import-Csv -Path (Join-Path $runDir 'acceptance_runs_*.csv') -Encoding UTF8)
        Assert-Equal $runColumns (@($csv[0].PSObject.Properties.Name) -join ',') "${n}: run CSV の列"
        Assert-Equal $runColumns (@($report.Runs[0].PSObject.Properties.Name) -join ',') "${n}: JSON Runs の項目"
        Assert-Equal $comparisonFields (@($cmp.PSObject.Properties.Name | Where-Object { $_ -ne 'AggregationRatioVsBestUnrounded' }) -join ',') "${n}: JSON Comparison の既存項目"
    }
}
finally {
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host ''
Write-Host "=== 結果: PASS $script:Pass / FAIL $script:Fail ===" -ForegroundColor $(if ($script:Fail -eq 0) { 'Green' } else { 'Red' })
if ($script:Fail -gt 0) { exit 1 }
exit 0
