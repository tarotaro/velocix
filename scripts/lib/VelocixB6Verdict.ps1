<#
.SYNOPSIS
    VELOCIX — B6（多数接続）の保存済み観測データを判定する（VELO-317）

.DESCRIPTION
    docs/ACCEPTANCE_RUNBOOK.md §6.2 の手順が dot-source する、B6 の判定の正本。
    渡されたデータまたは保存済みファイルを読むだけで、通信・負荷生成・設定変更はしない。
    判定の意味（FAIL / BLOCKED / PARTIAL / PASS との対応）は §6.2「判定」を参照。

.NOTES
    検証: scripts/tests/Test-VelocixB6Verdict.ps1（合成データ。B6 の実機受入の証跡にはならない）
    エンコーディング: UTF-8 (BOM 付き) / LF — PowerShell 5.1 で読むため BOM 必須（VELO-123）。
#>

function Get-B6Number($Value, [double]$Max = [double]::MaxValue, [switch]$Count) {
    # 有限の数値だけを返す（読めない値は何も返さない）。-Count: 0 以上 $Max 未満の整数だけ
    if (-not ($Value -is [int] -or $Value -is [long] -or $Value -is [double] -or $Value -is [decimal])) { return }
    $d = [double]$Value
    if ([double]::IsNaN($d) -or [double]::IsInfinity($d)) { return }
    if ($Count -and ($d -lt 0 -or $d -ge $Max -or [Math]::Floor($d) -ne $d)) { return }
    $Value
}

function ConvertTo-B6Row($Row) {
    # 判定に使う項目だけの写しを作る。読めない値（欠測・型違い・範囲外）は $null にそろえ、以後は $null だけを欠測として扱う
    # 範囲は製品の IPC の型に合わせる: バイト数・秒・proxy の累積は 64 ビット、それ以外の件数は 32 ビット
    $wide = 'uptimeSeconds', 'totalBytesSent', 'totalBytesReceived', 'bytesSent', 'bytesReceived', 'accepted', 'accelerated', 'direct', 'fallbackToDirect', 'rejected', 'failed'
    $bool = { param($v) if ($v -is [bool]) { $v } }
    $text = { param($v) if ($v -is [string] -and $v) { $v } }
    $pick = { param($o, $keys) $h = [ordered]@{}; foreach ($k in $keys) { $h[$k] = Get-B6Number $o.$k $(if ($wide -contains $k) { 9223372036854775808.0 } else { 2147483648.0 }) -Count }; $h }
    $list = { param($items, $name, $keys)   # 配列でない・名前が重複する一覧は読めないものとする
        if ($items -isnot [array]) { return }
        $out = @(foreach ($x in $items) { $h = & $pick $x $keys; $h[$name] = & $text $x.$name; [pscustomobject]$h })
        $names = @($out | ForEach-Object { $_.$name } | Where-Object { $_ })
        if (@($names | Sort-Object -Unique).Count -eq $names.Count) { , $out } }
    $tcp = $null; $status = $null; $statistics = $null; $proxy = $null
    if ($Row.tcp) { $tcp = & $pick $Row.tcp 'toDest', 'other'; $tcp['local'] = & $list $Row.tcp.local 'address' 'count'; $tcp = [pscustomobject]$tcp }
    if ($Row.status) { $status = [pscustomobject](& $pick $Row.status 'uptimeSeconds') }
    if ($Row.statistics) {
        $statistics = & $pick $Row.statistics 'totalConnections', 'established', 'totalBytesSent', 'totalBytesReceived'
        $statistics['perNic'] = & $list $Row.statistics.perNic 'nicName' ('bytesSent', 'bytesReceived'); $statistics = [pscustomobject]$statistics }
    if ($Row.proxy) {
        $proxy = & $pick $Row.proxy 'accepted', 'active', 'accelerated', 'direct', 'fallbackToDirect', 'rejected', 'failed'
        $proxy['perNic'] = & $list $Row.proxy.perNic 'nicName' 'active'; $proxy = [pscustomobject]$proxy }
    [pscustomobject]@{ t = $(if ($null -ne ($t = Get-B6Number $Row.t)) { [double]$t }); ok = & $bool $Row.ok; hostAlive = & $bool $Row.hostAlive; tcp = $tcp; status = $status; statistics = $statistics; proxy = $proxy }
}

function Select-B6OrderedRow($Rows) {
    # 記録の順序と時刻に矛盾がない行だけを返す。同じ時刻・逆順の行は、どちらの時刻が正しいか決められないので両方除く。
    # 「時刻が増え続ける並び」の最長のもの全部に必ず含まれる行を残す。1 行だけ時刻が大きく外れた場合は、その行だけが除かれる
    $r = @($Rows | Where-Object { $null -ne $_.t }); $n = $r.Count; $tidy = $true
    for ($i = 1; $i -lt $n; $i++) { if ($r[$i].t -le $r[$i - 1].t) { $tidy = $false; break } }
    if ($tidy) { return $r }
    $up = New-Object int[] $n; $down = New-Object int[] $n; $best = 0
    for ($i = 0; $i -lt $n; $i++) { $up[$i] = 1; for ($j = 0; $j -lt $i; $j++) { if ($r[$j].t -lt $r[$i].t -and $up[$j] -ge $up[$i]) { $up[$i] = $up[$j] + 1 } }; if ($up[$i] -gt $best) { $best = $up[$i] } }
    for ($i = $n - 1; $i -ge 0; $i--) { $down[$i] = 1; for ($j = $i + 1; $j -lt $n; $j++) { if ($r[$j].t -gt $r[$i].t -and $down[$j] -ge $down[$i]) { $down[$i] = $down[$j] + 1 } } }
    $at = New-Object int[] ($best + 1)
    for ($i = 0; $i -lt $n; $i++) { if ($up[$i] + $down[$i] - 1 -eq $best) { $at[$up[$i]]++ } }
    for ($i = 0; $i -lt $n; $i++) { if ($up[$i] + $down[$i] - 1 -eq $best -and $at[$up[$i]] -eq 1) { $r[$i] } }
}

# 判定。データだけを受け取るので、保存した記録や合成データでも同じ判定を確かめられる。
#   $Rows の t = 記録の開始時刻（秒）、$LoadStart = 同じ時計での負荷の開始時刻、$MaxGapSec = 許す観測の空き（採取は約 1 秒間隔）
#   $IfIndexOf = 送信元アドレス → ifIndex、$Rx0 / $Rx1 = NIC 名 → 負荷前後の受信バイト、$CurlLines = curl の出力行
function Get-B6Verdict($Rows, $Nics, [hashtable]$IfIndexOf, [hashtable]$Rx0, [hashtable]$Rx1, $CurlLines, [int]$N,
    [double]$LoadStart, [int]$HoldSec, [double]$MaxGapSec = 3) {
    $fail = @(); $unmet = @()
    # 区間は時刻だけで決める（負荷が途中で落ちても hold の記録を残す）。hold = 開始 10 秒後から終了 5 秒前まで
    $Rows = @($Rows | Where-Object { $_ } | ForEach-Object { ConvertTo-B6Row $_ } | Select-Object -Property *, @{ n = 'phase'; e = { $s = $_.t - $LoadStart
        if ($null -eq $_.t) { 'unknown' } elseif ($s -lt 0) { 'before' } elseif ($s -ge $HoldSec + 5) { 'after' } elseif ($s -ge 10 -and $s -lt $HoldSec - 5) { 'hold' } else { 'edge' } } })
    # 値の比較（$good・$pre・$hold・$end）には、順序に矛盾がない行だけを使う（順序は、IPC を読めなかった行も含めて確かめる）。除いた行があれば、下の観測の確認で必ず UNMET 以下になる
    $good = @(Select-B6OrderedRow $Rows | Where-Object ok); $pre = @($good | Where-Object phase -eq 'before')[-1]
    $holdAll = @($Rows | Where-Object phase -eq 'hold'); $hold = @($good | Where-Object phase -eq 'hold')
    $afterAll = @($Rows | Where-Object phase -eq 'after'); $end = @($good | Where-Object phase -eq 'after')[-1]
    $perNicSum = { param($r) [long](@($r.proxy.perNic | Where-Object { $_ }) | Measure-Object active -Sum).Sum }
    $min = { param($from, $f) if ($from.Count) { ($from | ForEach-Object $f | Measure-Object -Minimum).Minimum } }
    $inc = { param($a, $b) if ($null -ne $a -and $null -ne $b) { $a - $b } }

    # --- 値の欠測: 製品が必ず返す値と、採取側が必ず残す値。欠けた値は FAIL の証拠にも OK の根拠にもせず、UNMET にする ---
    $lack = { param($o, $keys) foreach ($k in $keys) { if ($null -eq $o.$k) { return $true } }; $false }
    $lost = @($Rows | Where-Object {
            (& $lack $_ 'ok', 'hostAlive') -or ($_.tcp -and (& $lack $_.tcp 'toDest', 'other', 'local')) -or
            @($_.tcp.local | Where-Object { $_ -and (& $lack $_ 'address', 'count') }).Count -or ($_.ok -and (
                (& $lack $_.status 'uptimeSeconds') -or
                (& $lack $_.statistics 'totalConnections', 'established', 'totalBytesSent', 'totalBytesReceived', 'perNic') -or
                (& $lack $_.proxy 'accepted', 'active', 'accelerated', 'direct', 'fallbackToDirect', 'rejected', 'failed', 'perNic') -or
                @($_.statistics.perNic | Where-Object { & $lack $_ 'nicName', 'bytesSent', 'bytesReceived' }).Count -or
                @($_.proxy.perNic | Where-Object { & $lack $_ 'nicName', 'active' }).Count)) }).Count -gt 0

    # --- 累積の減少: 順序が確かな行の間で、直近の読めた値と比べる（間に欠測や除いた行があっても減少は見逃さない）---
    $statDrop = 0; $uptimeDrop = 0; $proxyDrop = 0; $earlyDrop = $false; $holdDrop = $false
    $last = @{}; $prev = $null
    $listed = @{}; foreach ($y in @($Rows | ForEach-Object { $_.statistics.perNic } | Where-Object { $_.nicName })) { $listed[$y.nicName] = $true }
    $fell = { param($key, $value, $row)   # 減っていれば比較相手を返す
        if ($null -eq $value) { return }
        $old = $last[$key]; $last[$key] = [pscustomobject]@{ value = $value; phase = $row.phase }
        if ($old -and $value -lt $old.value) { $old } }
    foreach ($b in $good) {
        foreach ($k in 'totalConnections', 'totalBytesSent', 'totalBytesReceived') { if (& $fell $k $b.statistics.$k $b) { $statDrop++ } }
        foreach ($y in @($b.statistics.perNic | Where-Object { $_.nicName })) {
            $rxFell = & $fell "rx/$($y.nicName)" $y.bytesReceived $b; $txFell = & $fell "tx/$($y.nicName)" $y.bytesSent $b
            if ($rxFell -or $txFell) { $statDrop++ }
        }
        # 製品は、一度出した NIC の累積の行を消さない
        if (@($prev.statistics.perNic | Where-Object { $_.nicName -and @($b.statistics.perNic.nicName) -notcontains $_.nicName }).Count) { $lost = $true }
        if (& $fell 'uptime' $b.status.uptimeSeconds $b) { $uptimeDrop++ }
        $a = & $fell 'accepted' $b.proxy.accepted $b
        if ($a) {
            $proxyDrop++
            if ($a.phase -eq 'hold' -and $b.phase -eq 'hold') { $holdDrop = $true } elseif ($a.phase -in 'before', 'edge' -and $b.phase -in 'before', 'edge', 'hold') { $earlyDrop = $true }
        }
        $prev = $b
    }
    $ipcFailed = @($Rows | Where-Object { $_.ok -eq $false }).Count
    if (@($Rows | Where-Object { $_.hostAlive -eq $false }).Count -or $uptimeDrop) { $fail += '製品ホストの停止・再起動' }
    if ($ipcFailed) { $fail += "IPC 失敗 $ipcFailed 件" }
    if ($statDrop) { $fail += "statistics の累積の減少 $statDrop 件" }

    # --- 保持と経路: statistics・accepted・active を使わず、perNic[].active と製品 PID の TCP 接続で決める ---
    $held = $hold.Count -gt 0 -and -not @($hold | Where-Object { (& $perNicSum $_) -ne $N }).Count -and
        -not @($holdAll | Where-Object { -not $_.tcp -or $_.tcp.toDest -ne $N }).Count
    # curl の行は http_code,exitcode,size_download,time_total。1 行でも読めなければ、受信した証拠にしない
    $CurlLines = @($CurlLines | Where-Object { $_ })
    $curlBad = @($CurlLines | Where-Object { $_ -notmatch '^[0-9]{3},[0-9]+,[0-9]{1,18}(\.[0-9]+)?,[0-9]+(\.[0-9]+)?$' }).Count -gt 0
    $curlGot = $CurlLines.Count -eq $N -and -not $curlBad -and -not @($CurlLines | Where-Object { [double]($_ -split ',')[2] -le 0 }).Count
    $delta = [ordered]@{ totalConnections = & $inc $end.statistics.totalConnections $pre.statistics.totalConnections }
    foreach ($k in 'accepted', 'accelerated', 'direct', 'fallbackToDirect', 'rejected', 'failed') { $delta[$k] = & $inc $end.proxy.$k $pre.proxy.$k }
    # N より多い accepted / active は、ほかのクライアントが混ざった回（判定不能）。混ざっていなければ、各カウンターは N と一致するはず
    $mixed = $delta.accepted -gt $N -or @($hold | Where-Object { $_.proxy.active -gt $N -or (& $inc $_.proxy.accepted $pre.proxy.accepted) -gt $N }).Count -gt 0
    $off = { param($v) $null -ne $v -and ($v -lt $N -or (-not $mixed -and $v -ne $N)) }
    if ($mixed) { $unmet += 'ほかのクライアントの接続が混ざった' }
    if ($held -and $pre) {
        if (@($hold | Where-Object { & $off $_.proxy.active }).Count) { $fail += "保持中の active が $N でない" }
        if (@($hold | Where-Object { & $off $_.statistics.established }).Count) { $fail += "保持中の established が $N でない" }
        if (@($hold | Where-Object { & $off (& $inc $_.statistics.totalConnections $pre.statistics.totalConnections) }).Count) { $fail += "保持中の totalConnections の増分が $N でない" }
        if ($holdDrop) { $fail += '接続を保持したまま accepted が減った' }
        elseif (-not $earlyDrop -and @($hold | Where-Object { & $off (& $inc $_.proxy.accepted $pre.proxy.accepted) }).Count) { $fail += "保持中の accepted の増分が $N でない" }
        if ($end) {
            if (& $off $delta.totalConnections) { $fail += "終了後の totalConnections の増分が $N でない" }
            if (-not $proxyDrop) { foreach ($k in 'accepted', 'accelerated') { if (& $off $delta[$k]) { $fail += "終了後の $k の増分が $N でない" } } }
        }
    } elseif (-not $held) { $unmet += "$N 接続の Accelerate 保持を確認できない" }
    if ($end.tcp -and $end.tcp.toDest -eq 0 -and (($null -ne $end.statistics.established -and $end.statistics.established -ne 0) -or (& $perNicSum $end) -ne 0)) { $fail += '接続がないのに established / perNicActive が 0 に戻らない' }

    # --- 使った NIC: 保持中の送信元アドレスから決める（受信量の集計からは決めない）---
    $nicOf = @{}
    foreach ($l in @($holdAll | ForEach-Object { $_.tcp.local } | Where-Object { $_.address })) {
        $nicOf[$l.address] = @($Nics | Where-Object { $null -ne $IfIndexOf[$l.address] -and $_.interfaceIndex -eq $IfIndexOf[$l.address] })[0].name }
    $used = @($nicOf.Values | Where-Object { $_ } | Sort-Object -Unique)
    # FAIL の根拠にする NIC は、順序が確かな行の送信元だけから決める（$used には不確かな行の送信元も含め、UNMET の確認に使う）
    $sure = @($hold | ForEach-Object { $_.tcp.local } | Where-Object { $_.address } | ForEach-Object { $nicOf[$_.address] } | Where-Object { $_ } | Sort-Object -Unique)
    if (-not $nicOf.Count -or @($nicOf.Values | Where-Object { -not $_ }).Count) { $unmet += '送信元アドレスが候補 NIC のものと確認できない' }
    $split = @($hold | Where-Object tcp | Where-Object { $r = $_; @(@($used) + @($r.proxy.perNic.nicName) | Where-Object { $_ } | Sort-Object -Unique | Where-Object { $name = $_
        $t = [long](@($r.tcp.local | Where-Object { $_.address -and $nicOf[$_.address] -eq $name }) | Measure-Object count -Sum).Sum
        $t -ne [int]@($r.proxy.perNic | Where-Object nicName -eq $name)[0].active }).Count })
    if ($split.Count) { $unmet += 'NIC 別の接続数が TCP と perNic[].active で一致しない' }
    $noRx = @()   # engineRx の元の値が欠測した NIC。全記録がそろっていて一度も一覧に出ない NIC は、欠測ではなく「増えていない」とする
    $perNic = @(foreach ($name in @(@($used) + @($end.statistics.perNic.nicName) | Where-Object { $_ } | Sort-Object -Unique)) {
        $is = @($end.statistics.perNic | Where-Object nicName -eq $name)[0]; $was = @($pre.statistics.perNic | Where-Object nicName -eq $name)[0]
        $engineRx = $null; if ($is -and $pre) { $engineRx = & $inc $is.bytesReceived $(if ($was) { $was.bytesReceived } else { 0 }) }
        if ($null -eq $engineRx -and ($is -or $lost -or $listed[$name])) { $noRx += $name }
        $nicRx = $null   # 両時点に同じ NIC の値があり、減っていない場合だけ差を出す（$null = 照合不能）
        $from = Get-B6Number $Rx0[$name] 9223372036854775808.0 -Count; $to = Get-B6Number $Rx1[$name] 9223372036854775808.0 -Count
        if ($null -ne $from -and $null -ne $to -and $to -ge $from) { $nicRx = $to - $from }
        [pscustomobject]@{ nic = $name; used = $used -contains $name; engineRx = $engineRx; nicRx = $nicRx } })
    if ($held -and $curlGot -and $pre -and $end -and @($perNic | Where-Object { $sure -contains $_.nic -and $noRx -notcontains $_.nic -and -not ($_.engineRx -gt 0) }).Count) { $fail += '受信した接続がある NIC の engineRx が増えていない' }
    if (@($perNic | Where-Object { $_.used -and -not ($_.engineRx -gt 0 -and $null -ne $_.nicRx -and $_.nicRx -ge $_.engineRx) }).Count) { $unmet += '使った NIC の受信量を照合できない' }
    if (@($perNic | Where-Object { -not $_.used -and $_.engineRx }).Count) { $unmet += '保持中の接続がない NIC の engineRx が変わった' }

    # --- 観測の不足・負荷の不成立 ---
    # IPC と TCP の両方がそろった記録が、負荷前から終了後まで $MaxGapSec 以内の間隔で続いていること（保持区間の前後と途中の空きを含む）
    $full = @($Rows | Where-Object { $_.ok -and $_.tcp -and $null -ne $_.t }); $maxGap = $null; $back = $false
    for ($i = 1; $i -lt $full.Count; $i++) {
        $gap = $full[$i].t - $full[$i - 1].t; if ($null -eq $maxGap -or $gap -gt $maxGap) { $maxGap = $gap } }
    $timed = @($Rows | Where-Object { $null -ne $_.t }); for ($i = 1; $i -lt $timed.Count; $i++) { if ($timed[$i].t -le $timed[$i - 1].t) { $back = $true } }
    if ($full.Count -lt 2 -or $full[0].phase -ne 'before' -or $full[-1].phase -ne 'after' -or $back -or $maxGap -gt $MaxGapSec -or
        @($Rows | Where-Object phase -eq 'unknown').Count) { $unmet += "負荷前から終了後までの観測が $MaxGapSec 秒以内の間隔で続いていない" }
    if ($lost) { $unmet += '記録に必要な値が欠けている' }
    if (-not $pre -or -not $hold.Count -or -not $end) { $unmet += '負荷前・保持中・終了後のいずれかに IPC の成功サンプルがない' }
    if (@($Rows | Where-Object { $_.phase -ne 'edge' -and -not $_.tcp }).Count -or -not $afterAll.Count) { $unmet += 'TCP の記録が欠けている' }
    if ($pre -and ($pre.statistics.established -ne 0 -or $pre.proxy.active -ne 0 -or $pre.tcp.toDest)) { $unmet += '負荷前にほかの接続がある' }
    if ($end -and ($end.statistics.established -ne 0 -or $end.proxy.active -ne 0 -or $end.tcp.toDest)) { $unmet += '終了後に接続が残る' }
    if ($proxyDrop) { $unmet += 'プロキシの再起動・エンジン再構築と重なった' }
    foreach ($k in 'direct', 'fallbackToDirect', 'rejected', 'failed') { if ($delta[$k]) { $unmet += "$k が $($delta[$k]) 増えた" } }
    if (@($Rows | Where-Object { $_.tcp.other }).Count) { $unmet += '承認した宛先以外への接続がある' }
    $curlOut = @($CurlLines | ForEach-Object { ($_ -split ',')[0..1] -join '/' } | Group-Object | ForEach-Object { "$($_.Name) x$($_.Count)" })
    if ($curlBad) { $unmet += 'curl の出力に欠けた値か不正な値がある' }
    if (($curlOut -join ';') -ne "206/28 x$N") { $unmet += "curl が 206/28 x$N でない" }

    [pscustomobject][ordered]@{
        verdict = $(if ($fail) { 'FAIL' } elseif ($unmet) { 'UNMET' } else { 'OK' }); fail = $fail; unmet = $unmet; connections = $N
        samples = $Rows.Count; maxGapSec = $(if ($null -ne $maxGap) { [Math]::Round($maxGap, 2) }); ipcFailed = $ipcFailed; statisticsDecreases = $statDrop; uptimeDecreases = $uptimeDrop; proxyDecreases = $proxyDrop
        holdMin = [ordered]@{   # 保持中の最小値（totalConnections / accepted は負荷前からの増分）。判定は全サンプルで行う
            samples = $holdAll.Count; ipcOk = @($holdAll | Where-Object ok).Count; tcpRead = @($holdAll | Where-Object tcp).Count
            tcpToDest = & $min @($holdAll | Where-Object tcp) { $_.tcp.toDest }; perNicActive = & $min $hold { & $perNicSum $_ }
            active = & $min $hold { $_.proxy.active }; accepted = & $inc (& $min $hold { $_.proxy.accepted }) $pre.proxy.accepted
            established = & $min $hold { $_.statistics.established }
            totalConnections = & $inc (& $min $hold { $_.statistics.totalConnections }) $pre.statistics.totalConnections }
        delta = $delta; perNic = $perNic; curl = $curlOut }
}

function Get-B6SavedVerdict {
    <#
    .SYNOPSIS
        §6.2 の手順が保存した b6_*.result.json と、同じ名前の samples.jsonl / curl.csv から判定し直す。
    .DESCRIPTION
        result.json の verdict は使わず、保存された入力だけを Get-B6Verdict に渡す。ファイルは書き換えない。
        result / samples がない、または JSON として読めない場合は例外にする。curl.csv がなければ UNMET になる。
    #>
    param([Parameter(Mandatory = $true)][string]$ResultPath)

    $path = (Resolve-Path -LiteralPath $ResultPath -ErrorAction Stop).ProviderPath
    if ($path -notmatch '\.result\.json$') { throw "b6_*.result.json ではない: $path" }
    $base = $path -replace '\.result\.json$', ''
    $saved = [System.IO.File]::ReadAllText($path) | ConvertFrom-Json -ErrorAction Stop
    $rows = @([System.IO.File]::ReadAllLines("$base.samples.jsonl") | Where-Object { $_ } | ForEach-Object { $_ | ConvertFrom-Json -ErrorAction Stop })
    $lines = @(if (Test-Path -LiteralPath "$base.curl.csv") { [System.IO.File]::ReadAllLines("$base.curl.csv") })
    $map = @{}
    foreach ($key in 'ifIndexOf', 'rx0', 'rx1') {
        $map[$key] = @{}
        foreach ($p in @($saved.input.$key | Where-Object { $_ } | ForEach-Object { $_.PSObject.Properties })) { $map[$key][$p.Name] = $p.Value }
    }
    Get-B6Verdict $rows $saved.input.nics $map.ifIndexOf $map.rx0 $map.rx1 $lines $saved.connections $saved.input.loadStart $saved.holdSec
}
