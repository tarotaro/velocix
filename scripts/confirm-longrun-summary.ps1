<#
.SYNOPSIS
    VELOCIX — B1（長時間運転）の保存済み samples JSONL を再集計し、summary JSON と照合する（VELO-329）

.DESCRIPTION
    observe-longrun.ps1 が保存した同じ回の samples JSONL と summary JSON を読み、有効サンプル数、観測時間、
    IPC 可用性、Error 状態、再起動を採取時と同じ関数で再集計して、summary の値と照合する。
    ファイルを読むだけで、採取、通信、サービス操作、設定変更は行わない。B1 の合否は判定しない
    （B1Verdict は常に NOT_EVALUATED）。

    Status（INSUFFICIENT を優先する）:
      CONDITIONS_MET    証跡に不足がなく、summary と一致し、受入ランブック §6 の B1 の数値条件に反するものがない
      FAILURE_OBSERVED  証跡に不足がなく、summary と一致し、条件に反する事象を観測した（ObservedFailures）
      INSUFFICIENT      証跡の不足、破損、不一致がある（Reasons）。読めた範囲で見つかった事象は
                        ObservedFailures に残すが、観測全体の結果とは確定しない

    Reasons の Code。FirstLine は samples の最初の該当行:
      samples の不足
        CorruptLine          UTF-8 または JSON として不正、キーが重複、または採取形式と異なる
        SequenceGap          seq が飛んでいる（行の欠落。先頭が 1 でない場合を含む）
        SequenceRepeated     seq がそれまでの最大値以下（行の重複、並べ替え、ファイルの連結）
        TimeGap              直前のサンプルとの間隔が、予定より 1 採取間隔を超えて長い（PC のスリープ、長い IPC 待ちなど）
        ClockNotIncreasing   時刻が直前のサンプルより後になっていない
        PartialIpcFailure    IPC 採取の途中で失敗したのに、ipcOk が true（採取側の集計では成功に数える）
        StateUnknown         サービスの状態が製品にない値
        NoIpcSuccess         IPC に成功したサンプルがなく、Error 状態と再起動を確認できない
        ObservationTooShort  観測時間が、DurationSec から求めた採取側の下限より短い
        TailMissing          DurationSec と SampleIntervalSec から予定される最後のサンプルまで届いていない
                             （途中終了、末尾の行の欠落、最後の採取の長い IPC 待ち、時計の変更）
      summary の不足、samples との不一致
        SummaryUnreadable    JSON のオブジェクトとして読めない（中断した観測では 0 バイトになる）
        SummaryFieldInvalid  照合に必要な項目がない、または型や値が不正
        ParametersNotB1      採取条件が B1 と違う（DurationSec 18000 以上、MinAvailabilityPercent 99 以上、
                             ExpectRestart なし、attach モード、ServicePid あり）
        ArtifactNameMismatch summary の Artifacts にあるファイル名が、指定したファイルと違う
        ServicePidMismatch   サンプルの pid が summary の ServicePid と違うか整数ではない、またはプロセスを追跡していない
        SummaryMismatch      再集計した値が summary と違う（Mismatches）。別の回の summary、末尾の行の欠落、変更の疑い
        VerdictMismatch      再集計した値に採取側の判定を適用した結果が、summary の Verdict と違う

    ObservedFailures の Code:
      AvailabilityBelowMinimum  IPC 可用性が MinAvailabilityPercent（99 未満なら 99）に届かない。丸めずに件数で比べる
      ErrorStateObserved        サービスの Error 状態を観測した
      UnexpectedRestart         uptime が減った
      ProcessGone               観測対象のサービスプロセスが消失した（採取側の判定には含まれない）
      EarlyServiceExit          summary に、サービスが観測中に終了したと記録されている

    メモリ傾向（MemoryTrend）は参考値で、summary と違っていても Status に影響しない。

    限界:
      - 実機の Windows Service を観測したこと、サービスログを保存したこと、ファイルが変更されていないことは
        確認できない。B1 の受入には、実施記録とサービスログの確認が別に必要。
      - サンプルの間に起きて元に戻った状態の変化は記録されない。
      - summary の Checks と Notes、events と intervals の CSV は照合しない。単体の検査は validate-artifacts.ps1 で行う。

.PARAMETER SamplesPath
    保存済みの longrun_samples_<stamp>.jsonl。採取時のファイル名のまま渡す。ワイルドカードは展開しない。

.PARAMETER SummaryPath
    同じ回の longrun_summary_<stamp>.json。採取時のファイル名のまま渡す。

.EXAMPLE
    .\scripts\confirm-longrun-summary.ps1 `
        -SamplesPath .\artifacts\longrun\longrun_samples_20270102-090000.jsonl `
        -SummaryPath .\artifacts\longrun\longrun_summary_20270102-090000.json | ConvertTo-Json -Depth 4

.NOTES
    終了コード: 0 = CONDITIONS_MET / 1 = 実行できない / 2 = INSUFFICIENT / 3 = FAILURE_OBSERVED。
    PowerShell 5.1 以上。エンコーディング: UTF-8 (BOM 付き) / LF。
    テスト: scripts/tests/Test-ConfirmLongRunSummary.ps1（合成データのみ）。
#>

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$SamplesPath,
    [Parameter(Mandatory = $true)][string]$SummaryPath
)

$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'lib/VelocixLongRun.ps1')
. (Join-Path $PSScriptRoot 'lib/VelocixSampleReader.ps1')

# 受入ランブック §6 の B1。
$b1MinDurationSec = 18000
$b1MinAvailabilityPercent = 99

# IpcServiceState（src/MultiLAN.Core/Ipc/IpcMessages.cs）と同じ値。
$serviceStates = 'Starting', 'Running', 'Stopping', 'Stopped', 'Error'

$comparedFields = 'SampleCount', 'OkSampleCount', 'FailedSampleCount', 'AvailabilityPercent', 'FirstObservedUtc', 'LastObservedUtc',
    'ObservedDurationSec', 'ObservedDurationTicks', 'IpcGapCount', 'LongestGapSec', 'StatesObserved', 'FinalState', 'ErrorStateObserved',
    'RestartCount', 'UptimeFirstSeconds', 'UptimeLastSeconds', 'TimestampRegressionCount'
$memoryFields = 'MemoryWorkingSetFirstMB', 'MemoryWorkingSetLastMB', 'MemoryWorkingSetMinMB', 'MemoryWorkingSetMaxMB',
    'MemoryWorkingSetAvgMB', 'MemoryGrowthMBPerHour'

$reasons = [ordered]@{}
$failures = New-Object System.Collections.ArrayList

function Add-Reason {
    param([string]$Code, [string]$Detail, $Line = $null)
    if (-not $reasons.Contains($Code)) {
        $reasons[$Code] = [PSCustomObject][ordered]@{ Code = $Code; Count = 0; FirstLine = $Line; Detail = $Detail }
    }
    $reasons[$Code].Count++
}
function Add-Failure {
    param([string]$Code, [string]$Detail)
    [void]$failures.Add([PSCustomObject][ordered]@{ Code = $Code; Detail = $Detail })
}

function Get-EvidenceFile {
    param([string]$Path)
    $item = Get-Item -LiteralPath $Path
    if ($item -isnot [System.IO.FileInfo]) { throw "ファイルではありません: $Path" }
    $bytes = [System.IO.File]::ReadAllBytes($item.FullName)
    return [PSCustomObject]@{
        Name = $item.Name; Path = $item.FullName; Bytes = $bytes
        Sha256 = (Get-FileHash -InputStream ([System.IO.MemoryStream]::new($bytes)) -Algorithm SHA256).Hash
    }
}

function Test-Number {
    param($Value)
    return ((Test-JsonInteger $Value) -or $Value -is [double] -or $Value -is [decimal])
}

# 採取側の PID と終了コードは Int32。
function Test-Int32 {
    param($Value, [int]$Min = [int]::MinValue)
    return ((Test-JsonInteger $Value) -and $Value -ge $Min -and $Value -le [int]::MaxValue)
}

# summary の項目を返す。ない場合や Test を満たさない場合は理由を記録し、$null を返す。
function Get-SummaryField {
    param($Object, [string]$Name, [scriptblock]$Test)
    $value = $null
    $property = if ($Object -is [System.Management.Automation.PSCustomObject]) { $Object.PSObject.Properties[$Name] }
    if ($null -ne $property) { $value = $property.Value }
    if ($null -ne $value -and (& $Test $value)) { return $value }
    Add-Reason SummaryFieldInvalid "$Name がないか、型や値が不正"
}

# 型も含めて比べる。pwsh 7 の ConvertFrom-Json は時刻を DateTime に、5.1 は小数を decimal に変える。
function Test-SameValue {
    param($Recorded, $Recomputed)
    if ($null -eq $Recorded -or $null -eq $Recomputed) { return ($null -eq $Recorded -and $null -eq $Recomputed) }
    if ($Recomputed -is [bool]) { return ($Recorded -is [bool] -and $Recorded -eq $Recomputed) }
    if ($Recomputed -is [string]) {
        if ($Recorded -is [DateTime] -and $Recorded.Kind -eq [DateTimeKind]::Utc) { $Recorded = Format-LongRunUtc $Recorded }
        return ($Recorded -is [string] -and [string]::Equals($Recorded, $Recomputed, [StringComparison]::Ordinal))
    }
    if (-not (Test-Number $Recorded)) { return $false }
    try { return ([decimal]$Recorded -eq [decimal]$Recomputed) } catch { return $false }   # decimal の範囲外
}

$samplesFile = Get-EvidenceFile $SamplesPath
$summaryFile = Get-EvidenceFile $SummaryPath

# --- summary の読み取り ---
$report = $null
try {
    $text = (New-Object System.Text.UTF8Encoding($false, $true)).GetString($summaryFile.Bytes).TrimStart([char]0xFEFF)
    Assert-StrictJsonObject $text
    $report = $text | ConvertFrom-Json
}
catch { Add-Reason SummaryUnreadable $_.Exception.Message }

$recorded = $null
$recordedVerdict = $null
$mode = $null; $early = $null; $durationSec = $null; $intervalSec = $null; $expectRestart = $null; $minAvailability = $null; $servicePid = $null
if ($null -ne $report) {
    $isObject = { param($v) $v -is [System.Management.Automation.PSCustomObject] }
    $isBool = { param($v) $v -is [bool] }
    $isText = { param($v) $v -is [string] -and $v }
    $recordedVerdict = Get-SummaryField $report 'Verdict' { param($v) $v -is [string] -and $v -cin 'PASS', 'FAIL' }
    $mode = Get-SummaryField $report 'Mode' { param($v) $v -is [string] -and $v -cin 'managed', 'attach' }
    $early = Get-SummaryField $report 'EarlyServiceExit' $isBool
    $recorded = Get-SummaryField $report 'Summary' $isObject
    $parameters = Get-SummaryField $report 'Parameters' $isObject
    $artifacts = Get-SummaryField $report 'Artifacts' $isObject

    if ($null -ne $parameters) {
        # 範囲は observe-longrun.ps1 の引数と同じ。
        $durationSec = Get-SummaryField $parameters 'DurationSec' { param($v) (Test-Number $v) -and $v -ge 10 -and $v -le 604800 }
        $intervalSec = Get-SummaryField $parameters 'SampleIntervalSec' { param($v) (Test-JsonInteger $v) -and $v -ge 1 -and $v -le 3600 }
        $minAvailability = Get-SummaryField $parameters 'MinAvailabilityPercent' { param($v) (Test-Number $v) -and $v -ge 1 -and $v -le 100 }
        $expectRestart = Get-SummaryField $parameters 'ExpectRestart' $isBool

        if ($null -ne $durationSec -and $durationSec -lt $b1MinDurationSec) { Add-Reason ParametersNotB1 "DurationSec が $durationSec（$b1MinDurationSec 以上が必要）" }
        if ($null -ne $minAvailability -and $minAvailability -lt $b1MinAvailabilityPercent) { Add-Reason ParametersNotB1 "MinAvailabilityPercent が $minAvailability（$b1MinAvailabilityPercent 以上が必要）" }
        if ($expectRestart) { Add-Reason ParametersNotB1 '再起動を予期する観測（ExpectRestart）' }
        if ($null -eq $parameters.PSObject.Properties['ServicePid']) { Add-Reason SummaryFieldInvalid 'ServicePid がない' }
        elseif ($null -eq $parameters.ServicePid) { Add-Reason ParametersNotB1 'ServicePid の指定がなく、プロセスを追跡していない' }
        elseif (-not (Test-Int32 $parameters.ServicePid 1)) { Add-Reason SummaryFieldInvalid 'ServicePid が正の Int32 ではない' }
        else { $servicePid = $parameters.ServicePid }
    }
    $exitCode = $report.ServiceExitCode
    if ($null -ne $exitCode -and -not (Test-Int32 $exitCode)) { Add-Reason SummaryFieldInvalid 'ServiceExitCode が Int32 ではない'; $exitCode = $null }
    if ($mode -ceq 'managed') { Add-Reason ParametersNotB1 'スクリプトが起動したサービスの観測（managed モード）' }

    if ($null -ne $artifacts) {
        foreach ($pair in @(@('Samples', $samplesFile), @('Summary', $summaryFile))) {
            $path = Get-SummaryField $artifacts $pair[0] $isText
            if ($null -eq $path) { continue }
            $name = ($path -split '[\\/]')[-1]
            if ($name -ne $pair[1].Name) { Add-Reason ArtifactNameMismatch "Artifacts.$($pair[0]) は $name、指定は $($pair[1].Name)" }
        }
    }
}

# --- samples の再集計 ---
$entries = @(Read-LongRunSampleEntries $samplesFile.Bytes)
Add-ContinuityCodes $entries $(if ($null -ne $intervalSec) { $intervalSec } else { [int]::MaxValue })
$gone = @()
foreach ($entry in $entries) {
    $sample = $entry.Sample
    foreach ($code in @($entry.Unusable) + @($entry.Breaks)) {
        # IPC 失敗は可用性として、再起動とプロセスの消失は観測した事象として、下で扱う。
        if ($code -and $code -cnotin 'IpcFailed', 'ProcessGone', 'UptimeReset') { Add-Reason $code "$($entry.Line) 行目" $entry.Line }
    }
    if ($null -eq $sample) { continue }
    if ($sample.ProcessAlive -eq $false) { $gone += $sample }
    if ($sample.IpcOk) {
        if ($entry.IpcFailed) { Add-Reason PartialIpcFailure "$($sample.IpcError)" $entry.Line }
        # -cnotcontains は NUL などの不可視文字を無視するため、序数で比べる。
        if ([Array]::IndexOf($serviceStates, $sample.State) -lt 0) { Add-Reason StateUnknown "状態: $($sample.State)" $entry.Line }
    }
    if ($null -ne $servicePid -and ($null -eq $sample.ProcessAlive -or ($sample.ProcessAlive -and -not ((Test-JsonInteger $entry.RawPid) -and $entry.RawPid -eq $servicePid)))) {
        Add-Reason ServicePidMismatch "summary は $servicePid、サンプルは $(if ($null -eq $entry.RawPid) { 'なし' } else { ConvertTo-Json -InputObject $entry.RawPid -Compress })" $entry.Line
    }
}

$samples = @($entries | Where-Object { $null -ne $_.Sample } | ForEach-Object { $_.Sample })
$events = @(Get-LongRunEvents -Samples $samples -ExpectRestart:([bool]$expectRestart))
$observed = Get-LongRunSummary -Samples $samples -Events $events
if ($observed.OkSampleCount -eq 0) { Add-Reason NoIpcSuccess "読めたサンプル $($samples.Count) 件" }

# --- summary との照合 ---
$mismatches = @()
$memoryMatches = $null
if ($null -ne $recorded) {
    $missing = @()
    foreach ($name in $comparedFields) {
        $property = $recorded.PSObject.Properties[$name]
        if ($null -eq $property) {
            # VELO-142 より前の summary にはない。同じ精度の先頭と末尾の時刻を照合している。
            if ($name -cne 'ObservedDurationTicks') { $missing += $name }
            continue
        }
        if (Test-SameValue $property.Value $observed.$name) { continue }
        $shown = if ($property.Value -is [DateTime]) { Format-LongRunUtc $property.Value } else { $property.Value }
        $mismatches += [PSCustomObject][ordered]@{ Field = $name; Recorded = $shown; Recomputed = $observed.$name }
    }
    if ($missing.Count) { Add-Reason SummaryFieldInvalid "Summary にない項目: $($missing -join ', ')" }
    if ($mismatches.Count) { Add-Reason SummaryMismatch (@($mismatches | ForEach-Object { $_.Field }) -join ', ') }
    $memoryMatches = @($memoryFields | Where-Object {
            $property = $recorded.PSObject.Properties[$_]
            $null -eq $property -or -not (Test-SameValue $property.Value $observed.$_)
        }).Count -eq 0
}

$recomputedVerdict = $null
$minObservedSec = $null
$expectedCount = $null
if ($null -ne $durationSec -and $null -ne $intervalSec) {
    $minObservedSec = Get-LongRunMinObservedSec -DurationSec $durationSec -SampleIntervalSec $intervalSec
    $ticks = Get-LongRunObservedTicks -Summary $observed
    if (-not (Test-LongRunObservedDuration -Ticks $ticks -MinSec $minObservedSec)) {
        Add-Reason ObservationTooShort "観測 $($observed.ObservedDurationSec) 秒、下限 $minObservedSec 秒"
    }
    # 採取側の下限は大幅な不足だけを調べるため、予定した最後のサンプルまであることを別に確かめる。
    # seq k は (k - 1) x 間隔 秒以後、DurationSec より前に始まる。最後の予定から終了までが 0.1 秒以下なら求めない。
    $expectedCount = [int][Math]::Ceiling(([decimal]$durationSec - 0.1) / $intervalSec)
    $lastSeq = [int]($samples | Measure-Object -Property Seq -Maximum).Maximum
    # 時刻は、読めた最初のサンプルから数え、PC の時計の補正を見込んで半間隔（10 秒以上）の差を許す。
    $firstSeq = if ($samples.Count) { $samples[0].Seq } else { 1 }
    $minTailSec = ($expectedCount - $firstSeq) * $intervalSec - [Math]::Max($intervalSec / 2, 10)
    if ($lastSeq -lt $expectedCount -or -not (Test-LongRunObservedDuration -Ticks $ticks -MinSec $minTailSec)) {
        Add-Reason TailMissing "最後の seq は $lastSeq（$($observed.ObservedDurationSec) 秒）、予定は $expectedCount（$(($expectedCount - 1) * $intervalSec) 秒）"
    }
    if ($null -ne $minAvailability -and $null -ne $expectRestart -and $null -ne $mode -and $null -ne $early) {
        $corrupt = @($entries | Where-Object { $null -eq $_.Sample } | ForEach-Object { "$($_.Line) 行目" })
        $recomputedVerdict = (Get-LongRunVerdict -Summary $observed -ExpectRestart:$expectRestart -MinAvailabilityPercent $minAvailability `
                -ManagedMode ($mode -ceq 'managed') -ManagedExitCode $exitCode -ParseErrors $corrupt `
                -MinObservedDurationSec $minObservedSec -EarlyServiceExit $early).Verdict
        if ($null -ne $recordedVerdict -and $recordedVerdict -cne $recomputedVerdict) {
            Add-Reason VerdictMismatch "summary は $recordedVerdict、再集計では $recomputedVerdict"
        }
    }
}

# --- 観測した事象 ---
$requiredPercent = if ($minAvailability -gt $b1MinAvailabilityPercent) { $minAvailability } else { $b1MinAvailabilityPercent }
if ($samples.Count -and -not (Test-LongRunAvailability -OkCount $observed.OkSampleCount -SampleCount $samples.Count -MinPercent $requiredPercent)) {
    Add-Failure AvailabilityBelowMinimum "成功 $($observed.OkSampleCount) / 全 $($samples.Count)、下限 $requiredPercent %"
}
if ($observed.ErrorStateObserved) {
    $first = @($samples | Where-Object { $_.IpcOk -and $_.State -eq 'Error' })[0]
    Add-Failure ErrorStateObserved "最初の観測: $(Format-LongRunUtc $first.TimestampUtc)（seq $($first.Seq)）"
}
if (-not $expectRestart) {
    $restarts = @($events | Where-Object { $_.Type -eq 'uptime-reset' })
    if ($restarts.Count) { Add-Failure UnexpectedRestart "$($restarts.Count) 回、最初の観測: $($restarts[0].TimestampUtc)" }
    if ($gone.Count) { Add-Failure ProcessGone "$($gone.Count) サンプル、最初の観測: $(Format-LongRunUtc $gone[0].TimestampUtc)（seq $($gone[0].Seq)）" }
}
if ($early) { Add-Failure EarlyServiceExit 'summary の EarlyServiceExit が true' }

# --- 出力 ---
$status = if ($reasons.Count) { 'INSUFFICIENT' } elseif ($failures.Count) { 'FAILURE_OBSERVED' } else { 'CONDITIONS_MET' }

$memory = [ordered]@{ MatchesSummary = $memoryMatches; SampleCount = @($samples | Where-Object { $null -ne $_.WorkingSetMB }).Count }
foreach ($name in $memoryFields) { $memory[$name] = $observed.$name }

[PSCustomObject][ordered]@{
    Status            = $status
    B1Verdict         = 'NOT_EVALUATED'
    Reasons           = @($reasons.Values)
    ObservedFailures  = @($failures)
    Mismatches        = $mismatches
    RecordedVerdict   = $recordedVerdict
    RecomputedVerdict = $recomputedVerdict
    LineCount         = $entries.Count
    ExpectedSamples   = $expectedCount
    MinObservedSec    = $minObservedSec
    Recomputed        = $observed | Select-Object -Property $comparedFields
    MemoryTrend       = [PSCustomObject]$memory
    SamplesPath       = $samplesFile.Path
    SamplesSha256     = $samplesFile.Sha256
    SummaryPath       = $summaryFile.Path
    SummarySha256     = $summaryFile.Sha256
}

exit @{ CONDITIONS_MET = 0; INSUFFICIENT = 2; FAILURE_OBSERVED = 3 }[$status]
