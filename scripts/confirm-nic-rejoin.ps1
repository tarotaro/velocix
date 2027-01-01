<#
.SYNOPSIS
    VELOCIX — B2（NIC フラップ / 再参加）の保存済み証跡から、指定した NIC の再参加の遷移列を照合する（VELO-322）

.DESCRIPTION
    observe-longrun.ps1 が保存した 1 回分の summary JSON、events CSV、samples JSONL を読み、指定した NIC ごとに
    Available → Stopped → Revalidating → Available の遷移列を数える。ファイルを読むだけで、ケーブルやサービスの
    操作、通信、設定変更は行わない。B2 の合否は判定しない（B2Verdict は常に NOT_EVALUATED）。

    Status（全体と NIC ごと。全体は Reasons と全 NIC の結果をまとめたもの）:
      MATCHED       遷移列を 1 回以上確認でき、確認できない遷移列がない。B2 の PASS ではない
      NOT_OBSERVED  証跡に問題はなく、対象は全サンプルで Available のまま
      INCONCLUSIVE  上記以外。証跡が信用できない、遷移列の一部を確認できない、サービスの再起動があった、など

    遷移列の数え方:
      samples の隣り合うサンプルを比べ、Available を離れてから Available に戻るまでを 1 つの遷移列とする。
      Stopped と Revalidating の両方を順に確認できたものだけを ConfirmedCycles に数える。次の経路も含める。
        Available → Degraded → Stopped     接続失敗が先に検出された場合
        Revalidating → Stopped の繰り返し  ケーブルが抜けたまま待ち時間が過ぎた場合や、再接続に失敗した場合
      途中に確認できない箇所があるものは IncompleteSequences に残し、回数に含めない。Defects の意味:
        StartNotObserved         観測の開始時に Available ではなかった
        EndNotObserved           Available に戻る前に観測が終わった
        StoppedNotObserved       Stopped を確認できない
        RevalidatingNotObserved  Revalidating を確認できない
        UnexpectedTransition     製品の状態遷移にない変化で、間の状態を見落とした疑いがある
        IpcFailed / NicMissing / NicDuplicate / HealthUnknown
                                 IPC の失敗、対象の行がない、行が複数ある、健康状態が不明なサンプルを挟む
        ProcessGone              サービスのプロセスが消失していたサンプルを挟む（IPC が成功していても、応答したのは
                                 観測対象と別のプロセスの疑いがある）
        UptimeReset              サービスの再起動を挟む（再起動すると健康状態は Available から始まる）

    同じ観測と判断する条件（1 つでも満たさなければ、遷移列を数えず INCONCLUSIVE）:
      - 3 つのファイル名が summary の Artifacts の記録と一致する
      - samples に破損行、seq の欠番や重複、時刻の逆行や重複がない
      - events CSV の全レコードが採取形式と同じ 11 列で、samples から再計算したイベントと順序も含めて一致する
        （同じサンプルで連続する nic-added どうし、nic-removed どうしの順序だけは、採取時に決まっていないため問わない）
      - samples から再計算した件数と時刻が summary と一致する
    イベントの比較は Index、TimestampUtc、Type、From、To、Nic、Count、Explained で行う。Detail などの表示用の列は
    比較しない。

    Reasons は INCONCLUSIVE にする全体の理由、FollowUps は Status を変えない追加照合の項目:
      Reasons の UptimeReset / ProcessGone  サービスの再起動や消失の兆候。B2 では発生しないことが期待値
      FollowUps の StatsReset      累積送信バイトの減少。エンジン再構築では発生しないため、回帰の疑いとして
                                   ランブック §9.3 に沿ってサービスログと照合する
      FollowUps の HarnessNotPass  ハーネスの判定が PASS ではない。B2 の PASS にはハーネスの PASS も必要

    限界:
      - 時刻はサンプルの採取を始めた時刻で、ケーブルを操作した時刻ではない。実際の遷移は、おおむね
        PreviousSampleUtc から ObservedAtUtc のサンプルの採取が終わるまでの間にある。回数も物理操作の回数ではない
      - サンプルの間に起きて元に戻った変化は記録されない。通信があると Revalidating は短時間で終わるため、
        採取間隔（既定 10 秒）が長いと RevalidatingNotObserved になりやすい
      - イベント駆動の即時再検出が働いたか（§9.2）、遷移の原因がケーブル操作かは分からない
      - uptime が減らない再起動は検出できない
      - 3 つのファイルには観測の ID も PC 名もない。保存後に 3 つとも矛盾なく書き換えた場合は検出できない

.PARAMETER SummaryPath
    保存済みの longrun_summary_<stamp>.json。

.PARAMETER EventsPath
    同じ回の longrun_events_<stamp>.csv（保存時のファイル名のまま渡す）。

.PARAMETER SamplesPath
    同じ回の longrun_samples_<stamp>.jsonl（保存時のファイル名のまま渡す）。

.PARAMETER NicName
    照合する NIC の名前（複数可）。完全一致で、大文字と小文字も区別する。ワイルドカードは使えない。

.EXAMPLE
    .\scripts\confirm-nic-rejoin.ps1 `
        -SummaryPath .\artifacts\longrun\longrun_summary_20270102-090000.json `
        -EventsPath  .\artifacts\longrun\longrun_events_20270102-090000.csv `
        -SamplesPath .\artifacts\longrun\longrun_samples_20270102-090000.jsonl `
        -NicName 'イーサネット', 'イーサネット 2' | ConvertTo-Json -Depth 6

.NOTES
    終了コード: 0 = MATCHED / 1 = 実行できない / 2 = INCONCLUSIVE / 3 = NOT_OBSERVED。
    PowerShell 5.1 以上。エンコーディング: UTF-8 (BOM 付き) / LF。
    テスト: scripts/tests/Test-ConfirmNicRejoin.ps1（合成データのみ）。
#>

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$SummaryPath,
    [Parameter(Mandatory = $true)][string]$EventsPath,
    [Parameter(Mandatory = $true)][string]$SamplesPath,
    [Parameter(Mandatory = $true)][ValidatePattern('\S')][string[]]$NicName
)

$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'lib/VelocixLongRun.ps1')

$eventColumns = 'Index', 'TimestampUtc', 'Type', 'Severity', 'Detail', 'From', 'To', 'Nic', 'DurationSec', 'Count', 'Explained'
$comparedColumns = 'Index', 'TimestampUtc', 'Type', 'From', 'To', 'Nic', 'Count', 'Explained'
$healthStates = 'Available', 'Degraded', 'Stopped', 'Revalidating'
# NicHealthTracker の遷移のうち、Stopped と Revalidating を経て戻る経路にあるもの。
$expectedSteps = 'Available>Degraded', 'Available>Stopped', 'Degraded>Stopped', 'Stopped>Revalidating',
    'Revalidating>Stopped', 'Revalidating>Available'
$stepDefects = @{
    'Stopped>Available' = 'RevalidatingNotObserved'; 'Available>Revalidating' = 'StoppedNotObserved'
    'Degraded>Revalidating' = 'StoppedNotObserved'; 'Degraded>Available' = 'StoppedNotObserved'
}

$reasons = New-Object System.Collections.ArrayList
$followUps = New-Object System.Collections.ArrayList
function New-Finding { param([string]$Code, [string]$Message) [PSCustomObject][ordered]@{ Code = $Code; Message = $Message } }
function Add-Reason { param([string]$Code, [string]$Message) [void]$reasons.Add((New-Finding $Code $Message)) }
function Add-FollowUp { param([string]$Code, [string]$Message) [void]$followUps.Add((New-Finding $Code $Message)) }

function Get-EvidenceFile {
    param([string]$Path)
    $item = Get-Item -LiteralPath $Path
    if ($item -isnot [System.IO.FileInfo]) { throw "ファイルではありません: $Path" }
    return $item
}
function Test-Integer { param($Value) return ($Value -is [int] -or $Value -is [long]) }
# 「Z」付きの UTC だけを受け入れる。pwsh 7 の ConvertFrom-Json は DateTime、5.1 は文字列を返す。
function ConvertTo-UtcText {
    param($Value)
    if ($Value -is [DateTime]) {
        if ($Value.Kind -eq [DateTimeKind]::Utc) { return (Format-LongRunUtc $Value) }
        return $null
    }
    if ($Value -is [string] -and $Value -cmatch '\A\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z\z') { return $Value }
    return $null
}

# 採取スクリプトが書く型かを、変換前の値で確かめる（変換関数は型を強制変換するため）。
function Test-CollectorRecord {
    param($Raw)
    if (-not (Test-Integer $Raw.seq) -or $Raw.ipcOk -isnot [bool] -or $null -eq (ConvertTo-UtcText $Raw.timestampUtc) -or
        ($null -ne $Raw.processAlive -and $Raw.processAlive -isnot [bool])) { return $false }
    if (-not $Raw.ipcOk) { return $true }
    if ($Raw.status.state -isnot [string] -or -not (Test-Integer $Raw.status.uptimeSeconds) -or
        -not (Test-Integer $Raw.statistics.totalBytesSent) -or $Raw.nics -isnot [array]) { return $false }
    foreach ($nic in $Raw.nics) {
        if ($nic.name -isnot [string] -or ($null -ne $nic.healthState -and $nic.healthState -isnot [string])) { return $false }
    }
    return $true
}

# CSV を列の値の配列に分ける。Import-Csv は余分な列や空行を黙って捨てるため使わない。
# 引用符の中の改行は値の一部として扱う。形式や列数が違えば例外にする。
$csvField = [regex]'\G(?:"(?<value>[^"]*(?:""[^"]*)*)"|(?<value>[^",\r\n]*))(?<end>,|\r\n|\r|\n|\z)'
function Read-CsvRecords {
    param([string]$Text, [int]$ColumnCount)
    $position = 0
    $number = 0
    while ($position -lt $Text.Length) {
        $number++
        $values = New-Object 'System.Collections.Generic.List[string]'
        do {
            $match = $csvField.Match($Text, $position)
            if (-not $match.Success) { throw "$number 件目のレコード（見出しを含む）の引用符または区切りが不正" }
            $values.Add($match.Groups['value'].Value.Replace('""', '"'))
            $position += $match.Length
        } while ($match.Groups['end'].Value -ceq ',')
        if ($values.Count -ne $ColumnCount) { throw "$number 件目のレコード（見出しを含む）が $($values.Count) 列（期待 $ColumnCount 列）" }
        , $values.ToArray()
    }
}

# イベントを比較用の文字列にする。lib は同じサンプルの nic-added と nic-removed をハッシュテーブルの列挙順で
# 出力し、その順序はプロセスごとに変わる。連続するこれらの行だけを並べ替え、行の数と他の順序は保つ。
function Get-EventKeys {
    param([object[]]$Rows)
    $keys = [string[]]@($Rows | ForEach-Object {
            $row = $_
            # 値の区切りが曖昧にならないよう、長さを付けてつなぐ。
            -join @($comparedColumns | ForEach-Object { $text = "$($row.$_)"; "$($text.Length):$text" })
        })
    $start = 0
    while ($start -lt $keys.Count) {
        $end = $start + 1
        if ($Rows[$start].Type -cin 'nic-added', 'nic-removed') {
            while ($end -lt $keys.Count -and $Rows[$end].Type -ceq $Rows[$start].Type -and
                "$($Rows[$end].Index)" -ceq "$($Rows[$start].Index)") { $end++ }
            [Array]::Sort($keys, $start, $end - $start, [StringComparer]::Ordinal)
        }
        $start = $end
    }
    return , $keys
}

# 1 つの NIC の遷移列を調べる。$RestartIndexes は uptime の減少を検出したサンプルの位置。
function Get-NicResult {
    param([string]$Name, [object[]]$Samples, [int[]]$RestartIndexes)

    $confirmed = New-Object System.Collections.ArrayList
    $incomplete = New-Object System.Collections.ArrayList
    $state = $null          # 直前に確認できた状態
    $previousUtc = $null    # そのサンプルの時刻
    $open = $null           # Available に戻っていない遷移列
    $pending = @('StartNotObserved')   # 直前に確認できた状態から今までに、確認できなかった事柄
    $unobserved = 0

    for ($i = 0; $i -lt $Samples.Count; $i++) {
        $sample = $Samples[$i]
        if ($i -in $RestartIndexes) { $pending += 'UptimeReset' }

        $gap = $null
        $current = $null
        # ipcOk が true でも、応答の途中で失敗すると ipcError が残る。
        if ($sample.ProcessAlive -eq $false) { $gap = 'ProcessGone' }
        elseif (-not $sample.IpcOk -or $null -ne $sample.IpcError) { $gap = 'IpcFailed' }
        else {
            # lib は大文字と小文字の違う名前を同じ NIC として扱うため、そのような行も重複とみなす。
            $rows = @($sample.Nics | Where-Object { $_.Name -eq $Name })
            if ($rows.Count -gt 1) { $gap = 'NicDuplicate' }
            elseif ($rows.Count -eq 0 -or -not [string]::Equals($rows[0].Name, $Name, [StringComparison]::Ordinal)) { $gap = 'NicMissing' }
            elseif ($rows[0].HealthState -cnotin $healthStates) { $gap = 'HealthUnknown' }
            else { $current = $rows[0].HealthState }
        }
        if ($gap) { $unobserved++; $pending += $gap; continue }

        $utc = Format-LongRunUtc $sample.TimestampUtc
        if ($null -eq $open -and $current -cne 'Available') {
            $open = @{ Steps = New-Object System.Collections.ArrayList; Defects = @() }
        }
        if ($null -ne $open) {
            $open.Defects += $pending
            if ($current -cne $state) {
                [void]$open.Steps.Add([PSCustomObject][ordered]@{
                        From = $state; To = $current; PreviousSampleUtc = $previousUtc; ObservedAtUtc = $utc; Seq = $sample.Seq
                    })
                $step = "$state>$current"
                if ($null -ne $state -and $step -cnotin $expectedSteps) {
                    $open.Defects += $(if ($stepDefects.ContainsKey($step)) { $stepDefects[$step] } else { 'UnexpectedTransition' })
                }
            }
            if ($current -ceq 'Available') {
                $sequence = New-Sequence $open
                if ($open.Defects.Count) { [void]$incomplete.Add($sequence) } else { [void]$confirmed.Add($sequence) }
                $open = $null
            }
        }
        $state = $current
        $previousUtc = $utc
        $pending = @()
    }
    if ($null -ne $open) {
        $open.Defects += @($pending) + 'EndNotObserved'
        [void]$incomplete.Add((New-Sequence $open))
    }

    $status = 'INCONCLUSIVE'
    if ($incomplete.Count -eq 0) {
        if ($confirmed.Count) { $status = 'MATCHED' }
        elseif ($Samples.Count -and $unobserved -eq 0) { $status = 'NOT_OBSERVED' }
    }
    return [PSCustomObject][ordered]@{
        NicName = $Name; Status = $status; ConfirmedCycles = $confirmed.Count; UnobservedSamples = $unobserved
        FinalState = $state; Cycles = @($confirmed); IncompleteSequences = @($incomplete)
    }
}
function New-Sequence {
    param($Open)
    $steps = @($Open.Steps)
    return [PSCustomObject][ordered]@{
        Path = (@(@($steps[0].From) + @($steps | ForEach-Object { $_.To }) | Where-Object { $_ }) -join ' > ')
        FailedRejoins = @($steps | Where-Object { $_.From -ceq 'Revalidating' -and $_.To -ceq 'Stopped' }).Count
        Defects = @($Open.Defects | Select-Object -Unique); Transitions = $steps
    }
}

$summaryFile = Get-EvidenceFile $SummaryPath
$eventsFile = Get-EvidenceFile $EventsPath
$samplesFile = Get-EvidenceFile $SamplesPath

# ---------------------------------------------------------------------------
# samples
# ---------------------------------------------------------------------------

$samples = New-Object System.Collections.ArrayList
$badLines = @()
$sequenceGaps = @()
$clockErrors = @()
$lineNumber = 0
$expectedSeq = 1
foreach ($line in @(Get-Content -LiteralPath $samplesFile.FullName -Encoding UTF8)) {
    $lineNumber++
    if ([string]::IsNullOrWhiteSpace($line)) { continue }
    try {
        $sample = ConvertFrom-LongRunSample -Json $line
        if (-not (Test-CollectorRecord ($line | ConvertFrom-Json))) { throw '採取形式と異なる' }
    }
    catch { $badLines += $lineNumber; $expectedSeq++; continue }
    if ($sample.Seq -ne $expectedSeq) { $sequenceGaps += $lineNumber }
    $expectedSeq = $sample.Seq + 1
    if ($samples.Count -and $sample.TimestampUtc -le $samples[$samples.Count - 1].TimestampUtc) { $clockErrors += $lineNumber }
    [void]$samples.Add($sample)
}
$samples = @($samples)
if ($badLines.Count) { Add-Reason SampleInvalid "samples に読めない行、または採取形式と異なる行がある（行: $($badLines -join ', ')）" }
if ($sequenceGaps.Count) { Add-Reason SampleSequenceGap "samples の seq が 1 からの連番ではない。行の欠落、重複、連結の疑い（行: $($sequenceGaps -join ', ')）" }
if ($clockErrors.Count) { Add-Reason ClockAmbiguous "samples の時刻が前の行より後になっていない（行: $($clockErrors -join ', ')）" }
if ($samples.Count -eq 0) { Add-Reason NoSamples 'samples に読めるサンプルがない' }

$events = @(Get-LongRunEvents -Samples $samples)
$recomputed = Get-LongRunSummary -Samples $samples -Events $events

# ---------------------------------------------------------------------------
# summary
# ---------------------------------------------------------------------------

$report = $null
try { $report = Get-Content -LiteralPath $summaryFile.FullName -Raw -Encoding UTF8 | ConvertFrom-Json } catch { $report = $null }
if ($report -isnot [PSCustomObject] -or $report.Summary -isnot [PSCustomObject] -or $report.Artifacts -isnot [PSCustomObject]) {
    Add-Reason SummaryUnreadable 'summary を読めないか、Summary または Artifacts がない（中断した観測では 0 バイトになる）'
    $report = $null
}
else {
    foreach ($pair in @(@('Summary', $summaryFile), @('Events', $eventsFile), @('Samples', $samplesFile))) {
        $recorded = "$($report.Artifacts.($pair[0]))".Split([char[]]'\/')[-1]
        if ($recorded -ne $pair[1].Name) {
            Add-Reason ArtifactNameMismatch "summary に記録された $($pair[0]) は '$recorded' で、指定は '$($pair[1].Name)'"
        }
    }
    $differences = @(foreach ($name in 'SampleCount', 'OkSampleCount', 'FirstObservedUtc', 'LastObservedUtc', 'RestartCount',
            'StatsResetCount', 'HealthTransitionsCount') {
            $stored = $report.Summary.$name
            if ($name -like '*Utc') { $stored = ConvertTo-UtcText $stored }
            elseif (-not (Test-Integer $stored)) { $stored = $null }
            if ($null -eq $stored -or "$stored" -cne "$($recomputed.$name)") { "$name=$stored（再計算 $($recomputed.$name)）" }
        })
    if ($differences.Count) { Add-Reason SummaryMismatch "summary が samples からの再計算と一致しない: $($differences -join ' / ')" }
}

# ---------------------------------------------------------------------------
# events CSV
# ---------------------------------------------------------------------------

$records = $null
try {
    $records = @(Read-CsvRecords ([System.IO.File]::ReadAllText($eventsFile.FullName)) $eventColumns.Count)
    if ($records.Count -eq 0 -or ($records[0] -join ',') -cne ($eventColumns -join ',')) { throw '見出しが採取形式と異なる' }
}
catch {
    Add-Reason EventsUnreadable "events CSV が採取形式と異なる: $($_.Exception.Message)"
    $records = $null
}
if ($null -ne $records) {
    $stored = @($records | Select-Object -Skip 1 | ForEach-Object {
            $row = @{}
            for ($i = 0; $i -lt $eventColumns.Count; $i++) { $row[$eventColumns[$i]] = $_[$i] }
            [PSCustomObject]$row
        })
    $storedKeys = Get-EventKeys $stored
    $expectedKeys = Get-EventKeys $events
    $i = 0
    while ($i -lt $storedKeys.Count -and $i -lt $expectedKeys.Count -and $storedKeys[$i] -ceq $expectedKeys[$i]) { $i++ }
    if ($i -lt [Math]::Max($storedKeys.Count, $expectedKeys.Count)) {
        Add-Reason EventsMismatch ("events CSV が samples からの再計算と一致しない（{0} 件目のイベントから。CSV {1} 件 / 再計算 {2} 件）。別の観測か、欠落、重複、並べ替え、変更の疑い" -f `
            ($i + 1), $storedKeys.Count, $expectedKeys.Count)
    }
}

# ---------------------------------------------------------------------------
# 照合と出力
# ---------------------------------------------------------------------------

$evidenceConsistent = $reasons.Count -eq 0
$restarts = @($events | Where-Object { $_.Type -ceq 'uptime-reset' })
$nics = @(foreach ($name in @($NicName | Select-Object -Unique)) {
        if ($evidenceConsistent) { Get-NicResult $name $samples @($restarts | ForEach-Object { $_.Index }) }
        else {
            # 0 回と区別するため、数えていない回数は null にする。
            [PSCustomObject][ordered]@{
                NicName = $name; Status = 'INCONCLUSIVE'; ConfirmedCycles = $null; UnobservedSamples = $null
                FinalState = $null; Cycles = @(); IncompleteSequences = @()
            }
        }
    })

if ($evidenceConsistent) {
    $timesOf = { param($rows) "$(@($rows).Count) 件（$(@($rows | ForEach-Object { $_.TimestampUtc }) -join ', ')）" }
    # 最初のサンプルから消失していると process-gone イベントは出ないため、サンプルで調べる。
    $gone = @($samples | Where-Object { $_.ProcessAlive -eq $false })
    $resets = @($events | Where-Object { $_.Type -ceq 'stats-reset' })
    if ($restarts.Count) { Add-Reason UptimeReset "uptime-reset が $(& $timesOf $restarts)。B2 ではサービスの再起動がないことが期待値" }
    if ($gone.Count) { Add-Reason ProcessGone "サービスのプロセスが消失していたサンプルが $($gone.Count) 件（最初は $(Format-LongRunUtc $gone[0].TimestampUtc)）。サービスの終了、再起動、または ServicePid の誤りの疑い" }
    if ($resets.Count) {
        $unexplained = @($resets | Where-Object { $_.Explained -ne $true }).Count
        Add-FollowUp StatsReset "stats-reset が $(& $timesOf $resets)。うち再起動を伴わないもの $unexplained 件。ランブック §9.3 に沿ってサービスログと照合する"
    }
    if ($report.Verdict -cne 'PASS') { Add-FollowUp HarnessNotPass "ハーネスの判定が '$($report.Verdict)'。summary の Checks を確認する" }
}

$status = 'INCONCLUSIVE'
if ($reasons.Count -eq 0 -and @($nics | Where-Object { $_.Status -ceq 'INCONCLUSIVE' }).Count -eq 0) {
    $status = if (@($nics | Where-Object { $_.Status -ceq 'NOT_OBSERVED' }).Count) { 'NOT_OBSERVED' } else { 'MATCHED' }
}

[PSCustomObject][ordered]@{
    Status         = $status
    B2Verdict      = 'NOT_EVALUATED'
    Nics           = $nics
    Reasons        = @($reasons)
    FollowUps      = @($followUps)
    OperatorChecks = @(
        'ケーブルを抜き差しした NIC、回数、時刻（各 NIC 3〜5 回、間隔 30 秒以上）。この出力の回数と時刻は、サンプルで観測した遷移のもので、物理操作の記録ではない'
        'Get-NetAdapter で確認したリンク状態の記録'
        'イベント駆動の即時再検出の証跡（ランブック §9.2）'
        '3 つのファイルが、対象の PC で行った同じ回のものであること'
    )
    SampleCount    = $samples.Count
    FirstSampleUtc = $recomputed.FirstObservedUtc
    LastSampleUtc  = $recomputed.LastObservedUtc
    HarnessVerdict = $(if ($null -ne $report) { $report.Verdict } else { $null })
    Files          = @(foreach ($file in $summaryFile, $eventsFile, $samplesFile) {
            [PSCustomObject][ordered]@{ Path = $file.FullName; Sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash }
        })
}

exit @{ MATCHED = 0; INCONCLUSIVE = 2; NOT_OBSERVED = 3 }[$status]
