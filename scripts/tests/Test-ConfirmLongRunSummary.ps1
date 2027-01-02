<#
.SYNOPSIS
    VELOCIX — confirm-longrun-summary.ps1 の合成回帰テスト（VELO-329）

.DESCRIPTION
    一時ディレクトリの合成データだけを使う。B1 の実機判定ではない。行の形式の検査は
    lib/VelocixSampleReader.ps1 を共用する Test-ConfirmNicExclusion.ps1 が網羅する。
    Test-VelocixLongRun.ps1 からも実行される。

.NOTES
    終了コード: 0 = 全パス / 1 = 失敗あり。PowerShell 5.1 以上。
    エンコーディング: UTF-8 (BOM 付き) / LF。
#>

[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$script:Pass = 0
$script:Fail = 0

function Assert-Equal {
    param($Expected, $Actual, [string]$Name)
    if ("$Expected" -ceq "$Actual") { $script:Pass++ }
    else {
        $script:Fail++
        Write-Host "FAIL: $Name (期待: '$Expected' / 実際: '$Actual')" -ForegroundColor Red
    }
}

$scripts = Split-Path -Parent $PSScriptRoot
. (Join-Path $scripts 'lib/VelocixLongRun.ps1')
$target = Join-Path $scripts 'confirm-longrun-summary.ps1'
$base = [DateTime]::new(2027, 1, 2, 1, 0, 0, [DateTimeKind]::Utc)
$utf8 = New-Object System.Text.UTF8Encoding($false)
$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ('velocix-longrun-summary-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempDir | Out-Null
$samplesPath = Join-Path $tempDir 'longrun_samples_20270102-100000.jsonl'
$summaryPath = Join-Path $tempDir 'longrun_summary_20270102-100000.json'

# 採取側の下限は max(18000 / 2, 18000 - max(2 x 間隔, 120)) 秒。既定の 10 件は 0〜16200 秒で、下限は 14400 秒。
function New-Lines {
    param([int]$Count = 10, [int]$Interval = 1800, [int[]]$Failed = @(), [hashtable]$State = @{}, [int]$RestartAt = 0, [int[]]$Gone = @(), [int]$ProcessId = 4321)
    $started = 0
    for ($seq = 1; $seq -le $Count; $seq++) {
        $at = ($seq - 1) * $Interval
        if ($seq -eq $RestartAt) { $started = $at }
        $ok = $seq -notin $Failed
        $alive = $seq -notin $Gone
        '{"seq":' + $seq + ',"timestampUtc":"' + (Format-LongRunUtc $base.AddSeconds($at)) + '","ipcOk":' + "$ok".ToLower() +
        ',"ipcError":' + $(if ($ok) { 'null' } else { '"timeout"' }) + ',"processAlive":' + "$alive".ToLower() +
        ',"status":' + $(if ($ok) { '{"state":"' + $(if ($State[$seq]) { $State[$seq] } else { 'Running' }) + '","uptimeSeconds":' + ($at - $started + 5) + '}' } else { 'null' }) +
        ',"statistics":' + $(if ($ok) { '{"totalBytesSent":0}' } else { 'null' }) + ',"nics":' + $(if ($ok) { '[]' } else { 'null' }) +
        ',"process":' + $(if ($alive) { '{"pid":' + $ProcessId + ',"workingSetMB":' + (50 + $seq % 7) + '.5}' } else { 'null' }) + '}'
    }
}
# observe-longrun.ps1 と同じ関数で、行から summary を作る。
function New-Report {
    param([string[]]$Lines, [int]$Interval = 1800, [double]$Min = 99, [double]$Duration = 18000, [switch]$Restart, [bool]$Early = $false)
    $samples = @($Lines | ForEach-Object { ConvertFrom-LongRunSample -Json $_ })
    $summary = Get-LongRunSummary -Samples $samples -Events @(Get-LongRunEvents -Samples $samples -ExpectRestart:$Restart)
    return [PSCustomObject]@{
        Verdict          = (Get-LongRunVerdict -Summary $summary -ExpectRestart:$Restart -MinAvailabilityPercent $Min -EarlyServiceExit $Early `
                -MinObservedDurationSec (Get-LongRunMinObservedSec -DurationSec $Duration -SampleIntervalSec $Interval)).Verdict
        Mode             = 'attach'
        Parameters       = [PSCustomObject]@{
            DurationSec = $Duration; SampleIntervalSec = $Interval; ExpectRestart = [bool]$Restart; MinAvailabilityPercent = $Min; ServicePid = 4321
        }
        ServiceExitCode  = $null
        EarlyServiceExit = $Early
        Summary          = $summary
        Artifacts        = [PSCustomObject]@{ Samples = 'D:\run\' + (Split-Path -Leaf $samplesPath); Summary = '.\run/' + (Split-Path -Leaf $summaryPath) }
    }
}
function Invoke-Target {
    param([string[]]$Lines, $Report)
    [System.IO.File]::WriteAllText($samplesPath, (@($Lines | ForEach-Object { "$_`n" }) -join ''), $utf8)
    [System.IO.File]::WriteAllText($summaryPath, $(if ($Report -is [string]) { $Report } else { $Report | ConvertTo-Json -Depth 10 }), $utf8)
    return (Invoke-Saved $samplesPath $summaryPath)
}
function Invoke-Saved {
    param([string]$Samples, [string]$Summary)
    $result = & $target -SamplesPath $Samples -SummaryPath $Summary
    $result | Add-Member -NotePropertyName ExitCode -NotePropertyValue $LASTEXITCODE
    return $result
}
function Get-Codes { param($Items) return (@($Items | ForEach-Object { $_.Code } | Sort-Object) -join ' ') }
function Assert-Case {
    param([string]$Name, $Result, [string]$Status, [string]$Reasons = '', [string]$Failures = '')
    Assert-Equal $Status $Result.Status "$Name → Status"
    Assert-Equal @{ CONDITIONS_MET = 0; INSUFFICIENT = 2; FAILURE_OBSERVED = 3 }[$Status] $Result.ExitCode "$Name → 終了コード"
    Assert-Equal $Reasons (Get-Codes $Result.Reasons) "$Name → Reasons"
    Assert-Equal $Failures (Get-Codes $Result.ObservedFailures) "$Name → ObservedFailures"
    Assert-Equal 'NOT_EVALUATED' $Result.B1Verdict "$Name → B1 は判定しない"
}

try {
    # --- 一致する正常な観測 ---
    $good = @(New-Lines)
    $r = Invoke-Target $good (New-Report $good)
    Assert-Case '正常' $r 'CONDITIONS_MET'
    Assert-Equal 'PASS PASS 10 10 100 16200 14400' "$($r.RecordedVerdict) $($r.RecomputedVerdict) $($r.LineCount) $($r.Recomputed.OkSampleCount) $($r.Recomputed.AvailabilityPercent) $($r.Recomputed.ObservedDurationSec) $($r.MinObservedSec)" '正常: 再集計の値'
    Assert-Equal 'True 10 51.5 53.5' "$($r.MemoryTrend.MatchesSummary) $($r.MemoryTrend.SampleCount) $($r.MemoryTrend.MemoryWorkingSetFirstMB) $($r.MemoryTrend.MemoryWorkingSetLastMB)" '正常: メモリ傾向'
    Assert-Equal "$((Get-FileHash -LiteralPath $samplesPath).Hash) $((Get-FileHash -LiteralPath $summaryPath).Hash)" "$($r.SamplesSha256) $($r.SummarySha256)" '入力の SHA-256'
    $json = $r | ConvertTo-Json -Depth 4 | ConvertFrom-Json
    Assert-Equal 'True True True' "$($json.Reasons -is [array]) $($json.ObservedFailures -is [array]) $($json.Mismatches -is [array])" 'JSON でも空の一覧は配列'

    # --- 可用性 99% の境界。採取予定の件数は 18000 / 60 = 300 と 18239 / 61 = 299 ---
    foreach ($case in @(
            @(300, 3, 'CONDITIONS_MET', '', 99), @(300, 4, 'FAILURE_OBSERVED', 'AvailabilityBelowMinimum', 98.67),
            @(299, 2, 'CONDITIONS_MET', '', 99.33), @(299, 3, 'FAILURE_OBSERVED', 'AvailabilityBelowMinimum', 99))) {
        $interval = if ($case[0] -eq 300) { 60 } else { 61 }
        $lines = @(New-Lines $case[0] $interval -Failed @(100..(99 + $case[1])))
        $r = Invoke-Target $lines (New-Report $lines $interval -Duration ($case[0] * $interval))
        Assert-Case "可用性 $($case[1]) / $($case[0]) 件失敗" $r $case[2] '' $case[3]
        Assert-Equal "$($case[4]) 1" "$($r.Recomputed.AvailabilityPercent) $($r.Recomputed.IpcGapCount)" "可用性 $($case[1]) / $($case[0]): 表示値と gap"
    }
    $lines = @(New-Lines 298 60)
    Assert-Case '観測時間が下限未満' (Invoke-Target $lines (New-Report $lines 60)) 'INSUFFICIENT' 'ObservationTooShort TailMissing'
    $lines = @(New-Lines 299 60)
    Assert-Case '観測時間は下限ちょうどで、末尾の 1 件がない' (Invoke-Target $lines (New-Report $lines 60)) 'INSUFFICIENT' 'TailMissing'
    $lines = @(New-Lines 300 60 -Failed 100)
    Assert-Case '99 より高い下限は記録された値を使う' (Invoke-Target $lines (New-Report $lines 60 -Min 99.9)) 'FAILURE_OBSERVED' '' 'AvailabilityBelowMinimum'

    # --- 完全な証跡で観測された失敗 ---
    $early = { param($l) New-Report $l -Early $true }
    foreach ($case in @(
            @('Error 状態', @(New-Lines -State @{ 5 = 'Error' }), 'ErrorStateObserved'),
            @('先頭だけ Error 状態', @(New-Lines -State @{ 1 = 'Error' }), 'ErrorStateObserved'),
            @('再起動', @(New-Lines -RestartAt 6), 'UnexpectedRestart'),
            @('IPC 欠測', @(New-Lines -Failed 4, 5), 'AvailabilityBelowMinimum'),
            @('プロセスの消失', @(New-Lines -Gone 6), 'ProcessGone'),
            @('Error と再起動', @(New-Lines -State @{ 5 = 'Error' } -RestartAt 6), 'ErrorStateObserved UnexpectedRestart'))) {
        Assert-Case $case[0] (Invoke-Target $case[1] (New-Report $case[1])) 'FAILURE_OBSERVED' '' $case[2]
    }
    Assert-Case '早期終了の記録' (Invoke-Target $good (& $early $good)) 'FAILURE_OBSERVED' '' 'EarlyServiceExit'
    $r = Invoke-Target @(New-Lines -RestartAt 6) (New-Report @(New-Lines -RestartAt 6))
    Assert-Equal 'FAIL FAIL 1 1 回、最初の観測: 2027-01-02T03:30:00.000Z' "$($r.RecordedVerdict) $($r.RecomputedVerdict) $($r.Recomputed.RestartCount) $($r.ObservedFailures[0].Detail)" '再起動: 判定と時刻'

    # --- 途中終了 ---
    $short = @(New-Lines 5)
    Assert-Case '途中で切れた観測' (Invoke-Target $short (New-Report $short)) 'INSUFFICIENT' 'ObservationTooShort TailMissing'
    $short = @(New-Lines 5 -State @{ 3 = 'Error' })
    Assert-Case '途中で切れた観測の Error' (Invoke-Target $short (New-Report $short)) 'INSUFFICIENT' 'ObservationTooShort TailMissing' 'ErrorStateObserved'
    Assert-Case '保存後に末尾の行が欠落' (Invoke-Target $good[0..8] (New-Report $good)) 'INSUFFICIENT' 'SummaryMismatch TailMissing'
    Assert-Case '末尾の行が途中で切断' (Invoke-Target (@($good[0..8]) + $good[9].Substring(0, 90)) (New-Report $good)) 'INSUFFICIENT' 'CorruptLine SummaryMismatch TailMissing VerdictMismatch'
    Assert-Case '中断した観測（0 バイトの summary）' (Invoke-Target $good '') 'INSUFFICIENT' 'SummaryUnreadable'
    $none = @(New-Lines -Failed (1..10))
    Assert-Case 'IPC 成功なし' (Invoke-Target $none (New-Report $none)) 'INSUFFICIENT' 'NoIpcSuccess' 'AvailabilityBelowMinimum'
    Assert-Case '空の samples' (Invoke-Target @() (New-Report $good)) 'INSUFFICIENT' 'NoIpcSuccess ObservationTooShort SummaryMismatch TailMissing VerdictMismatch'

    # --- 採取予定の最後のサンプル（採取側の下限だけでは分からない欠落）---
    foreach ($case in @(
            @(4, 3600, 18000, 'TailMissing', 5), @(5, 3600, 18000, '', 5), @(6, 3600, 18000, '', 5),
            @(9, 1800, 18000, 'TailMissing', 10), @(10, 1800, 18000.05, '', 10), @(10, 1800, 18001, 'TailMissing', 11))) {
        $lines = @(New-Lines $case[0] $case[1])
        $r = Invoke-Target $lines (New-Report $lines $case[1] -Duration $case[2])
        $name = "$($case[2]) 秒を $($case[1]) 秒間隔で $($case[0]) 件"
        Assert-Case $name $r $(if ($case[3]) { 'INSUFFICIENT' } else { 'CONDITIONS_MET' }) $case[3]
        Assert-Equal "PASS $($case[4])" "$($r.RecomputedVerdict) $($r.ExpectedSamples)" "${name}: 採取側の判定と予定の件数"
    }
    # 件数は予定どおりでも、最後の時刻が予定（05:30）より半間隔を超えて早ければ、観測期間の証拠にならない。
    foreach ($case in @(@('05:15:00.000Z', ''), @('05:14:59.000Z', 'TailMissing'))) {
        $lines = @($good)
        $lines[9] = $lines[9].Replace('05:30:00.000Z', $case[0])
        Assert-Case "最後の時刻が $($case[0])" (Invoke-Target $lines (New-Report $lines)) $(if ($case[1]) { 'INSUFFICIENT' } else { 'CONDITIONS_MET' }) $case[1]
    }

    # --- samples の破損と欠落 ---
    $r = Invoke-Target (@($good[0..3]) + $good[5..9]) (New-Report $good)
    Assert-Case '行の欠落' $r 'INSUFFICIENT' 'SequenceGap SummaryMismatch'
    Assert-Equal '5 SampleCount:10>9 OkSampleCount:10>9' "$(@($r.Reasons | Where-Object { $_.Code -eq 'SequenceGap' })[0].FirstLine) $(@($r.Mismatches | ForEach-Object { '{0}:{1}>{2}' -f $_.Field, $_.Recorded, $_.Recomputed }) -join ' ')" '行の欠落: 行番号と差'
    # 欠けた行に合わせて summary を作り直しても、欠落は残る。
    $gap = @($good[0..3]) + $good[5..9]
    Assert-Case '欠落した行からの summary' (Invoke-Target $gap (New-Report $gap)) 'INSUFFICIENT' 'SequenceGap'
    Assert-Case '先頭の行の欠落' (Invoke-Target $good[1..9] (New-Report $good[1..9])) 'INSUFFICIENT' 'SequenceGap'
    $twice = @($good[0..4]) + $good[4..9]
    Assert-Case '行の重複' (Invoke-Target $twice (New-Report $twice)) 'INSUFFICIENT' 'SequenceRepeated'
    $broken = @($good[0..3]) + 'x' + $good[5..9]
    Assert-Case '破損行' (Invoke-Target $broken (New-Report $good)) 'INSUFFICIENT' 'CorruptLine SummaryMismatch VerdictMismatch'
    $slept = @($good[0..4]) + @((New-Lines 14)[9..13] | ForEach-Object { $_ })
    for ($i = 5; $i -lt 10; $i++) { $slept[$i] = $slept[$i] -replace '^\{"seq":\d+', "{`"seq`":$($i + 1)" }
    Assert-Case '採取の空白' (Invoke-Target $slept (New-Report $slept)) 'INSUFFICIENT' 'TimeGap'
    $back = @($good)
    $back[5] = $back[5].Replace('T03:30:00.000Z', 'T02:00:00.000Z')
    Assert-Case '時刻の逆行' (Invoke-Target $back (New-Report $back)) 'INSUFFICIENT' 'ClockNotIncreasing TimeGap'
    $partial = @($good)
    $partial[5] = $partial[5].Replace('"ipcError":null', '"ipcError":"x"')
    Assert-Case '途中で失敗した採取' (Invoke-Target $partial (New-Report $partial)) 'INSUFFICIENT' 'PartialIpcFailure'
    foreach ($state in 'Unknown', 'running', 'Running\u0000') {
        $lines = @(New-Lines -State @{ 5 = $state })
        Assert-Case "不明な状態 $state" (Invoke-Target $lines (New-Report $lines)) 'INSUFFICIENT' 'StateUnknown'
    }

    # --- summary の取り違えと不整合 ---
    $other = @($good | ForEach-Object { $_.Replace('"2027-01-02T', '"2027-01-03T') })
    $r = Invoke-Target $good (New-Report $other)
    Assert-Case '別の回の summary（件数は同じ）' $r 'INSUFFICIENT' 'SummaryMismatch'
    Assert-Equal 'FirstObservedUtc LastObservedUtc' (@($r.Mismatches | ForEach-Object { $_.Field }) -join ' ') '別の回の summary: 差のある項目'
    Assert-Equal '2027-01-03T01:00:00.000Z' $r.Mismatches[0].Recorded '別の回の summary: 記録された時刻'
    $error5 = @(New-Lines -State @{ 5 = 'Error' })
    Assert-Case '失敗を隠した summary' (Invoke-Target $error5 (New-Report $good)) 'INSUFFICIENT' 'SummaryMismatch VerdictMismatch' 'ErrorStateObserved'
    $report = New-Report $error5
    $report.Verdict = 'PASS'
    Assert-Case '判定だけの変更' (Invoke-Target $error5 $report) 'INSUFFICIENT' 'VerdictMismatch' 'ErrorStateObserved'
    $edits = [ordered]@{
        'SummaryMismatch 可用性'             = { param($x) $x.Summary.AvailabilityPercent = 99.5 }
        'SummaryMismatch 数値が文字列'       = { param($x) $x.Summary.SampleCount = '10' }
        'SummaryMismatch 真偽値が文字列'     = { param($x) $x.Summary.ErrorStateObserved = 'False' }
        'SummaryMismatch null'               = { param($x) $x.Summary.RestartCount = $null }
        'SummaryMismatch 観測時間'           = { param($x) $x.Summary.ObservedDurationTicks++ }
        'SummaryMismatch 巨大な数値'         = { param($x) $x.Summary.OkSampleCount = 1e300 }
        'SummaryFieldInvalid 件数なし'       = { param($x) $x.Summary.PSObject.Properties.Remove('OkSampleCount') }
        'SummaryFieldInvalid Summary なし'   = { param($x) $x.PSObject.Properties.Remove('Summary') }
        'SummaryFieldInvalid Parameters なし' = { param($x) $x.Parameters = $null }
        'SummaryFieldInvalid 間隔なし'       = { param($x) $x.Parameters.PSObject.Properties.Remove('SampleIntervalSec') }
        'SummaryFieldInvalid 間隔 0'         = { param($x) $x.Parameters.SampleIntervalSec = 0 }
        'SummaryFieldInvalid 時間が文字列'   = { param($x) $x.Parameters.DurationSec = '18000' }
        'SummaryFieldInvalid 再起動の予期'   = { param($x) $x.Parameters.ExpectRestart = 'false' }
        'SummaryFieldInvalid 未知の Verdict' = { param($x) $x.Verdict = 'pass' }
        'SummaryFieldInvalid 早期終了なし'   = { param($x) $x.PSObject.Properties.Remove('EarlyServiceExit') }
        'SummaryFieldInvalid 終了コード'     = { param($x) $x.ServiceExitCode = 'x' }
        'SummaryFieldInvalid 大きい終了コード' = { param($x) $x.ServiceExitCode = 2147483648 }
        'SummaryFieldInvalid 小さい終了コード' = { param($x) $x.ServiceExitCode = -2147483649 }
        'SummaryFieldInvalid pid 0'          = { param($x) $x.Parameters.ServicePid = 0 }
        'SummaryFieldInvalid 負の pid'       = { param($x) $x.Parameters.ServicePid = -1 }
        'SummaryFieldInvalid 大きい pid'     = { param($x) $x.Parameters.ServicePid = 2147483648 }
        'SummaryFieldInvalid pid が文字列'   = { param($x) $x.Parameters.ServicePid = '4321' }
        'SummaryFieldInvalid 成果物名なし'   = { param($x) $x.Artifacts.Samples = $null }
        'SummaryFieldInvalid pid なし'       = { param($x) $x.Parameters.PSObject.Properties.Remove('ServicePid') }
        'ArtifactNameMismatch 別の samples'  = { param($x) $x.Artifacts.Samples += '_2' }
        'ArtifactNameMismatch 別の summary'  = { param($x) $x.Artifacts.Summary = 'longrun_summary_20270102-100000_2.json' }
        'ServicePidMismatch 別のプロセス'    = { param($x) $x.Parameters.ServicePid = 1 }
        'ParametersNotB1 短い観測'           = { param($x) $x.Parameters.DurationSec = 17999 }
        'ParametersNotB1 低い下限'           = { param($x) $x.Parameters.MinAvailabilityPercent = 98.9 }
        'ParametersNotB1 pid を指定しない'   = { param($x) $x.Parameters.ServicePid = $null }
        'ParametersNotB1 managed'            = { param($x) $x.Mode = 'managed' }
    }
    foreach ($name in $edits.Keys) {
        $report = New-Report $good
        & $edits[$name] $report
        Assert-Case $name (Invoke-Target $good $report) 'INSUFFICIENT' $name.Split(' ')[0]
    }
    # managed の終了コードは採取側の判定で Int32 に変換される。
    foreach ($case in @(@(2147483648, 'ParametersNotB1 SummaryFieldInvalid'), @(0, 'ParametersNotB1'), @(-1, 'ParametersNotB1 VerdictMismatch'))) {
        $report = New-Report $good
        $report.Mode = 'managed'
        $report.ServiceExitCode = $case[0]
        Assert-Case "managed の終了コード $($case[0])" (Invoke-Target $good $report) 'INSUFFICIENT' $case[1]
    }
    $zero = @(New-Lines -ProcessId 0)
    $report = New-Report $zero
    $report.Parameters.ServicePid = 0
    Assert-Case 'summary と全行の pid が 0' (Invoke-Target $zero $report) 'INSUFFICIENT' 'SummaryFieldInvalid'
    foreach ($value in '"4321"', '4321.0', 'true', 'null', '[4321]', '4322') {
        $lines = @($good | ForEach-Object { $_.Replace('"pid":4321', '"pid":' + $value) })
        # 採取側の関数でも読めない値は破損行になる。
        $codes = if ($value -ceq '[4321]') { 'CorruptLine NoIpcSuccess ObservationTooShort SummaryMismatch TailMissing VerdictMismatch' } else { 'ServicePidMismatch' }
        Assert-Case "行の pid が $value" (Invoke-Target $lines (New-Report $good)) 'INSUFFICIENT' $codes
    }
    $restarted = @(New-Lines -RestartAt 6)
    Assert-Case '再起動を予期した観測' (Invoke-Target $restarted (New-Report $restarted -Restart)) 'INSUFFICIENT' 'ParametersNotB1'
    $text = New-Report $good | ConvertTo-Json -Depth 10
    foreach ($case in @(@('途中で切れた summary', $text.Substring(0, 300)), @('キーの重複', $text.Insert(1, '"Verdict":"FAIL",')), @('オブジェクトではない', '[]'))) {
        Assert-Case $case[0] (Invoke-Target $good $case[1]) 'INSUFFICIENT' 'SummaryUnreadable'
    }

    # --- Status に影響しないもの ---
    $report = New-Report $good
    $report.Summary.MemoryGrowthMBPerHour = 12345
    $r = Invoke-Target $good $report
    Assert-Case 'メモリ傾向の不一致は参考' $r 'CONDITIONS_MET'
    Assert-Equal 'False' $r.MemoryTrend.MatchesSummary 'メモリ傾向の不一致を出力する'
    $report = New-Report $good
    $report.Summary.PSObject.Properties.Remove('ObservedDurationTicks')
    Assert-Case 'VELO-142 より前の summary' (Invoke-Target $good $report) 'CONDITIONS_MET'

    # --- 実際の observe-longrun.ps1 が保存した summary。採取したサンプルを合成の行に置き換え、
    #     長さに関する引数だけを、保存の直前に B1 の値へ書き換える ---
    $observe = {
        param($Script, $Dir, $Text, $ProcessId)
        function ConvertTo-Json {
            param([Parameter(ValueFromPipeline = $true)]$InputObject, [switch]$Compress, [int]$Depth = 2)
            process {
                if ($InputObject.PSObject.Properties['ipcOk']) { return $(if ($InputObject.seq -eq 1) { $Text } else { '' }) }
                $InputObject.Parameters.DurationSec = [double]18000
                $InputObject.Parameters.SampleIntervalSec = 1800
                Microsoft.PowerShell.Utility\ConvertTo-Json -InputObject $InputObject -Compress:$Compress -Depth $Depth
            }
        }
        & $Script -Attach -PipeName 'velocix-test-velo329' -ServicePid $ProcessId -DurationSec 10 -SampleIntervalSec 10 `
            -ConnectTimeoutMs 500 -OutputDir $Dir 3>$null 6>$null | Out-Null
    }
    $realDir = Join-Path $tempDir 'real'
    $text = @(New-Lines -ProcessId $PID) -join "`n"
    & $observe (Join-Path $scripts 'observe-longrun.ps1') $realDir $text $PID
    $r = Invoke-Saved (Get-ChildItem -LiteralPath $realDir -Filter 'longrun_samples_*').FullName (Get-ChildItem -LiteralPath $realDir -Filter 'longrun_summary_*').FullName
    Assert-Case '実際のスクリプトが保存した summary' $r 'CONDITIONS_MET'
    Assert-Equal 'True' $r.MemoryTrend.MatchesSummary '実際のスクリプトが保存した summary: メモリ傾向'

    # --- 製品との対応、実行できない入力、文字コード ---
    $enum = [regex]::Match([System.IO.File]::ReadAllText((Join-Path (Split-Path -Parent $scripts) 'src/MultiLAN.Core/Ipc/IpcMessages.cs')), 'enum IpcServiceState\s*\{([^}]*)\}').Groups[1].Value
    $members = @([regex]::Matches($enum, '(?m)^\s*(\w+),') | ForEach-Object { $_.Groups[1].Value })
    $listed = [regex]::Match([System.IO.File]::ReadAllText($target), "(?m)^\`$serviceStates = (.+)$").Groups[1].Value.Trim()
    Assert-Equal "'$($members -join "', '")'" $listed '製品の IpcServiceState と同じ状態'
    foreach ($case in @(@('samples がない', (Join-Path $tempDir 'none'), $summaryPath), @('summary がない', $samplesPath, (Join-Path $tempDir 'none')), @('ディレクトリ', $tempDir, $summaryPath))) {
        $threw = $false
        try { [void](Invoke-Saved $case[1] $case[2]) } catch { $threw = $true }
        Assert-Equal 'True' $threw "$($case[0]) → エラー"
    }
    # 5.1 が UTF-8 として読む条件（Test-LongRunPs51Compat.ps1 と同じ。VELO-123）。
    foreach ($path in $target, $PSCommandPath) {
        Assert-Equal 'EF-BB-BF' ([BitConverter]::ToString([System.IO.File]::ReadAllBytes($path), 0, 3)) "$(Split-Path -Leaf $path) は UTF-8 BOM で始まる"
    }
}
finally { Remove-Item -LiteralPath $tempDir -Recurse -Force }

Write-Host ("結果: {0} 項目中 {1} 合格 / {2} 失敗" -f ($script:Pass + $script:Fail), $script:Pass, $script:Fail)
if ($script:Fail -gt 0) { exit 1 }
exit 0
