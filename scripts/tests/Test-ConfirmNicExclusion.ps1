<#
.SYNOPSIS
    VELOCIX — confirm-nic-exclusion.ps1 の合成回帰テスト（VELO-320）

.DESCRIPTION
    一時ディレクトリの合成 JSONL だけを使う。git は合成応答に差し替え、履歴の有無に
    依存しないようにする（実際の履歴での確認は、修正コミットがある場合だけ行う）。
    B4 の実機判定ではない。Test-VelocixLongRun.ps1 からも実行される。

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

$target = Join-Path (Split-Path -Parent $PSScriptRoot) 'confirm-nic-exclusion.ps1'
$goodCommit = 'a' * 40
$oldCommit = 'b' * 40
$unknownCommit = 'c' * 40
# 合成の採取元コミット時刻。サンプルはこの 1 時間後から始まる。
$commitTime = [DateTimeOffset]::new(2027, 1, 2, 0, 0, 0, [TimeSpan]::Zero)

function New-Nic {
    param([string]$Name, [string]$Flag = ',"isCandidate":false')
    return '{"name":"' + $Name + '"' + $Flag + ',"healthState":"Healthy","healthReason":"ok"}'
}
$ethernet = New-Nic 'イーサネット' ',"isCandidate":true'
$excluded = New-Nic 'Tailscale'
$candidate = New-Nic 'Tailscale' ',"isCandidate":true'

function New-Line {
    param([int]$Seq, [string[]]$Nics, [string]$IpcOk = 'true', [int]$OffsetSec = 3600)
    $utc = $commitTime.AddSeconds($OffsetSec + $Seq).ToString('yyyy-MM-ddTHH:mm:ss.fffZ', [Globalization.CultureInfo]::InvariantCulture)
    return '{"seq":' + $Seq + ',"timestampUtc":"' + $utc + '","ipcOk":' + $IpcOk +
        ',"ipcError":null,"processAlive":null,"process":null,"status":{"state":"Running","uptimeSeconds":100},"statistics":{"totalBytesSent":0},"nics":[' + ($Nics -join ',') + ']}'
}
function New-FailedLine {
    param([int]$Seq)
    return '{"seq":' + $Seq + ',"timestampUtc":"2027-01-02T01:30:00.000Z","ipcOk":false,"ipcError":"timeout","processAlive":null,"process":null,"status":null,"statistics":null,"nics":null}'
}

$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ('velocix-nic-exclusion-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempDir | Out-Null
$samplesPath = Join-Path $tempDir 'samples [1].jsonl'   # 角括弧がワイルドカードとして展開されないこと

function Invoke-Target {
    param([string[]]$Lines, [string]$Commit = $goodCommit, [string]$Name = 'Tailscale', [byte[]]$Bytes)
    # 採取スクリプトと同じ BOM なし UTF-8。
    if (-not $Bytes) { $Bytes = (New-Object System.Text.UTF8Encoding($false)).GetBytes((@($Lines | ForEach-Object { "$_`n" }) -join '')) }
    [System.IO.File]::WriteAllBytes($samplesPath, $Bytes)
    $arguments = @{ SamplesPath = $samplesPath; AdapterName = $Name }
    if ($Commit) { $arguments.CollectorCommit = $Commit }
    $result = & $target @arguments
    $result | Add-Member -NotePropertyName ExitCode -NotePropertyValue $LASTEXITCODE
    return $result
}

function Assert-Case {
    param([string]$Name, $Result, [string]$Status, [string]$Reasons = '', [string]$Counts)
    Assert-Equal $Status $Result.Status "$Name → Status"
    Assert-Equal @{ EXCLUDED = 0; INSUFFICIENT = 2; CANDIDATE = 3 }[$Status] $Result.ExitCode "$Name → 終了コード"
    Assert-Equal $Reasons (@($Result.Reasons | ForEach-Object { '{0}:{1}@{2}' -f $_.Code, $_.Count, $_.FirstLine }) -join ' ') "$Name → Reasons"
    if ($Counts) {
        Assert-Equal $Counts ('{0}/{1}/{2}' -f $Result.SampleCount, $Result.ExcludedCount, $Result.CandidateCount) "$Name → 全件/除外/候補"
    }
}

try {
    # --- 実際の git 履歴（差し替え前。shallow クローンでは省略）---
    $fix = '3e2fdd9e2ace2fb1e3f7e164e6dd99f22c1f2b25'
    $ErrorActionPreference = 'Continue'
    & git -C $PSScriptRoot rev-parse --verify --quiet "$fix^{commit}" 2>$null | Out-Null
    $hasHistory = $LASTEXITCODE -eq 0
    $ErrorActionPreference = 'Stop'
    $okLines = @(1..3 | ForEach-Object { New-Line $_ @($ethernet, $excluded) })
    if ($hasHistory) {
        Assert-Case '実履歴: 修正コミット' (Invoke-Target $okLines $fix) 'EXCLUDED'
        Assert-Case '実履歴: 修正の親' (Invoke-Target $okLines (git -C $PSScriptRoot rev-parse "$fix^1")) 'INSUFFICIENT' 'CollectorTooOld:1@'
        Assert-Case '実履歴: 存在しない SHA' (Invoke-Target $okLines $unknownCommit) 'INSUFFICIENT' 'CollectorUnknown:1@'
    }
    else { Write-Host '省略: 修正コミットが履歴にないため、実際の git での確認は行わない。' }

    function git {
        $commit = $args[-1]
        $global:LASTEXITCODE = if ($commit -eq $goodCommit) { 0 } elseif ($commit -eq $oldCommit) { 1 } else { 128 }
        if ($args -contains 'show') { $commitTime.ToUnixTimeSeconds() }
    }

    # --- 除外 ---
    $r = Invoke-Target $okLines
    Assert-Case '明示的な false' $r 'EXCLUDED' '' '3/3/0'
    Assert-Equal 'True' $r.CollectorConfirmed '採取元を確認済み'
    Assert-Equal '2027-01-02T01:00:01.000Z' $r.FirstSampleUtc '最初のサンプル時刻'
    Assert-Equal '2027-01-02T01:00:03.000Z' $r.LastSampleUtc '最後のサンプル時刻'
    Assert-Equal (Get-FileHash -LiteralPath $samplesPath).Hash $r.SamplesSha256 '入力の SHA-256'
    Assert-Case '日本語名' (Invoke-Target @(New-Line 1 @($excluded, (New-Nic '仮想 アダプター 表'))) -Name '仮想 アダプター 表') 'EXCLUDED' '' '1/1/0'
    Assert-Case '空行は無視' (Invoke-Target @($okLines[0], '', $okLines[1])) 'EXCLUDED' '' '2/2/0'

    # --- 候補入り ---
    Assert-Case '明示的な true' (Invoke-Target @(New-Line 1 @($candidate))) 'CANDIDATE' '' '1/0/1'
    Assert-Case '途中で true' (Invoke-Target @($okLines[0], (New-Line 2 @($candidate)), $okLines[2])) 'CANDIDATE' '' '3/2/1'
    Assert-Case 'true と採取失敗' (Invoke-Target @((New-Line 1 @($candidate)), (New-FailedLine 2))) 'CANDIDATE' 'IpcFailed:1@2' '2/0/1'

    # --- フラグが不明 ---
    foreach ($case in @(
            @('欠落', ''), @('null', ',"isCandidate":null'), @('文字列 false', ',"isCandidate":"false"'),
            @('文字列 true', ',"isCandidate":"true"'), @('数値 0', ',"isCandidate":0'), @('配列', ',"isCandidate":[false]'))) {
        $line = New-Line 2 @($ethernet, (New-Nic 'Tailscale' $case[1]))
        Assert-Case "フラグ $($case[0])" (Invoke-Target @($okLines[0], $line)) 'INSUFFICIENT' 'FlagUnknown:1@2' '2/1/0'
    }

    # --- 対象行 ---
    Assert-Case '対象行の欠落' (Invoke-Target @($okLines[0], (New-Line 2 @($ethernet)))) 'INSUFFICIENT' 'TargetMissing:1@2' '2/1/0'
    Assert-Case 'nics が空' (Invoke-Target @(New-Line 1 @())) 'INSUFFICIENT' 'TargetMissing:1@1' '1/0/0'
    Assert-Case '重複 (false, false)' (Invoke-Target @($okLines[0], (New-Line 2 @($excluded, $excluded)))) 'INSUFFICIENT' 'TargetDuplicate:1@2' '2/1/0'
    Assert-Case '重複 (false, true)' (Invoke-Target @(New-Line 1 @($excluded, $candidate))) 'INSUFFICIENT' 'TargetDuplicate:1@1' '1/0/0'
    foreach ($other in 'tailscale', 'Tailscale 2', 'Tailscale ', "Tail$([char]0x200B)scale") {
        Assert-Case "別名 '$other'" (Invoke-Target @(New-Line 1 @(New-Nic $other))) 'INSUFFICIENT' 'TargetMissing:1@1'
    }
    Assert-Case 'ワイルドカードは名前として扱う' (Invoke-Target $okLines -Name 'Tail*') 'INSUFFICIENT' 'TargetMissing:3@1' '3/0/0'
    Assert-Case 'name が配列' (Invoke-Target @((New-Line 1 @($excluded)).Replace('"Tailscale"', '["Tailscale"]'))) 'INSUFFICIENT' 'CorruptLine:1@1'

    # --- サンプルの欠損 ---
    Assert-Case '一部の採取失敗' (Invoke-Target @($okLines[0], (New-FailedLine 2), $okLines[2])) 'INSUFFICIENT' 'IpcFailed:1@2' '3/2/0'
    Assert-Case '全件の採取失敗' (Invoke-Target @((New-FailedLine 1), (New-FailedLine 2))) 'INSUFFICIENT' 'IpcFailed:2@1' '2/0/0'
    Assert-Case '空ファイル' (Invoke-Target @()) 'INSUFFICIENT' 'NoSamples:1@' '0/0/0'
    Assert-Case '空行だけ' (Invoke-Target @('', '  ')) 'INSUFFICIENT' 'NoSamples:1@' '0/0/0'
    Assert-Case '途中で切れた行' (Invoke-Target @($okLines[0], $okLines[1].Substring(0, 80))) 'INSUFFICIENT' 'CorruptLine:1@2' '2/1/0'
    Assert-Case 'NUL だけの行' (Invoke-Target @($okLines[0], ("$([char]0)" * 8))) 'INSUFFICIENT' 'CorruptLine:1@2' '2/1/0'
    Assert-Case 'JSON の null' (Invoke-Target @($okLines[0], 'null')) 'INSUFFICIENT' 'CorruptLine:1@2' '2/1/0'
    Assert-Case '必須項目の欠落' (Invoke-Target @('{"seq":1,"ipcOk":true}')) 'INSUFFICIENT' 'CorruptLine:1@1' '1/0/0'
    Assert-Case 'ipcOk が文字列' (Invoke-Target @(New-Line 1 @($excluded) '"false"')) 'INSUFFICIENT' 'CorruptLine:1@1' '1/0/0'
    Assert-Case '行の欠落' (Invoke-Target @($okLines[0], $okLines[2])) 'INSUFFICIENT' 'SequenceGap:1@2' '2/2/0'
    Assert-Case '先頭の欠落' (Invoke-Target @($okLines[1], $okLines[2])) 'INSUFFICIENT' 'SequenceGap:1@1' '2/2/0'
    Assert-Case '行の重複' (Invoke-Target @($okLines[0], $okLines[0])) 'INSUFFICIENT' 'SequenceGap:1@2' '2/2/0'

    # --- 変換で失われる情報（PR #252 レビュー指摘）---
    $line2 = $okLines[1]
    $corruptCases = [ordered]@{
        'isCandidate の重複 (true, false)' = $line2.Replace('"isCandidate":false', '"isCandidate":true,"isCandidate":false')
        'isCandidate の重複 (エスケープ)'  = $line2.Replace('"isCandidate":false', '"isCandid\u0061te":true,"isCandidate":false')
        'isCandidate の重複 (大文字違い)'  = $line2.Replace('"isCandidate":false', '"IsCandidate":true,"isCandidate":false')
        'ipcOk の重複 (false, true)'       = $line2.Replace('"ipcOk":true', '"ipcOk":false,"ipcOk":true')
        'nics の重複'                      = $line2.Replace('"nics":', '"nics":[],"nics":')
        'status 内の重複'                  = $line2.Replace('"state":"Running"', '"state":"Error","state":"Running"')
        'キーの大文字違い'                 = $line2.Replace('"isCandidate":false', '"ISCANDIDATE":false')
        'nics が単一オブジェクト'          = (New-Line 2 @($excluded)).Replace('[', '').Replace(']', '')
        'nics が null'                     = $line2 -replace '"nics":\[.*\]', '"nics":null'
        'nics の要素が null'               = $line2.Replace('"nics":[', '"nics":[null,')
        'nics の要素が配列'                = (New-Line 2 @("[$excluded]"))
        'status が配列'                    = $line2 -replace '"status":(\{.*?\})', '"status":[$1]'
        'state が数値'                     = $line2.Replace('"Running"', '1')
        'uptimeSeconds が文字列'           = $line2.Replace('"uptimeSeconds":100', '"uptimeSeconds":"100"')
        'ipcError の欠落'                  = $line2.Replace('"ipcError":null,', '')
        'キーに不可視文字'                 = $line2.Replace('"ipcError"', '"ipcError\u0000"')
        'タイムゾーンのない時刻'           = $line2.Replace('.000Z"', '.000"')
        '入れ子だけが UTC (statistics)'    = $line2.Replace('2027-01-02T', '2027-01-03T').Replace('.000Z"', '.000"').Replace('"totalBytesSent":0', '"totalBytesSent":0,"timestampUtc":"2027-01-03T01:00:02.000Z"')
        '入れ子だけが UTC (先頭)'          = $line2.Replace('2027-01-02T', '2027-01-03T').Replace('.000Z"', '.000"').Replace('{"seq"', '{"x":{"seq":2,"timestampUtc":"2027-01-03T01:00:02.000Z"},"seq"')
        '文字列の中だけが UTC'             = $line2.Replace('2027-01-02T', '2027-01-03T').Replace('.000Z"', '.000"').Replace('"Running"', '"\"timestampUtc\":\"2027-01-03T01:00:02.000Z\""')
        'オフセット付きの時刻'             = $line2.Replace('.000Z"', '.000+09:00"')
        'ミリ秒のない時刻'                 = $line2.Replace('.000Z"', 'Z"')
        '存在しない日付'                   = $line2.Replace('2027-01-02T', '2027-02-30T')
        '行全体が配列'                     = "[$line2]"
        '末尾コンマ (行)'                  = $line2 + ','
        '末尾コンマ (配列)'                = $line2.Replace(']}', ',]}')
        '末尾コンマ (オブジェクト)'        = $line2.Substring(0, $line2.Length - 1) + ',}'
        '1 行に 2 サンプル'                = $line2 + $line2
        'コメント'                         = $line2 + '/* x */'
        '単一引用符'                       = $line2.Replace('"Running"', "'Running'")
        '引用符のないキー'                 = $line2.Replace('"seq"', 'seq')
        '先頭ゼロの数値'                   = $line2.Replace('"uptimeSeconds":100', '"uptimeSeconds":0100')
        'NaN'                              = $line2.Replace('"totalBytesSent":0', '"totalBytesSent":0,"x":NaN')
        '文字列内の制御文字'               = $line2.Replace('Running', "Run`tning")
        '末尾の NUL'                       = $line2 + [char]0
        'JSON ではない空白だけの行'        = [string][char]0xA0
    }
    foreach ($name in $corruptCases.Keys) {
        Assert-Case $name (Invoke-Target @($okLines[0], $corruptCases[$name], $okLines[2])) 'INSUFFICIENT' 'CorruptLine:1@2' '3/2/0'
    }
    Assert-Case '採取途中のエラー (ipcOk=true)' (Invoke-Target @($okLines[0], $line2.Replace('"ipcError":null', '"ipcError":"x"'))) 'INSUFFICIENT' 'IpcFailed:1@2' '2/1/0'
    Assert-Case '採取途中のエラー (nics=null)' (Invoke-Target @($okLines[0], ($corruptCases['nics が null'].Replace('"ipcError":null', '"ipcError":"x"')))) 'INSUFFICIENT' 'IpcFailed:1@2' '2/1/0'

    # 不正な UTF-8 は、その行だけを破損とする。@ を 1 バイトずつ置き換える。
    foreach ($bad in @(@('FF', @(0xFF)), @('途中で切れた文字', @(0xE3, 0x82)), @('冗長表現', @(0xC0, 0xAF)))) {
        $latin1 = [System.Text.Encoding]::GetEncoding(28591)
        $badText = $latin1.GetString([byte[]]$bad[1])
        $bytes = $latin1.GetBytes((New-Line 1 @($excluded)) + "`n" + (New-Line 2 @($excluded)).Replace('Running', "Run$badText") + "`n" + (New-Line 3 @($excluded)) + "`n")
        Assert-Case "不正な UTF-8 ($($bad[0]))" (Invoke-Target -Bytes $bytes) 'INSUFFICIENT' 'CorruptLine:1@2' '3/2/0'
    }

    # --- 正しい JSON を破損扱いにしない ---
    $tricky = $line2.Replace('"Running"', '"Run {}[],: \" \\ \u0027 \/ 表"').Replace('"totalBytesSent":0', '"totalBytesSent":0,"rate":-1.5E+3,"empty":{},"list":[[],{"a":1},{"a":2}],"仮想 \"NIC\"":true')
    Assert-Case '記号・エスケープ・入れ子' (Invoke-Target @($okLines[0], $tricky)) 'EXCLUDED' '' '2/2/0'
    Assert-Case '空白と CRLF' (Invoke-Target @(($okLines[0] + "`r"), ($line2.Replace('":', '" : ').Replace(',"', " ,`t`"") + " `r"))) 'EXCLUDED' '' '2/2/0'

    # 実際の採取関数の出力を、観測スクリプトと同じ引数で保存したもの。
    $observePath = Join-Path (Split-Path -Parent $PSScriptRoot) 'observe-longrun.ps1'
    $ast = [System.Management.Automation.Language.Parser]::ParseFile($observePath, [ref]$null, [ref]$null)
    $collector = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Get-LongRunSampleRecord' }, $true)
    . (Join-Path (Split-Path -Parent $PSScriptRoot) 'lib/VelocixLongRun.ps1')
    . ([scriptblock]::Create($collector.Extent.Text))
    $PipeName = 'synthetic'; $ConnectTimeoutMs = 500; $IpcReadTimeoutMs = 500
    function Invoke-VelocixIpcMethods {
        param($PipeName, $Methods, $ConnectTimeoutMs, $ReadTimeoutMs)
        if ($ipcFails) { throw 'timeout' }
        return @{
            status     = '{"state":"Running","uptimeSeconds":1,"detail":"<it''s & 表>"}' | ConvertFrom-Json
            nics       = ('{"nics":[' + $excluded + ']}') | ConvertFrom-Json
            statistics = '{"totalBytesSent":0,"perNic":[{"name":"a"},{"name":"b"}]}' | ConvertFrom-Json
        }
    }
    $ipcFails = $false
    # 時刻だけは、合成の採取元コミットより後に置き換える。
    function Get-CollectedLine {
        param([int]$Seq, [int]$ObservePid)
        $record = Get-LongRunSampleRecord -Seq $Seq -ObservePid $ObservePid
        $record.timestampUtc = $commitTime.AddSeconds($Seq).ToString('yyyy-MM-ddTHH:mm:ss.fffZ', [Globalization.CultureInfo]::InvariantCulture)
        return $record | ConvertTo-Json -Compress -Depth 6
    }
    $collected = @((Get-CollectedLine 1 0), (Get-CollectedLine 2 $PID))
    Assert-Case '実際の採取関数の出力' (Invoke-Target $collected) 'EXCLUDED' '' '2/2/0'
    $ipcFails = $true
    $collected += Get-CollectedLine 3 0
    Assert-Case '実際の採取関数の失敗' (Invoke-Target $collected) 'INSUFFICIENT' 'IpcFailed:1@3' '3/2/0'

    # --- 採取元 ---
    $r = Invoke-Target $okLines $oldCommit
    Assert-Case '旧版の false' $r 'INSUFFICIENT' 'CollectorTooOld:1@' '3/3/0'
    Assert-Equal 'False' $r.CollectorConfirmed '旧版は確認済みにしない'
    Assert-Case '採取元が未指定' (Invoke-Target $okLines '') 'INSUFFICIENT' 'CollectorUnknown:1@' '3/3/0'
    Assert-Case '採取元を確認できない' (Invoke-Target $okLines $unknownCommit) 'INSUFFICIENT' 'CollectorUnknown:1@' '3/3/0'
    Assert-Case '旧版の true' (Invoke-Target @(New-Line 1 @($candidate)) $oldCommit) 'INSUFFICIENT' 'CollectorTooOld:1@' '1/0/1'
    Assert-Case 'コミットより前のサンプル' (Invoke-Target @(New-Line 1 @($excluded) 'true' -3600)) 'INSUFFICIENT' 'CollectorMismatch:1@1' '1/1/0'

    # --- 実行できない入力 ---
    foreach ($case in @(
            @('存在しないファイル', @{ SamplesPath = (Join-Path $tempDir 'none.jsonl'); AdapterName = 'Tailscale' }),
            @('ディレクトリ', @{ SamplesPath = $tempDir; AdapterName = 'Tailscale' }),
            @('短い SHA', @{ SamplesPath = $samplesPath; AdapterName = 'Tailscale'; CollectorCommit = '3e2fdd9' }),
            @('空白の名前', @{ SamplesPath = $samplesPath; AdapterName = ' ' }))) {
        $arguments = $case[1]
        $threw = $false
        try { & $target @arguments | Out-Null } catch { $threw = $true }
        Assert-Equal 'True' $threw "$($case[0]) → エラー"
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
