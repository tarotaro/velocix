<#
.SYNOPSIS
    VELOCIX — 保存済みの長時間観測 JSONL から、指定した NIC の候補除外を確認する（VELO-320）

.DESCRIPTION
    observe-longrun.ps1 が保存した longrun_samples_*.jsonl を読み、指定したアダプターの
    isCandidate を集計する。ファイルと git の履歴を読むだけで、通信や設定変更は行わない。

    受入ランブック §6 の B4 のうち、候補からの除外だけを扱う。健康状態、帯域への非干渉、
    B4 全体の合否は判定しない。

    Status:
      EXCLUDED      採取元を確認でき、全サンプルに対象の行が 1 つずつあり、すべて Boolean の false
      CANDIDATE     採取元を確認でき、対象が Boolean の true だったサンプルが 1 つ以上ある
                    （他のサンプルに証拠不足があっても CANDIDATE。不足の内容は Reasons に残す）
      INSUFFICIENT  上記以外。除外とも候補入りとも言えない

    集計範囲: ファイル内の空行を除く全行。1 行でも証拠不足があれば EXCLUDED にしない。
    名前の比較: nics[].name との完全一致（大文字・小文字、空白、全角・半角も区別する）。
    部分一致やワイルドカードは使わない。

    Reasons の Code（Count は該当した行数、FirstLine は最初の行番号）:
      CollectorUnknown  採取元のコミットが未指定、または git で確認できない
      CollectorTooOld   採取元が VELO-319 の修正を含まない（欠測も false と保存する旧版）
      CollectorMismatch 採取元のコミットより前の時刻のサンプルがある
      NoSamples         サンプルがない
      CorruptLine       UTF-8 または JSON として不正、キーが重複、または採取形式と異なる
      SequenceGap       seq が 1 からの連番ではない（行の欠落、重複、ファイルの連結）
      IpcFailed         そのサンプルの IPC 採取に失敗している
      TargetMissing     対象の行がない
      TargetDuplicate   同じサンプルに対象の行が複数ある
      FlagUnknown       isCandidate が Boolean ではない（欠落、null、文字列、数値など）

    手順（採取元の確認を含む）:
      1. 採取の直前に、採取に使うチェックアウトで次を実行し、出力を証跡と一緒に保存する。
           git rev-parse HEAD
           git status --porcelain -- scripts
         2 つ目に出力があれば未コミットの変更があるため、そのまま採取しない。
         採取が終わるまでチェックアウトを変更せず、終了後に同じ 2 つの出力を再確認する。
      2. 対象のアダプター名を Get-NetAdapter などで確認し、記録する。
      3. observe-longrun.ps1 で採取する。途中で中断した回は使わない（要約 JSON が 0 バイト）。
      4. 手順 1 で記録した SHA を -CollectorCommit に渡す。
    JSONL には採取元が記録されない。採取時の記録がなければ -CollectorCommit を省略する
    （INSUFFICIENT になる）。現在の HEAD や推測した SHA を渡さないこと。このスクリプトは
    SHA が修正を含むことと時刻の矛盾だけを調べ、その SHA で採取した事実は記録に依存する。

.PARAMETER SamplesPath
    保存済みの longrun_samples_*.jsonl。ワイルドカードは展開しない。

.PARAMETER AdapterName
    確認するアダプター名（手順 2 で確認した名前）。

.PARAMETER CollectorCommit
    採取に使ったチェックアウトのコミット（40 桁の SHA）。採取時に記録した値だけを渡す。

.EXAMPLE
    .\scripts\confirm-nic-exclusion.ps1 -SamplesPath .\artifacts\longrun\longrun_samples_20270102-090000.jsonl `
        -AdapterName 'Tailscale' -CollectorCommit <採取時に記録した SHA> | ConvertTo-Json -Depth 4

.NOTES
    終了コード: 0 = EXCLUDED / 1 = 実行できない / 2 = INSUFFICIENT / 3 = CANDIDATE。
    採取元の確認には git と、修正コミットまでの履歴（shallow ではないクローン）が必要。
    PowerShell 5.1 以上。エンコーディング: UTF-8 (BOM 付き) / LF。
#>

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$SamplesPath,

    [Parameter(Mandatory = $true)]
    [ValidatePattern('\S')]
    [string]$AdapterName,

    [ValidatePattern('^[0-9a-fA-F]{40}$')]
    [string]$CollectorCommit
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

. (Join-Path $PSScriptRoot 'lib/VelocixLongRun.ps1')
. (Join-Path $PSScriptRoot 'lib/VelocixSampleReader.ps1')

# VELO-319（PR #251）の統合コミット。これを含まない採取元の false は欠測の可能性がある。
$fixCommit = '3e2fdd9e2ace2fb1e3f7e164e6dd99f22c1f2b25'

$messages = @{
    CollectorUnknown  = '採取元のコミットを確認できない'
    CollectorTooOld   = '採取元が VELO-319 の修正を含まない'
    CollectorMismatch = '採取元のコミットより前の時刻のサンプルがある'
    NoSamples         = 'サンプルがない'
    CorruptLine       = 'サンプルとして読めない行がある'
    SequenceGap       = 'seq が 1 からの連番ではない'
    IpcFailed         = 'IPC 採取に失敗したサンプルがある'
    TargetMissing     = '対象の行がないサンプルがある'
    TargetDuplicate   = '同じサンプルに対象の行が複数ある'
    FlagUnknown       = '対象の isCandidate が Boolean ではない'
}
$reasons = [ordered]@{}

function Add-Reason {
    param([string]$Code, $Line = $null)
    if (-not $reasons.Contains($Code)) {
        $reasons[$Code] = [PSCustomObject]@{
            Code = $Code; Count = 0; FirstLine = $Line; Message = $messages[$Code]
        }
    }
    $reasons[$Code].Count++
}

# 採取元が修正を含めばコミット時刻（UNIX 秒）を返す。確認できなければ理由を記録して $null。
function Get-CollectorCommitTime {
    param([string]$Commit)
    # 5.1 では Stop のまま stderr を捨てると、git のエラー出力が例外になる。
    $ErrorActionPreference = 'Continue'
    $code = 'CollectorUnknown'
    if ($Commit -and (Get-Command git -ErrorAction SilentlyContinue)) {
        & git -C $PSScriptRoot merge-base --is-ancestor $fixCommit $Commit 2>$null | Out-Null
        if ($LASTEXITCODE -eq 0) {
            $time = & git -C $PSScriptRoot show -s --format=%ct $Commit 2>$null
            if ($LASTEXITCODE -eq 0 -and "$time" -match '^\d+$') { return [long]"$time" }
        }
        elseif ($LASTEXITCODE -eq 1) { $code = 'CollectorTooOld' }
    }
    Add-Reason $code
    return $null
}

$file = Get-Item -LiteralPath $SamplesPath
if ($file -isnot [System.IO.FileInfo]) { throw "ファイルではありません: $SamplesPath" }

$commitTime = Get-CollectorCommitTime $CollectorCommit
$collectorConfirmed = $null -ne $commitTime

$sampleCount = 0
$excludedCount = 0
$candidateCount = 0
$firstUtc = $null
$lastUtc = $null
$expectedSeq = 1

$bytes = [System.IO.File]::ReadAllBytes($file.FullName)
foreach ($entry in Read-LongRunSampleEntries $bytes) {
    $sampleCount++
    $lineNumber = $entry.Line
    $sample = $entry.Sample
    if ($null -eq $sample) { Add-Reason CorruptLine $lineNumber; $expectedSeq++; continue }

    if ($sample.Seq -ne $expectedSeq) { Add-Reason SequenceGap $lineNumber }
    $expectedSeq = $sample.Seq + 1

    if ($null -eq $firstUtc -or $sample.TimestampUtc -lt $firstUtc) { $firstUtc = $sample.TimestampUtc }
    if ($null -eq $lastUtc -or $sample.TimestampUtc -gt $lastUtc) { $lastUtc = $sample.TimestampUtc }
    if ($null -ne $commitTime -and
        ([DateTimeOffset]$sample.TimestampUtc).ToUnixTimeSeconds() -lt $commitTime) {
        Add-Reason CollectorMismatch $lineNumber
        $collectorConfirmed = $false
    }

    if ($entry.IpcFailed) { Add-Reason IpcFailed $lineNumber; continue }

    # -eq は大文字・小文字や一部の不可視文字を無視するため、序数で比べる。
    $rows = @($sample.Nics | Where-Object { [string]::Equals($_.Name, $AdapterName, [StringComparison]::Ordinal) })
    if ($rows.Count -eq 0) { Add-Reason TargetMissing $lineNumber }
    elseif ($rows.Count -gt 1) { Add-Reason TargetDuplicate $lineNumber }
    elseif ($null -eq $rows[0].IsCandidate) { Add-Reason FlagUnknown $lineNumber }
    elseif ($rows[0].IsCandidate) { $candidateCount++ }
    else { $excludedCount++ }
}
if ($sampleCount -eq 0) { Add-Reason NoSamples }

$status = 'INSUFFICIENT'
if ($collectorConfirmed -and $candidateCount -gt 0) { $status = 'CANDIDATE' }
elseif ($reasons.Count -eq 0 -and $excludedCount -eq $sampleCount) { $status = 'EXCLUDED' }

[PSCustomObject][ordered]@{
    Status             = $status
    AdapterName        = $AdapterName
    SampleCount        = $sampleCount
    ExcludedCount      = $excludedCount
    CandidateCount     = $candidateCount
    Reasons            = @($reasons.Values)
    FirstSampleUtc     = $(if ($null -ne $firstUtc) { Format-LongRunUtc $firstUtc })
    LastSampleUtc      = $(if ($null -ne $lastUtc) { Format-LongRunUtc $lastUtc })
    CollectorCommit    = $(if ($CollectorCommit) { $CollectorCommit })
    CollectorConfirmed = $collectorConfirmed
    SamplesPath        = $file.FullName
    SamplesSha256      = (Get-FileHash -InputStream ([System.IO.MemoryStream]::new($bytes)) -Algorithm SHA256).Hash
}

exit @{ EXCLUDED = 0; INSUFFICIENT = 2; CANDIDATE = 3 }[$status]
