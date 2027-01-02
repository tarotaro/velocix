<#
.SYNOPSIS
    VELOCIX — 保存済みの長時間観測 JSONL を行単位で厳密に読む関数集（VELO-320 / VELO-328 / VELO-329）

.DESCRIPTION
    observe-longrun.ps1 が書いた形だけを受け入れ、破損や曖昧さのある行を区別する。
    ファイル I/O は行わない。confirm-nic-exclusion.ps1、summarize-nic-health.ps1、confirm-longrun-summary.ps1 が使う。
    先に lib/VelocixLongRun.ps1 をドットソースしておくこと。compare-tailscale-evidence.ps1 と new-t7-evidence.ps1 は
    JSON の検査だけを使うため不要。

.NOTES
    PowerShell 5.1 以上。エンコーディング: UTF-8 (BOM 付き) / LF。
#>

# ConvertFrom-Json は重複キーの前の値を捨て、7 では末尾コンマなども受け入れる。
# 情報が失われる前に、行が重複キーのない厳密な JSON（RFC 8259）のオブジェクト 1 つで
# あることを確認し、違えば例外にする。キーは PowerShell と同じく大文字・小文字を区別しない。
$tokenPattern = [regex]'"(?:[^"\\\x00-\x1f]|\\(?:["\\/bfnrt]|u[0-9a-fA-F]{4}))*"(?:[ \t\r\n]*:)?|[ \t\r\n]+|"|[^ \t\r\n{}\[\],:"]+'
$scalarPattern = [regex]'^(?:true|false|null|-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?)\z'
$containerPattern = [regex]'\{(?:k[0-9]+:v(?:,k[0-9]+:v)*)?\}|\[(?:v(?:,v)*)?\]'

function Assert-StrictJsonObject {
    param([string]$Json)
    $keyIds = New-Object 'System.Collections.Generic.Dictionary[string,int]' ([StringComparer]::OrdinalIgnoreCase)

    # 字句を、キーは k<番号>:、値は v に置き換える。
    $shape = $tokenPattern.Replace($Json, [System.Text.RegularExpressions.MatchEvaluator]{
            param($match)
            $token = $match.Value
            if ($token.Trim(" `t`r`n").Length -eq 0) { return '' }
            if ($token.Length -gt 1 -and $token[0] -eq '"') {
                if ($token[-1] -ne ':') { return 'v' }
                $key = [regex]::Unescape($token.Substring(1, $token.LastIndexOf('"') - 1))
                # .Count は、JSON に Count というキーがあるとその値を返す。
                if (-not $keyIds.ContainsKey($key)) { $keyIds[$key] = $keyIds.psbase.Count }
                return "k$($keyIds[$key]):"
            }
            if ($scalarPattern.IsMatch($token)) { return 'v' }
            throw "JSON の字句が不正です: $token"
        })
    if ($shape[0] -ne '{') { throw 'JSON のオブジェクトではありません。' }

    # 内側のオブジェクトと配列から順に v へ畳む。正しい JSON なら最後に v だけが残る。
    do {
        $before = $shape
        $shape = $containerPattern.Replace($before, [System.Text.RegularExpressions.MatchEvaluator]{
                param($match)
                $seen = @{}
                foreach ($key in [regex]::Matches($match.Value, 'k[0-9]+')) {
                    if ($seen.ContainsKey($key.Value)) { throw 'JSON のキーが重複しています。' }
                    $seen[$key.Value] = $true
                }
                return 'v'
            })
    } while ($shape -cne $before)
    if ($shape -cne 'v') { throw 'JSON の構造が不正です。' }
}

# pwsh 7 の ConvertFrom-Json は、時刻に見える文字列を DateTime に変え、元の表記を失う。
# 5.1 と同じ結果にするため、すべての文字列値の先頭に目印を付けて読み、Remove-TextMark で外す。
function Add-TextMark {
    param([string]$Json)
    return [regex]::Replace($Json, '"((?:[^"\\]|\\.)*)"(\s*:)?', [System.Text.RegularExpressions.MatchEvaluator]{
            param($match)
            if ($match.Groups[2].Success) { $match.Value } else { '"~' + $match.Groups[1].Value + '"' }
        })
}
function Remove-TextMark {
    param($Value)
    if ($Value -is [string]) { return $Value.Substring(1) }
    if ($Value -is [array]) { return , @(foreach ($item in $Value) { Remove-TextMark $item }) }
    if ($Value -is [System.Management.Automation.PSCustomObject]) {
        foreach ($property in $Value.PSObject.Properties) { $property.Value = Remove-TextMark $property.Value }
    }
    return $Value
}

function Assert-JsonObject {
    param($Value, [string[]]$Keys, [string]$Name)
    if ($Value -isnot [System.Management.Automation.PSCustomObject]) { throw "$Name がオブジェクトではありません。" }
    # -eq や -ccontains は NUL などの不可視文字を無視するため、序数で比べる。
    $names = [string[]]@($Value.PSObject.Properties | ForEach-Object { $_.Name })
    foreach ($key in $Keys) {
        if ([Array]::IndexOf($names, $key) -lt 0) { throw "$Name に $key がありません。" }
    }
}

function Test-JsonInteger {
    param($Value)
    return ($Value -is [int] -or $Value -is [long])
}

# observe-longrun.ps1 の Get-LongRunSampleRecord が書く形を確認する。変換関数は型を強制変換する
# ため、変換前の値で調べる。採取元が書き足した未知の項目は許す。
function Assert-CollectorRecord {
    param($Record)
    Assert-JsonObject $Record @('seq', 'timestampUtc', 'ipcOk', 'ipcError', 'processAlive', 'status', 'statistics', 'nics', 'process') 'サンプル'
    if (-not (Test-JsonInteger $Record.seq)) { throw 'seq が整数ではありません。' }
    if ($Record.ipcOk -isnot [bool]) { throw 'ipcOk が Boolean ではありません。' }
    if ($null -ne $Record.ipcError -and $Record.ipcError -isnot [string]) { throw 'ipcError が文字列ではありません。' }
    if ($null -ne $Record.processAlive -and $Record.processAlive -isnot [bool]) { throw 'processAlive が Boolean ではありません。' }
    if ($null -ne $Record.process) { Assert-JsonObject $Record.process @('pid', 'workingSetMB') 'process' }
    if (-not $Record.ipcOk -or $null -ne $Record.ipcError) { return }

    Assert-JsonObject $Record.status @('state', 'uptimeSeconds') 'status'
    if ($Record.status.state -isnot [string]) { throw 'state が文字列ではありません。' }
    if (-not (Test-JsonInteger $Record.status.uptimeSeconds)) { throw 'uptimeSeconds が整数ではありません。' }
    Assert-JsonObject $Record.statistics @('totalBytesSent') 'statistics'
    if (-not (Test-JsonInteger $Record.statistics.totalBytesSent)) { throw 'totalBytesSent が整数ではありません。' }

    if ($Record.nics -isnot [array]) { throw 'nics が配列ではありません。' }
    foreach ($nic in $Record.nics) {
        Assert-JsonObject $nic @('name', 'healthState', 'healthReason') 'nics の要素'
        if ($nic.name -isnot [string]) { throw 'name が文字列ではありません。' }
        if ($null -ne $nic.healthState -and $nic.healthState -isnot [string]) { throw 'healthState が文字列ではありません。' }
        if ($nic.healthReason -isnot [string]) { throw 'healthReason が文字列ではありません。' }
        # 欠落は FlagUnknown として扱う。大文字・小文字の違うキーは採取形式ではない。
        $flag = $nic.PSObject.Properties['isCandidate']
        if ($null -ne $flag -and $flag.Name -cne 'isCandidate') { throw 'isCandidate のキーが採取形式と異なります。' }
    }
}

# 空行を除く各行を { Line; Sample; IpcFailed; RawPid } として返す。Sample は ConvertFrom-LongRunSample の
# 結果で、UTF-8、JSON、採取形式のどれかが不正な行では $null。RawPid は型を変換する前の process.pid。
function Read-LongRunSampleEntries {
    param([byte[]]$Bytes)
    # 不正な UTF-8 をその行だけの破損として扱うため、バイト列を行に分けてから復号する。
    # Latin-1 は 1 バイトを 1 文字に写すので、元のバイト列へ戻せる。
    $latin1 = [System.Text.Encoding]::GetEncoding(28591)
    $strictUtf8 = New-Object System.Text.UTF8Encoding($false, $true)
    $lineNumber = 0
    foreach ($rawLine in $latin1.GetString($Bytes).Split([char]10)) {
        $lineNumber++
        if ($rawLine.Trim(" `t`r").Length -eq 0) { continue }
        $sample = $null
        $ipcFailed = $false
        $rawPid = $null
        try {
            $line = $strictUtf8.GetString($latin1.GetBytes($rawLine))
            if ($lineNumber -eq 1) { $line = $line.TrimStart([char]0xFEFF) }
            Assert-StrictJsonObject $line
            # 7 の ConvertFrom-Json は時刻を DateTime に変えるため、元の文字列で調べる。入れ子の
            # 同名キーに一致しないよう、採取スクリプトが書く行頭の seq, timestampUtc に固定する。
            if ($line -cnotmatch '^[ \t\r\n]*\{[ \t\r\n]*"seq"[ \t\r\n]*:[ \t\r\n]*[0-9]+[ \t\r\n]*,[ \t\r\n]*"timestampUtc"[ \t\r\n]*:[ \t\r\n]*"[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]{3}Z"') {
                throw 'timestampUtc が UTC の時刻ではありません。'
            }
            $raw = $line | ConvertFrom-Json
            Assert-CollectorRecord $raw
            # ipcOk=true でも、採取途中で失敗すると ipcError が入り、nics などが欠ける。
            $ipcFailed = -not $raw.ipcOk -or $null -ne $raw.ipcError
            if ($null -ne $raw.process) { $rawPid = $raw.process.pid }
            $sample = ConvertFrom-LongRunSample -Json $line
        }
        catch { $sample = $null }
        [PSCustomObject]@{ Line = $lineNumber; Sample = $sample; IpcFailed = $ipcFailed; RawPid = $rawPid }
    }
}

# NIC によらない欠測を各行に付ける。Unusable はサンプルを使えない理由、Breaks は直前から連続しない理由。
function Add-ContinuityCodes {
    param([object[]]$Entries, [double]$SampleIntervalSec)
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
