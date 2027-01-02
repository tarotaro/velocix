<#
.SYNOPSIS
    VELOCIX — 保存済みのサービスコンソールログから、電源通知後の NIC 再検出を集計する（VELO-326）

.DESCRIPTION
    MultiLAN.Service のコンソールログを読み、電源通知に応えた NIC 再検出の完了行（VELO-323）を
    行番号とともに出力する。ファイルを読むだけで、通信、サービス操作、設定変更は行わない。

    対象のログ形式（1 行に 1 件。時刻はローカル時刻で、日付はない）:
      HH:mm:ss.fff info: MultiLAN.Service.MultiLANServiceHost[0] NIC re-detection completed
      (power resume or display state notification): NotificationCount=<1 以上の整数>
      FirstNotifiedAtUtc=<yyyy-MM-ddTHH:mm:ss.fffffffZ> ElapsedMs=<0 以上の整数> BindingsChanged=<True|False>
    （実際は改行なしの 1 行。）検出失敗は、同じカテゴリの fail 行
    「NIC detection failed (<trigger>); keeping the previous inventory」を数える。
    文字コードは UTF-8、BOM 付き UTF-16（5.1 の Tee-Object の出力）、CP932 に対応する。
    ファイルログ（service-*.jsonl）とイベントログは対象外。

    Status（ログに残った行の集計で、B8 の合否ではない）:
      COMPLETED         有効な完了行が 1 行以上あり、検出失敗も Reasons もない
      DETECTION_FAILED  検出失敗の行が 1 行以上ある（完了行があっても、こちらを優先する）
      INSUFFICIENT      上記以外。再検出が完了したとも失敗したとも言えない

    Reasons の Code（Count は該当した行数、FirstLine は最初の行番号）:
      EmptyLog       空行以外の行がない
      NoCompletion   有効な完了行がない（通知なし、旧版のログ、記録漏れは区別できない）
      MalformedLine  完了行または検出失敗の行が壊れている、値が範囲外、時刻が無効
      UnreadableLine NUL を含む行がある（書き込み中の電源断、BOM のない UTF-16 など）

    この集計だけでは分からないこと:
      - スリープから復帰したかどうか。画面の ON/OFF の通知でも同じ完了行が出る。
      - 復帰の遅延。ElapsedMs は、サービスが最初の通知を受け取ってから再検出が完了するまでの
        時間で、PC が復帰した時刻からの時間ではない。観測者が記録した時刻と照合すること。
      - 周期の再検出が動いたかどうか。構成が変わらない周期の再検出はログに残らないため、
        完了行がないことを周期フォールバックの証拠にしない。
      - 検出失敗が電源通知によるものか。trigger の event には NIC 変更の通知も含まれる。

.PARAMETER LogPath
    保存済みのコンソールログ。ワイルドカードは展開しない。採取の手順は受入ランブック §10.3。
    サービスを終了し、書き込みが終わったファイルを渡す。

.EXAMPLE
    .\scripts\summarize-power-redetection.ps1 -LogPath .\artifacts\velo69\service-console.log |
        ConvertTo-Json -Depth 4

.NOTES
    終了コード: 0 = COMPLETED / 1 = 実行できない / 2 = INSUFFICIENT / 3 = DETECTION_FAILED。
    FirstNotifiedAtUtc が 2027-01-01 より前の行は、完了行の追加（VELO-323）より前の時刻で、
    PC の時計が正しくないため MalformedLine にする。未来の時刻かどうかは調べない。
    PowerShell 5.1 以上。エンコーディング: UTF-8 (BOM 付き) / LF。
#>

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$LogPath
)

$ErrorActionPreference = 'Stop'

$messages = @{
    EmptyLog       = 'ログに行がない'
    NoCompletion   = '電源通知に応えた再検出の完了行がない'
    MalformedLine  = '完了行または検出失敗の行として読めない行がある'
    UnreadableLine = 'NUL を含む行がある'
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

# MultiLANServiceHost.cs の LogPowerResumeRefresh と TryRefresh が書く固定の文言。
$completedText = 'NIC re-detection completed (power resume or display state notification): NotificationCount='
$failedText = 'NIC detection failed ('

$hostLine = [regex]'^(?<time>(?:[01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9]\.[0-9]{3}) (?<level>[a-z]{4}): MultiLAN\.Service\.MultiLANServiceHost\[0\] ?(?<message>.*)\z'
$completedMessage = [regex]('^' + [regex]::Escape($completedText) +
    '(?<count>[1-9][0-9]*) FirstNotifiedAtUtc=(?<utc>[0-9]{4}-[0-9]{2}-[0-9]{2}T(?:[01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9]\.[0-9]{7}Z) ElapsedMs=(?<elapsed>0|[1-9][0-9]*) BindingsChanged=(?<changed>True|False)\z')
$failedMessage = [regex]'^NIC detection failed \((?<trigger>[a-z]+)\); keeping the previous inventory(?: |\z)'

# 行の途中が欠けても対象行だったと分かる語。1 つでもあれば、無関係な行として捨てない。
$completedMarker = [regex]'(?i)NIC re-detection completed|display state notification\)|(?<![a-z])(?:NotificationCount|FirstNotifiedAtUtc|BindingsChanged)='
$failedMarker = [regex]'(?i)NIC detection failed|keeping the previous inventory'

$minUtc = [DateTime]::new(2027, 1, 1, 0, 0, 0, [DateTimeKind]::Utc)
$maxElapsedMs = [long][Math]::Floor([TimeSpan]::MaxValue.Ticks / [decimal][TimeSpan]::TicksPerMillisecond)

# 完了行の値を返す。範囲外の値や無効な時刻なら $null。
function ConvertTo-Completion {
    param([System.Text.RegularExpressions.Match]$Match, [int]$LineNumber, [string]$LogTime)
    $count = 0
    $elapsed = [long]0
    $utc = [DateTime]::MinValue
    if (-not [int]::TryParse($Match.Groups['count'].Value, [ref]$count)) { return $null }
    if (-not [long]::TryParse($Match.Groups['elapsed'].Value, [ref]$elapsed) -or $elapsed -gt $maxElapsedMs) { return $null }
    $styles = [Globalization.DateTimeStyles]'AssumeUniversal, AdjustToUniversal'
    if (-not [DateTime]::TryParseExact($Match.Groups['utc'].Value, "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'",
            [Globalization.CultureInfo]::InvariantCulture, $styles, [ref]$utc) -or $utc -lt $minUtc) { return $null }
    return [PSCustomObject][ordered]@{
        LineNumber         = $LineNumber
        LogTime            = $LogTime
        FirstNotifiedAtUtc = $Match.Groups['utc'].Value
        NotificationCount  = $count
        ElapsedMs          = $elapsed
        BindingsChanged    = $Match.Groups['changed'].Value -ceq 'True'
    }
}

$file = Get-Item -LiteralPath $LogPath
if ($file -isnot [System.IO.FileInfo]) { throw "ファイルではありません: $LogPath" }

# 対象行は ASCII だけなので、UTF-16 以外は 1 バイトを 1 文字に写す Latin-1 で読む。
# CP932 や壊れたバイトが混じっても、対象行の照合に影響しない。
$bytes = [System.IO.File]::ReadAllBytes($file.FullName)
$encoding = [System.Text.Encoding]::GetEncoding(28591)
$offset = 0
if ($bytes.Length -ge 2 -and $bytes[0] -eq 0xFF -and $bytes[1] -eq 0xFE) { $encoding = [System.Text.Encoding]::Unicode; $offset = 2 }
elseif ($bytes.Length -ge 2 -and $bytes[0] -eq 0xFE -and $bytes[1] -eq 0xFF) { $encoding = [System.Text.Encoding]::BigEndianUnicode; $offset = 2 }
elseif ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF) { $offset = 3 }

$completions = New-Object System.Collections.Generic.List[object]
$failures = New-Object System.Collections.Generic.List[object]
$lineNumber = 0
$lineCount = 0

foreach ($rawLine in $encoding.GetString($bytes, $offset, $bytes.Length - $offset).Split([char]10)) {
    $lineNumber++
    $line = $rawLine
    if ($line.EndsWith("`r", [StringComparison]::Ordinal)) { $line = $line.Substring(0, $line.Length - 1) }
    if ($line.Trim().Length -eq 0) { continue }
    $lineCount++

    if ($line.IndexOf([char]0) -ge 0) { Add-Reason UnreadableLine $lineNumber; continue }

    $hostMatch = $hostLine.Match($line)
    $message = $hostMatch.Groups['message'].Value
    $level = $hostMatch.Groups['level'].Value

    if ($hostMatch.Success -and $level -ceq 'info') {
        $match = $completedMessage.Match($message)
        if ($match.Success) {
            $completion = ConvertTo-Completion $match $lineNumber $hostMatch.Groups['time'].Value
            if ($null -ne $completion) { $completions.Add($completion) } else { Add-Reason MalformedLine $lineNumber }
            continue
        }
    }
    if ($hostMatch.Success -and $level -ceq 'fail') {
        $match = $failedMessage.Match($message)
        if ($match.Success) {
            $failures.Add([PSCustomObject][ordered]@{
                    LineNumber = $lineNumber
                    LogTime    = $hostMatch.Groups['time'].Value
                    Trigger    = $match.Groups['trigger'].Value
                })
            # 行が連結して、失敗の後ろに完了行が続いている場合。
            if ($completedMarker.IsMatch($message)) { Add-Reason MalformedLine $lineNumber }
            continue
        }
    }

    # 対象行の語があるのに形式が合わない行と、対象の文言の途中で切れた行。
    if ($completedMarker.IsMatch($line) -or $failedMarker.IsMatch($line) -or ($hostMatch.Success -and
            ($completedText.StartsWith($message, [StringComparison]::Ordinal) -or $failedText.StartsWith($message, [StringComparison]::Ordinal)))) {
        Add-Reason MalformedLine $lineNumber
    }
}
if ($lineCount -eq 0) { Add-Reason EmptyLog }
elseif ($completions.Count -eq 0) { Add-Reason NoCompletion }

$status = 'INSUFFICIENT'
if ($failures.Count -gt 0) { $status = 'DETECTION_FAILED' }
elseif ($reasons.Count -eq 0) { $status = 'COMPLETED' }

[PSCustomObject][ordered]@{
    Status            = $status
    LineCount         = $lineCount
    CompletionCount   = $completions.Count
    Completions       = $completions.ToArray()
    DetectionFailures = $failures.ToArray()
    Reasons           = @($reasons.Values)
    LogPath           = $file.FullName
    LogSha256         = (Get-FileHash -InputStream ([System.IO.MemoryStream]::new($bytes)) -Algorithm SHA256).Hash
}

exit @{ COMPLETED = 0; INSUFFICIENT = 2; DETECTION_FAILED = 3 }[$status]
