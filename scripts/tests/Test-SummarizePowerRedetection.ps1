<#
.SYNOPSIS
    VELOCIX — summarize-power-redetection.ps1 の合成回帰テスト（VELO-326）

.DESCRIPTION
    一時ディレクトリの合成ログだけを使う。完了行と検出失敗の文言は製品ソースの書式から
    組み立て、製品側の変更で集計できなくなればテストが失敗するようにする。
    B8 の実機判定ではない。Test-VelocixLongRun.ps1 からも実行される。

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

$scriptsDir = Split-Path -Parent $PSScriptRoot
$target = Join-Path $scriptsDir 'summarize-power-redetection.ps1'

# --- 製品ソースの書式 ---
$serviceDir = Join-Path (Split-Path -Parent $scriptsDir) 'src/MultiLAN.Service'
$hostSource = [System.IO.File]::ReadAllText((Join-Path $serviceDir 'MultiLANServiceHost.cs'))
$programSource = [System.IO.File]::ReadAllText((Join-Path $serviceDir 'Program.cs'))
$completedTemplate = [regex]::Match($hostSource, '"(NIC re-detection completed [^"]*)"').Groups[1].Value
$failedTemplate = [regex]::Match($hostSource, '"(NIC detection failed [^"]*)"').Groups[1].Value
Assert-Equal 'True' ($completedTemplate.Length -gt 0 -and $failedTemplate.Length -gt 0) '製品ソースに対象の文言がある'
Assert-Equal 'True' $programSource.Contains('o.SingleLine = true;') '製品のコンソールログは 1 行形式'
Assert-Equal 'True' $programSource.Contains('o.TimestampFormat = "HH:mm:ss.fff ";') '製品のコンソールログの時刻形式'

$category = 'MultiLAN.Service.MultiLANServiceHost[0]'
function New-Completion {
    param([string]$Count = '1', [string]$Utc = '2027-01-02T03:04:05.1234567Z', [string]$Elapsed = '12', [string]$Changed = 'False', [string]$Time = '12:04:05.135')
    return "$Time info: $category " + $completedTemplate.Replace('{NotificationCount}', $Count).Replace(
        '{FirstNotifiedAtUtc}', $Utc).Replace('{ElapsedMs}', $Elapsed).Replace('{BindingsChanged}', $Changed)
}
function New-Failure {
    param([string]$Trigger = 'event')
    return "12:10:00.000 fail: $category " + $failedTemplate.Replace('{Trigger}', $Trigger) +
        ' System.InvalidOperationException: 列挙に失敗    at MultiLAN.Core.Detection.X()'
}
$started = "12:00:00.000 info: $category MultiLAN service host started (version 1.0.0.0, pipe 'MultiLAN.Ipc.v1', 2 candidate NIC(s), engine active)"
$registered = "12:00:00.010 info: $category Power notification registration succeeded (RegisterSuspendResumeNotification + RegisterPowerSettingNotification[console display state])"
$periodic = "12:00:31.000 info: $category NIC inventory changed (periodic): 2 candidate(s), 2 usable for new connections (Automatic)"
$eventChanged = "12:04:05.130 info: $category NIC inventory changed (event): 1 candidate(s), 1 usable for new connections (Automatic)"

$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ('velocix-power-redetection-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempDir | Out-Null
$logPath = Join-Path $tempDir 'service [1].log'   # 角括弧がワイルドカードとして展開されないこと

function Invoke-Target {
    param([string[]]$Lines, [System.Text.Encoding]$Encoding = (New-Object System.Text.UTF8Encoding($false)), [byte[]]$Bytes)
    if (-not $Bytes) { $Bytes = [byte[]]@($Encoding.GetPreamble()) + $Encoding.GetBytes((@($Lines | ForEach-Object { "$_`r`n" }) -join '')) }
    [System.IO.File]::WriteAllBytes($logPath, $Bytes)
    $result = & $target -LogPath $logPath
    $result | Add-Member -NotePropertyName ExitCode -NotePropertyValue $LASTEXITCODE
    return $result
}

# Completions は「行:件数/ms/変更」、Failures は「行:trigger」で比べる。
function Assert-Case {
    param([string]$Name, $Result, [string]$Status, [string]$Completions = '', [string]$Failures = '', [string]$Reasons = '')
    Assert-Equal $Status $Result.Status "$Name → Status"
    Assert-Equal @{ COMPLETED = 0; INSUFFICIENT = 2; DETECTION_FAILED = 3 }[$Status] $Result.ExitCode "$Name → 終了コード"
    Assert-Equal $Completions (@($Result.Completions | ForEach-Object { '{0}:{1}/{2}/{3}' -f $_.LineNumber, $_.NotificationCount, $_.ElapsedMs, $_.BindingsChanged }) -join ' ') "$Name → 完了行"
    Assert-Equal $Failures (@($Result.DetectionFailures | ForEach-Object { '{0}:{1}' -f $_.LineNumber, $_.Trigger }) -join ' ') "$Name → 検出失敗"
    Assert-Equal $Reasons (@($Result.Reasons | ForEach-Object { '{0}:{1}@{2}' -f $_.Code, $_.Count, $_.FirstLine }) -join ' ') "$Name → Reasons"
}

try {
    # --- 完了 ---
    $r = Invoke-Target @($started, $registered, (New-Completion))
    Assert-Case '構成不変' $r 'COMPLETED' '3:1/12/False'
    Assert-Equal '2027-01-02T03:04:05.1234567Z' $r.Completions[0].FirstNotifiedAtUtc '最初の通知時刻'
    Assert-Equal '12:04:05.135' $r.Completions[0].LogTime 'ログの時刻'
    Assert-Equal 'True' ($r.Completions[0].BindingsChanged -is [bool]) '変更の有無は Boolean'
    Assert-Equal '3/1' "$($r.LineCount)/$($r.CompletionCount)" '行数と完了行数'
    Assert-Equal (Get-FileHash -LiteralPath $logPath).Hash $r.LogSha256 '入力の SHA-256'
    Assert-Equal '' (@($r.PSObject.Properties.Name | Where-Object { $_ -match 'B8|Verdict' }) -join ' ') 'B8 の判定を出力しない'
    $json = $r | ConvertTo-Json -Depth 4 | ConvertFrom-Json
    Assert-Equal 3 $json.Completions[0].LineNumber 'JSON に変換しても行番号が残る'

    Assert-Case '変更あり' (Invoke-Target @($started, $eventChanged, (New-Completion -Changed 'True'))) 'COMPLETED' '3:1/12/True'
    Assert-Case '複数通知と複数行' (Invoke-Target @((New-Completion -Count '3' -Elapsed '5012'), $periodic, '', (New-Completion -Changed 'True'))) 'COMPLETED' '1:3/5012/False 4:1/12/True'
    Assert-Case '値の上限' (Invoke-Target @(New-Completion -Count '2147483647' -Elapsed '922337203685477')) 'COMPLETED' '1:2147483647/922337203685477/False'
    Assert-Case '値の下限' (Invoke-Target @(New-Completion -Utc '0001-01-01T00:00:00.0000000Z' -Elapsed '0')) 'COMPLETED' '1:1/0/False'
    Assert-Case '過去の壁時計' (Invoke-Target @(New-Completion -Utc '2026-12-31T23:59:59.9999999Z')) 'COMPLETED' '1:1/12/False'
    Assert-Case 'うるう日' (Invoke-Target @(New-Completion -Utc '2028-02-29T00:00:00.0000000Z')) 'COMPLETED' '1:1/12/False'

    # --- 採取側の地域設定による時刻の区切り（製品と同じ書式指定で作る）---
    $logTime = [DateTime]::new(2027, 1, 2, 12, 34, 21, 42)
    foreach ($separator in @([Globalization.CultureInfo]::GetCultures('AllCultures') | ForEach-Object { $_.DateTimeFormat.TimeSeparator }) + '.', '-', ' h ', '時' | Sort-Object -Unique) {
        $format = [Globalization.CultureInfo]::InvariantCulture.DateTimeFormat.Clone()
        $format.TimeSeparator = $separator
        $time = $logTime.ToString('HH:mm:ss.fff', $format)
        $lines = @((New-Completion -Time $time), (New-Failure).Replace('12:10:00.000', $time), $started.Replace('12:00:00.000', $time))
        foreach ($name in 'utf-8', 'utf-8 BOM', 'utf-16', 'utf-16BE', 'shift_jis') {
            $encoding = if ($name -eq 'utf-8 BOM') { New-Object System.Text.UTF8Encoding($true) }
            elseif ($name -eq 'utf-8') { New-Object System.Text.UTF8Encoding($false) }
            else { [System.Text.Encoding]::GetEncoding($name) }
            if ($encoding.GetString($encoding.GetBytes($separator)) -cne $separator) { continue }
            $r = Invoke-Target $lines $encoding
            Assert-Case "区切り '$separator' ($name)" $r 'DETECTION_FAILED' '1:1/12/False' '2:event'
            Assert-Equal "$time $time" "$($r.Completions[0].LogTime) $($r.DetectionFailures[0].LogTime)" "区切り '$separator' ($name) → ログの時刻"
        }
    }

    # --- 有効な別イベントの本文に似た語がある ---
    foreach ($text in 'Ethernet NotificationCount=2', 'FirstNotifiedAtUtc=x BindingsChanged=True', 'NIC detection failed', 'NIC re-detection completed', 'keeping the previous inventory') {
        foreach ($source in $category, 'MultiLAN.Service.Ipc.IpcServer[0]') {
            Assert-Case "別イベント '$text' ($source)" (Invoke-Target @((New-Completion), "12:05:00.000 info: $source NIC selection set to explicit: $text")) 'COMPLETED' '1:1/12/False'
        }
    }
    Assert-Case '再検出ループの停止' (Invoke-Target @((New-Completion), "12:05:00.000 crit: $category NIC refresh loop crashed unexpectedly System.Exception: x")) 'COMPLETED' '1:1/12/False'

    # --- 文字コード ---
    $mixed = @('12:00:00.000 info: X[0] NIC 選択: イーサネット', (New-Completion))
    foreach ($case in @(
            @('UTF-8 BOM 付き', (New-Object System.Text.UTF8Encoding($true))), @('UTF-16LE', [System.Text.Encoding]::Unicode),
            @('UTF-16BE', [System.Text.Encoding]::BigEndianUnicode))) {
        Assert-Case "$($case[0])" (Invoke-Target $mixed $case[1]) 'COMPLETED' '2:1/12/False'
        Assert-Case "$($case[0]) の先頭行" (Invoke-Target @(New-Completion) $case[1]) 'COMPLETED' '1:1/12/False'
    }
    $ascii = [System.Text.Encoding]::ASCII
    $cp932 = [byte[]](0x83, 0x43, 0x81, 0x5B, 0x95, 0x5C, 0x0A)   # CP932 の「イー表」。UTF-8 としては不正
    Assert-Case 'CP932' (Invoke-Target -Bytes ($cp932 + $ascii.GetBytes((New-Completion)))) 'COMPLETED' '2:1/12/False'
    Assert-Case 'BOM のない UTF-16' (Invoke-Target -Bytes ([System.Text.Encoding]::Unicode.GetBytes((New-Completion)))) 'INSUFFICIENT' '' '' 'UnreadableLine:1@1 NoCompletion:1@'
    Assert-Case 'NUL の並び' (Invoke-Target @((New-Completion), ("$([char]0)" * 8))) 'INSUFFICIENT' '1:1/12/False' '' 'UnreadableLine:1@2'
    New-Completion | Tee-Object -LiteralPath $logPath | Out-Null
    $r = & $target -LogPath $logPath
    Assert-Equal 'COMPLETED' $r.Status 'このシェルの Tee-Object で保存したログ'

    # --- 完了の証拠にしない行 ---
    Assert-Case '空ファイル' (Invoke-Target @()) 'INSUFFICIENT' '' '' 'EmptyLog:1@'
    Assert-Case '空行だけ' (Invoke-Target @('', '  ')) 'INSUFFICIENT' '' '' 'EmptyLog:1@'
    Assert-Case '旧版・登録成功だけ' (Invoke-Target @($started, $registered)) 'INSUFFICIENT' '' '' 'NoCompletion:1@'
    Assert-Case '周期・NIC 変更だけ' (Invoke-Target @($started, $periodic, $eventChanged)) 'INSUFFICIENT' '' '' 'NoCompletion:1@'

    # --- 検出失敗 ---
    Assert-Case '通知後の検出失敗' (Invoke-Target @($started, (New-Failure))) 'DETECTION_FAILED' '' '2:event' 'NoCompletion:1@'
    Assert-Case '失敗の後に完了' (Invoke-Target @((New-Failure), (New-Completion))) 'DETECTION_FAILED' '2:1/12/False' '1:event'
    Assert-Case '完了と周期の失敗' (Invoke-Target @((New-Completion), (New-Failure 'periodic'))) 'DETECTION_FAILED' '1:1/12/False' '2:periodic'
    Assert-Case '失敗と破損行' (Invoke-Target @((New-Failure), (New-Completion -Count '0'))) 'DETECTION_FAILED' '' '1:event' 'MalformedLine:1@2 NoCompletion:1@'
    Assert-Case '失敗に完了行が連結' (Invoke-Target @((New-Failure) + (New-Completion))) 'DETECTION_FAILED' '' '1:event' 'MalformedLine:1@1 NoCompletion:1@'
    Assert-Case '手動の失敗' (Invoke-Target @(New-Failure 'manual')) 'DETECTION_FAILED' '' '1:manual' 'NoCompletion:1@'
    foreach ($case in @(
            @('製品にない trigger', (New-Failure 'unrelated')), @('trigger が空', (New-Failure '')), @('trigger の大文字', (New-Failure 'Event')),
            @('失敗の区切りなし', (New-Failure).Replace('[0] ', '[0]')), @('失敗の区切りが 2 つ', (New-Failure).Replace('[0] ', '[0]  ')),
            @('失敗の例外なし', (New-Failure).Substring(0, (New-Failure).IndexOf(' System.'))), @('失敗の例外の区切りなし', (New-Failure).Replace(' System.', 'System.')),
            @('失敗のレベル違い', (New-Failure).Replace(' fail: ', ' info: ')))) {
        Assert-Case $case[0] (Invoke-Target @((New-Completion), $case[1])) 'INSUFFICIENT' '1:1/12/False' '' 'MalformedLine:1@2'
    }
    Assert-Case '失敗の文言が途中で切れた' (Invoke-Target @((New-Completion), (New-Failure).Substring(0, 90))) 'INSUFFICIENT' '1:1/12/False' '' 'MalformedLine:1@2'

    # --- 異常値と破損（有効な完了行が別にあっても COMPLETED にしない）---
    $good = New-Completion
    foreach ($case in @(
            @('件数 0', (New-Completion -Count '0')), @('件数が負', (New-Completion -Count '-1')), @('件数が int を超える', (New-Completion -Count '2147483648')),
            @('件数の先頭が 0', (New-Completion -Count '01')), @('件数が空', (New-Completion -Count '')), @('件数が全角', (New-Completion -Count '１')),
            @('ms が負', (New-Completion -Elapsed '-1')), @('ms が小数', (New-Completion -Elapsed '1.5')), @('ms が TimeSpan を超える', (New-Completion -Elapsed '922337203685478')),
            @('ms が long を超える', (New-Completion -Elapsed '9223372036854775808')), @('変更の有無が小文字', (New-Completion -Changed 'false')), @('変更の有無が空', (New-Completion -Changed '')),
            @('存在しない日付', (New-Completion -Utc '2027-02-30T03:04:05.1234567Z')), @('24 時', (New-Completion -Utc '2027-01-02T24:00:00.0000000Z')),
            @('60 秒', (New-Completion -Utc '2027-01-02T03:04:60.0000000Z')), @('UTC ではない', (New-Completion -Utc '2027-01-02T03:04:05.1234567+09:00')),
            @('Z がない', (New-Completion -Utc '2027-01-02T03:04:05.1234567')), @('小数 3 桁', (New-Completion -Utc '2027-01-02T03:04:05.123Z')),
            @('0 年', (New-Completion -Utc '0000-01-01T00:00:00.0000000Z')), @('平年の 2 月 29 日', (New-Completion -Utc '2027-02-29T00:00:00.0000000Z')),
            @('カテゴリの後の区切りなし', $good.Replace('[0] ', '[0]')), @('カテゴリの後の区切りが 2 つ', $good.Replace('[0] ', '[0]  ')),
            @('カテゴリの後がタブ', $good.Replace('[0] ', "[0]`t")), @('時刻の後の区切りなし', $good.Replace(' info:', 'info:')),
            @('レベルの後の区切りなし', $good.Replace('info: ', 'info:')), @('時刻の区切りが不一致', (New-Completion -Time '12:04.05.135')),
            @('時刻の区切りなし', (New-Completion -Time '120405.135')), @('別の行の後ろに連結', "$periodic$good"),
            @('ログ時刻が無効', (New-Completion -Time '25:00:00.000')), @('レベル違い', $good.Replace(' info: ', ' warn: ')),
            @('カテゴリ違い', $good.Replace('MultiLANServiceHost', 'Other')), @('EventId 違い', $good.Replace('[0]', '[1]')),
            @('前置きあり', "> $good"), @('後ろに余分な文字', "$good x"), @('2 行が連結', "$good$good"), @('JSON のファイルログ', "{`"message`":`"$good`"}"),
            @('前半が欠けた行', $good.Substring($good.IndexOf('FirstNotified'))), @('大文字・小文字違い', $good.Replace('NIC re-detection', 'nic Re-detection')))) {
        Assert-Case $case[0] (Invoke-Target @($good, $case[1])) 'INSUFFICIENT' '1:1/12/False' '' 'MalformedLine:1@2'
    }
    Assert-Case '破損行だけ' (Invoke-Target @(New-Completion -Count '0')) 'INSUFFICIENT' '' '' 'MalformedLine:1@1 NoCompletion:1@'

    # カテゴリの直後から末尾の 1 文字手前まで、どこで切れても有効な行とみなさない。
    $accepted = @(($good.IndexOf($category) + $category.Length)..($good.Length - 1) | Where-Object {
            $r = Invoke-Target -Bytes ($ascii.GetBytes($good.Substring(0, $_)))
            $r.Status -cne 'INSUFFICIENT' -or $r.CompletionCount -ne 0 -or $r.Reasons[0].Code -cne 'MalformedLine'
        })
    Assert-Equal '' ($accepted -join ' ') '途中で切れた完了行は、どの位置でも MalformedLine'

    # 本文の先頭がどこまで欠けても、有効な完了行と一緒にあるときに見逃さない。
    foreach ($case in @(@('完了行', $good, $good.Length), @('検出失敗', (New-Failure), (New-Failure).IndexOf(' System.')))) {
        $start = $case[1].IndexOf($category) + $category.Length + 1
        $prefix = $case[1].Substring(0, $start)
        $bodies = @(($start + 1)..($case[2] - 1) | ForEach-Object { $prefix + $case[1].Substring($_) })
        $r = Invoke-Target (@($good) + $bodies)
        Assert-Case "$($case[0])の本文の先頭が欠けた行" $r 'INSUFFICIENT' '1:1/12/False' '' "MalformedLine:$($bodies.Count)@2"
    }
    Assert-Case '本文の両端が欠けた行' (Invoke-Target @($good, "12:05:00.000 info: $category display state notif")) 'INSUFFICIENT' '1:1/12/False' '' 'MalformedLine:1@2'
    $tail = $good.Substring($good.IndexOf('FirstNotified'))
    Assert-Case '選択イベントの NIC 名が完了行の後半と同じ' (Invoke-Target @($good, "12:05:00.000 info: $category NIC selection set to explicit: $tail", "12:05:01.000 info: $category NIC selection set to explicit: Ethernet, $tail")) 'COMPLETED' '1:1/12/False'
    foreach ($byte in 0x80, 0x81, 0xA0, 0xFF) {
        $line = New-Completion -Time "12$([char]$byte)04$([char]$byte)05.135"
        Assert-Case "時刻が UTF-8 でも CP932 でもない ($byte)" (Invoke-Target -Bytes ([System.Text.Encoding]::GetEncoding(28591).GetBytes($line))) 'INSUFFICIENT' '' '' 'MalformedLine:1@1 NoCompletion:1@'
    }

    # BOM が示す文字コードとして不正な対象行。単独でも、有効な完了行と混在しても根拠にしない。
    $cp932Encoding = [System.Text.Encoding]::GetEncoding(932)
    $utf8 = New-Object System.Text.UTF8Encoding($false)
    $kanjiTime = '12時04時05.135'
    # 各行の '~' を、その文字コードで不正なバイト列に置き換える。
    function Get-BrokenBytes {
        param([System.Text.Encoding]$Encoding, [byte[]]$Invalid, [string]$Text)
        $parts = $Text.Split('~')
        $buffer = New-Object System.Collections.Generic.List[byte]
        for ($i = 0; $i -lt $parts.Count; $i++) {
            if ($i -gt 0) { $buffer.AddRange($Invalid) }
            $buffer.AddRange([byte[]]$Encoding.GetBytes($parts[$i]))
        }
        return , $buffer.ToArray()
    }
    $brokenTime = New-Completion -Time '12~04~05.135'
    $brokenFailure = (New-Failure).Replace('12:10:00.000', '12~10~00.000')
    foreach ($case in @(
            @('UTF-8 BOM に CP932', [byte[]](0xEF, 0xBB, 0xBF), $utf8, $cp932Encoding.GetBytes('時')),
            @('UTF-8 BOM に途中で切れた UTF-8', [byte[]](0xEF, 0xBB, 0xBF), $utf8, [byte[]](0xE6, 0x99)),
            @('UTF-16LE の未対の上位サロゲート', [byte[]](0xFF, 0xFE), [System.Text.Encoding]::Unicode, [byte[]](0x00, 0xD8)),
            @('UTF-16LE の未対の下位サロゲート', [byte[]](0xFF, 0xFE), [System.Text.Encoding]::Unicode, [byte[]](0x00, 0xDC)),
            @('UTF-16BE の未対の上位サロゲート', [byte[]](0xFE, 0xFF), [System.Text.Encoding]::BigEndianUnicode, [byte[]](0xD8, 0x00)),
            @('UTF-16LE の U+FFFD', [byte[]](0xFF, 0xFE), [System.Text.Encoding]::Unicode, [byte[]](0xFD, 0xFF)))) {
        $name, $bom, $textEncoding, $invalid = $case
        Assert-Case "$name → 単独" (Invoke-Target -Bytes ($bom + (Get-BrokenBytes $textEncoding $invalid $brokenTime))) 'INSUFFICIENT' '' '' 'MalformedLine:1@1 NoCompletion:1@'
        $r = Invoke-Target -Bytes ($bom + (Get-BrokenBytes $textEncoding $invalid ((New-Completion -Time $kanjiTime), $brokenTime, $brokenFailure, $good -join "`r`n")))
        Assert-Case "$name → 混在" $r 'INSUFFICIENT' '1:1/12/False 4:1/12/False' '' 'MalformedLine:2@2'
        Assert-Equal $kanjiTime $r.Completions[0].LogTime "$name → 有効な行の時刻"
        if ($name -notlike '*U+FFFD') {
            # 対象行は例外の本文まで検証し、無関係な行の不正なバイトは問わない。
            Assert-Case "$name → 例外の本文" (Invoke-Target -Bytes ($bom + (Get-BrokenBytes $textEncoding $invalid "$good`r`n$(New-Failure)~"))) 'INSUFFICIENT' '1:1/12/False' '' 'MalformedLine:1@2'
            Assert-Case "$name → 無関係な行" (Invoke-Target -Bytes ($bom + (Get-BrokenBytes $textEncoding $invalid "$periodic~`r`n$good"))) 'COMPLETED' '2:1/12/False'
        }
    }

    # ホストのほかの文言を製品ソースから集め、対象行の残りと誤らないこと。
    $others = @([regex]::Matches($hostSource, '_logger\.Log\w*\((?:\s*ex,)?\s*"([^"]+)"') | ForEach-Object { $_.Groups[1].Value } |
            Where-Object { $_ -cne $completedTemplate -and $_ -cne $failedTemplate })
    Assert-Equal 'True' ($others.Count -ge 10) 'ホストのほかの文言を集められる'
    Assert-Case 'ホストのほかの文言' (Invoke-Target (@($good) + @($others | ForEach-Object { "12:05:00.000 info: $category $_" }))) 'COMPLETED' '1:1/12/False'

    # --- 実行できない入力 ---
    foreach ($path in (Join-Path $tempDir 'none.log'), $tempDir) {
        $threw = $false
        try { & $target -LogPath $path | Out-Null } catch { $threw = $true }
        Assert-Equal 'True' $threw "$(Split-Path -Leaf $path) → エラー"
    }

    # 5.1 が UTF-8 として読む条件（Test-LongRunPs51Compat.ps1 と同じ。VELO-123）。
    foreach ($path in $target, $PSCommandPath) {
        $bytes = [System.IO.File]::ReadAllBytes($path)
        Assert-Equal 'EF-BB-BF' ([BitConverter]::ToString($bytes, 0, 3)) "$(Split-Path -Leaf $path) は UTF-8 BOM で始まる"
    }
}
finally { Remove-Item -LiteralPath $tempDir -Recurse -Force }

Write-Host ("結果: {0} 項目中 {1} 合格 / {2} 失敗" -f ($script:Pass + $script:Fail), $script:Pass, $script:Fail)
if ($script:Fail -gt 0) { exit 1 }
exit 0
