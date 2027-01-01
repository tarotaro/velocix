<#
.SYNOPSIS
    VELOCIX — B3（サービス再起動 / 復旧）の保存済み証跡を、受入ランブック §6.1 の判定と照合する（VELO-321）

.DESCRIPTION
    observe-longrun.ps1 の summary JSON と samples JSONL、measure-restart-recovery.ps1 の復帰レポート JSON を
    読み、1 回の観測（B3-a または B3-b）を照合する。ファイルを読むだけで、サービス操作、通信、設定変更は行わない。
    B3 の合否は判定しない（B3Verdict は常に NOT_EVALUATED）。

    Status:
      MATCHED       ファイルで確かめられる条件（下の 0〜4）をすべて満たす。B3 の PASS ではない。
                    OperatorChecks を担当者が確認するまで、この観測は PASS にならない
      FAIL          §6.1 の条件に反する証拠がある（他に照合不能の条件があっても FAIL）
      INCONCLUSIVE  照合できない条件がある。または、3 つのファイルを同じ観測と対応付けられない
                    （この場合は見つかった違反も Reasons に残すが、FAIL とは確定しない）

    Conditions の Id（1〜5 は §6.1「判定」の番号）:
      0  3 つのファイルが読め、同じ観測のものとして矛盾がない
      1  ハーネスが PASS で、Parameters が §6.1 の値と一致する。サンプルから再計算しても PASS になる
      2  復帰時間が期限以内で、SCM でも確認している
      3  RestartCount = 1、FinalState = Running
      4  IPC 失敗サンプルがすべて OperatedAtUtc から RecoveredAtUtc まで（両端を含む）にある
      5  担当者の確認（入力からは立証できないため、常に OPERATOR）

    条件 4 の時刻: サンプルの timestampUtc は採取を始めた時刻で、終わった時刻は記録されない。採取は 1 件ずつ
    順に行うので、次のように扱う（FailedSamples の Placement）。
      InWindow   区間内に採取を始めた
      InFlight   操作前に始めたが、ipcError にある IPC 読み書きの待ち時間（ミリ秒）から、操作時も採取中だったと
                 確かめられる。§6.1 の例外として区間内とみなす
      Ambiguous  操作前の最後のサンプルで、操作時に採取中だったか分からない（照合不能）
      Before     操作前に次のサンプルが始まっているので、操作前に終わっている（違反）
      After      復帰後に始めた（違反）
      Unknown    位置が決まらない。区間の端の時刻がないか信用できない、サンプルに欠けや時刻の矛盾がある、
                 または復帰レポートを同じ観測や再起動と対応付けられない
    時刻はすべてミリ秒に切り捨てて保存されているため、1 ミリ秒未満の前後は区別できない。

    同じ観測かどうかは、記録されたファイル名、サンプルからの再計算と summary の一致、サービスの pid、
    操作と再起動の時刻から調べる。復帰レポートには観測の ID、PC 名、サービス名、パイプ名がないため、矛盾が
    ないことまでしか言えない（出力の Limitations）。

.PARAMETER SummaryPath
    保存済みの longrun_summary_<stamp>.json。

.PARAMETER SamplesPath
    同じ回の longrun_samples_<stamp>.jsonl（summary の Artifacts.Samples にある名前のまま渡す）。

.PARAMETER RecoveryPath
    同じ回の restart_recovery_<シナリオ>_<stamp>.json。シナリオはこのファイルの値を使う。

.EXAMPLE
    .\scripts\confirm-restart-evidence.ps1 `
        -SummaryPath  .\artifacts\longrun\longrun_summary_20270102-090000.json `
        -SamplesPath  .\artifacts\longrun\longrun_samples_20270102-090000.jsonl `
        -RecoveryPath .\artifacts\longrun\restart_recovery_B3-a_20270102-090312.json | ConvertTo-Json -Depth 4

.NOTES
    終了コード: 0 = MATCHED / 1 = 実行できない / 2 = INCONCLUSIVE / 3 = FAIL。
    PowerShell 5.1 以上。エンコーディング: UTF-8 (BOM 付き) / LF。
    テスト: scripts/tests/Test-ConfirmRestartEvidence.ps1（合成データのみ）。
#>

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$SummaryPath,
    [Parameter(Mandatory = $true)][string]$SamplesPath,
    [Parameter(Mandatory = $true)][string]$RecoveryPath
)

$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'lib/VelocixLongRun.ps1')

# §6.1 の固定値（B3 以外には使わない）。期限は Get-RestartRecoveryVerdict の値を使う。
$durationSec = 600
$intervalSec = 10
$minAvailability = @{ 'B3-a' = 93; 'B3-b' = 83 }
$pipeName = 'MultiLAN.Ipc.v1'
# observe-longrun.ps1 と同じ式: max(要求 / 2, 要求 - max(2 x 間隔, 120))
$minObservedSec = [Math]::Max($durationSec / 2, $durationSec - [Math]::Max(2 * $intervalSec, 120))

$reasons = New-Object System.Collections.ArrayList
$evaluated = @{}      # 最後まで調べた条件だけを OK にする
$script:unlinked = $false

function Add-Reason {
    param([int]$Condition, [ValidateSet('FAIL', 'INCONCLUSIVE')][string]$Kind, [string]$Code, [string]$Message)
    [void]$reasons.Add([PSCustomObject][ordered]@{ Condition = $Condition; Kind = $Kind; Code = $Code; Message = $Message })
}
function Add-Unlinked {
    param([string]$Code, [string]$Message)
    $script:unlinked = $true
    Add-Reason 0 INCONCLUSIVE $Code $Message
}

# 読み書きの時間切れのメッセージにある待ち時間から、採取が少なくとも続いていた時刻を返す（なければ $null）。
# タイマーの誤差を見込み、100 ミリ秒短く数える。
# lib/VelocixIpc.ps1 のクライアントが待った場合の形式だけを受け入れる。サービスが返したエラーなどに同じ文言が
# 含まれていても、クライアントが待った証拠にはならない。
$timeoutPattern = "\A$([regex]::Escape($pipeName)) '(?:status|nics|statistics)' " +
    '(?:レスポンス(?:ヘッダ|ボディ): (?<ms>\d{1,6}) ms 以内に応答がありませんでした（必要 \d+ バイト中 \d+ バイト読み取り済み）。' +
    '|リクエスト(?:ヘッダ|ボディ): (?<ms>\d{1,6}) ms 以内に応答がありませんでした（必要 \d+ バイト中 \d+ バイト書き込み済み — )'
function Get-EarliestEnd {
    param($Sample)
    if ($Sample.IpcOk -or "$($Sample.IpcError)" -cnotmatch $timeoutPattern) { return $null }
    return $Sample.TimestampUtc.AddMilliseconds([int]$Matches['ms'] - 100)
}

function Get-EvidenceFile {
    param([string]$Path)
    $item = Get-Item -LiteralPath $Path
    if ($item -isnot [System.IO.FileInfo]) { throw "ファイルではありません: $Path" }
    return $item
}
function Read-JsonObject {
    param($File)
    try { $value = Get-Content -LiteralPath $File.FullName -Raw -Encoding UTF8 | ConvertFrom-Json }
    catch { return $null }
    if ($value -is [System.Management.Automation.PSCustomObject]) { return $value }
    return $null
}
function Test-Integer { param($Value) return ($Value -is [int] -or $Value -is [long]) }
function Test-Number {
    param($Value)
    return ((Test-Integer $Value) -or $Value -is [double] -or $Value -is [decimal])
}
# 「Z」付きの UTC だけを受け入れる。pwsh 7 の ConvertFrom-Json は DateTime、5.1 は文字列を返す。
function ConvertTo-Utc {
    param($Value)
    if ($Value -is [DateTime]) {
        if ($Value.Kind -eq [DateTimeKind]::Utc) { return $Value }
        return $null
    }
    $parsed = [DateTimeOffset]::MinValue
    if ($Value -is [string] -and $Value -cmatch '\A\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d{1,7})?Z\z' -and
        [DateTimeOffset]::TryParse($Value, [Globalization.CultureInfo]::InvariantCulture,
            [Globalization.DateTimeStyles]::RoundtripKind, [ref]$parsed)) { return $parsed.UtcDateTime }
    return $null
}

$summaryFile = Get-EvidenceFile $SummaryPath
$samplesFile = Get-EvidenceFile $SamplesPath
$recoveryFile = Get-EvidenceFile $RecoveryPath

# ---------------------------------------------------------------------------
# 読み取り
# ---------------------------------------------------------------------------

$report = Read-JsonObject $summaryFile
$summary = $null
if ($null -eq $report) {
    Add-Unlinked SummaryUnreadable 'summary を JSON として読めない（中断した観測では 0 バイトになる）'
}
elseif ($report.Summary -isnot [System.Management.Automation.PSCustomObject] -or
    $report.Parameters -isnot [System.Management.Automation.PSCustomObject]) {
    Add-Unlinked SummaryIncomplete 'summary に Summary または Parameters がない'
    $report = $null
}
else { $summary = $report.Summary }

$samples = @()
$badLines = @()
$pids = @()
$lineNumber = 0
$samplesIntact = $true
$expectedSeq = 1
foreach ($line in @(Get-Content -LiteralPath $samplesFile.FullName -Encoding UTF8)) {
    $lineNumber++
    if ([string]::IsNullOrWhiteSpace($line)) { continue }
    try { $sample = ConvertFrom-LongRunSample -Json $line; $raw = $line | ConvertFrom-Json }
    catch { $badLines += $lineNumber; $expectedSeq++; continue }
    $samples += , $sample
    # 変換関数は型を強制変換し、オフセットのない時刻も受け入れるため、元の値も確認する。
    if ($raw.ipcOk -isnot [bool] -or -not (Test-Integer $raw.seq) -or $null -eq (ConvertTo-Utc $raw.timestampUtc) -or
        ($raw.ipcOk -and ($raw.status.state -isnot [string] -or -not (Test-Integer $raw.status.uptimeSeconds)))) {
        $badLines += $lineNumber
    }
    elseif ($raw.seq -ne $expectedSeq) {
        $samplesIntact = $false
        Add-Reason 0 INCONCLUSIVE SampleSequenceGap "$lineNumber 行目の seq が $($raw.seq)（期待 $expectedSeq）。行の欠落、重複、連結の疑い"
    }
    $expectedSeq = $sample.Seq + 1
    if ($null -ne $sample.Pid) { $pids += $sample.Pid }
}
if ($badLines.Count) {
    $samplesIntact = $false
    Add-Reason 0 INCONCLUSIVE SampleInvalid "samples に読めない行、または値の型や時刻が不正な行がある（行: $($badLines -join ', ')）"
}
if ($samples.Count -eq 0) {
    $samplesIntact = $false
    Add-Reason 0 INCONCLUSIVE NoSamples '読めるサンプルがない'
}

$recovery = Read-JsonObject $recoveryFile
$scenario = $null
$operated = $null
$recovered = $null
if ($null -eq $recovery) { Add-Reason 0 INCONCLUSIVE RecoveryUnreadable '復帰レポートを JSON として読めない' }
elseif ($recovery.Scenario -isnot [string] -or $recovery.Scenario -cnotin 'B3-a', 'B3-b') {
    Add-Reason 0 INCONCLUSIVE ScenarioUnknown '復帰レポートの Scenario が B3-a / B3-b ではない'
}
else { $scenario = $recovery.Scenario }

# ---------------------------------------------------------------------------
# 条件 2: 復帰時間。レポートの値どうしが矛盾する場合は、その時刻を条件 4 にも使わない
# ---------------------------------------------------------------------------

$recoveryUsable = $false
$limitSec = $null
if ($scenario) {
    $limitSec = (Get-RestartRecoveryVerdict -Scenario $scenario -ElapsedSec $null).LimitSec
    $operated = ConvertTo-Utc $recovery.OperatedAtUtc
    $recovered = ConvertTo-Utc $recovery.RecoveredAtUtc
    $ipcAt = ConvertTo-Utc $recovery.IpcRunningAtUtc
    $scmAt = ConvertTo-Utc $recovery.ScmRunningAtUtc
    $stopped = ConvertTo-Utc $recovery.StoppedAtUtc
    $started = ConvertTo-Utc $recovery.StartedAtUtc
    $elapsed = $recovery.ElapsedSec

    $problems = @()
    foreach ($name in 'Verdict', 'ElapsedSec', 'LimitSec', 'OperatedAtUtc', 'StoppedAtUtc', 'StartedAtUtc', 'ScmRunningAtUtc',
        'IpcRunningAtUtc', 'RecoveredAtUtc', 'ScmChecked', 'PreviousPid') {
        if (-not $recovery.PSObject.Properties[$name]) { $problems += "$name がない" }
        elseif ($name -like '*AtUtc' -and $null -ne $recovery.$name -and $null -eq (ConvertTo-Utc $recovery.$name)) {
            $problems += "$name が UTC の時刻ではない"
        }
    }
    if ($recovery.Verdict -isnot [string] -or $recovery.Verdict -cnotin 'PASS', 'FAIL') { $problems += 'Verdict が PASS / FAIL ではない' }
    if (-not (Test-Integer $recovery.LimitSec) -or $recovery.LimitSec -ne $limitSec) { $problems += "LimitSec が $limitSec ではない" }
    if ($recovery.ScmChecked -isnot [bool]) { $problems += 'ScmChecked が Boolean ではない' }
    elseif (-not $recovery.ScmChecked -and $null -ne $recovery.ScmRunningAtUtc) { $problems += 'ScmChecked が false なのに SCM の確認時刻がある' }
    if (-not (Test-Integer $recovery.PreviousPid) -or $recovery.PreviousPid -le 0) { $problems += 'PreviousPid が正の整数ではない' }
    if ($null -eq $operated) { $problems += 'OperatedAtUtc がない' }

    if ($null -eq $recovery.RecoveredAtUtc) {
        if ($null -ne $elapsed -or $recovery.Verdict -ceq 'PASS') { $problems += '復帰時刻がないのに、復帰時間または PASS が記録されている' }
        # 測定スクリプトは、必要な確認（SCM を調べる環境では SCM と IPC、ほかは IPC）がそろうと復帰時刻を記録する。
        if ($null -ne $ipcAt -and ($null -ne $scmAt -or $recovery.ScmChecked -eq $false)) { $problems += '復帰の確認がそろっているのに、復帰時刻がない' }
    }
    elseif (-not (Test-Number $elapsed)) { $problems += 'ElapsedSec が数値ではない' }
    elseif ($null -ne $operated -and $null -ne $recovered) {
        # 時刻はミリ秒に切り捨て、ElapsedSec は小数 3 桁に丸めてあるので、差は 2 ミリ秒未満になる。
        if ($elapsed -lt 0 -or $recovered -lt $operated) { $problems += '復帰が操作より前になっている' }
        elseif ([Math]::Abs(($recovered - $operated).TotalMilliseconds - 1000 * [double]$elapsed) -ge 2) { $problems += 'ElapsedSec が時刻の差と合わない' }
        # 判定は丸める前の値で行われるため、ちょうど期限の値では PASS も FAIL もあり得る。
        if (($elapsed -gt $limitSec -and $recovery.Verdict -ceq 'PASS') -or ($elapsed -lt $limitSec -and $recovery.Verdict -ceq 'FAIL')) {
            $problems += 'Verdict が ElapsedSec と期限に合わない'
        }
        $latest = $ipcAt
        if ($null -ne $scmAt -and $scmAt -gt $ipcAt) { $latest = $scmAt }
        if ($null -eq $ipcAt -or $recovered -ne $latest) { $problems += 'RecoveredAtUtc が IPC と SCM の確認時刻の遅いほうと合わない' }
        if ($recovery.ScmChecked -eq $true -and $null -eq $scmAt) { $problems += 'ScmChecked が true なのに SCM の確認時刻がない' }
    }
    # 再起動後の確認は、操作（B3-a では開始要求）より前にはあり得ない。
    $floor = @($operated, $stopped, $started | Where-Object { $null -ne $_ } | Sort-Object)[-1]
    foreach ($at in $scmAt, $ipcAt) {
        if ($null -ne $at -and $null -ne $floor -and $at -lt $floor) { $problems += 'SCM または IPC の確認時刻が、操作または開始要求より前になっている' }
    }
    $order = @($operated, $stopped, $started, $recovered | Where-Object { $null -ne $_ })
    for ($i = 1; $i -lt $order.Count; $i++) {
        if ($order[$i] -lt $order[$i - 1]) { $problems += '操作、停止、開始、復帰の時刻の順序が逆'; break }
    }

    if ($problems.Count) {
        Add-Reason 2 INCONCLUSIVE RecoveryInconsistent "復帰レポートの値が欠けているか矛盾する: $(@($problems | Select-Object -Unique) -join ' / ')"
    }
    else {
        $recoveryUsable = $true
        if ($null -eq $recovered) { Add-Reason 2 FAIL RecoveryNotConfirmed "復帰を確認できなかった（期限 $limitSec 秒）" }
        elseif ($recovery.Verdict -ceq 'FAIL') { Add-Reason 2 FAIL RecoveryDeadlineExceeded "復帰まで $elapsed 秒（丸め後）で、期限 $limitSec 秒を超えた" }
        if (-not $recovery.ScmChecked) { Add-Reason 2 INCONCLUSIVE ScmNotChecked 'SCM を確認していない測定で、B3 の証跡にならない' }
        if ($scenario -ceq 'B3-b' -and ($null -ne $stopped -or $null -ne $started)) {
            Add-Reason 2 INCONCLUSIVE UnexpectedOperation 'B3-b のレポートに停止完了または開始要求の時刻がある。手動操作の有無を確認する必要がある'
        }
    }
    $evaluated[2] = $true
}

# ---------------------------------------------------------------------------
# 条件 0: 同じ観測か
# ---------------------------------------------------------------------------

$recomputed = $null
$restartEvents = @()
if ($samples.Count) {
    $events = @(Get-LongRunEvents -Samples $samples -ExpectRestart)
    $restartEvents = @($events | Where-Object { $_.Type -eq 'uptime-reset' })
    $recomputed = Get-LongRunSummary -Samples $samples -Events $events
    if ($recomputed.TimestampRegressionCount) {
        $samplesIntact = $false
        Add-Reason 0 INCONCLUSIVE ClockAmbiguous "サンプルの時刻が $($recomputed.TimestampRegressionCount) 回逆行している"
    }
    elseif ($samplesIntact -and $null -ne $report -and $report.Parameters.DurationSec -eq $durationSec -and $report.Parameters.SampleIntervalSec -eq $intervalSec) {
        # seq k の採取は、開始から (k - 1) x 10 秒以後、600 秒未満に始まる（経過時間は時計の変更を受けない）。
        # 時計が変わると、時刻の差だけがこの範囲を外れる。待ち時間の丸めを見込み、1 秒の余裕を置く。
        $start = $samples[0].TimestampUtc
        $early = @($samples | Where-Object { ($_.TimestampUtc - $start).TotalSeconds -lt ($_.Seq - $samples[0].Seq) * $intervalSec - 1 })
        if ($early.Count -or $recomputed.ObservedDurationTicks -gt ($durationSec + 1) * [TimeSpan]::TicksPerSecond) {
            $samplesIntact = $false
            Add-Reason 0 INCONCLUSIVE ClockAmbiguous 'サンプルの時刻の差が採取の間隔や観測時間と合わない。観測中に時計が変わった疑い'
        }
    }
    # 採取は 1 件ずつ行うので、次の採取は前の採取が終わってから始まる。
    $overlapping = @(for ($i = 0; $i + 1 -lt $samples.Count; $i++) {
            $earliestEnd = Get-EarliestEnd $samples[$i]
            if ($null -ne $earliestEnd -and $earliestEnd -gt $samples[$i + 1].TimestampUtc) { $samples[$i].Seq }
        })
    if ($overlapping.Count) {
        $samplesIntact = $false
        Add-Reason 0 INCONCLUSIVE SampleTimingContradiction "ipcError の待ち時間が終わる前に、次のサンプルが始まっている（seq: $($overlapping -join ', ')）"
    }
}

if ($null -ne $report) {
    foreach ($pair in @(@('Samples', $samplesFile), @('Summary', $summaryFile))) {
        $recorded = $report.Artifacts.($pair[0])
        if ($recorded -isnot [string] -or -not $recorded) {
            Add-Unlinked ArtifactNameMissing "summary の Artifacts.$($pair[0]) がない"
        }
        elseif (($recorded -split '[\\/]')[-1] -ne $pair[1].Name) {
            Add-Unlinked ArtifactNameMismatch "summary に記録された $($pair[0]) は $(($recorded -split '[\\/]')[-1]) で、指定は $($pair[1].Name)"
        }
    }

    $differences = @()
    $missing = @()
    foreach ($name in 'SampleCount', 'OkSampleCount', 'FailedSampleCount', 'RestartCount', 'TimestampRegressionCount',
        'UptimeFirstSeconds', 'UptimeLastSeconds', 'FirstObservedUtc', 'LastObservedUtc', 'FinalState', 'ErrorStateObserved') {
        $stored = $summary.$name
        if ($name -like '*Utc') { $stored = ConvertTo-Utc $stored; if ($null -ne $stored) { $stored = Format-LongRunUtc $stored } }
        elseif ($name -eq 'FinalState') { if ($stored -isnot [string]) { $stored = $null } }
        elseif ($name -eq 'ErrorStateObserved') { if ($stored -isnot [bool]) { $stored = $null } }
        elseif (-not (Test-Integer $stored)) { $stored = $null }
        # IPC 成功が 0 件なら、再計算でも $null になる項目がある。
        if ($null -eq $stored -and ($null -eq $recomputed -or $null -ne $recomputed.$name)) { $missing += $name }
        elseif ($null -ne $recomputed -and "$stored" -cne "$($recomputed.$name)") { $differences += "$name=$stored（再計算 $($recomputed.$name)）" }
    }
    if ($missing.Count) { Add-Reason 0 INCONCLUSIVE SummaryIncomplete "summary の値が欠けているか不正: $($missing -join ', ')" }
    if ($differences.Count) {
        Add-Unlinked SummarySamplesMismatch "summary が samples からの再計算と一致しない。別の観測か、保存後の欠落や変更の疑い: $($differences -join ' / ')"
    }

    $servicePid = $report.Parameters.ServicePid
    if (-not (Test-Integer $servicePid)) { Add-Unlinked ServicePidMissing 'summary に ServicePid がなく、復帰レポートと照合できない' }
    else {
        if ($pids.Count -eq 0) { Add-Unlinked SamplePidMissing 'samples にサービスの pid がなく、summary と照合できない' }
        elseif (@($pids | Where-Object { $_ -ne $servicePid }).Count) { Add-Unlinked SamplePidMismatch "samples に ServicePid $servicePid と違う pid がある" }
        if ($scenario -and (Test-Integer $recovery.PreviousPid) -and $recovery.PreviousPid -ne $servicePid) {
            Add-Unlinked RecoveryPidMismatch "復帰レポートの PreviousPid $($recovery.PreviousPid) が、観測した ServicePid $servicePid と違う"
        }
    }
    if ($report.Parameters.PipeName -cne $pipeName) {
        Add-Unlinked PipeNotDefault "観測したパイプが既定の $pipeName ではない。復帰の測定と同じサービスか照合できない"
    }
}

$restartObserved = $true
if ($recoveryUsable -and $samples.Count) {
    $first = $samples[0].TimestampUtc
    $last = $samples[$samples.Count - 1].TimestampUtc
    if ($operated -lt $first -or $operated -gt $last) { Add-Unlinked OperationOutsideObservation '操作の時刻が観測の範囲外にある' }
    elseif ($null -ne $recovered -and -not @($samples | Where-Object { $_.IpcOk -and $_.TimestampUtc -gt $recovered }).Count) {
        Add-Reason 0 INCONCLUSIVE NoSampleAfterRecovery '復帰後の IPC 成功サンプルがなく、復帰後の状態を照合できない'
    }
    # uptime が減った 2 つの成功サンプルの間に再起動があった。その間が操作〜復帰と重なる再起動が 1 つもなければ、
    # 復帰レポートは別の再起動のものである。
    if ($samplesIntact -and $null -ne $recovered) {
        $matching = @($restartEvents | Where-Object {
                $index = $_.Index
                $previousOk = @($samples[0..($index - 1)] | Where-Object { $_.IpcOk })[-1]
                # 操作前に始まったサンプルが再起動後の応答を受け取ることもあるため、次のサンプルの開始で終わりを判断する。
                $endedBefore = $index + 1 -lt $samples.Count -and $samples[$index + 1].TimestampUtc -lt $operated
                -not $endedBefore -and $previousOk.TimestampUtc -le $recovered
            })
        if ($restartEvents.Count -eq 0) {
            $restartObserved = $false
            Add-Reason 4 INCONCLUSIVE RestartNotObserved 'samples に再起動（uptime の減少）がなく、操作から復帰までの区間と対応付けられない'
        }
        elseif ($matching.Count -eq 0) {
            Add-Unlinked RestartOutsideWindow 'samples のどの再起動（uptime の減少）も、操作から復帰までの区間と重ならない'
        }
    }
}
$evaluated[0] = $true

# ---------------------------------------------------------------------------
# 条件 1 と 3: ハーネスの判定、パラメーター、可用性、再起動回数、最終状態
# ---------------------------------------------------------------------------

if ($null -ne $report -and $scenario) {
    if ($report.Verdict -ceq 'FAIL') { Add-Reason 1 FAIL HarnessFailed 'ハーネスの Verdict が FAIL' }
    elseif ($report.Verdict -cne 'PASS') { Add-Reason 1 INCONCLUSIVE HarnessVerdictInvalid 'ハーネスの Verdict が PASS / FAIL ではない' }

    $expected = [ordered]@{
        DurationSec = $durationSec; SampleIntervalSec = $intervalSec; ExpectRestart = $true
        MinAvailabilityPercent = $minAvailability[$scenario]; Mode = 'attach'
    }
    foreach ($name in $expected.Keys) {
        $actual = if ($name -eq 'Mode') { $report.Mode } else { $report.Parameters.$name }
        $want = $expected[$name]
        $valid = if ($want -is [bool]) { $actual -is [bool] } elseif ($want -is [string]) { $actual -is [string] } else { Test-Number $actual }
        if (-not $valid) { Add-Reason 1 INCONCLUSIVE ParameterInvalid "$name が欠けているか、型が不正" }
        elseif ($actual -cne $want) { Add-Reason 1 FAIL ParameterMismatch "$name が $actual（$scenario は $want）" }
    }

    if (-not $samplesIntact) { Add-Reason 1 INCONCLUSIVE RecheckImpossible 'samples が不完全なため、可用性などを再計算できない' }
    else {
        $recheck = Get-LongRunVerdict -Summary $recomputed -ExpectRestart -MinAvailabilityPercent $minAvailability[$scenario] `
            -MinObservedDurationSec $minObservedSec
        foreach ($check in @($recheck.Checks | Where-Object { -not $_.Pass })) {
            Add-Reason 1 FAIL RecheckFailed "$($check.Item) — $($check.Detail)"
        }
    }
    $evaluated[1] = $true
}

if ($null -ne $summary) {
    if (-not (Test-Integer $summary.RestartCount)) { Add-Reason 3 INCONCLUSIVE RestartCountInvalid 'RestartCount が欠けているか、整数ではない' }
    elseif ($summary.RestartCount -ne 1) { Add-Reason 3 FAIL RestartCountMismatch "RestartCount が $($summary.RestartCount)（期待 1）" }
    if ($summary.FinalState -isnot [string]) { Add-Reason 3 INCONCLUSIVE FinalStateInvalid 'FinalState が欠けているか、文字列ではない' }
    elseif ($summary.FinalState -cne 'Running') { Add-Reason 3 FAIL FinalStateMismatch "FinalState が $($summary.FinalState)（期待 Running）" }
    $evaluated[3] = $true
}

# ---------------------------------------------------------------------------
# 条件 4: IPC 失敗サンプルの位置
# ---------------------------------------------------------------------------

$failedSamples = @()
# 欠けた行や時刻の矛盾があると前後が決まらず、復帰レポートが別の観測や再起動のものなら区間の端を使えない。
$canPlace = $recoveryUsable -and $samplesIntact -and $restartObserved -and -not $script:unlinked
if ($samples.Count) {
    for ($i = 0; $i -lt $samples.Count; $i++) {
        $sample = $samples[$i]
        if ($sample.IpcOk) { continue }
        $at = $sample.TimestampUtc
        $placement = 'Unknown'
        if ($canPlace) {
            if ($at -lt $operated) {
                $earliestEnd = Get-EarliestEnd $sample
                if ($i + 1 -lt $samples.Count -and $samples[$i + 1].TimestampUtc -lt $operated) { $placement = 'Before' }
                elseif ($null -ne $earliestEnd -and $earliestEnd -ge $operated) { $placement = 'InFlight' }
                else { $placement = 'Ambiguous' }
            }
            elseif ($null -ne $recovered) { $placement = $(if ($at -le $recovered) { 'InWindow' } else { 'After' }) }
        }
        $failedSamples += [PSCustomObject][ordered]@{
            Seq = $sample.Seq; TimestampUtc = Format-LongRunUtc $at; Placement = $placement; IpcError = $sample.IpcError
        }
    }
    $seqOf = { param($names) @($failedSamples | Where-Object { $_.Placement -in $names } | ForEach-Object { $_.Seq }) }
    $outside = @(& $seqOf @('Before', 'After'))
    $ambiguous = @(& $seqOf @('Ambiguous'))
    $unknown = @(& $seqOf @('Unknown'))
    if ($outside.Count) { Add-Reason 4 FAIL FailureOutsideWindow "操作から復帰までの区間の外に IPC 失敗がある（seq: $($outside -join ', ')）" }
    if ($ambiguous.Count) {
        Add-Reason 4 INCONCLUSIVE FailureTimingAmbiguous "操作の直前に始まった IPC 失敗が、操作時に採取中だったか確かめられない（seq: $($ambiguous -join ', ')）"
    }
    if ($unknown.Count) { Add-Reason 4 INCONCLUSIVE FailurePlacementUnknown "区間内か決められない IPC 失敗がある（seq: $($unknown -join ', ')）" }
    # 欠けた行が失敗だった可能性や、区間が決まらない可能性があれば、失敗が見えなくても OK にしない。
    $evaluated[4] = $canPlace -and $null -ne $recovered
}

# ---------------------------------------------------------------------------
# 出力
# ---------------------------------------------------------------------------

$names = @(
    '証跡の完全性と同じ観測であること', 'ハーネスの PASS・パラメーター・可用性', '復帰期限と SCM 確認',
    '再起動回数と最終状態', 'IPC 失敗が操作から復帰までの区間内', '担当者の確認')
$conditions = @(foreach ($id in 0..5) {
        $own = @($reasons | Where-Object { $_.Condition -eq $id })
        $result = if ($id -eq 5) { 'OPERATOR' }
        elseif (@($own | Where-Object { $_.Kind -eq 'FAIL' }).Count) { 'FAIL' }
        elseif ($own.Count -or -not $evaluated[$id]) { 'INCONCLUSIVE' }
        else { 'OK' }
        [PSCustomObject][ordered]@{ Id = $id; Name = $names[$id]; Result = $result }
    })

$status = 'INCONCLUSIVE'
if (-not $script:unlinked) {
    if (@($conditions | Where-Object { $_.Result -eq 'FAIL' }).Count) { $status = 'FAIL' }
    elseif (@($conditions | Where-Object { $_.Result -eq 'INCONCLUSIVE' }).Count -eq 0) { $status = 'MATCHED' }
}

$offset = $null
if ($null -ne $operated -and $samples.Count) { $offset = [Math]::Round(($operated - $samples[0].TimestampUtc).TotalSeconds, 3) }

$operatorChecks = @()
if ($scenario -cne 'B3-b') { $operatorChecks += 'B3-a: 停止時の WIN32_EXIT_CODE が 0（sc.exe query の記録）。操作が sc.exe stop → start だったこと' }
if ($scenario -cne 'B3-a') {
    $operatorChecks += 'B3-b: 手動で開始せず、SCM の自動再起動で Running に復帰したこと。操作が Stop-Process による強制終了だったこと'
    $operatorChecks += 'B3-b: 事前の sc.exe qfailure が §6.1 の前提どおりで、直近 1 日の異常終了が 1 回以下だったこと'
}
$operatorChecks += "操作は 1 回だけで、観測開始から 2〜5 分の間に行ったこと（最初のサンプルから操作まで $(if ($null -eq $offset) { '不明' } else { "$offset 秒" })）"
$operatorChecks += '3 つのファイルが同じ PC、同じサービス、同じ回のものであること'
$operatorChecks += 'B3 には B3-a と B3-b の両方が必要。復帰期限は暫定基準で、再レビューが済むまで B3 を PASS にしない'

[PSCustomObject][ordered]@{
    Status              = $status
    B3Verdict           = 'NOT_EVALUATED'
    Scenario            = $scenario
    Conditions          = $conditions
    Reasons             = @($reasons)
    OperatorChecks      = $operatorChecks
    Limitations         = @(
        '復帰レポートには観測の ID、PC 名、サービス名、パイプ名がない。同じ観測かは pid と時刻の矛盾の有無でしか調べられない',
        'サンプルには採取を終えた時刻がない。操作時に採取中だったかは、IPC 読み書きの時間切れのメッセージがある場合しか確かめられない',
        '観測中に時計が進んでも、サンプルの時刻の差が観測時間を超えなければ、採取の遅れと区別できない',
        '保存後にファイルが書き換えられていないことは証明できない'
    )
    SampleCount         = $samples.Count
    OkSampleCount       = @($samples | Where-Object { $_.IpcOk }).Count
    FailedSamples       = $failedSamples
    OperatedAtUtc       = $(if ($null -ne $operated) { Format-LongRunUtc $operated } else { $null })
    RecoveredAtUtc      = $(if ($null -ne $recovered) { Format-LongRunUtc $recovered } else { $null })
    LimitSec            = $limitSec
    OperationOffsetSec  = $offset
    Files               = @(foreach ($file in $summaryFile, $samplesFile, $recoveryFile) {
            [PSCustomObject][ordered]@{ Path = $file.FullName; Sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash }
        })
}

exit @{ MATCHED = 0; INCONCLUSIVE = 2; FAIL = 3 }[$status]
