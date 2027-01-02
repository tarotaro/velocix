<#
.SYNOPSIS
    VELO-142 — 長時間観測の可用性と観測時間を丸め前の値で判定することの回帰テスト。

.DESCRIPTION
    JSONL 行 → ConvertFrom-LongRunSample → Get-LongRunEvents → Get-LongRunSummary →
    Get-LongRunVerdict の実経路に合成サンプルを通し、下限の直下・一致・直上と
    ゼロサンプルを検証する。保存済み JSON を読み直した要約と、成果物検査
    （Test-LongRunSummaryArtifact）も対象。オフライン・管理権限不要・実 NIC 不使用。

.EXAMPLE
    pwsh -File scripts/tests/Test-LongRunRawThreshold.ps1

.NOTES
    終了コード: 0 = 全パス / 1 = 失敗あり。
    エンコーディング: UTF-8 (BOM 付き) / LF（Windows PowerShell 5.1 でも実行するため）。
#>

[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot '../lib/VelocixLongRun.ps1')

$script:Pass = 0
$script:Fail = 0

function Assert-Equal {
    param($Expected, $Actual, [string]$Name)
    if ($null -ne $Actual -and $Expected -eq $Actual) {
        $script:Pass++
        Write-Verbose "PASS: $Name"
    }
    else {
        $script:Fail++
        Write-Host "FAIL: $Name (期待: '$Expected' / 実際: '$Actual')" -ForegroundColor Red
    }
}

$t0 = [DateTime]::new(2026, 12, 27, 0, 0, 0, [DateTimeKind]::Utc)

# observe-longrun.ps1 と同じ形状の JSONL 行。Ticks は $t0 からの経過（100 ns 単位）。
function New-SampleLine {
    param([long]$Ticks, [bool]$IpcOk = $true, [string]$Format = 'yyyy-MM-ddTHH:mm:ss.fffZ')
    $ts = $t0.AddTicks($Ticks).ToString($Format, [Globalization.CultureInfo]::InvariantCulture)
    if (-not $IpcOk) { return "{`"seq`":1,`"timestampUtc`":`"$ts`",`"ipcOk`":false,`"ipcError`":`"x`"}" }
    $uptime = 100 + [long][math]::Floor($Ticks / 10000000)
    return "{`"seq`":1,`"timestampUtc`":`"$ts`",`"ipcOk`":true,`"status`":{`"state`":`"Running`",`"uptimeSeconds`":$uptime},`"statistics`":{`"totalBytesSent`":0}}"
}

function Get-SummaryFromLines {
    param([AllowEmptyCollection()][string[]]$Lines)
    $samples = @(foreach ($line in $Lines) { ConvertFrom-LongRunSample -Json $line })
    return (Get-LongRunSummary -Samples $samples -Events @(Get-LongRunEvents -Samples $samples))
}

# 成功 $Ok 件 / 全 $Total 件（1 秒間隔・失敗は末尾）
function New-AvailabilitySummary {
    param([int]$Ok, [int]$Total)
    return (Get-SummaryFromLines -Lines @(for ($i = 0; $i -lt $Total; $i++) {
                New-SampleLine -Ticks ($i * 10000000L) -IpcOk ($i -lt $Ok)
            }))
}

function New-DurationSummary {
    param([long]$FirstTicks = 0, [long]$LastTicks, [string]$Format = 'yyyy-MM-ddTHH:mm:ss.fffZ')
    return (Get-SummaryFromLines -Lines @(
            (New-SampleLine -Ticks $FirstTicks -Format $Format), (New-SampleLine -Ticks $LastTicks -Format $Format)))
}

function Get-CheckPass {
    param($Verdict, [string]$Like)
    $c = @($Verdict.Checks | Where-Object { $_.Item -like $Like })
    if ($c.Count -ne 1) { return "チェック $($c.Count) 件" }
    return $c[0].Pass
}

function Copy-ViaJson { param($Value) return ($Value | ConvertTo-Json -Depth 10 | ConvertFrom-Json) }

Write-Host '=== VELO-142: 長時間観測の下限判定（丸め前の値）===' -ForegroundColor Cyan

# --- 可用性 ---------------------------------------------------------------
foreach ($c in @(
        @{ Ok = 9899; N = 9999; Min = 99; Shown = 99; Pass = $false }        # 98.9999 %
        @{ Ok = 296; N = 299; Min = 99; Shown = 99; Pass = $false }          # 98.9967 %
        @{ Ok = 297; N = 300; Min = 99; Shown = 99; Pass = $true }           # 一致
        @{ Ok = 298; N = 301; Min = 99; Shown = 99; Pass = $true }           # 99.0033 %
        @{ Ok = 2; N = 3; Min = 66.67; Shown = 66.67; Pass = $false }        # 小数の下限（66.6667 %）
        @{ Ok = 299; N = 300; Min = 100; Shown = 99.67; Pass = $false }
        @{ Ok = 300; N = 300; Min = 100; Shown = 100; Pass = $true }
    )) {
    $label = "可用性 $($c.Ok)/$($c.N) 下限 $($c.Min)"
    $sum = New-AvailabilitySummary -Ok $c.Ok -Total $c.N
    Assert-Equal $c.Shown $sum.AvailabilityPercent "$label : 表示値は小数 2 桁のまま"
    $v = Get-LongRunVerdict -Summary $sum -MinAvailabilityPercent $c.Min
    Assert-Equal $c.Pass (Get-CheckPass $v 'IPC 可用性*') "$label : チェック"
    Assert-Equal $(if ($c.Pass) { 'PASS' } else { 'FAIL' }) $v.Verdict "$label : 総合判定"
    $v = Get-LongRunVerdict -Summary (Copy-ViaJson $sum) -MinAvailabilityPercent $c.Min
    Assert-Equal $c.Pass (Get-CheckPass $v 'IPC 可用性*') "$label : JSON 往復後のチェック"
}

# --- 観測時間 -------------------------------------------------------------
$fine = 'yyyy-MM-ddTHH:mm:ss.fffffffZ'
foreach ($c in @(
        @{ First = 0; Last = 599600000; Min = 60; Shown = 60; Pass = $false }     # 59.96 s
        @{ First = 0; Last = 599990000; Min = 60; Shown = 60; Pass = $false }     # 59.999 s
        @{ First = 0; Last = 600000000; Min = 60; Shown = 60; Pass = $true }      # 一致
        @{ First = 0; Last = 600010000; Min = 60; Shown = 60; Pass = $true }      # 60.001 s
        @{ First = 1230000; Last = 601230000; Min = 60; Shown = 60; Pass = $true }
        @{ First = 0; Last = 300000000; Min = 30.5; Shown = 30; Pass = $false }   # 要求 61 秒 / 2
        @{ First = 0; Last = 305000000; Min = 30.5; Shown = 30.5; Pass = $true }
        # ミリ秒未満: 文字列化した時刻の差は 60.000 s になるが実際は 59.9991 s
        @{ First = 9000; Last = 600000000; Min = 60; Shown = 60; Pass = $false; Format = $fine }
        @{ First = 0; Last = 599999999; Min = 60; Shown = 60; Pass = $false; Format = $fine }
        @{ First = 0; Last = 600000001; Min = 60; Shown = 60; Pass = $true; Format = $fine }
    )) {
    $format = if ($c.Format) { $c.Format } else { 'yyyy-MM-ddTHH:mm:ss.fffZ' }
    $label = "観測時間 $($c.First)..$($c.Last) ticks 下限 $($c.Min)"
    $sum = New-DurationSummary -FirstTicks $c.First -LastTicks $c.Last -Format $format
    Assert-Equal $c.Shown $sum.ObservedDurationSec "$label : 表示値は小数 1 桁のまま"
    $v = Get-LongRunVerdict -Summary $sum -MinObservedDurationSec $c.Min
    Assert-Equal $c.Pass (Get-CheckPass $v '観測時間 >=*') "$label : チェック"
    Assert-Equal $(if ($c.Pass) { 'PASS' } else { 'FAIL' }) $v.Verdict "$label : 総合判定"
    $v = Get-LongRunVerdict -Summary (Copy-ViaJson $sum) -MinObservedDurationSec $c.Min
    Assert-Equal $c.Pass (Get-CheckPass $v '観測時間 >=*') "$label : JSON 往復後のチェック"
}

# --- ゼロサンプル（下限 0 でも可用性を充足と扱わない）---------------------
$sum = Get-SummaryFromLines -Lines @()
$v = Get-LongRunVerdict -Summary $sum -MinAvailabilityPercent 0 -MinObservedDurationSec 1
Assert-Equal 'FAIL' $v.Verdict 'ゼロサンプル: 総合判定'
Assert-Equal $false (Get-CheckPass $v 'IPC 可用性*') 'ゼロサンプル: 可用性チェック'
Assert-Equal $false (Get-CheckPass $v '観測時間 >=*') 'ゼロサンプル: 観測時間チェック'

# --- 既存 JSON の要約（ObservedDurationTicks なし）------------------------
foreach ($c in @(@{ Last = 599600000; Pass = $false }, @{ Last = 600000000; Pass = $true })) {
    $old = Copy-ViaJson (New-DurationSummary -LastTicks $c.Last)
    $old.PSObject.Properties.Remove('ObservedDurationTicks')
    $v = Get-LongRunVerdict -Summary $old -MinObservedDurationSec 60
    Assert-Equal $c.Pass (Get-CheckPass $v '観測時間 >=*') "既存 JSON: 先頭・末尾時刻から判定（$($c.Last) ticks）"
}

# --- 証拠の欠落（丸めた表示値だけでは充足と扱わない）----------------------
foreach ($field in 'SampleCount', 'OkSampleCount') {
    $sum = Copy-ViaJson (New-AvailabilitySummary -Ok 3 -Total 3)
    $sum.PSObject.Properties.Remove($field)
    $v = Get-LongRunVerdict -Summary $sum
    Assert-Equal $false (Get-CheckPass $v 'IPC 可用性*') "証拠欠落: $field なし → 可用性チェック"
}
foreach ($field in 'FirstObservedUtc', 'LastObservedUtc') {
    $sum = Copy-ViaJson (New-DurationSummary -LastTicks 600000000)
    $sum.PSObject.Properties.Remove('ObservedDurationTicks')
    $sum.$field = $null
    $v = Get-LongRunVerdict -Summary $sum -MinObservedDurationSec 60
    Assert-Equal $false (Get-CheckPass $v '観測時間 >=*') "証拠欠落: $field = null → 観測時間チェック"
    Assert-Equal 'PASS' (Get-LongRunVerdict -Summary $sum).Verdict "証拠欠落: $field = null でも下限の指定がなければ従来どおり"
}

# --- 成果物検査: 旧ハーネスが丸めで PASS と記録した JSON を弾く ------------
# VelocixArtifactCheck.ps1 は BOM なし（pwsh 7 用）のため、5.1 ではここを実行しない。
if ($PSVersionTable.PSVersion.Major -ge 6) {
. (Join-Path $PSScriptRoot '../lib/VelocixArtifactCheck.ps1')

function Get-ArtifactErrorCount {
    param($Summary, [int]$DurationSec, [string]$DropParameter = '')
    $report = [PSCustomObject]@{
        GeneratedAt = '2026-12-27T00:00:00'; Verdict = 'PASS'; Mode = 'attach'; EarlyServiceExit = $false
        Checks = @([PSCustomObject]@{ Item = 'x'; Pass = $true; Detail = 'x' }); Notes = @()
        Parameters = [PSCustomObject]@{ DurationSec = $DurationSec; SampleIntervalSec = 1; ExpectRestart = $false; MinAvailabilityPercent = 99 }
        Summary = $Summary
        Artifacts = [PSCustomObject]@{ Samples = 'a'; Events = 'b'; Intervals = 'c'; Summary = 'd' }
    }
    if ($DropParameter) { $report.Parameters.PSObject.Properties.Remove($DropParameter) }
    $r = Test-LongRunSummaryArtifact -Text ($report | ConvertTo-Json -Depth 10) -FileName 'x.json'
    return @($r.Findings | Where-Object { $_.Level -eq 'ERROR' }).Count
}

Assert-Equal 1 (Get-ArtifactErrorCount (New-AvailabilitySummary -Ok 296 -Total 299) 100) '成果物検査: 可用性 直下 → ERROR'
Assert-Equal 0 (Get-ArtifactErrorCount (New-AvailabilitySummary -Ok 297 -Total 300) 100) '成果物検査: 可用性 一致 → 指摘なし'
Assert-Equal 0 (Get-ArtifactErrorCount (New-AvailabilitySummary -Ok 298 -Total 301) 100) '成果物検査: 可用性 直上 → 指摘なし'
Assert-Equal 1 (Get-ArtifactErrorCount (New-DurationSummary -LastTicks 599600000) 120) '成果物検査: 観測時間 直下 → ERROR'
Assert-Equal 0 (Get-ArtifactErrorCount (New-DurationSummary -LastTicks 600000000) 120) '成果物検査: 観測時間 一致 → 指摘なし'
Assert-Equal 0 (Get-ArtifactErrorCount (New-DurationSummary -LastTicks 600010000) 120) '成果物検査: 観測時間 直上 → 指摘なし'

# 再検証に必要な証拠が欠けた PASS は、下限未達かどうかを問わず ERROR
foreach ($ok in 296, 299) {
    $sum = New-AvailabilitySummary -Ok $ok -Total 299
    $sum.SampleCount = $null
    Assert-Equal 1 (Get-ArtifactErrorCount $sum 100) "成果物検査: $ok/299・SampleCount = null → ERROR"
    $sum = New-AvailabilitySummary -Ok $ok -Total 299
    Assert-Equal $true ((Get-ArtifactErrorCount $sum 100 -DropParameter 'MinAvailabilityPercent') -ge 1) "成果物検査: $ok/299・MinAvailabilityPercent なし → ERROR"
}
foreach ($last in 599600000, 600000000) {
    foreach ($field in 'FirstObservedUtc', 'LastObservedUtc') {
        $sum = New-DurationSummary -LastTicks $last
        $sum | Add-Member -NotePropertyName ObservedDurationTicks -NotePropertyValue $null -Force
        $sum.$field = $null
        Assert-Equal 1 (Get-ArtifactErrorCount $sum 120) "成果物検査: $last ticks・ticks と $field = null → ERROR"
    }
}
# 旧 JSON（ticks なし・時刻あり）は引き続き検証できる
foreach ($c in @(@{ Last = 599600000; Errors = 1 }, @{ Last = 600000000; Errors = 0 })) {
    $sum = New-DurationSummary -LastTicks $c.Last
    $sum.PSObject.Properties.Remove('ObservedDurationTicks')
    Assert-Equal $c.Errors (Get-ArtifactErrorCount $sum 120) "成果物検査: 旧 JSON $($c.Last) ticks → ERROR $($c.Errors) 件"
}
}
else { Write-Host '注: 成果物検査の項目は pwsh 7 でのみ実行（この実行ではスキップ）。' }

# 保存済みの B3 証跡の照合（VELO-321。事例は専用テストにある）
Write-Host '--- Test-ConfirmRestartEvidence.ps1'
& (Join-Path $PSScriptRoot 'Test-ConfirmRestartEvidence.ps1')
Assert-Equal 0 $LASTEXITCODE 'B3 の保存済み証跡の照合: 専用テストが合格'

Write-Host ''
Write-Host ("結果: {0} 項目中 {1} 合格 / {2} 失敗" -f ($script:Pass + $script:Fail), $script:Pass, $script:Fail)
if ($script:Fail -gt 0) { exit 1 }
exit 0
