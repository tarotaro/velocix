<#
.SYNOPSIS
    VELOCIX — 保存済みの長時間観測 JSONL から、指定した NIC の健康状態の遷移と欠測を集計する（VELO-328）

.DESCRIPTION
    observe-longrun.ps1 が保存した longrun_samples_*.jsonl を読み、指定した NIC ごとに、確認できた件数、
    時刻付きの健康状態の遷移、欠測箇所を出力する。ファイルを読むだけで、通信や設定変更は行わない。

    受入ランブック §6 の B4（Tailscale 併存）で、物理 NIC の健康状態を照合するための集計。B4 の合否は
    判定しない（B4Verdict は常に NOT_EVALUATED）。候補からの除外は confirm-nic-exclusion.ps1、B2 の再参加は
    confirm-nic-rejoin.ps1 で確認する。帯域への非干渉は扱わない。

    Status（NIC ごとと全体。全体は INSUFFICIENT、NOT_ALL_AVAILABLE の順に優先する）:
      ALL_AVAILABLE      欠測がなく、全サンプルで Available
      NOT_ALL_AVAILABLE  欠測がなく、Available 以外の状態を 1 回以上観測した
      INSUFFICIENT       欠測が 1 か所以上あるか、サンプルが 2 件未満。確認できた遷移は Transitions に残る

    Transitions: 間に欠測のない、隣り合う 2 つのサンプルで状態が変わったもの。実際の変化は、おおむね
      PreviousSampleUtc から ObservedAtUtc のサンプルの採取が終わるまでの間にある。Reason は変化後の healthReason。
    Gaps: 直前に確認できたサンプル（FromUtc、FromState）から次に確認できたサンプル（ToUtc、ToState）まで。
      観測の先頭または末尾が欠けた場合、その側は null。StateDiffers が true なら前後の状態が違うが、
      いつ、何回変わったかは確認できないため、Transitions に含めない。前後の状態が同じでも、その間に
      変化がなかったとは言えない。FirstMissingUtc と LastMissingUtc は、使えなかったサンプルのうち
      時刻を読めたものの範囲。

    Codes の意味。Reasons の Count は該当した行数、FirstLine は最初の行番号:
      サンプルを使えないもの（MissingSamples に数える）
        CorruptLine       UTF-8 または JSON として不正、キーが重複、または採取形式と異なる
        SequenceRepeated  seq がそれまでの最大値以下（行の重複、並べ替え、ファイルの連結）
        ProcessGone       サービスのプロセスが消失している（IPC が成功しても別のプロセスの疑いがある）
        IpcFailed         IPC 採取に失敗している
        TargetMissing     対象の行がない
        TargetDuplicate   対象の行が複数ある（大文字・小文字だけが違う名前を含む）
        HealthUnknown     healthState がない（製品が追跡していない NIC）、または未知の値
      サンプルは使えるが、直前のサンプルから連続していないもの
        SequenceGap       seq が飛んでいる（行の欠落。先頭が 1 でない場合を含む）
        TimeGap           直前のサンプルとの間隔が、予定より 1 採取間隔を超えて長い（PC のスリープなど）
        ClockNotIncreasing 時刻が直前のサンプルより後になっていない
        UptimeReset       uptime が減った（サービスの再起動。健康状態は Available から始まる）
      サンプル数
        TooFewSamples     サンプルが 2 件未満で、期間を観測したと言えない

    手順:
      1. 対象の物理 NIC の名前を Get-NetAdapter -Physical などで確認し、記録する。JSONL には物理 NIC か
         どうかが残らないため、このスクリプトでは確認できない。
      2. Tailscale を起動した状態で observe-longrun.ps1 を実行し、samples JSONL と summary JSON を保存する。
      3. summary JSON の Parameters.SampleIntervalSec の値を -SampleIntervalSec に渡す。
      4. 出力の SampleCount が summary JSON の Summary.SampleCount と一致することを確認する。末尾の行が
         失われていても、JSONL だけでは検出できない。

    限界: サンプルの間に起きて元に戻った変化は記録されない。uptime が減らない再起動は検出できない。
    Tailscale が動作していたか、変化の原因が何かは分からない。

.PARAMETER SamplesPath
    保存済みの longrun_samples_*.jsonl。ワイルドカードは展開しない。

.PARAMETER NicName
    対象の NIC の名前（複数可）。完全一致で、大文字と小文字も区別する。ワイルドカードは使えない。

.PARAMETER SampleIntervalSec
    採取時の -SampleIntervalSec。TimeGap の判断に使う。

.EXAMPLE
    .\scripts\summarize-nic-health.ps1 -SamplesPath .\artifacts\longrun\longrun_samples_20270102-090000.jsonl `
        -NicName 'イーサネット', 'イーサネット 2' -SampleIntervalSec 10 | ConvertTo-Json -Depth 5

.NOTES
    終了コード: 0 = ALL_AVAILABLE / 1 = 実行できない / 2 = INSUFFICIENT / 3 = NOT_ALL_AVAILABLE。
    PowerShell 5.1 以上。エンコーディング: UTF-8 (BOM 付き) / LF。
    テスト: scripts/tests/Test-SummarizeNicHealth.ps1（合成データのみ）。
#>

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$SamplesPath,
    [Parameter(Mandatory = $true)][ValidatePattern('\S')][string[]]$NicName,
    [Parameter(Mandatory = $true)][ValidateRange(1, 3600)][int]$SampleIntervalSec
)

$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'lib/VelocixLongRun.ps1')
. (Join-Path $PSScriptRoot 'lib/VelocixSampleReader.ps1')

# NicHealthState（src/MultiLAN.Core/Health/NicHealthState.cs）と同じ値。
$healthStates = 'Available', 'Degraded', 'Stopped', 'Revalidating'

function Format-OptionalUtc {
    param($Sample)
    if ($null -ne $Sample) { return (Format-LongRunUtc $Sample.TimestampUtc) }
}

# NIC によらない欠測を各行に付ける。Unusable はサンプルを使えない理由、Breaks は直前から連続しない理由。
function Add-ContinuityCodes {
    param([object[]]$Entries)
    $previous = $null       # 直前に読めたサンプル
    $previousUptime = $null # 直前に IPC が成功したサンプルの uptime
    $lastSeq = 0            # 読めない行も 1 件と数えた、直前の seq
    foreach ($entry in $Entries) {
        $unusable = $null
        $breaks = @()
        $sample = $entry.Sample
        if ($null -eq $sample) { $unusable = 'CorruptLine'; $lastSeq++ }
        elseif ($null -ne $previous -and $sample.Seq -le $previous.Seq) { $unusable = 'SequenceRepeated' }
        else {
            if ($sample.Seq -ne $lastSeq + 1) { $breaks += 'SequenceGap' }
            if ($null -ne $previous) {
                $elapsed = ($sample.TimestampUtc - $previous.TimestampUtc).TotalSeconds
                if ($elapsed -le 0) { $breaks += 'ClockNotIncreasing' }
                elseif ($elapsed -gt $SampleIntervalSec * ([double]$sample.Seq - $previous.Seq + 1)) { $breaks += 'TimeGap' }
            }
            $previous = $sample
            $lastSeq = $sample.Seq

            if ($sample.ProcessAlive -eq $false) { $unusable = 'ProcessGone' }
            elseif ($entry.IpcFailed) { $unusable = 'IpcFailed' }
            else {
                if ($null -ne $previousUptime -and $sample.UptimeSeconds -lt $previousUptime) { $breaks += 'UptimeReset' }
                $previousUptime = $sample.UptimeSeconds
            }
        }
        $entry | Add-Member -NotePropertyMembers @{ Unusable = $unusable; Breaks = $breaks }
    }
}

function Get-NicHealth {
    param([string]$Name, [object[]]$Entries)
    $transitions = New-Object System.Collections.ArrayList
    $gaps = New-Object System.Collections.ArrayList
    $reasons = [ordered]@{}
    $counts = [ordered]@{}
    foreach ($known in $healthStates) { $counts[$known] = 0 }
    $observed = 0
    $firstState = $null
    $state = $null      # 直前に確認できた状態
    $last = $null       # そのサンプル
    $gap = $null        # 直前に確認できたサンプルから続いている欠測

    foreach ($entry in $Entries) {
        $sample = $entry.Sample
        $unusable = $entry.Unusable
        $row = $null
        if (-not $unusable) {
            # 大文字・小文字だけが違う行は、どちらが対象か決められないため重複とみなす。
            $rows = @($sample.Nics | Where-Object { [string]::Equals($_.Name, $Name, [StringComparison]::OrdinalIgnoreCase) })
            if ($rows.Count -gt 1) { $unusable = 'TargetDuplicate' }
            elseif ($rows.Count -eq 0 -or -not [string]::Equals($rows[0].Name, $Name, [StringComparison]::Ordinal)) { $unusable = 'TargetMissing' }
            # -ccontains は NUL などの不可視文字を無視するため、序数で比べる。
            elseif ([Array]::IndexOf($healthStates, $rows[0].HealthState) -lt 0) { $unusable = 'HealthUnknown' }
            else { $row = $rows[0] }
        }

        $codes = @($entry.Breaks) + @($unusable | Where-Object { $_ })
        if ($codes.Count) {
            if ($null -eq $gap) {
                $gap = @{ Codes = @(); Missing = 0; FirstLine = $entry.Line; LastLine = 0; First = $null; Last = $null }
            }
            $gap.LastLine = $entry.Line
            foreach ($code in $codes) {
                if ($code -cnotin $gap.Codes) { $gap.Codes += $code }
                if (-not $reasons.Contains($code)) { $reasons[$code] = [PSCustomObject][ordered]@{ Code = $code; Count = 0; FirstLine = $entry.Line } }
                $reasons[$code].Count++
            }
            if ($unusable) {
                $gap.Missing++
                if ($null -ne $sample) {
                    if ($null -eq $gap.First) { $gap.First = $sample }
                    $gap.Last = $sample
                }
            }
        }
        if ($null -eq $row) { continue }

        if ($null -ne $gap) { [void]$gaps.Add((New-Gap $gap $last $state $sample $row.HealthState)); $gap = $null }
        elseif ($null -ne $last -and $row.HealthState -cne $state) {
            [void]$transitions.Add([PSCustomObject][ordered]@{
                    From = $state; To = $row.HealthState; PreviousSampleUtc = Format-OptionalUtc $last
                    ObservedAtUtc = Format-OptionalUtc $sample; Seq = $sample.Seq; Line = $entry.Line; Reason = $row.HealthReason
                })
        }
        if ($null -eq $firstState) { $firstState = $row.HealthState }
        $observed++
        $counts[$row.HealthState]++
        $state = $row.HealthState
        $last = $sample
    }
    if ($null -ne $gap) { [void]$gaps.Add((New-Gap $gap $last $state $null $null)) }
    if ($Entries.Count -lt 2) { $reasons['TooFewSamples'] = [PSCustomObject][ordered]@{ Code = 'TooFewSamples'; Count = $Entries.Count; FirstLine = $null } }

    $status = if ($reasons.Count) { 'INSUFFICIENT' } elseif ($counts['Available'] -eq $Entries.Count) { 'ALL_AVAILABLE' } else { 'NOT_ALL_AVAILABLE' }
    return [PSCustomObject][ordered]@{
        NicName = $Name; Status = $status; ObservedSamples = $observed; MissingSamples = $Entries.Count - $observed
        StateCounts = [PSCustomObject]$counts; FirstState = $firstState; LastState = $state
        Transitions = @($transitions); Gaps = @($gaps); Reasons = @($reasons.Values)
    }
}

function New-Gap {
    param($Gap, $From, $FromState, $To, $ToState)
    return [PSCustomObject][ordered]@{
        Codes = $Gap.Codes; MissingSamples = $Gap.Missing
        FromUtc = Format-OptionalUtc $From; ToUtc = Format-OptionalUtc $To
        FromState = $FromState; ToState = $ToState
        StateDiffers = $(if ($null -ne $From -and $null -ne $To) { $FromState -cne $ToState })
        FirstMissingUtc = Format-OptionalUtc $Gap.First; LastMissingUtc = Format-OptionalUtc $Gap.Last
        FirstLine = $Gap.FirstLine; LastLine = $Gap.LastLine
    }
}

$file = Get-Item -LiteralPath $SamplesPath
if ($file -isnot [System.IO.FileInfo]) { throw "ファイルではありません: $SamplesPath" }
$bytes = [System.IO.File]::ReadAllBytes($file.FullName)

$entries = @(Read-LongRunSampleEntries $bytes)
Add-ContinuityCodes $entries
$nics = @($NicName | Select-Object -Unique | ForEach-Object { Get-NicHealth $_ $entries })

$status = 'ALL_AVAILABLE'
foreach ($candidate in 'NOT_ALL_AVAILABLE', 'INSUFFICIENT') {
    if (@($nics | Where-Object { $_.Status -ceq $candidate }).Count) { $status = $candidate }
}
$readable = @($entries | Where-Object { $null -ne $_.Sample } | ForEach-Object { $_.Sample })

[PSCustomObject][ordered]@{
    Status            = $status
    B4Verdict         = 'NOT_EVALUATED'
    SampleCount       = $entries.Count
    FirstSampleUtc    = $(if ($readable.Count) { Format-LongRunUtc $readable[0].TimestampUtc })
    LastSampleUtc     = $(if ($readable.Count) { Format-LongRunUtc $readable[-1].TimestampUtc })
    SampleIntervalSec = $SampleIntervalSec
    Nics              = $nics
    SamplesPath       = $file.FullName
    SamplesSha256     = (Get-FileHash -InputStream ([System.IO.MemoryStream]::new($bytes)) -Algorithm SHA256).Hash
}

exit @{ ALL_AVAILABLE = 0; INSUFFICIENT = 2; NOT_ALL_AVAILABLE = 3 }[$status]
