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
    「NIC detection failed (<event|periodic|manual>); keeping the previous inventory <例外>」を数える。
    ログ時刻の「:」は、採取した PC の地域設定の時刻の区切り（「.」など）に変わることがある。
    文字コードは UTF-8、BOM 付き UTF-16（5.1 の Tee-Object の出力）、CP932 に対応する。
    BOM があればその文字コードとして読み、対象行に不正なバイトがあれば MalformedLine にする。
    ファイルログ（service-*.jsonl）とイベントログは対象外。

    Status（ログに残った行の集計で、B8 の合否ではない）:
      COMPLETED         有効な完了行が 1 行以上あり、検出失敗も Reasons もない
      DETECTION_FAILED  検出失敗の行が 1 行以上ある（完了行があっても、こちらを優先する）
      INSUFFICIENT      上記以外。再検出が完了したとも失敗したとも言えない

    Reasons の Code（Count は該当した行数、FirstLine は最初の行番号）:
      EmptyLog       空行以外の行がない
      NoCompletion   有効な完了行がない（通知なし、旧版のログ、記録漏れは区別できない）
      MalformedLine  完了行または検出失敗の行が壊れている、値が範囲外、時刻が無効
                     （別のイベントとして読める行は、本文に似た語があっても数えない）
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
    FirstNotifiedAtUtc は形式と暦だけを調べる。PC の時計が正しかったかどうかは分からないため、
    採取時に観測者が記録した時刻と照合すること。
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

# 時刻の区切りは地域設定で変わり、Windows では利用者も変更できるため、同じ区切りが 2 回続くことだけを調べる。
$header = '(?:[01][0-9]|2[0-3])(?<sep>[^0-9]{1,9})[0-5][0-9]\k<sep>[0-5][0-9]\.[0-9]{3}) (?<level>trce|dbug|info|warn|fail|crit): '
$hostCategory = 'MultiLAN\.Service\.MultiLANServiceHost\[0\]'
$hostLine = [regex]('^(?<time>' + $header + $hostCategory + '(?<gap>\s*)(?<message>.*)\z')
$anyLine = [regex]('^(?<time>' + $header + '[^ \[\]]+\[-?[0-9]+\] (?<message>.*)\z')
$completedMessage = [regex]('^' + [regex]::Escape($completedText) +
    '(?<count>[1-9][0-9]*) FirstNotifiedAtUtc=(?<utc>[0-9]{4}-[0-9]{2}-[0-9]{2}T(?:[01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9]\.[0-9]{7}Z) ElapsedMs=(?<elapsed>0|[1-9][0-9]*) BindingsChanged=(?<changed>True|False)\z')
$failedMessage = [regex]'^NIC detection failed \((?<trigger>event|periodic|manual)\); keeping the previous inventory [^ ]'

$failedFull = @('event', 'periodic', 'manual' | ForEach-Object { "$failedText$_); keeping the previous inventory" })

# 別のイベントとして読める行は、本文の先頭が対象の文言のときだけ対象行とみなす。NIC 名などの
# 自由な文字列に同じ語が含まれることがあるため、本文の途中は調べない。
$targetStart = [regex]'(?i)^\s*NIC (?:re-detection|detection failed)'
# 値の途中または次の項目から始まる、完了行の後半。
$fieldStart = [regex]'^(?:[0-9A-Za-z:.-]* )?(?:FirstNotifiedAtUtc|ElapsedMs|BindingsChanged)='
# 行が連結して、別の行の途中から対象行が始まっている場合。
$joinedTarget = [regex]('(?i).(?<time>' + $header + $hostCategory + '\s*NIC (?:re-detection|detection failed)')
# 行頭が壊れて、どのイベントか分からない行に残った対象行の語。
$fragment = [regex]'(?i)NIC re-detection completed|display state notification\)|(?<![a-z])(?:NotificationCount|FirstNotifiedAtUtc|BindingsChanged)=|NIC detection failed|keeping the previous inventory'

$maxElapsedMs = [long][Math]::Floor([TimeSpan]::MaxValue.Ticks / [decimal][TimeSpan]::TicksPerMillisecond)

# ホストの本文が、対象の文言の一部だけか、対象行の前を失った残りなら $true。本文の先頭から
# 照合するので、NIC 名など、別のイベントの途中にある同じ語には一致しない。
function Test-TargetRemnant {
    param([string]$Message)
    $ordinal = [StringComparison]::Ordinal
    foreach ($text in @($completedText) + $failedFull) {
        if ($text.IndexOf($Message, $ordinal) -ge 0) { return $true }
    }
    if ($fieldStart.IsMatch($Message) -or 'True'.EndsWith($Message, $ordinal) -or 'False'.EndsWith($Message, $ordinal)) { return $true }

    # 最初の「=」までが、固定の文言か項目名の後半か。
    $head = $Message.Substring(0, $Message.IndexOf('=') + 1)
    if ($head.Length -gt 0) {
        foreach ($text in $completedText, 'FirstNotifiedAtUtc=', 'ElapsedMs=', 'BindingsChanged=') {
            if ($text.EndsWith($head, $ordinal)) { return $true }
        }
    }
    # 失敗の文言の後半に、例外の本文が続いているか。
    foreach ($text in $failedFull) {
        for ($i = 0; $i -lt $text.Length; $i++) {
            if ($Message.StartsWith($text.Substring($i) + ' ', $ordinal)) { return $true }
        }
    }
    return $false
}

# 照合用に読んだ文字列を元の文字に戻す。ログの文字コードとして不正なら $null。
function ConvertFrom-RawText {
    param([string]$Text)
    if (-not $isByteText) {
        if ($Text.IndexOf($invalidUtf16, [StringComparison]::Ordinal) -ge 0) { return $null }
        return $Text
    }
    foreach ($candidate in $textEncodings) {
        try { return $candidate.GetString($encoding.GetBytes($Text)) } catch [System.Text.DecoderFallbackException] { continue }
    }
    return $null
}

# 対象行の時刻を元の文字で返す。時刻が読めないか、BOM 付きのログで行のどこかが不正なら $null。
function Get-LogTime {
    param([string]$Line, [string]$Time)
    if ($hasBom -and $null -eq (ConvertFrom-RawText $Line)) { return $null }
    $decoded = ConvertFrom-RawText $Time
    # U+FFFD は保存前に失われた文字。ほかは、CP932 の未定義のバイト（0x80、0xA0、0xFD～0xFF）が
    # 例外にならずに変わる文字。
    if ($decoded -cmatch '[\u0080\uF8F0-\uF8F3\uFFFD]') { return $null }
    return $decoded
}

# 完了行の値を返す。範囲外の値や無効な時刻なら $null。
function ConvertTo-Completion {
    param([System.Text.RegularExpressions.Match]$Match, [int]$LineNumber, [string]$LogTime)
    $count = 0
    $elapsed = [long]0
    $utc = [DateTime]::MinValue
    if (-not $LogTime) { return $null }
    if (-not [int]::TryParse($Match.Groups['count'].Value, [ref]$count)) { return $null }
    if (-not [long]::TryParse($Match.Groups['elapsed'].Value, [ref]$elapsed) -or $elapsed -gt $maxElapsedMs) { return $null }
    $styles = [Globalization.DateTimeStyles]'AssumeUniversal, AdjustToUniversal'
    if (-not [DateTime]::TryParseExact($Match.Groups['utc'].Value, "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'",
            [Globalization.CultureInfo]::InvariantCulture, $styles, [ref]$utc)) { return $null }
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
# CP932 や壊れたバイトが混じっても、対象行の照合に影響しない。時刻だけは出力前に元の文字に戻す。
# 不正な UTF-16 は、元からある U+FFFD と区別できるよう、文字ではない U+FFFF に置き換えて読む。
$invalidUtf16 = [string][char]0xFFFF
function New-Utf16Encoding {
    param([string]$Name)
    return [System.Text.Encoding]::GetEncoding($Name, [System.Text.EncoderFallback]::ExceptionFallback,
        (New-Object System.Text.DecoderReplacementFallback($invalidUtf16)))
}

$bytes = [System.IO.File]::ReadAllBytes($file.FullName)
$encoding = [System.Text.Encoding]::GetEncoding(28591)
$offset = 0
if ($bytes.Length -ge 2 -and $bytes[0] -eq 0xFF -and $bytes[1] -eq 0xFE) { $encoding = New-Utf16Encoding 'utf-16'; $offset = 2 }
elseif ($bytes.Length -ge 2 -and $bytes[0] -eq 0xFE -and $bytes[1] -eq 0xFF) { $encoding = New-Utf16Encoding 'utf-16BE'; $offset = 2 }
elseif ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF) { $offset = 3 }

$isByteText = $encoding.CodePage -eq 28591
$hasBom = $offset -gt 0
# BOM があればその文字コードだけで読む。UTF-8 か CP932 かを推定するのは、BOM がないときだけ。
$textEncodings = @(New-Object System.Text.UTF8Encoding($false, $true))
if (-not $hasBom) {
    $textEncodings += [System.Text.Encoding]::GetEncoding(932, [System.Text.EncoderFallback]::ExceptionFallback, [System.Text.DecoderFallback]::ExceptionFallback)
}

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
    if ($hostMatch.Success -and $hostMatch.Groups['gap'].Value -ceq ' ') {
        $logTime = Get-LogTime $line $hostMatch.Groups['time'].Value
        $level = $hostMatch.Groups['level'].Value
        $completion = $null
        $match = $completedMessage.Match($message)
        if ($level -ceq 'info' -and $match.Success) {
            $completion = ConvertTo-Completion $match $lineNumber $logTime
        }
        if ($null -ne $completion) { $completions.Add($completion); continue }

        $match = $failedMessage.Match($message)
        if ($level -ceq 'fail' -and $match.Success -and $logTime) {
            $failures.Add([PSCustomObject][ordered]@{
                    LineNumber = $lineNumber
                    LogTime    = $logTime
                    Trigger    = $match.Groups['trigger'].Value
                })
            if ($joinedTarget.IsMatch($line)) { Add-Reason MalformedLine $lineNumber }
            continue
        }
    }

    # 正しい形式ではなかった行のうち、対象行の一部だったもの。
    $anyMatch = $anyLine.Match($line)
    $damaged = $joinedTarget.IsMatch($line)
    if ($hostMatch.Success) {
        $damaged = $damaged -or $targetStart.IsMatch($message) -or (Test-TargetRemnant $message.TrimStart())
    }
    elseif ($anyMatch.Success) { $damaged = $damaged -or $targetStart.IsMatch($anyMatch.Groups['message'].Value) }
    else { $damaged = $damaged -or $fragment.IsMatch($line) }
    if ($damaged) { Add-Reason MalformedLine $lineNumber }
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
