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
                if (-not $keyIds.ContainsKey($key)) { $keyIds[$key] = $keyIds.Count }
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

$file = Get-Item -LiteralPath $SamplesPath
if ($file -isnot [System.IO.FileInfo]) { throw "ファイルではありません: $SamplesPath" }

$commitTime = Get-CollectorCommitTime $CollectorCommit
$collectorConfirmed = $null -ne $commitTime

$sampleCount = 0
$excludedCount = 0
$candidateCount = 0
$firstUtc = $null
$lastUtc = $null
$lineNumber = 0
$expectedSeq = 1

# 不正な UTF-8 をその行だけの破損として扱うため、バイト列を行に分けてから復号する。
# Latin-1 は 1 バイトを 1 文字に写すので、元のバイト列へ戻せる。
$bytes = [System.IO.File]::ReadAllBytes($file.FullName)
$latin1 = [System.Text.Encoding]::GetEncoding(28591)
$strictUtf8 = New-Object System.Text.UTF8Encoding($false, $true)

foreach ($rawLine in $latin1.GetString($bytes).Split([char]10)) {
    $lineNumber++
    if ($rawLine.Trim(" `t`r").Length -eq 0) { continue }
    $sampleCount++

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
        $sample = ConvertFrom-LongRunSample -Json $line
    }
    catch {
        Add-Reason CorruptLine $lineNumber
        $expectedSeq++
        continue
    }

    if ($raw.seq -ne $expectedSeq) { Add-Reason SequenceGap $lineNumber }
    $expectedSeq = $raw.seq + 1

    if ($null -eq $firstUtc -or $sample.TimestampUtc -lt $firstUtc) { $firstUtc = $sample.TimestampUtc }
    if ($null -eq $lastUtc -or $sample.TimestampUtc -gt $lastUtc) { $lastUtc = $sample.TimestampUtc }
    if ($null -ne $commitTime -and
        ([DateTimeOffset]$sample.TimestampUtc).ToUnixTimeSeconds() -lt $commitTime) {
        Add-Reason CollectorMismatch $lineNumber
        $collectorConfirmed = $false
    }

    if ($ipcFailed) { Add-Reason IpcFailed $lineNumber; continue }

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
