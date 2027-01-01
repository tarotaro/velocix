<#
.SYNOPSIS
    VELOCIX — confirm-nic-rejoin.ps1 の合成回帰テスト（VELO-322）

.DESCRIPTION
    一時ディレクトリの合成ファイルだけを使う。events CSV と summary は採取スクリプトと同じ lib の関数と書き方で作る。
    ケーブルやサービスの操作、通信は行わない。B2 の実機判定ではない。

.EXAMPLE
    pwsh -NoProfile -File scripts/tests/Test-ConfirmNicRejoin.ps1
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/tests/Test-ConfirmNicRejoin.ps1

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
$target = Join-Path $scripts 'confirm-nic-rejoin.ps1'
. (Join-Path $scripts 'lib/VelocixLongRun.ps1')

$t0 = [DateTime]::new(2027, 1, 2, 0, 0, 0, [DateTimeKind]::Utc)
$utf8 = New-Object System.Text.UTF8Encoding($false)
$root = Join-Path ([System.IO.Path]::GetTempPath()) ('velocix-b2-' + [Guid]::NewGuid().ToString('N'))
[void](New-Item -ItemType Directory -Path $root)
$script:caseNumber = 0
$lan1 = 'イーサネット'
$lan2 = 'イーサネット 2'
$stateNames = @{ A = 'Available'; D = 'Degraded'; S = 'Stopped'; R = 'Revalidating'; '?' = $null; X = 'Broken' }

# 1 回の観測を作る。$Nics は NIC 名 → 1 文字が 1 サンプルの状態列（10 秒間隔）。
#   A/D/S/R = 健康状態、? = null、X = 未知の値、- = 行なし、! = IPC 失敗（どれか 1 つの NIC に書けばよい）
#   -EditRows  集計前の変更（採取時に起きたこと） / -EditSamples・-EditCsv・-EditSummary  保存後の変更
function New-Evidence {
    param(
        [System.Collections.IDictionary]$Nics, [int[]]$Restarts = @(), [int[]]$StatsResets = @(),
        [scriptblock]$EditRows, [scriptblock]$EditSamples, [scriptblock]$EditCsv, [scriptblock]$EditSummary
    )
    $script:caseNumber++
    $dir = Join-Path $root $script:caseNumber
    [void](New-Item -ItemType Directory -Path $dir)
    $paths = @{
        SummaryPath = Join-Path $dir 'longrun_summary_20270102-090000.json'
        EventsPath  = Join-Path $dir 'longrun_events_20270102-090000.csv'
        SamplesPath = Join-Path $dir 'longrun_samples_20270102-090000.jsonl'
    }
    $count = @($Nics.Values)[0].Length
    $uptime = 1000
    $sent = 5000
    $rows = @(foreach ($seq in 1..$count) {
            $uptime += 10
            $sent += 100
            if ($seq -in $Restarts) { $uptime = 1; $sent = 0 }
            if ($seq -in $StatsResets) { $sent = 0 }
            $ok = -not @($Nics.Values | Where-Object { $_[$seq - 1] -eq '!' }).Count
            $list = @(foreach ($name in $Nics.Keys) {
                    $mark = [string]$Nics[$name][$seq - 1]
                    if ($mark -ne '-') { [PSCustomObject][ordered]@{ name = $name; isCandidate = $mark -eq 'A'; healthState = $stateNames[$mark]; healthReason = '' } }
                })
            [PSCustomObject][ordered]@{
                seq = $seq; timestampUtc = Format-LongRunUtc $t0.AddSeconds(($seq - 1) * 10); ipcOk = $ok
                ipcError = $(if ($ok) { $null } else { 'pipe broken' }); processAlive = $true
                status = $(if ($ok) { [PSCustomObject]@{ state = 'Running'; uptimeSeconds = $uptime } } else { $null })
                statistics = $(if ($ok) { [PSCustomObject]@{ totalBytesSent = $sent } } else { $null })
                nics = $(if ($ok) { , $list } else { $null }); process = [PSCustomObject]@{ pid = 4321; workingSetMB = 50.5 }
            }
        })
    if ($EditRows) { & $EditRows $rows }
    $lines = @($rows | ForEach-Object { $_ | ConvertTo-Json -Compress -Depth 6 })
    $parsed = @($lines | ForEach-Object { ConvertFrom-LongRunSample -Json $_ })
    $events = @(Get-LongRunEvents -Samples $parsed)
    if ($events.Count) { $events | Export-Csv -LiteralPath $paths.EventsPath -NoTypeInformation -Encoding UTF8 }
    else {
        'Index,TimestampUtc,Type,Severity,Detail,From,To,Nic,DurationSec,Count,Explained' |
            Set-Content -LiteralPath $paths.EventsPath -Encoding UTF8
    }
    $report = [PSCustomObject]@{
        Verdict = 'PASS'; Summary = Get-LongRunSummary -Samples $parsed -Events $events
        Artifacts = [PSCustomObject]@{
            Samples = 'C:\other\' + (Split-Path -Leaf $paths.SamplesPath); Events = 'C:\other\' + (Split-Path -Leaf $paths.EventsPath)
            Summary = 'C:\other\' + (Split-Path -Leaf $paths.SummaryPath)
        }
    }
    if ($EditSamples) { $lines = @(& $EditSamples $lines) }
    if ($EditSummary) { & $EditSummary $report }
    [System.IO.File]::WriteAllLines($paths.SamplesPath, [string[]]$lines, $utf8)
    [System.IO.File]::WriteAllText($paths.SummaryPath, ($report | ConvertTo-Json -Depth 10), $utf8)
    if ($EditCsv) {
        $csv = @(& $EditCsv @([System.IO.File]::ReadAllLines($paths.EventsPath)))
        [System.IO.File]::WriteAllLines($paths.EventsPath, [string[]]$csv, $utf8)
    }
    return $paths
}
function Invoke-Target {
    param($Paths, [string[]]$NicName = @($lan1))
    $out = & $target @Paths -NicName $NicName
    $out | Add-Member -NotePropertyName ExitCode -NotePropertyValue $LASTEXITCODE
    return $out
}
# 1 NIC の状態列を照合する。残りの引数は New-Evidence に渡す。
function Invoke-Case {
    param([string]$States, [hashtable]$With = @{})
    return (Invoke-Target (New-Evidence -Nics ([ordered]@{ $lan1 = $States }) @With))
}
function Assert-Case {
    param($Result, [string]$Status, $Cycles, [string]$Defects, [string]$Codes, [string]$Name)
    Assert-Equal $Status $Result.Status "${Name}: Status"
    Assert-Equal @{ MATCHED = 0; INCONCLUSIVE = 2; NOT_OBSERVED = 3 }[$Status] $Result.ExitCode "${Name}: 終了コード"
    Assert-Equal $Cycles $Result.Nics[0].ConfirmedCycles "${Name}: 確認できた回数"
    Assert-Equal $Defects (@($Result.Nics[0].IncompleteSequences | ForEach-Object { $_.Defects -join '+' }) -join ',') "${Name}: 確認できない遷移列"
    Assert-Equal $Codes (@($Result.Reasons | ForEach-Object { $_.Code }) -join ',') "${Name}: 理由"
    Assert-Equal 'NOT_EVALUATED' $Result.B2Verdict "${Name}: B2 の合否を出さない"
}

try {
    # --- 正しい遷移列 ---
    $r = Invoke-Case 'AASSRRAA'
    Assert-Case $r MATCHED 1 '' '' '1 NIC・1 回'
    $cycle = $r.Nics[0].Cycles[0]
    Assert-Equal 'Available > Stopped > Revalidating > Available' $cycle.Path '1 回: 経路'
    Assert-Equal '3,5,7' (@($cycle.Transitions | ForEach-Object { $_.Seq }) -join ',') '1 回: 遷移を観測した seq'
    Assert-Equal '2027-01-02T00:00:10.000Z' $cycle.Transitions[0].PreviousSampleUtc '1 回: 直前のサンプルの時刻'
    Assert-Equal '2027-01-02T00:00:20.000Z' $cycle.Transitions[0].ObservedAtUtc '1 回: 観測した時刻'
    Assert-Equal 'Available' $r.Nics[0].FinalState '1 回: 最後の状態'
    Assert-Equal 0 @($r.FollowUps).Count '1 回: 追加照合なし'
    Assert-Equal 3 @($r.Files | Where-Object { $_.Sha256.Length -eq 64 }).Count '3 ファイルのハッシュを表示'
    Assert-Equal 1 @($r.OperatorChecks -match '物理操作の記録ではない').Count '遷移時刻と物理操作の違いを表示'
    Assert-Case (Invoke-Case 'ASRASRASRA') MATCHED 3 '' '' '3 回'
    $r = Invoke-Case 'ASRSRA'
    Assert-Case $r MATCHED 1 '' '' '再参加の失敗を挟む'
    Assert-Equal 1 $r.Nics[0].Cycles[0].FailedRejoins '再参加の失敗の回数'
    $r = Invoke-Case 'ADSRA'
    Assert-Case $r MATCHED 1 '' '' 'Degraded を経て Stopped'
    Assert-Equal 'Available > Degraded > Stopped > Revalidating > Available' $r.Nics[0].Cycles[0].Path 'Degraded を経る: 経路を表示'
    $r = Invoke-Case 'AAAA'
    Assert-Case $r NOT_OBSERVED 0 '' '' '変化なし（CSV は見出しだけ）'

    # --- 複数 NIC。別の NIC の行で補わない ---
    $paths = New-Evidence -Nics ([ordered]@{ $lan1 = 'ASRAASRA'; $lan2 = 'AASSRRAA'; 'Tailscale' = '????????' })
    $r = Invoke-Target $paths $lan1, $lan2
    Assert-Case $r MATCHED 2 '' '' '2 NIC'
    Assert-Equal 1 $r.Nics[1].ConfirmedCycles '2 NIC: 2 つ目の回数'
    Assert-Equal 1 @((Invoke-Target $paths $lan1, $lan1).Nics).Count '同じ名前の重複指定は 1 件にする'
    $r = Invoke-Target $paths $lan1, 'Tailscale'
    Assert-Case $r INCONCLUSIVE 2 '' '' '健康状態を追跡しない NIC を含む'
    Assert-Equal 'MATCHED,INCONCLUSIVE' (@($r.Nics | ForEach-Object { $_.Status }) -join ',') '追跡しない NIC: NIC ごとの結果'
    $r = Invoke-Target (New-Evidence -Nics ([ordered]@{ $lan1 = 'ASRA'; $lan2 = 'AAAA' })) $lan1, $lan2
    Assert-Equal 'NOT_OBSERVED/3' "$($r.Status)/$($r.ExitCode)" '片方だけ再参加: 全体'
    $r = Invoke-Target (New-Evidence -Nics ([ordered]@{ $lan1 = 'ASSA'; $lan2 = 'AARA' })) $lan1, $lan2
    Assert-Case $r INCONCLUSIVE 0 'RevalidatingNotObserved' '' '別 NIC の Revalidating で補わない'
    Assert-Equal 'StoppedNotObserved' $r.Nics[1].IncompleteSequences[0].Defects[0] '別 NIC の Stopped で補わない'
    $paths = New-Evidence -Nics ([ordered]@{ 'LAN' = 'ASRA' })
    foreach ($name in 'lan', 'LA', 'LAN*', 'WAN') {
        $r = Invoke-Target $paths $name
        Assert-Case $r INCONCLUSIVE 0 '' '' "名前 '$name' は一致しない"
        Assert-Equal 4 $r.Nics[0].UnobservedSamples "名前 '$name': 全サンプルで行がない"
    }

    # --- 遷移の欠落 ---
    Assert-Case (Invoke-Case 'ASAA') INCONCLUSIVE 0 'RevalidatingNotObserved' '' 'Revalidating なし'
    Assert-Case (Invoke-Case 'ARAA') INCONCLUSIVE 0 'StoppedNotObserved' '' 'Stopped なし'
    Assert-Case (Invoke-Case 'ADRA') INCONCLUSIVE 0 'StoppedNotObserved' '' 'Degraded から Revalidating'
    Assert-Case (Invoke-Case 'ADAA') INCONCLUSIVE 0 'StoppedNotObserved' '' 'Degraded から復帰'
    Assert-Case (Invoke-Case 'ASDSRA') INCONCLUSIVE 0 'UnexpectedTransition' '' 'Stopped から Degraded'
    Assert-Case (Invoke-Case 'ASRR') INCONCLUSIVE 0 'EndNotObserved' '' '戻る前に終了'
    Assert-Case (Invoke-Case 'SSRA') INCONCLUSIVE 0 'StartNotObserved' '' '開始時に Stopped'
    $r = Invoke-Case 'ASRAASAASRAS'
    Assert-Case $r INCONCLUSIVE 2 'RevalidatingNotObserved,EndNotObserved' '' '正しい 2 回と不完全な 2 回'

    # --- 取得不良を挟む ---
    Assert-Case (Invoke-Case 'AS!RA') INCONCLUSIVE 0 'IpcFailed' '' '遷移列の途中で IPC 失敗'
    Assert-Case (Invoke-Case 'A!SRA') INCONCLUSIVE 0 'IpcFailed' '' '離れる直前に IPC 失敗'
    Assert-Case (Invoke-Case 'ASR!A') INCONCLUSIVE 0 'IpcFailed' '' '戻る直前に IPC 失敗'
    Assert-Case (Invoke-Case 'ASR!') INCONCLUSIVE 0 'IpcFailed+EndNotObserved' '' 'IPC 失敗のまま終了'
    Assert-Case (Invoke-Case 'AS-RA') INCONCLUSIVE 0 'NicMissing' '' '行の消失を挟む'
    Assert-Case (Invoke-Case 'AS?RA') INCONCLUSIVE 0 'HealthUnknown' '' '健康状態が null'
    Assert-Case (Invoke-Case 'ASXRA') INCONCLUSIVE 0 'HealthUnknown' '' '健康状態が未知の値'
    $r = Invoke-Case 'A!AASRA'
    Assert-Case $r MATCHED 1 '' '' '遷移列の外の IPC 失敗'
    Assert-Equal 1 $r.Nics[0].UnobservedSamples '遷移列の外の IPC 失敗: 件数を表示'
    Assert-Case (Invoke-Case 'AA!A') INCONCLUSIVE 0 '' '' '変化なしでも IPC 失敗があれば断定しない'
    Assert-Case (Invoke-Case '!!!!') INCONCLUSIVE 0 '' '' '全サンプルで IPC 失敗'
    Assert-Case (Invoke-Case 'ASRA' @{ EditRows = { param($x) $x[1].ipcError = 'late failure' } }) INCONCLUSIVE 0 'IpcFailed+StoppedNotObserved' '' 'ipcOk=true でも ipcError がある'
    $twice = { param($x) $x[2].nics = @($x[2].nics[0], $x[2].nics[0]) }
    Assert-Case (Invoke-Case 'ASRA' @{ EditRows = $twice }) INCONCLUSIVE 0 'NicDuplicate+RevalidatingNotObserved' '' '同じ NIC の行が 2 つ'

    # --- 再起動と統計リセット ---
    $r = Invoke-Case 'AASSRRAA' @{ Restarts = 5 }
    Assert-Case $r INCONCLUSIVE 0 'UptimeReset' 'UptimeReset' '遷移列の途中で再起動'
    Assert-Equal 'StatsReset' (@($r.FollowUps | ForEach-Object { $_.Code }) -join ',') '再起動に伴う stats-reset も報告'
    Assert-Equal 1 @($r.FollowUps.Message -match '伴わないもの 0 件').Count '再起動に伴う stats-reset の区別'
    Assert-Case (Invoke-Case 'ASRAAA' @{ Restarts = 6 }) INCONCLUSIVE 1 '' 'UptimeReset' '遷移列の外で再起動'
    Assert-Case (Invoke-Case 'AS!AAA' @{ Restarts = 4 }) INCONCLUSIVE 0 'IpcFailed+UptimeReset+RevalidatingNotObserved' 'UptimeReset' 'IPC 失敗の後に再起動を検出'
    $r = Invoke-Case 'AASSRRAA' @{ StatsResets = 5 }
    Assert-Case $r MATCHED 1 '' '' '再起動を伴わない stats-reset'
    Assert-Equal 'StatsReset' (@($r.FollowUps | ForEach-Object { $_.Code }) -join ',') 'stats-reset を追加照合として報告'
    Assert-Equal 1 @($r.FollowUps.Message -match '2027-01-02T00:00:40.000Z.*伴わないもの 1 件.*§9\.3').Count 'stats-reset の時刻と参照先'
    Assert-Case (Invoke-Case 'ASRAA' @{ EditRows = { param($x) $x[4].processAlive = $false } }) INCONCLUSIVE 1 '' 'ProcessGone' '遷移列の外でプロセスが消失'
    # IPC が成功し uptime も増え続けていても、消失をまたぐ遷移列は数えない。
    $goneCases = @(
        @('ASRA', @(3, 4), 'ProcessGone+EndNotObserved'), @('ASSRA', @(3), 'ProcessGone'), @('ASRA', @(2), 'ProcessGone+StoppedNotObserved')
        @('ASRRA', @(4), 'ProcessGone'), @('AASRA', @(2), 'ProcessGone'), @('ASRA', @(1, 2, 3, 4), '')
    )
    foreach ($case in $goneCases) {
        $seqs = $case[1]
        $edit = { param($x) foreach ($seq in $seqs) { $x[$seq - 1].processAlive = $false } }.GetNewClosure()
        $r = Invoke-Case $case[0] @{ EditRows = $edit }
        Assert-Case $r INCONCLUSIVE 0 $case[2] 'ProcessGone' "$($case[0]) の $($seqs -join ', ') 件目でプロセスが消失"
        Assert-Equal INCONCLUSIVE $r.Nics[0].Status "$($case[0]) の $($seqs -join ', ') 件目で消失: NIC の結果"
    }
    Assert-Case (Invoke-Case 'ASRA' @{ EditRows = { param($x) foreach ($row in $x) { $row.processAlive = $null } } }) MATCHED 1 '' '' 'pid を追跡しない観測'
    Assert-Case (Invoke-Case 'ASRA' @{ EditRows = { param($x) $x[2].processAlive = 'false' } }) INCONCLUSIVE $null '' `
        'SampleInvalid,SummaryMismatch,EventsMismatch' 'processAlive が文字列'
    $r = Invoke-Case 'ASRA' @{ EditSummary = { param($x) $x.Verdict = 'FAIL' } }
    Assert-Case $r MATCHED 1 '' '' 'ハーネスが FAIL'
    Assert-Equal 'HarnessNotPass' $r.FollowUps[0].Code 'ハーネスが FAIL: 追加照合'

    # --- events CSV の破損、欠落、重複、並べ替え（見出しは 0 行目、イベントは 1〜3 行目）---
    $csvCases = [ordered]@{
        '欠落'                 = { param($x) $x[0, 1, 3] }
        '重複'                 = { param($x) $x[0, 1, 2, 2, 3] }
        '並べ替え'             = { param($x) $x[0, 2, 1, 3] }
        '余分なイベント'       = { param($x) $x + $x[3] }
        '見出しだけ'           = { param($x) $x[0] }
        '時刻の変更'           = { param($x) $x -replace '00:00:20\.000Z', '00:00:21.000Z' }
        'NIC 名の変更'         = { param($x) $x -replace 'イーサネット', 'イーサネット 2' }
        '大文字と小文字の変更' = { param($x) $x -creplace '"Stopped"', '"stopped"' }
    }
    foreach ($name in $csvCases.Keys) {
        $r = Invoke-Case 'ASRA' @{ EditCsv = $csvCases[$name] }
        Assert-Case $r INCONCLUSIVE $null '' 'EventsMismatch' "CSV の$name"
        Assert-Equal $true ($null -eq $r.Nics[0].ConfirmedCycles) "CSV の${name}: 回数は 0 ではなく null"
    }
    # 列数や引用符が採取形式と違うレコードは、比較する列が一致していても拒否する。
    $formatCases = [ordered]@{
        '12 列目の追加'           = { param($x) $x[0, 1, 2]; $x[3] + ',"extra"' }
        '空の 12 列目の追加'      = { param($x) $x[0]; $x[1] + ','; $x[2, 3] }
        '最後の列の欠落'          = { param($x) $x[0, 1, 2]; $x[3].Substring(0, $x[3].LastIndexOf(',')) }
        '見出しの 12 列目'        = { param($x) $x[0] + ',"Extra"'; $x[1..3] }
        '行の途中で切れている'    = { param($x) $x[0, 1, 2]; $x[3].Substring(0, 60) }
        '引用符の途中で切れている' = { param($x) $x[0, 1, 2]; $x[3].Substring(0, 10) }
        '途中の空行'              = { param($x) $x[0, 1]; ''; $x[2, 3] }
        '引用符の後の余分な文字'  = { param($x) $x[0, 1, 2]; $x[3].Replace('"health-change"', '"health-change"x') }
    }
    foreach ($name in $formatCases.Keys) {
        Assert-Case (Invoke-Case 'ASRA' @{ EditCsv = $formatCases[$name] }) INCONCLUSIVE $null '' 'EventsUnreadable' "CSV の$name"
    }
    $odd = "LAN `"1`", a`r`nb"
    $r = Invoke-Target (New-Evidence -Nics ([ordered]@{ $odd = 'ASRA' })) $odd
    Assert-Case $r MATCHED 1 '' '' '引用符、コンマ、改行を含む NIC 名'

    # --- 同じサンプルで追加、削除された NIC の行。順序は採取したプロセスごとに変わる ---
    # 1 行目は対象の health-change、2〜5 行目は 4 NIC の追加（または削除）、6〜7 行目は後のサンプルの health-change。
    foreach ($type in 'nic-added', 'nic-removed') {
        $mark = if ($type -eq 'nic-added') { '--AAAA' } else { 'AA----' }
        $many = @{ Nics = [ordered]@{ $lan1 = 'AASRAA'; n1 = $mark; n2 = $mark; n3 = $mark; n4 = $mark } }
        $r = Invoke-Target (New-Evidence @many -EditCsv { param($x) $script:csvTypes = @($x | ForEach-Object { $_.Split('"')[5] }) -join ','; $x })
        Assert-Equal "Type,health-change,$type,$type,$type,$type,health-change,health-change" $script:csvTypes "${type}: 前提の行の並び"
        Assert-Case $r MATCHED 1 '' '' "${type}: 保存時の順序"
        foreach ($order in @(0, 1, 5, 4, 3, 2, 6, 7), @(0, 1, 3, 5, 2, 4, 6, 7)) {
            $edit = { param($x) $x[$order] }.GetNewClosure()
            Assert-Case (Invoke-Target (New-Evidence @many -EditCsv $edit)) MATCHED 1 '' '' "${type}: 同じサンプル内の順序違い（$order）"
        }
        $badOrders = [ordered]@{
            '1 行を別の行の重複に置換' = 0, 1, 2, 2, 4, 5, 6, 7; '重複の追加' = 0, 1, 2, 2, 3, 4, 5, 6, 7; '欠落' = 0, 1, 2, 3, 4, 6, 7
            'health-change との入れ替え' = 0, 2, 1, 3, 4, 5, 6, 7; '後のサンプルとの入れ替え' = 0, 1, 2, 3, 4, 6, 5, 7
        }
        foreach ($name in $badOrders.Keys) {
            $order = $badOrders[$name]
            $edit = { param($x) $x[$order] }.GetNewClosure()
            Assert-Case (Invoke-Target (New-Evidence @many -EditCsv $edit)) INCONCLUSIVE $null '' 'EventsMismatch' "${type}: $name"
        }
    }
    # 隣のサンプルの追加どうしは、種類が同じでも入れ替えを認めない。
    $edit = { param($x) $x[0, 2, 1] }
    $r = Invoke-Target (New-Evidence -Nics ([ordered]@{ $lan1 = 'AAAA'; n1 = '-AAA'; n2 = '--AA' }) -EditCsv $edit)
    Assert-Case $r INCONCLUSIVE $null '' 'EventsMismatch' '別のサンプルの nic-added の入れ替え'

    Assert-Case (Invoke-Case 'AAAA' @{ EditCsv = { param($x) $x; '"1","2027-01-02T00:00:10.000Z","health-change","Info","","Available","Stopped","x","","1",""' } }) `
        INCONCLUSIVE $null '' 'EventsMismatch' '変化なしの観測に CSV だけの遷移'
    foreach ($edit in { param($x) $x[1..3] }, { param($x) '' }, { param($x) $x -replace '"?Nic"?', 'Type' }) {
        Assert-Case (Invoke-Case 'ASRA' @{ EditCsv = $edit }) INCONCLUSIVE $null '' 'EventsUnreadable' "CSV の見出しが不正（$edit）"
    }

    # --- samples の破損、順序不明 ---
    Assert-Case (Invoke-Case 'AAAASRA' @{ EditSamples = { param($x) $x[0]; '{"seq":2,'; $x[2..6] } }) INCONCLUSIVE $null '' `
        'SampleInvalid,SummaryMismatch,EventsMismatch' 'samples の破損行'
    Assert-Case (Invoke-Case 'ASRAA' @{ EditSamples = { param($x) $x[0..3] } }) INCONCLUSIVE $null '' 'SummaryMismatch' 'samples の末尾の欠落'
    Assert-Case (Invoke-Case 'ASRA' @{ EditSamples = { param($x) $x[0, 1, 1, 2, 3] } }) INCONCLUSIVE $null '' `
        'SampleSequenceGap,ClockAmbiguous,SummaryMismatch,EventsMismatch' 'samples の行の重複'
    Assert-Case (Invoke-Case 'ASRA' @{ EditSamples = { param($x) $x -replace '"uptimeSeconds":1020', '"uptimeSeconds":"1020"' } }) `
        INCONCLUSIVE $null '' 'SampleInvalid,SummaryMismatch,EventsMismatch' 'samples の値の型が不正'
    Assert-Case (Invoke-Case 'ASRA' @{ EditSamples = { param($x) } }) INCONCLUSIVE $null '' 'NoSamples,SummaryMismatch,EventsMismatch' 'samples が空'
    # 採取時から順序が確定しない場合は、CSV と summary が samples と一致していても数えない。
    Assert-Case (Invoke-Case 'ASRA' @{ EditRows = { param($x) $x[2].seq = 7 } }) INCONCLUSIVE $null '' 'SampleSequenceGap' 'seq の欠番'
    foreach ($sec in 10, 5) {
        $at = Format-LongRunUtc $t0.AddSeconds($sec)
        $edit = { param($x) $x[2].timestampUtc = $at }.GetNewClosure()
        Assert-Case (Invoke-Case 'ASRA' @{ EditRows = $edit }) INCONCLUSIVE $null '' 'ClockAmbiguous' "3 件目の時刻が $sec 秒（2 件目は 10 秒）"
    }

    # --- summary と、別の観測との組み合わせ ---
    Assert-Case (Invoke-Case 'ASRA' @{ EditSummary = { param($x) $x.Artifacts.Events = 'C:\other\longrun_events_20270102-090000_2.csv' } }) `
        INCONCLUSIVE $null '' 'ArtifactNameMismatch' '別の回の名前'
    Assert-Case (Invoke-Case 'ASRA' @{ EditSummary = { param($x) $x.Summary.HealthTransitionsCount = 6 } }) INCONCLUSIVE $null '' 'SummaryMismatch' '件数の不一致'
    Assert-Case (Invoke-Case 'ASRA' @{ EditSummary = { param($x) $x.Summary.PSObject.Properties.Remove('RestartCount') } }) INCONCLUSIVE $null '' 'SummaryMismatch' '件数の欠落'
    $one = New-Evidence -Nics ([ordered]@{ $lan1 = 'ASRA' })
    $other = New-Evidence -Nics ([ordered]@{ $lan1 = 'AASRA' })
    foreach ($key in @($one.Keys)) {
        $mixed = $one.Clone()
        $mixed[$key] = $other[$key]   # ファイル名は同じで、内容だけが別の観測
        $r = Invoke-Target $mixed
        Assert-Equal 'INCONCLUSIVE/2/True' "$($r.Status)/$($r.ExitCode)/$($null -eq $r.Nics[0].ConfirmedCycles)" "$key だけ別の観測"
    }
    [System.IO.File]::WriteAllText($one.SummaryPath, '')
    Assert-Case (Invoke-Target $one) INCONCLUSIVE $null '' 'SummaryUnreadable' '中断した観測（summary が 0 バイト）'

    # --- 読み取り専用で、同じ入力なら同じ結果。存在しないファイルは実行エラー ---
    $hash = { @($other.Values | Sort-Object | ForEach-Object { (Get-FileHash -LiteralPath $_).Hash }) -join ',' }
    $before = & $hash
    $first = Invoke-Target $other | ConvertTo-Json -Depth 6
    Assert-Equal $first (Invoke-Target $other | ConvertTo-Json -Depth 6) '同じ入力では同じ結果'
    Assert-Equal $before (& $hash) '入力を書き換えない'
    Assert-Equal 2 @(Get-ChildItem -LiteralPath (Split-Path -Parent $other.EventsPath) | Where-Object { $_.Name -notlike '*summary*' }).Count '入力の場所にファイルを作らない'
    $missing = $other.Clone()
    $missing.EventsPath = Join-Path $root 'none.csv'
    $failed = $false
    try { [void](Invoke-Target $missing) } catch { $failed = $true }
    Assert-Equal $true $failed '存在しないファイルは例外'
}
finally {
    Remove-Item -LiteralPath $root -Recurse -Force
}

Write-Host ("結果: {0} 項目中 {1} 合格 / {2} 失敗" -f ($script:Pass + $script:Fail), $script:Pass, $script:Fail)
if ($script:Fail -gt 0) { exit 1 }
exit 0
