<#
.SYNOPSIS
    VELO-317 — B6（多数接続）の判定 scripts/lib/VelocixB6Verdict.ps1 の回帰テスト（合成データ）

.DESCRIPTION
    合成した観測データを判定関数に渡し、verdict（OK / UNMET / FAIL）と理由の両方を照合する。
      - VELO-301 のレビューで使った 43 件
      - 値の欠測、順序の入れ替わり、累積の減少、終了後の接続残り
      - 保存ファイル（result / samples / curl）からの再判定と、runbook §6.2 が判定を二重に持たないこと

    通信・IPC・負荷生成・管理者権限なし。一時フォルダーだけに書き込む。
    B6 の実機受入の証跡にはならない。

.EXAMPLE
    pwsh -File scripts/tests/Test-VelocixB6Verdict.ps1
    powershell -NoProfile -ExecutionPolicy Bypass -File scripts/tests/Test-VelocixB6Verdict.ps1

.NOTES
    終了コード: 0 = 全パス / 1 = 失敗あり。
    エンコーディング: UTF-8 (BOM 付き) / LF（Windows PowerShell 5.1 でも実行するため）。
#>

[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../lib/VelocixB6Verdict.ps1')

$script:Pass = 0
$script:Fail = 0

function Assert-True([bool]$Condition, [string]$Name) {
    if ($Condition) { $script:Pass++; Write-Verbose "PASS: $Name" }
    else { $script:Fail++; Write-Host "FAIL: $Name" -ForegroundColor Red }
}

# 1 行分の観測。負荷は t=100 に始まり、接続（NIC ごとに $Half 本）は 0 秒から $H 秒まで続く
function New-Row([double]$Sec, [int]$Half, [int]$H) {
    $n = 0; $tot = 10; $accel = 10; $rx = 1000
    if ($Sec -ge 0) { $tot = 10 + 2 * $Half; $rx = 1000 + 10 * [Math]::Min($Sec, $H) }
    if ($Sec -ge 0 -and $Sec -lt $H) { $n = $Half }
    if ($Sec -ge $H) { $accel = $tot }
    [pscustomobject]@{
        t = 100 + $Sec; ok = $true; hostAlive = $true
        tcp = [pscustomobject]@{ toDest = 2 * $n; other = 0
            local = @(if ($n) { [pscustomobject]@{ address = '10.0.0.1'; count = $n }; [pscustomobject]@{ address = '10.0.0.2'; count = $n } }) }
        status = [pscustomobject]@{ uptimeSeconds = 500 + [int]$Sec }
        statistics = [pscustomobject]@{ totalConnections = $tot; established = 2 * $n; totalBytesSent = $rx; totalBytesReceived = 2 * $rx
            perNic = @([pscustomobject]@{ nicName = 'A'; bytesReceived = $rx; bytesSent = $rx }, [pscustomobject]@{ nicName = 'B'; bytesReceived = $rx; bytesSent = $rx }) }
        proxy = [pscustomobject]@{ accepted = $tot; active = 2 * $n; accelerated = $accel; direct = 0; fallbackToDirect = 0; rejected = 0; failed = 0
            perNic = @([pscustomobject]@{ nicName = 'A'; active = $n }, [pscustomobject]@{ nicName = 'B'; active = $n }) }
    }
}

# 1 件の確認。$Change の中で使える変数: $D = 全行、$hold / $after / $load / $late = 区間の行、$x0 / $x1 = NIC の受信バイト、
# $c = curl の行、$ix = アドレス → ifIndex、$nics = 候補 NIC。$Why は「fail / unmet」を連結した文字列への正規表現
function T([string]$Name, [string]$Want, [string]$Why, [scriptblock]$Change, [int]$Half = 2, [int]$H = 30) {
    $D = @(-9..($H + 14) | ForEach-Object { New-Row $_ $Half $H })
    $sec = { param($from, $to) $D | Where-Object { $_.t -ge 100 + $from -and $_.t -lt 100 + $to } }
    $hold = @(& $sec 10 ($H - 5)); $after = @(& $sec ($H + 5) 999); $load = @(& $sec 0 999); $late = @(& $sec 10 999)
    $x0 = @{ A = 0L; B = 0L }; $x1 = @{ A = 5000L; B = 5000L }; $c = @('206,28,50,20') * (2 * $Half)
    $ix = @{ '10.0.0.1' = 1; '10.0.0.2' = 2 }
    $nics = @([pscustomobject]@{ name = 'A'; interfaceIndex = 1 }, [pscustomobject]@{ name = 'B'; interfaceIndex = 2 })
    if ($Change) { . $Change }
    $v = Get-B6Verdict $D $nics $ix $x0 $x1 $c (2 * $Half) 100 $H
    $text = ($v.fail + $v.unmet) -join ' / '
    Assert-True ($v.verdict -ceq $Want -and $text -match $Why) "$Name (期待: $Want '$Why' / 実際: $($v.verdict) '$text')"
}

Write-Host '=== VELO-317: B6 の判定（合成データ。実機受入ではない）===' -ForegroundColor Cyan

$keep={param($secs) @($D|Where-Object{($_.t-100) -in $secs})}
$gapOnly='^負荷前から終了後までの観測が[^/]*$'; $nicOnly='^使った NIC の受信量を照合できない$'
T 'baseline' OK '^$'
T '120 connections, 60 s' OK '^$' $null 60 60
# 観測の範囲と間隔
T 'review3: 120 conn, rows at -1/35/65 s only' UNMET $gapOnly { $D=& $keep (-1,35,65) } 60 60
T 'one hold sample, edges dense' UNMET $gapOnly { $D=@($D|Where-Object{$_.t -lt 110 -or $_.t -eq 117 -or $_.t -ge 125}) }
T 'gap 4 s inside hold' UNMET $gapOnly { $D=@($D|Where-Object{($_.t-100) -notin 15,16,17}) }
T 'gap 3 s inside hold' OK '^$' { $D=@($D|Where-Object{($_.t-100) -notin 15,16}) }
T 'start of hold not covered' UNMET $gapOnly { $D=@($D|Where-Object{$_.t -lt 100 -or $_.t -ge 115}) }
T 'end of hold not covered' UNMET $gapOnly { $D=@($D|Where-Object{$_.t -lt 120 -or $_.t -ge 135}) }
T 'last row before the load too early' UNMET $gapOnly { $D=@($D|Where-Object{$_.t -lt 96 -or $_.t -ge 100}) }
T 'gap after the load' UNMET $gapOnly { $D=@($D|Where-Object{$_.t -lt 136 -or $_.t -ge 142}) }
T 'TCP unread for 3 edge rows' UNMET $gapOnly { foreach($q in & $sec 2 5){$q.tcp=$null} }
T 'TCP unread for 1 hold row' UNMET '^4 接続[^/]*/ TCP の記録[^/]*$' { $hold[3].tcp=$null }
T 'time goes back' UNMET $gapOnly { $hold[5].t=$hold[3].t }
T 'time missing' UNMET '観測が' { $hold[5].t=$null }
T 'no rows before the load' UNMET 'IPC の成功サンプル' { $D=@(& $sec 0 999) }
T 'no rows after the load' UNMET 'IPC の成功サンプル' { $D=@(& $sec -9 35) }
T 'no rows at all' UNMET 'IPC の成功サンプル' { $D=@() }
T 'product fault wins over a gap' FAIL 'established が 4.*観測が' { foreach($q in $hold){$q.statistics.established=0}; $D=@($D|Where-Object{($_.t-100) -notin 15,16,17}) }
# 製品のカウンター
T 'accepted+active+delta 0' FAIL '保持中の active.*保持中の accepted.*終了後の accepted' { foreach($q in $D){$q.proxy.accepted=0;$q.proxy.active=0} }
T 'accepted 0 only' FAIL '保持中の accepted' { foreach($q in $D){$q.proxy.accepted=0} }
T 'hold active 0 only' FAIL '保持中の active' { foreach($q in $hold){$q.proxy.active=0} }
T 'one hold sample active low' FAIL '保持中の active' { $hold[4].proxy.active=3 }
T 'established high' FAIL 'established' { $hold[4].statistics.established=5 }
T 'totalConnections short' FAIL '保持中の totalConnections' { foreach($q in $load){$q.statistics.totalConnections=13} }
T 'accelerated short' FAIL '^終了後の accelerated' { foreach($q in $after){$q.proxy.accelerated=13} }
T 'other client mixed' UNMET '^ほかのクライアント[^/]*$' { foreach($q in $late){$q.proxy.accepted=15} }
T 'engine rebuild before hold' UNMET '^プロキシの再起動[^/]*$' { foreach($q in $load){$q.proxy.accepted-=10;$q.proxy.accelerated-=10} }
T 'accepted drops while held' FAIL 'accepted が減った' { foreach($q in & $sec 18 999){$q.proxy.accepted=0} }
T 'perNicActive stuck after end' FAIL '0 に戻らない' { $after[-1].proxy.perNic[0].active=1 }
T 'restart, holds lost, no hold IPC' FAIL '停止・再起動 / IPC 失敗' { foreach($q in $hold){$q.ok=$false;$q.hostAlive=$false;$q.tcp.toDest=0;$q.statistics=$null;$q.proxy=$null;$q.status=$null} }
T 'destination dropped' UNMET '^4 接続' { foreach($q in $hold){$q.tcp.toDest=0;$q.tcp.local=@();$q.statistics.established=0;$q.proxy.active=0;foreach($z in $q.proxy.perNic){$z.active=0}} }
T 'after TCP all missing' UNMET '観測が.*TCP の記録' { foreach($q in $after){$q.tcp=$null} }
T 'one after TCP missing' UNMET '^TCP の記録' { $after[2].tcp=$null }
# 使った NIC
T 'B engineRx 0, no start' FAIL 'engineRx が増えていない.*照合できない' { foreach($q in $D){$q.statistics.perNic[1].bytesReceived=1000};$x0.Remove('B') }
T 'B engineRx negative' FAIL '累積の減少.*engineRx が増えていない' { foreach($q in $after){$q.statistics.perNic[1].bytesReceived=50} }
T 'B engineRx 0, curl bytes unknown' UNMET $nicOnly { foreach($q in $D){$q.statistics.perNic[1].bytesReceived=1000}; $c=@('206,28,0,20')*4 }
T 'B nic start missing' UNMET $nicOnly { $x0.Remove('B') }
T 'B nic end missing' UNMET $nicOnly { $x1.Remove('B') }
T 'B nic counter went back' UNMET $nicOnly { $x0.B=9000L }
T 'B nicRx below engineRx' UNMET $nicOnly { $x1.B=10L }
T 'B source not candidate' UNMET '候補 NIC' { $ix['10.0.0.2']=9 }
T 'B address lookup missing' UNMET '候補 NIC' { $ix.Remove('10.0.0.2') }
T 'NIC split differs' UNMET '^NIC 別の接続数[^/]*$' { foreach($q in $hold){$q.proxy.perNic[0].active=3;$q.proxy.perNic[1].active=1} }

# 値の欠測: それだけでは FAIL にも OK にもしない
$lostOnly = '^記録に必要な値が欠けている$'
foreach ($path in 'status.uptimeSeconds', 'statistics.totalConnections', 'statistics.totalBytesSent', 'statistics.totalBytesReceived',
    'proxy.accepted', 'proxy.accelerated', 'proxy.direct', 'proxy.fallbackToDirect', 'proxy.rejected', 'proxy.failed', 'tcp.other') {
    $part, $key = $path -split '\.'
    T "$path missing in every row" UNMET $lostOnly { foreach ($q in $D) { $q.$part.$key = $null } }
    T "$path missing in one hold row" UNMET $lostOnly { $hold[3].$part.$key = $null }
}
T 'established missing in one hold row' UNMET $lostOnly { $hold[3].statistics.established = $null }
T 'active missing in one hold row' UNMET $lostOnly { $hold[3].proxy.active = $null }
T 'established missing at the end' UNMET '^記録に必要な値' { $after[-1].statistics.established = $null }
T 'toDest missing before the load' UNMET $lostOnly { foreach ($q in $D) { if ($q.t -lt 100) { $q.tcp.toDest = $null } } }
T 'toDest missing after the load' UNMET $lostOnly { foreach ($q in $after) { $q.tcp.toDest = $null } }
T 'hostAlive missing' UNMET $lostOnly { $hold[3].hostAlive = $null }
T 'ok missing' UNMET '記録に必要な値' { $hold[3].ok = $null }
T 'IPC ok but statistics absent' UNMET '記録に必要な値' { foreach ($q in $D) { $q.statistics = $null } }
T 'statistics.perNic absent at the end' UNMET '^使った NIC の受信量[^/]*/ 記録に必要な値[^/]*$' { $after[-1].statistics.perNic = $null }
T 'perNic bytesReceived missing at the end' UNMET '^使った NIC の受信量[^/]*/ 記録に必要な値[^/]*$' { $after[-1].statistics.perNic[1].bytesReceived = $null }
T 'used NIC never listed in statistics' FAIL 'engineRx が増えていない' { foreach ($q in $D) { $q.statistics.perNic = @($q.statistics.perNic[0]) } }
T 'NIC row vanishes for a while' UNMET $lostOnly { foreach ($q in $hold[2..4]) { $q.statistics.perNic = @($q.statistics.perNic[0]) } }
T 'nic counter null at the start' UNMET $nicOnly { $x0.B = $null }
T 'nic counter null at the end' UNMET $nicOnly { $x1.B = $null }
T 'nic counters unreadable' UNMET $nicOnly { $x0.Clear(); $x1.Clear() }
T 'nic counter reset to 0' UNMET $nicOnly { $x0.B = 7000L; $x1.B = 0L }
T 'ifIndex unknown on both sides' UNMET '候補 NIC のものと確認できない' { $ix['10.0.0.2'] = $null; $nics[1].interfaceIndex = $null }
T 'curl output missing' UNMET '^curl が 206/28 x4 でない$' { $c = @() }
T 'one curl line missing' UNMET '^curl が 206/28 x4 でない$' { $c = @($c[0..2]) }
$curlBad = '^curl の出力に欠けた値か不正な値がある$'
foreach ($line in '206,28', '206,28,,20', '206,28,50', '206,28,bad,20', '206,28,５０,20', '206,28,50,２０', '206,28,-1,20', '206,28,50,bad', '206,28,99999999999999999999,20', '206,28,50,20,1') {
    T "curl line '$line' in every row" UNMET $curlBad { $c = @($line) * 4 }
    T "curl line '$line' in one row" UNMET $curlBad { $c[2] = $line }
    T "curl line '$line', engineRx 0" UNMET '^使った NIC の受信量[^/]*/ curl の出力に[^/]*$' { foreach ($q in $D) { $q.statistics.perNic[1].bytesReceived = 1000 }; $c[2] = $line }
}
T 'curl size with decimals' OK '^$' { $c = @('206,28,50.000,20.001') * 4 }
# 送信元を特定できない行、途中まであった NIC の行の欠測
T 'source address missing in one hold row' UNMET '^(?!.*FAIL).*記録に必要な値' { $hold[3].tcp.local[0].address = $null }
T 'source count missing in one hold row' UNMET '記録に必要な値' { $hold[3].tcp.local[0].count = $null }
T 'source list missing in one hold row' UNMET '記録に必要な値' { $hold[3].tcp.local = $null }
T 'NIC row missing only at the end' UNMET '^使った NIC の受信量[^/]*/ 記録に必要な値[^/]*$' { $after[-1].statistics.perNic = @($after[-1].statistics.perNic[0]) }
T 'NIC rows all missing at the end' UNMET '^使った NIC の受信量[^/]*/ 記録に必要な値[^/]*$' { $after[-1].statistics.perNic = @() }
T 'NIC not listed while another row is unreadable' UNMET '記録に必要な値' { foreach ($q in $D) { $q.statistics.perNic = @($q.statistics.perNic[0]) }; $hold[3].statistics.perNic = $null }
# 範囲外の数値も読めない値として扱う（有限でない、負、端数、製品の型の上限超え）
foreach ($bad in [double]::NaN, [double]::PositiveInfinity, [double]::NegativeInfinity) {
    T "t = $bad" UNMET '観測が' { $hold[3].t = $bad }
    T "every t = $bad" UNMET '観測が' { foreach ($q in $D) { $q.t = $bad } }
    T "nic counter = $bad" UNMET $nicOnly { $x1.B = $bad }
}
foreach ($bad in [double]::NaN, -1, 3.5, 2147483648L, 1e300) {
    T "perNic active = $bad" UNMET '記録に必要な値' { $hold[3].proxy.perNic[0].active = $bad }
    T "source count = $bad" UNMET '記録に必要な値' { $hold[3].tcp.local[0].count = $bad }
    T "toDest = $bad" UNMET '記録に必要な値' { $hold[3].tcp.toDest = $bad }
    T "established = $bad" UNMET $lostOnly { $hold[3].statistics.established = $bad }
    T "totalConnections = $bad" UNMET $lostOnly { $hold[3].statistics.totalConnections = $bad }
}
foreach ($bad in [double]::NaN, [double]::PositiveInfinity, -1, 3.5, 1e300) {
    T "totalBytesSent = $bad" UNMET $lostOnly { $hold[3].statistics.totalBytesSent = $bad }
    T "uptimeSeconds = $bad" UNMET $lostOnly { $hold[3].status.uptimeSeconds = $bad }
}
T 'two large active counts' UNMET '保持を確認できない' { foreach ($z in $hold[3].proxy.perNic) { $z.active = 2147483647 } }
T '64-bit counters' OK '^$' { foreach ($q in $D) { $q.statistics.totalBytesSent += 9000000000000000000L; $q.proxy.accepted += 5000000000L; $q.proxy.accelerated += 5000000000L } }
# 型の違う値は読めない値として扱い、例外にもしない
foreach ($path in 't', 'ok', 'hostAlive', 'status.uptimeSeconds', 'statistics.totalConnections', 'statistics.established', 'statistics.totalBytesSent', 'statistics.perNic',
    'proxy.accepted', 'proxy.active', 'proxy.accelerated', 'proxy.failed', 'proxy.perNic', 'tcp.toDest', 'tcp.other', 'tcp.local') {
    T "$path is not readable" UNMET '(記録に必要な値|観測が)' { $part, $key = $path -split '\.'; if ($key) { $hold[3].$part.$key = 'bad' } else { $hold[3].$part = 'bad' } }
}
T 'perNic bytes not readable' UNMET $lostOnly { $hold[3].statistics.perNic[0].bytesSent = 'bad' }
T 'perNic name missing' UNMET '記録に必要な値' { $hold[3].statistics.perNic[1].nicName = $null }
T 'same NIC listed twice' UNMET '記録に必要な値' { $hold[3].statistics.perNic[1].nicName = 'A'; $hold[3].statistics.perNic[1].bytesSent = 1 }
T 'nic counter not readable' UNMET $nicOnly { $x0.B = 'bad' }
# 製品異常の証拠は、欠測や観測の空きがあっても優先する
T 'IPC failure in one hold row' FAIL '^IPC 失敗 1 件' { $q = $hold[3]; $q.ok = $false; $q.status = $null; $q.statistics = $null; $q.proxy = $null }
T 'host gone in one row' FAIL '^製品ホストの停止・再起動$' { $hold[3].hostAlive = $false }
T 'uptime goes back' FAIL '^製品ホストの停止・再起動$' { foreach ($q in $late) { $q.status.uptimeSeconds -= 505 } }
T 'uptime goes back across a missing value' FAIL '^製品ホストの停止・再起動 / 記録に必要な値' { foreach ($q in $late) { $q.status.uptimeSeconds -= 505 }; $hold[0].status.uptimeSeconds = $null }
foreach ($key in 'totalConnections', 'totalBytesSent', 'totalBytesReceived') {
    T "$key decreases" FAIL '^statistics の累積の減少 1 件' { $hold[3].statistics.$key = 1 }
}
T 'perNic bytesSent decreases' FAIL '^statistics の累積の減少 1 件$' { $hold[3].statistics.perNic[0].bytesSent = 1 }
T 'bytes decrease across a missing value' FAIL '^statistics の累積の減少 1 件 / 記録に必要な値' { $hold[3].statistics.totalBytesSent = $null; $hold[4].statistics.totalBytesSent = 1 }
T 'bytes decrease while the NIC row is gone' FAIL '^statistics の累積の減少 1 件 / 記録に必要な値' { foreach ($q in $hold[2..4]) { $q.statistics.perNic = @($q.statistics.perNic[0]) }; $hold[5].statistics.perNic[1].bytesReceived = 1 }
# 順序の入れ替わりで生じた見かけの減少は FAIL にしない。正しい順序の箇所の減少は FAIL のまま
T 'two hold rows swapped' UNMET $gapOnly { $D[20], $D[21] = $D[21], $D[20] }
T 'rows reversed' UNMET '観測が' { [array]::Reverse($D) }
T 'swapped rows and a real decrease' FAIL '^statistics の累積の減少 1 件 / 負荷前から' { $D[20], $D[21] = $D[21], $D[20]; $after[-2].statistics.totalBytesSent = 1 }
# 同じ時刻の行や時刻のない行とは前後を決められない。その前後で確定できる減少は FAIL のまま
$copy = { param($row, $time) $new = $row | ConvertTo-Json -Depth 6 | ConvertFrom-Json; $new.t = $time; $new }
T 'older sample repeated at the same time' UNMET $gapOnly { $D = @($D[0..22]) + (& $copy $D[21] $D[22].t) + @($D[23..($D.Count - 1)]) }
T 'real decrease after a repeated time' FAIL '^statistics の累積の減少 1 件 / 負荷前から' { $D[24].statistics.totalBytesSent = 1; $D = @($D[0..22]) + (& $copy $D[21] $D[22].t) + @($D[23..($D.Count - 1)]) }
T 'restart across a repeated time' FAIL '^製品ホストの停止・再起動 / 負荷前から' { foreach ($q in $D[23..($D.Count - 1)]) { $q.status.uptimeSeconds -= 505 }; $D = @($D[0..22]) + (& $copy $D[22] $D[22].t) + @($D[23..($D.Count - 1)]) }
T 'older sample without a time' UNMET '観測が' { $D = @($D[0..22]) + (& $copy $D[21] $null) + @($D[23..($D.Count - 1)]) }
T 'real decrease across a row without a time' FAIL '^statistics の累積の減少 1 件 / 負荷前から' { $D[22].t = $null; $D[23].statistics.totalBytesSent = 1 }
# 時刻が誤った行は、値が前の行のものでも後の行のものでも根拠にしない（$at = 挿入位置、$from = 値の元、$time = 付ける時刻）
$insert = { param($at, $from, $time) @($D[0..($at - 1)]) + (& $copy $D[$from] $time) + @($D[$at..($D.Count - 1)]) }
T 'later sample at a repeated time' UNMET $gapOnly { $D = & $insert 23 24 $D[22].t }
T 'later sample at a slightly earlier time' UNMET $gapOnly { $D = & $insert 23 24 ($D[22].t - 0.5) }
T 'later sample repeated, then a real decrease' FAIL '^statistics の累積の減少 1 件 / 負荷前から' { $D[26].statistics.totalBytesSent = 1; $D = & $insert 23 24 $D[22].t }
T 'one time far ahead' UNMET '観測が' { $D[12].t = 9999 }
T 'one time far ahead and a real decrease' FAIL '^statistics の累積の減少 1 件 / 負荷前から' { $D[12].t = 9999; $D[26].statistics.totalBytesSent = 1 }
$toC = { param($row) $row.tcp.local[1].address = '10.0.0.3'; $row.proxy.perNic[1].nicName = 'C' }
$addC = { $nics += [pscustomobject]@{ name = 'C'; interfaceIndex = 3 }; $ix['10.0.0.3'] = 3; $x0.C = 0L; $x1.C = 5000L }
T 'repeated time with another NIC' UNMET '^使った NIC の受信量[^/]*/ 負荷前から[^/]*$' { . $addC; $D = & $insert 23 22 $D[22].t; & $toC $D[23] }
T 'row without a time with another NIC' UNMET $gapOnly { . $addC; $D = & $insert 23 22 $null; & $toC $D[23] }
T 'another NIC in a certain row' FAIL '^受信した接続がある NIC の engineRx が増えていない' { . $addC; & $toC $D[22] }
T 'NIC listed only in a repeated row' UNMET '観測が' { foreach ($q in $D) { $q.statistics.perNic = @($q.statistics.perNic[0]) }; $D = & $insert 23 22 $D[22].t; $D[23].statistics.perNic = @($D[23].statistics.perNic[0], [pscustomobject]@{ nicName = 'B'; bytesSent = 1; bytesReceived = 1 }) }
T 'late sample at the time of an unreadable row' UNMET '記録に必要な値' { $D[8].ok = $null; $D = & $insert 9 35 $D[8].t }
T 'hold sample repeated at the end' UNMET $gapOnly { $D = @($D) + (& $copy $D[25] $D[-1].t) }
T 'late sample repeated before the load' UNMET $gapOnly { $D = & $insert 9 40 $D[8].t }
# 終了後の接続残り・混入・Direct
T 'connection left after the load' UNMET '^終了後に接続が残る$' { foreach ($q in $after) { $q.tcp.toDest = 1; $q.statistics.established = 1; $q.proxy.active = 1; $q.proxy.perNic[0].active = 1 } }
T 'only TCP left after the load' UNMET '^終了後に接続が残る$' { foreach ($q in $after) { $q.tcp.toDest = 1 } }
T 'established left without TCP' FAIL '^接続がないのに' { foreach ($q in $after) { $q.statistics.established = 1 } }
T 'connection before the load' UNMET '^負荷前にほかの接続がある$' { foreach ($q in $D) { if ($q.t -lt 100) { $q.tcp.toDest = 1 } } }
T 'other destination' UNMET '^承認した宛先以外への接続がある$' { $hold[3].tcp.other = 1 }
T 'other client while holding' UNMET '^ほかのクライアントの接続が混ざった$' { $hold[3].proxy.active = 5 }
foreach ($key in 'direct', 'fallbackToDirect', 'rejected', 'failed') {
    T "$key increases" UNMET "^$key が 1 増えた$" { foreach ($q in $after) { $q.proxy.$key = 1 } }
}

# --- 保存ファイルからの再判定（§6.2 の Invoke-B6Load と同じ形式で保存する）---
$dir = Join-Path ([System.IO.Path]::GetTempPath()) "velocix-b6-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $dir | Out-Null
try {
    $rows = @(-9..44 | ForEach-Object { New-Row $_ 2 30 }); $lines = @('206,28,50,20') * 4
    $nics = @([pscustomobject]@{ name = 'A'; interfaceIndex = 1 }, [pscustomobject]@{ name = 'B'; interfaceIndex = 2 })
    $ix = @{ '10.0.0.1' = 1; '10.0.0.2' = 2 }; $x0 = @{ A = 0L; B = 0L }; $x1 = @{ A = 5000L; B = 5000L }
    $direct = Get-B6Verdict $rows $nics $ix $x0 $x1 $lines 4 100 30
    $base = Join-Path $dir 'b6_[load]_20270102-000000'   # [ ] を含むパスもそのまま読む
    $utf8 = New-Object System.Text.UTF8Encoding($true)
    $saveRows = { param($r) [System.IO.File]::WriteAllLines("$base.samples.jsonl", [string[]]@($r | ForEach-Object { $_ | ConvertTo-Json -Compress -Depth 6 }), $utf8) }
    $saveResult = { param($rx0)
        $result = [ordered]@{ label = 'load'; holdSec = 30 }
        $direct.PSObject.Properties | ForEach-Object { $result[$_.Name] = $_.Value }
        $result['input'] = [ordered]@{ loadStart = 100; nics = $nics; ifIndexOf = $ix; rx0 = $rx0; rx1 = $x1 }
        [System.IO.File]::WriteAllText("$base.result.json", ([pscustomobject]$result | ConvertTo-Json -Depth 5), $utf8) }
    & $saveRows $rows; & $saveResult $x0; [System.IO.File]::WriteAllLines("$base.curl.csv", [string[]]$lines)
    $before = @(Get-ChildItem -LiteralPath $dir | Get-FileHash | ForEach-Object { $_.Hash }) -join ','
    $again = Get-B6SavedVerdict "$base.result.json"
    Assert-True ($direct.verdict -ceq 'OK') '保存: 元の判定は OK'
    Assert-True (($again | ConvertTo-Json -Depth 5) -ceq ($direct | ConvertTo-Json -Depth 5)) '保存: 再判定の全項目が元の判定と一致する'
    Assert-True ((@(Get-ChildItem -LiteralPath $dir | Get-FileHash | ForEach-Object { $_.Hash }) -join ',') -ceq $before) '保存: ファイルを書き換えない'

    & $saveResult @{ A = 0L }
    Assert-True ((Get-B6SavedVerdict "$base.result.json").verdict -ceq 'UNMET') '保存: NIC の開始値がなければ UNMET'
    & $saveResult @{}
    Assert-True ((Get-B6SavedVerdict "$base.result.json").verdict -ceq 'UNMET') '保存: NIC の開始値が空なら UNMET'
    & $saveResult $x0
    $rows[30].statistics.totalBytesSent = 1; & $saveRows $rows
    Assert-True ((Get-B6SavedVerdict "$base.result.json").verdict -ceq 'FAIL') '保存: 保存済みの verdict が OK でも、記録から FAIL と判定する'
    $rows[30] = New-Row 21 2 30; & $saveRows $rows
    Remove-Item -LiteralPath "$base.curl.csv"
    Assert-True ((Get-B6SavedVerdict "$base.result.json").verdict -ceq 'UNMET') '保存: curl.csv がなければ UNMET'
    $throws = { try { $null = Get-B6SavedVerdict "$base.result.json"; $false } catch { $true } }
    [System.IO.File]::AppendAllText("$base.samples.jsonl", '{"t":146,"ok":tr')
    Assert-True (& $throws) '保存: 途中で切れた行は例外にする'
    Remove-Item -LiteralPath "$base.samples.jsonl"
    Assert-True (& $throws) '保存: samples がなければ例外にする'
}
finally { Remove-Item -LiteralPath $dir -Recurse -Force }

# --- runbook §6.2 は判定関数を読み込むだけで、同じ定義を持たない ---
$doc = [System.IO.File]::ReadAllText((Join-Path $PSScriptRoot '../../docs/ACCEPTANCE_RUNBOOK.md'))
$block = [regex]::Match($doc.Substring($doc.IndexOf('### 6.2 B6')), '(?s)```powershell\r?\n(.*?)```').Groups[1].Value
$tokens = $null; $parseErrors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseInput($block, [ref]$tokens, [ref]$parseErrors)
$defined = @($ast.FindAll({ param($x) $x -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $true) | ForEach-Object { $_.Name })
Assert-True ($block.Length -gt 0 -and @($parseErrors).Count -eq 0) 'runbook: §6.2 のスクリプトに構文エラーがない'
Assert-True ($defined -contains 'Invoke-B6Load' -and $defined -notcontains 'Get-B6Verdict') 'runbook: §6.2 は判定関数を定義しない'
Assert-True ($block.Contains('. .\scripts\lib\VelocixB6Verdict.ps1')) 'runbook: §6.2 は判定関数を読み込む'

Write-Host ''
Write-Host ("結果: {0} 項目中 {1} 合格 / {2} 失敗" -f ($script:Pass + $script:Fail), $script:Pass, $script:Fail)
if ($script:Fail -gt 0) { exit 1 }
exit 0
