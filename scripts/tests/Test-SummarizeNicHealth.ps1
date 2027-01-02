<#
.SYNOPSIS
    VELOCIX — summarize-nic-health.ps1 の合成回帰テスト（VELO-328）

.DESCRIPTION
    一時ディレクトリの合成 JSONL だけを使う。B4 の実機判定ではない。行の形式の検査は
    lib/VelocixSampleReader.ps1 を共用する Test-ConfirmNicExclusion.ps1 が網羅する。
    Test-VelocixLongRun.ps1 からも実行される。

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

$scripts = Split-Path -Parent $PSScriptRoot
$target = Join-Path $scripts 'summarize-nic-health.ps1'
$base = [DateTime]::new(2027, 1, 2, 1, 0, 0, [DateTimeKind]::Utc)
$A = 'イーサネット'
$B = 'イーサネット 2'

function New-Nic {
    param([string]$Name, [string]$State)
    $value = if ($State -ceq 'null') { 'null' } else { "`"$State`"" }
    return '{"name":"' + $Name + '","isCandidate":true,"healthState":' + $value + ',"healthReason":"r-' + $State + '"}'
}
# seq N は 01:00:00 の N*10 秒後。-At で秒を変える。
function New-Line {
    param([int]$Seq, [string[]]$Nics, [int]$Uptime = (100 + $Seq * 10), [int]$At = ($Seq * 10), [string]$Alive = 'true')
    $utc = $base.AddSeconds($At).ToString('yyyy-MM-ddTHH:mm:ss.fffZ', [Globalization.CultureInfo]::InvariantCulture)
    return '{"seq":' + $Seq + ',"timestampUtc":"' + $utc + '","ipcOk":true,"ipcError":null,"processAlive":' + $Alive +
        ',"status":{"state":"Running","uptimeSeconds":' + $Uptime + '},"statistics":{"totalBytesSent":0},"nics":[' + ($Nics -join ',') +
        '],"process":{"pid":1,"workingSetMB":1}}'
}
function New-FailedLine {
    param([int]$Seq)
    $utc = $base.AddSeconds($Seq * 10).ToString('yyyy-MM-ddTHH:mm:ss.fffZ', [Globalization.CultureInfo]::InvariantCulture)
    return '{"seq":' + $Seq + ',"timestampUtc":"' + $utc + '","ipcOk":false,"ipcError":"timeout","processAlive":true,"status":null,"statistics":null,"nics":null,"process":null}'
}
# 状態を並べた 1 NIC の観測。'-' は IPC 失敗。
function New-Series {
    param([string[]]$States)
    for ($i = 0; $i -lt $States.Count; $i++) {
        if ($States[$i] -ceq '-') { New-FailedLine ($i + 1) } else { New-Line ($i + 1) @(New-Nic $A $States[$i]) }
    }
}

$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ('velocix-nic-health-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempDir | Out-Null
$samplesPath = Join-Path $tempDir 'samples [1].jsonl'   # 角括弧がワイルドカードとして展開されないこと

function Invoke-Target {
    param([string[]]$Lines, [string[]]$Name = $A, [int]$Interval = 10)
    [System.IO.File]::WriteAllText($samplesPath, (@($Lines | ForEach-Object { "$_`n" }) -join ''), (New-Object System.Text.UTF8Encoding($false)))
    $result = & $target -SamplesPath $samplesPath -NicName $Name -SampleIntervalSec $Interval
    $result | Add-Member -NotePropertyName ExitCode -NotePropertyValue $LASTEXITCODE
    return $result
}
function Get-Time { param($Utc) if ($Utc) { $Utc.Substring(14, 5) } else { '?' } }
function Format-Transitions {
    param($Nic)
    return (@($Nic.Transitions | ForEach-Object { '{0}>{1}@{2}-{3}' -f $_.From, $_.To, (Get-Time $_.PreviousSampleUtc), (Get-Time $_.ObservedAtUtc) }) -join ' ')
}
function Format-Gaps {
    param($Nic)
    return (@($Nic.Gaps | ForEach-Object {
                '{0}:{1}@{2}-{3}{4}' -f ($_.Codes -join '+'), $_.MissingSamples, (Get-Time $_.FromUtc), (Get-Time $_.ToUtc), $(if ($_.StateDiffers) { '!' })
            }) -join ' ')
}
# Counts は 確認できた件数/欠測件数。Gaps の ! は前後の状態が違うこと。
function Assert-Case {
    param([string]$Name, $Result, [string]$Status, [string]$Counts, [string]$Transitions = '', [string]$Gaps = '')
    $nic = $Result.Nics[0]
    Assert-Equal $Status $Result.Status "$Name → Status"
    Assert-Equal $Status $nic.Status "$Name → NIC の Status"
    Assert-Equal @{ ALL_AVAILABLE = 0; INSUFFICIENT = 2; NOT_ALL_AVAILABLE = 3 }[$Status] $Result.ExitCode "$Name → 終了コード"
    Assert-Equal $Counts "$($nic.ObservedSamples)/$($nic.MissingSamples)" "$Name → 確認/欠測"
    Assert-Equal $Transitions (Format-Transitions $nic) "$Name → Transitions"
    Assert-Equal $Gaps (Format-Gaps $nic) "$Name → Gaps"
}

try {
    # --- 欠測なし ---
    $r = Invoke-Target (New-Series Available, Available, Available)
    Assert-Case '正常安定' $r 'ALL_AVAILABLE' '3/0'
    Assert-Equal 'NOT_EVALUATED' $r.B4Verdict 'B4 は判定しない'
    Assert-Equal '3 2027-01-02T01:00:10.000Z 2027-01-02T01:00:30.000Z' "$($r.SampleCount) $($r.FirstSampleUtc) $($r.LastSampleUtc)" '採取期間'
    Assert-Equal (Get-FileHash -LiteralPath $samplesPath).Hash $r.SamplesSha256 '入力の SHA-256'
    Assert-Equal 0 @($r.Nics[0].Reasons).Count '正常安定: 理由なし'

    $r = Invoke-Target (New-Series Available, Degraded, Stopped, Stopped, Revalidating, Available)
    Assert-Case '状態遷移' $r 'NOT_ALL_AVAILABLE' '6/0' ('Available>Degraded@00:10-00:20 Degraded>Stopped@00:20-00:30 ' +
        'Stopped>Revalidating@00:40-00:50 Revalidating>Available@00:50-01:00')
    Assert-Equal 'r-Stopped 3 3' "$($r.Nics[0].Transitions[1].Reason) $($r.Nics[0].Transitions[1].Seq) $($r.Nics[0].Transitions[1].Line)" '遷移の理由と行'
    Assert-Equal '2/1/2/1' (@($r.Nics[0].StateCounts.PSObject.Properties | ForEach-Object { $_.Value }) -join '/') '状態ごとの件数'
    Assert-Case '戻らない遷移' (Invoke-Target (New-Series Available, Stopped)) 'NOT_ALL_AVAILABLE' '2/0' 'Available>Stopped@00:10-00:20'
    Assert-Case '停止のまま安定' (Invoke-Target (New-Series Stopped, Stopped)) 'NOT_ALL_AVAILABLE' '2/0'

    # --- 複数 NIC ---
    $mixed = @(
        (New-Line 1 @((New-Nic $A Available), (New-Nic 'Tailscale' null), (New-Nic $B Available)))
        (New-Line 2 @((New-Nic $B Stopped), (New-Nic $A Available)))
        (New-Line 3 @((New-Nic $A Available), (New-Nic 'x' Bogus), (New-Nic 'x' Stopped)))
    )
    $r = Invoke-Target $mixed @($A, $B, $A)
    Assert-Equal 'INSUFFICIENT 2 2' "$($r.Status) $($r.ExitCode) $(@($r.Nics).Count)" '混在: 全体は不足を優先'
    Assert-Equal "$A ALL_AVAILABLE  " "$($r.Nics[0].NicName) $($r.Nics[0].Status) $(Format-Transitions $r.Nics[0]) $(Format-Gaps $r.Nics[0])" '混在: 他の NIC の異常は影響しない'
    Assert-Equal "$B INSUFFICIENT Available>Stopped@00:10-00:20 TargetMissing:1@00:20-?" "$($r.Nics[1].NicName) $($r.Nics[1].Status) $(Format-Transitions $r.Nics[1]) $(Format-Gaps $r.Nics[1])" '混在: 遷移と欠落'
    Assert-Equal 'NOT_ALL_AVAILABLE 3' "$((Invoke-Target $mixed[0..1] @($A, $B)) | ForEach-Object { "$($_.Status) $($_.ExitCode)" })" '混在: 遷移だけ'

    # --- 対象を確認できないサンプル（2 件目だけを差し替える）---
    $good = @(New-Series Available, Available, Available)
    $bad = [ordered]@{
        'TargetMissing 行がない'            = New-Line 2 @(New-Nic $B Available)
        'TargetMissing nics が空'           = New-Line 2 @()
        'TargetDuplicate 同じ名前'          = New-Line 2 @((New-Nic $A Available), (New-Nic $A Available))
        'TargetDuplicate 状態が違う'        = New-Line 2 @((New-Nic $A Available), (New-Nic $A Stopped))
        'HealthUnknown 未知の値'            = New-Line 2 @(New-Nic $A Healthy)
        'HealthUnknown null'                = New-Line 2 @(New-Nic $A null)
        'HealthUnknown 空文字列'            = New-Line 2 @(New-Nic $A '')
        'HealthUnknown 大文字違い'          = New-Line 2 @(New-Nic $A available)
        'HealthUnknown 不可視文字'          = New-Line 2 @(New-Nic $A 'Available\u0000')
        'IpcFailed 失敗'                    = New-FailedLine 2
        'IpcFailed 途中で失敗'              = $good[1].Replace('"ipcError":null', '"ipcError":"x"')
        'ProcessGone IPC は成功'            = New-Line 2 @(New-Nic $A Available) -Alive 'false'
        'CorruptLine 途中で切れた行'        = $good[1].Substring(0, 90)
        'CorruptLine キーの重複'            = $good[1].Replace('"healthState":"Available"', '"healthState":"Stopped","healthState":"Available"')
        'CorruptLine healthState が数値'    = $good[1].Replace('"healthState":"Available"', '"healthState":0')
        'CorruptLine JSON の null'          = 'null'
    }
    foreach ($name in $bad.Keys) {
        $code = $name.Split(' ')[0]
        $r = Invoke-Target @($good[0], $bad[$name], $good[2])
        Assert-Case $name $r 'INSUFFICIENT' '2/1' '' "${code}:1@00:10-00:30"
        Assert-Equal "${code}:1@2" (@($r.Nics[0].Reasons | ForEach-Object { '{0}:{1}@{2}' -f $_.Code, $_.Count, $_.FirstLine }) -join ' ') "$name → Reasons"
        # 欠測をまたいで状態が変わっても、確定した遷移にしない。
        Assert-Case "$name をまたぐ変化" (Invoke-Target @($good[0], $bad[$name], (New-Line 3 @(New-Nic $A Stopped)))) 'INSUFFICIENT' '2/1' '' "${code}:1@00:10-00:30!"
    }
    Assert-Case '大文字違いの重複' (Invoke-Target @((New-Line 1 @((New-Nic 'LAN' Available), (New-Nic 'lan' Stopped))), (New-Line 2 @(New-Nic 'LAN' Available))) 'LAN') 'INSUFFICIENT' '1/1' '' 'TargetDuplicate:1@?-00:20'
    Assert-Case '大文字違いの名前' (Invoke-Target @(1..2 | ForEach-Object { New-Line $_ @(New-Nic 'lan' Available) }) 'LAN') 'INSUFFICIENT' '0/2' '' 'TargetMissing:2@?-?'
    Assert-Case 'ワイルドカードは名前として扱う' (Invoke-Target $good 'イーサ*') 'INSUFFICIENT' '0/3' '' 'TargetMissing:3@?-?'

    # --- 欠測の範囲 ---
    $r = Invoke-Target (New-Series Available, Stopped, -, -, Available, Degraded)
    Assert-Case 'IPC 欠測の前後の遷移は残る' $r 'INSUFFICIENT' '4/2' 'Available>Stopped@00:10-00:20 Available>Degraded@00:50-01:00' 'IpcFailed:2@00:20-00:50!'
    $gap = $r.Nics[0].Gaps[0]
    Assert-Equal '00:30 00:40 3 4 Stopped Available' "$(Get-Time $gap.FirstMissingUtc) $(Get-Time $gap.LastMissingUtc) $($gap.FirstLine) $($gap.LastLine) $($gap.FromState) $($gap.ToState)" '欠測したサンプルの時刻と行'
    Assert-Case '先頭と末尾の欠測' (Invoke-Target (New-Series -, Available, Available, -)) 'INSUFFICIENT' '2/2' '' 'IpcFailed:1@?-00:20 IpcFailed:1@00:30-?'
    Assert-Case '全件の欠測' (Invoke-Target (New-Series -, -)) 'INSUFFICIENT' '0/2' '' 'IpcFailed:2@?-?'
    Assert-Case '種類の違う連続した欠測' (Invoke-Target @($good[0], (New-FailedLine 2), 'x', (New-Line 4 @(New-Nic $A Available)))) 'INSUFFICIENT' '2/2' '' 'IpcFailed+CorruptLine:2@00:10-00:40'

    # --- サンプルは読めるが連続していない ---
    $stopped3 = New-Line 3 @(New-Nic $A Stopped)
    Assert-Case '行の欠落' (Invoke-Target @($good[0], $stopped3)) 'INSUFFICIENT' '2/0' '' 'SequenceGap:0@00:10-00:30!'
    Assert-Case '先頭の行の欠落' (Invoke-Target @($good[1], $good[2])) 'INSUFFICIENT' '2/0' '' 'SequenceGap:0@?-00:20'
    Assert-Case '行の重複' (Invoke-Target @($good[0], $good[0], $good[1])) 'INSUFFICIENT' '2/1' '' 'SequenceRepeated:1@00:10-00:20'
    Assert-Case '行の入れ替え' (Invoke-Target @($good[0], $good[2], $good[1])) 'INSUFFICIENT' '2/1' '' 'SequenceGap:0@00:10-00:30 SequenceRepeated:1@00:30-?'
    Assert-Case '採取の空白' (Invoke-Target @($good[0], (New-Line 2 @(New-Nic $A Stopped) -At 3600))) 'INSUFFICIENT' '2/0' '' 'TimeGap:0@00:10-00:00!'
    Assert-Case '間隔の上限ちょうど' (Invoke-Target @($good[0], (New-Line 2 @(New-Nic $A Available) -At 30))) 'ALL_AVAILABLE' '2/0'
    Assert-Case '間隔の上限超過' (Invoke-Target @($good[0], (New-Line 2 @(New-Nic $A Available) -At 31))) 'INSUFFICIENT' '2/0' '' 'TimeGap:0@00:10-00:31'
    Assert-Case '指定した採取間隔を使う' (Invoke-Target $good -Interval 4) 'INSUFFICIENT' '3/0' '' 'TimeGap:0@00:10-00:20 TimeGap:0@00:20-00:30'
    Assert-Case '時刻の逆行' (Invoke-Target @($good[0], (New-Line 2 @(New-Nic $A Stopped) -At 5))) 'INSUFFICIENT' '2/0' '' 'ClockNotIncreasing:0@00:10-00:05!'
    Assert-Case '再起動' (Invoke-Target @($good[0], (New-Line 2 @(New-Nic $A Stopped) -Uptime 1))) 'INSUFFICIENT' '2/0' '' 'UptimeReset:0@00:10-00:20!'
    Assert-Case 'IPC 欠測中の再起動' (Invoke-Target @($good[0], (New-FailedLine 2), (New-Line 3 @(New-Nic $A Available) -Uptime 1))) 'INSUFFICIENT' '2/1' '' 'IpcFailed+UptimeReset:1@00:10-00:30'

    # --- 空・少数の入力 ---
    foreach ($case in @(@('空ファイル', @(), '0/0'), @('空行だけ', @('', ' '), '0/0'), @('1 件だけ', @($good[0]), '1/0'))) {
        $r = Invoke-Target $case[1]
        Assert-Case $case[0] $r 'INSUFFICIENT' $case[2]
        Assert-Equal 'TooFewSamples' (@($r.Nics[0].Reasons | ForEach-Object { $_.Code }) -join ' ') "$($case[0]) → Reasons"
    }
    Assert-Case '破損行だけ' (Invoke-Target @('x', '{')) 'INSUFFICIENT' '0/2' '' 'CorruptLine:2@?-?'

    # --- 出力と製品の対応 ---
    $json = Invoke-Target $good | ConvertTo-Json -Depth 5 | ConvertFrom-Json
    Assert-Equal 'True True True' "$($json.Nics -is [array]) $($json.Nics[0].Transitions -is [array]) $($json.Nics[0].Gaps -is [array])" 'JSON でも空の一覧は配列'
    $enum = [regex]::Match([System.IO.File]::ReadAllText((Join-Path (Split-Path -Parent $scripts) 'src/MultiLAN.Core/Health/NicHealthState.cs')), 'enum NicHealthState\s*\{([^}]*)\}').Groups[1].Value
    $members = @([regex]::Matches($enum, '(?m)^\s*(\w+),') | ForEach-Object { $_.Groups[1].Value })
    Assert-Equal ($members -join ' ') (@($json.Nics[0].StateCounts.PSObject.Properties | ForEach-Object { $_.Name }) -join ' ') '製品の NicHealthState と同じ状態'

    # --- 実行できない入力 ---
    foreach ($case in @(
            @('存在しないファイル', @{ SamplesPath = (Join-Path $tempDir 'none.jsonl'); NicName = $A; SampleIntervalSec = 10 }),
            @('ディレクトリ', @{ SamplesPath = $tempDir; NicName = $A; SampleIntervalSec = 10 }),
            @('空白の名前', @{ SamplesPath = $samplesPath; NicName = ' '; SampleIntervalSec = 10 }))) {
        $arguments = $case[1]
        $threw = $false
        try { & $target @arguments | Out-Null } catch { $threw = $true }
        Assert-Equal 'True' $threw "$($case[0]) → エラー"
    }

    # 5.1 が UTF-8 として読む条件（Test-LongRunPs51Compat.ps1 と同じ。VELO-123）。
    foreach ($path in $target, $PSCommandPath, (Join-Path $scripts 'lib/VelocixSampleReader.ps1')) {
        Assert-Equal 'EF-BB-BF' ([BitConverter]::ToString([System.IO.File]::ReadAllBytes($path), 0, 3)) "$(Split-Path -Leaf $path) は UTF-8 BOM で始まる"
    }
}
finally { Remove-Item -LiteralPath $tempDir -Recurse -Force }

Write-Host ("結果: {0} 項目中 {1} 合格 / {2} 失敗" -f ($script:Pass + $script:Fail), $script:Pass, $script:Fail)
if ($script:Fail -gt 0) { exit 1 }
exit 0
