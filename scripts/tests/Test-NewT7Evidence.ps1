<#
.SYNOPSIS
    VELOCIX — new-t7-evidence.ps1 の合成回帰テスト（VELO-333）

.DESCRIPTION
    1. 合成した NIC 一覧と帯域計測 JSON で、証跡の内容と、証跡を作らない条件を確認する。
    2. 合成 NIC で nic-inventory.ps1 と verify-bandwidth.ps1 の本体を実行し、保存された JSON から証跡を作れること、
       その証跡を -T7EvidenceFile が受け付け、成果物検査でもエラーにならないことを確認する。

    スリープ、ネットワーク通信、昇格はしない。T7 の実機検証ではない。Test-VerifyBandwidthPorts.ps1 からも実行される。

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
$target = Join-Path $scripts 'new-t7-evidence.ps1'
. (Join-Path $scripts 'lib/VelocixArtifactCheck.ps1')
$utf8 = New-Object System.Text.UTF8Encoding($false)
$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ('velocix-t7-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempDir | Out-Null
$beforePath = Join-Path $tempDir 'before[1].json'   # 角括弧はワイルドカードとして扱わない
$afterPath = Join-Path $tempDir 'after.json'
$evidencePath = Join-Path $tempDir 't7-evidence.json'
$runId = '_0123456789abcdef0123456789abcdef.json'

function New-Nic {
    param([int]$Number, [string]$Name = "イーサネット $Number")
    [PSCustomObject]@{
        Name = $Name; IfIndex = 10 + $Number; Description = "Synthetic LAN $Number"; MacAddress = "02-00-00-00-00-0$Number"; Status = 'Up'
        Virtual = $false; IPv4 = "192.0.2.$Number"; Candidate = $true; ExcludedReason = $null
    }
}
function New-Snapshot {
    param([string]$At)
    $vpn = New-Nic 9 'Tailscale'
    $vpn.Virtual = $true; $vpn.Candidate = $false; $vpn.MacAddress = ''; $vpn.ExcludedReason = '仮想アダプター'
    [PSCustomObject]@{
        GeneratedAt = $At; ComputerName = 'TEST-PC'; IncludeWifi = $false; SampleIntervalSec = 0
        Summary = [PSCustomObject]@{ TotalAdapters = 3; CandidateCount = 2 }; Adapters = @((New-Nic 1), (New-Nic 2), $vpn)
    }
}
# 一覧の件数を、編集後のアダプターに合わせる。
function Update-Summary {
    param($Snapshot)
    $Snapshot.Summary.TotalAdapters = $Snapshot.Adapters.Count
    $Snapshot.Summary.CandidateCount = @($Snapshot.Adapters | Where-Object { $_.Candidate }).Count
}
function New-Measurement {
    param([int]$NicCount = 2, [int]$PerNic = 4, [int]$Seconds = 60)
    $mb = 4000
    $ids = @(1..$NicCount)
    $bits = [double]$NicCount * $PerNic * $mb * 1MB * 8 / $Seconds
    $row = [PSCustomObject]@{
        Timestamp = '2027-01-02T10:03:01'; Mode = 'MultiConn'; Direction = 'Upload'; Run = 1; ServerIp = '192.0.2.100'; ServerPort = 5301; DurationSec = $Seconds
        TotalGbps = [math]::Round($bits / 1e9, 3); TotalBitsPerSecond = $bits; AppMB = $NicCount * $PerNic * $mb
        PerNic = @($ids | ForEach-Object {
                [PSCustomObject]@{
                    Nic = "イーサネット $_"; ifIndex = 10 + $_; IPv4 = "192.0.2.$_"; Connections = $PerNic; AppMB = $PerNic * $mb; CounterSentMB = $PerNic * $mb * 1.05
                    SentRatio = 1.05; CounterSource = 'NetAdapterStatistics'; SendCheck = 'PASS'; SendCheckReason = ''; Ok = $true
                }
            })
        AllNicsCarried = $true; Verified = $true
        Connections = @(foreach ($n in $ids) { for ($i = 0; $i -lt $PerNic; $i++) { [PSCustomObject]@{ BindIp = "192.0.2.$n"; IfIndex = 10 + $n; BytesWritten = [long]$mb * 1MB; Gbps = 0.559; Seconds = $Seconds + 0.01; Error = $null } } })
        ExpectedConnections = $NicCount * $PerNic; ConnectionErrors = 0; AllConnectionsCarried = $true
    }
    [PSCustomObject]@{
        GeneratedAt = '2027-01-02T10:03:02'
        Parameters = [PSCustomObject]@{ Mode = 'MultiConn'; ServerIp = '192.0.2.100'; ServerPort = 5301; DurationSec = $Seconds; Runs = 1; ConnectionsPerNic = $PerNic; MinSentRatio = 0.9 }
        Candidates = @($ids | ForEach-Object { [PSCustomObject]@{ Name = "イーサネット $_"; ifIndex = 10 + $_; IPv4 = "192.0.2.$_" } })
        Results = @($row)
    }
}
# 接続とカウンタの編集後に、計測本体と同じ方法で集計値を作り直す。
function Update-Totals {
    param($Measurement)
    $row = $Measurement.Results[0]
    $good = @($row.Connections | Where-Object { $null -eq $_.Error })
    foreach ($n in $row.PerNic) {
        $mine = @($good | Where-Object { $_.IfIndex -eq $n.ifIndex })
        $n.Connections = $mine.Count
        $n.AppMB = [long]($mine | Measure-Object -Property BytesWritten -Sum).Sum / 1MB
        if ($null -ne $n.CounterSentMB) {
            $n.SentRatio = if ($n.AppMB -gt 0) { [math]::Round($n.CounterSentMB / $n.AppMB, 3) } else { 0 }
            $n.SendCheck = if ($n.AppMB -gt 0 -and $n.SentRatio -ge 0.9) { 'PASS' } else { 'FAIL' }
        }
        else { $n.SentRatio = $null; $n.SendCheck = 'NOT_OBSERVABLE' }
        $n.Ok = $n.SendCheck -eq 'PASS'
    }
    $bytes = [long]($good | Measure-Object -Property BytesWritten -Sum).Sum
    $row.AppMB = $bytes / 1MB
    $row.TotalBitsPerSecond = [double]$bytes * 8 / $row.DurationSec
    $row.TotalGbps = [math]::Round($row.TotalBitsPerSecond / 1e9, 3)
    $row.ConnectionErrors = $row.Connections.Count - $good.Count
    $row.AllConnectionsCarried = $row.ConnectionErrors -eq 0 -and @($good | Where-Object { $_.BytesWritten -eq 0 }).Count -eq 0
    $row.AllNicsCarried = @($row.PerNic | Where-Object { $_.AppMB -le 0 }).Count -eq 0
    $row.Verified = $row.AllNicsCarried -and @($row.PerNic | Where-Object { -not $_.Ok }).Count -eq 0
}

# $b / $a は復帰前後の一覧、$m は計測、$row はその 1 件目、$o は引数。Edit で変える。
function Invoke-Case {
    param([scriptblock]$Edit = {}, [scriptblock]$EditText = { param($Side, $Text) $Text }, $Measurement = (New-Measurement), [string]$Stamp = '20270102_100200')
    $b = New-Snapshot '2027-01-02T09:50:00'
    $a = New-Snapshot '2027-01-02T10:01:00'
    $m = $Measurement
    $row = $m.Results[0]
    $o = @{ ResumedAt = '2027-01-02T10:00:00'; SleepStartedAt = '2027-01-02T09:55:00' }
    . $Edit
    $measurementPath = Join-Path $tempDir "velocix-verify_$Stamp$runId"
    $paths = [ordered]@{ Before = $beforePath; After = $afterPath; Measurement = $measurementPath }
    $data = @{ Before = $b; After = $a; Measurement = $m }
    foreach ($side in $paths.Keys) { [System.IO.File]::WriteAllText($paths[$side], (& $EditText $side ($data[$side] | ConvertTo-Json -Depth 8)), $utf8) }
    if (Test-Path -LiteralPath $evidencePath) { Remove-Item -LiteralPath $evidencePath }
    $r = & $target -BeforePath $beforePath -AfterPath $afterPath -MeasurementPath $measurementPath -OutputPath $evidencePath @o
    $r | Add-Member -NotePropertyMembers @{ ExitCode = $LASTEXITCODE; Saved = $null }
    if (Test-Path -LiteralPath $evidencePath) { $r.Saved = [System.IO.File]::ReadAllText($evidencePath, $utf8) | ConvertFrom-Json }
    Remove-Item -LiteralPath $measurementPath
    return $r
}
function Get-ReasonText { param($Result) return (@($Result.Reasons | ForEach-Object { "$($_.Code):$($_.Side)" }) -join ' ') }
function Assert-Created {
    param([string]$Name, [string]$Verdict, $Result)
    Assert-Equal "CREATED $Verdict $(@{ PASS = 0; FAIL = 3; PARTIAL = 4 }[$Verdict]) NOT_EVALUATED " "$($Result.Status) $($Result.EvidenceVerdict) $($Result.ExitCode) $($Result.AcceptanceVerdict) $(Get-ReasonText $Result)" "$Name → 証跡を作成"
    Assert-Equal $Verdict (Get-T7EvidenceOutcome -Evidence $Result.Saved).Verdict "$Name → 保存した証跡の判定"
}
function Assert-Insufficient {
    param([string]$Name, [string]$Reasons, $Result)
    Assert-Equal "INSUFFICIENT  2 $Reasons" "$($Result.Status) $($Result.EvidenceVerdict) $($Result.ExitCode) $(Get-ReasonText $Result)" "$Name → 証跡不足"
    Assert-Equal 'True True' "$($null -eq $Result.Saved) $($null -eq $Result.OutputPath)" "$Name → 証跡を書き出さない"
}

try {
    # --- 正常系 ---
    $r = Invoke-Case { $o.Notes = '手動でスリープ' }
    Assert-Created '正常系' 'PASS' $r
    $s = $r.Saved
    Assert-Equal 'SchemaVersion,Executed,ResumedAt,SleepStartedAt,Redetect,Resend,Notes' (@($s.PSObject.Properties | ForEach-Object { $_.Name }) -join ',') '正常系: 既存形式の項目だけ'
    Assert-Equal '1 True True True' "$($s.SchemaVersion) $($s.Executed) $($s.Redetect.Ok) $($s.Resend.Ok)" '正常系: 真偽値'
    Assert-Equal '2027-01-02T10:00:00' ([datetime]$s.ResumedAt).ToString('s') '正常系: ResumedAt'
    Assert-Equal 'イーサネット 1,イーサネット 2|イーサネット 1,イーサネット 2|' "$($s.Redetect.NicsBefore -join ',')|$($s.Redetect.NicsAfter -join ',')|$($s.Redetect.Missing -join ',')" '正常系: NIC'
    Assert-Equal '192.0.2.100 MultiConn 8 60 33554432000 4.474 PASS' "$($s.Resend.ServerIp) $($s.Resend.Mode) $($s.Resend.Connections) $($s.Resend.DurationSec) $($s.Resend.BytesWritten) $($s.Resend.Gbps) $($s.Resend.SendCheck)" '正常系: Resend'
    Assert-Equal 'True True' "$($s.Notes.StartsWith("手動でスリープ`n")) $($s.Notes.Contains($r.Files[2].Sha256))" '正常系: Notes'
    $saved = $r | ConvertTo-Json -Depth 5 | ConvertFrom-Json
    Assert-Equal 'True True' "$($saved.Reasons -is [array]) $($saved.EvidenceFindings -is [array])" '空の一覧は配列'
    $r = Invoke-Case { $o.Remove('SleepStartedAt') }
    Assert-Created 'スリープ開始の省略' 'PASS' $r
    Assert-Equal $false ([bool]$r.Saved.PSObject.Properties['SleepStartedAt']) 'スリープ開始の省略: 項目を作らない'
    Assert-Created '順序の境界' 'PASS' (Invoke-Case { $b.GeneratedAt = $o.SleepStartedAt; $a.GeneratedAt = $o.ResumedAt; $row.Timestamp = '2027-01-02T10:01:00'; $m.GeneratedAt = $row.Timestamp } -Stamp '20270102_100000')
    Assert-Created 'BOM 付き' 'PASS' (Invoke-Case -EditText { param($Side, $Text) [string][char]0xFEFF + $Text })
    $r = Invoke-Case {
        $a.Adapters[0].Name = 'Ethernet 7'; $a.Adapters[0].IfIndex = 77; $a.Adapters[0].Description = 'Synthetic LAN 1 #2'; $a.Adapters[0].MacAddress = '02:00:00:00:00:01'
        $m.Candidates[0].Name = 'Ethernet 7'; $m.Candidates[0].ifIndex = 77; $row.PerNic[0].Nic = 'Ethernet 7'; $row.PerNic[0].ifIndex = 77
        foreach ($c in $row.Connections[0..3]) { $c.IfIndex = 77 }
    }
    Assert-Created '復帰後に名前と ifIndex が変化' 'PASS' $r
    Assert-Equal 'イーサネット 1,イーサネット 2' ($r.Saved.Redetect.NicsAfter -join ',') '名前の変化: 復帰前の名前で記録'
    Assert-Created '複数の IPv4' 'PASS' (Invoke-Case { $a.Adapters[0].IPv4 = '198.51.100.7, 192.0.2.1' })
    Assert-Created '仮想アダプターと同じ MAC' 'PASS' (Invoke-Case { foreach ($x in $b, $a) { $x.Adapters[2].MacAddress = $x.Adapters[0].MacAddress } })

    # --- NIC の欠落（確認できた失敗）---
    $r = Invoke-Case { $a.Adapters = @($a.Adapters[0], $a.Adapters[2]); Update-Summary $a } -Measurement (New-Measurement 1 8)
    Assert-Created 'NIC が一覧にない' 'FAIL' $r
    Assert-Equal 'False イーサネット 2 イーサネット 1 8' "$($r.Saved.Redetect.Ok) $($r.Saved.Redetect.Missing -join ',') $($r.Saved.Redetect.NicsAfter -join ',') $($r.Saved.Resend.Connections)" 'NIC が一覧にない: 記録'
    $r = Invoke-Case { $a.Adapters[1].Status = 'Disconnected'; $a.Adapters[1].Candidate = $false; $a.Adapters[1].IPv4 = $null; Update-Summary $a } -Measurement (New-Measurement 1 4)
    Assert-Created 'NIC がリンクダウン' 'FAIL' $r
    $r = Invoke-Case { $a.Adapters = @($a.Adapters[0], $a.Adapters[2]); Update-Summary $a }
    Assert-Insufficient '欠落した NIC が計測にある' 'TargetMismatch:' $r
    Assert-Equal 'Present Missing' (@($r.Nics | ForEach-Object { $_.State }) -join ' ') '証跡不足でも確認できた欠落を表示'

    # --- 同じ NIC か決められない、対象の矛盾 ---
    Assert-Insufficient 'MAC の変化' 'NicIdentityUnclear:' (Invoke-Case { $a.Adapters[1].MacAddress = '02-00-00-00-00-77' })
    Assert-Insufficient '復帰前の MAC がない' 'NicIdentityUnclear:' (Invoke-Case { $b.Adapters[1].MacAddress = '' })
    Assert-Insufficient '復帰前の MAC が 0' 'NicIdentityUnclear:' (Invoke-Case { foreach ($x in $b, $a) { $x.Adapters[1].MacAddress = '00-00-00-00-00-00' } })
    Assert-Insufficient '復帰前の MAC の重複' 'NicIdentityUnclear: NicIdentityUnclear:' (Invoke-Case { $b.Adapters[1].MacAddress = $b.Adapters[0].MacAddress })
    Assert-Insufficient '復帰後の MAC の重複' 'NicIdentityUnclear: NicIdentityUnclear:' (Invoke-Case { $a.Adapters[1].MacAddress = $a.Adapters[0].MacAddress })
    Assert-Insufficient '復帰後に IPv4 がない' 'NicUnusable:After' (Invoke-Case { $a.Adapters[1].IPv4 = $null; $a.Adapters[1].Candidate = $false; Update-Summary $a })
    Assert-Insufficient '対象の一部だけ計測' 'TargetMismatch:' (Invoke-Case -Measurement (New-Measurement 1 8))
    Assert-Insufficient '対象外の NIC も計測' 'TargetMismatch:' (Invoke-Case -Measurement (New-Measurement 3 4))
    Assert-Insufficient '計測の NIC 名が違う' 'TargetMismatch:' (Invoke-Case { $m.Candidates[0].Name = 'x'; $row.PerNic[0].Nic = 'x' })
    Assert-Insufficient '計測の IPv4 が違う' 'TargetMismatch:' (Invoke-Case { $m.Candidates[0].IPv4 = '192.0.2.50'; $row.PerNic[0].IPv4 = '192.0.2.50'; foreach ($c in $row.Connections[0..3]) { $c.BindIp = '192.0.2.50' } })
    Assert-Insufficient '候補がない' 'NoTarget:Before' (Invoke-Case { foreach ($n in $b.Adapters) { $n.Candidate = $false }; Update-Summary $b })
    Assert-Insufficient '別の PC' 'CaptureMismatch:' (Invoke-Case { $a.ComputerName = 'OTHER' })
    Assert-Insufficient '採取条件の違い' 'CaptureMismatch:' (Invoke-Case { $a.IncludeWifi = $true })

    # --- 時刻 ---
    Assert-Insufficient '復帰前の計測' 'TimeOrderInvalid:Measurement' (Invoke-Case -Stamp '20270102_095959')
    Assert-Insufficient '一覧も計測も復帰前' 'TimeOrderInvalid:After TimeOrderInvalid:Measurement' (Invoke-Case { $a.GeneratedAt = '2027-01-02T09:58:00' } -Stamp '20270102_095900')
    Assert-Insufficient '一覧より前の計測' 'TimeOrderInvalid:Measurement' (Invoke-Case -Stamp '20270102_100059')
    Assert-Insufficient '復帰前に採取した「復帰後」の一覧' 'TimeOrderInvalid:After' (Invoke-Case { $a.GeneratedAt = '2027-01-02T09:59:59' })
    Assert-Insufficient '復帰後に採取した「復帰前」の一覧' 'TimeOrderInvalid:Before' (Invoke-Case { $b.GeneratedAt = '2027-01-02T10:00:00'; $o.Remove('SleepStartedAt') })
    Assert-Insufficient 'スリープ開始後の「復帰前」の一覧' 'TimeOrderInvalid:Before' (Invoke-Case { $b.GeneratedAt = '2027-01-02T09:55:01' })
    Assert-Insufficient '前後の取り違え' 'TimeOrderInvalid:Before TimeOrderInvalid:After' (Invoke-Case { $b.GeneratedAt, $a.GeneratedAt = $a.GeneratedAt, $b.GeneratedAt })
    Assert-Insufficient 'スリープ開始と復帰の逆転' 'TimeOrderInvalid:' (Invoke-Case { $o.SleepStartedAt = '2027-01-02T10:00:00' })
    Assert-Insufficient '計測時間より短い開始から終了' 'FieldInvalid:Measurement' (Invoke-Case { $row.Timestamp = '2027-01-02T10:02:58' })
    Assert-Insufficient '保存より後の終了' 'FieldInvalid:Measurement' (Invoke-Case { $m.GeneratedAt = '2027-01-02T10:03:00' })
    Assert-Insufficient '間隔を空けた採取' 'FieldInvalid:After' (Invoke-Case { $a.SampleIntervalSec = 600 })
    foreach ($value in '2027-01-02T10:01:00Z', '2027-01-02T10:01:00+09:00', '2027-01-02 10:01:00', '2027-02-30T10:01:00', '') {
        Assert-Insufficient "一覧の時刻 '$value'" 'FieldInvalid:After' (Invoke-Case { $a.GeneratedAt = $value })
    }

    # 全接続が 0 秒で失敗した計測でも、終了が開始より前なら証跡にしない
    $failAtOnce = { foreach ($c in $row.Connections) { $c.Error = 'refused'; $c.Seconds = 0; $c.BytesWritten = 0 }; Update-Totals $m }
    Assert-Insufficient '開始の 1 秒前の終了' 'FieldInvalid:Measurement' (Invoke-Case { . $failAtOnce; $row.Timestamp = '2027-01-02T10:01:59' })
    Assert-Created '開始と同じ秒の終了' 'FAIL' (Invoke-Case { . $failAtOnce; $row.Timestamp = '2027-01-02T10:02:00' })

    # --- すべての記録で一致していても、不正な IPv4 や重複した NIC は証跡にしない ---
    # 1 本目の NIC の IPv4 を、前後の一覧と計測のすべてで置き換える。
    $setAddress = {
        param($Value)
        $b.Adapters[0].IPv4 = $Value; $a.Adapters[0].IPv4 = $Value; $m.Candidates[0].IPv4 = $Value; $row.PerNic[0].IPv4 = $Value
        foreach ($c in $row.Connections[0..3]) { $c.BindIp = $Value }
    }
    $allInvalid = 'FieldInvalid:Before FieldInvalid:After FieldInvalid:Measurement'
    foreach ($value in 'invalid', '192.0.2', '192.0.2.256', '192.0.2.01', '1', '192.0.2.1/24', ' 192.0.2.1', "192.0.2.1`n", 'fd00::1', '0.0.0.0', '127.0.0.1', '169.254.1.1', '224.0.0.1', '255.255.255.255', '192.0.2.2') {
        Assert-Insufficient "すべての記録で IPv4 が '$value'" $allInvalid (Invoke-Case { . $setAddress $value })
    }
    Assert-Created 'すべての記録で別の正しい IPv4' 'PASS' (Invoke-Case { . $setAddress '10.0.0.255' })
    foreach ($value in '192.0.2.1, invalid', '192.0.2.1,192.0.2.7', '192.0.2.1, ', '192.0.2.1, 192.0.2.2') {
        Assert-Insufficient "復帰後の IPv4 の一覧が '$value'" 'FieldInvalid:After' (Invoke-Case { $a.Adapters[0].IPv4 = $value })
    }
    Assert-Insufficient '計測だけ IPv4 が不正' 'FieldInvalid:Measurement' (Invoke-Case { $m.Candidates[0].IPv4 = 'invalid'; $row.PerNic[0].IPv4 = 'invalid'; foreach ($c in $row.Connections[0..3]) { $c.BindIp = 'invalid' } })
    Assert-Insufficient '候補ではない NIC の IPv4 が不正' 'FieldInvalid:After' (Invoke-Case { $a.Adapters[2].IPv4 = 'invalid' })
    Assert-Insufficient '復帰前の NIC 名の重複' 'FieldInvalid:Before' (Invoke-Case { $b.Adapters[1].Name = $b.Adapters[0].Name })
    Assert-Insufficient '復帰後の NIC 名の重複' 'FieldInvalid:After' (Invoke-Case { $a.Adapters[1].Name = $a.Adapters[0].Name })
    Assert-Insufficient '候補ではない NIC と同じ名前' 'FieldInvalid:Before' (Invoke-Case { $b.Adapters[2].Name = $b.Adapters[0].Name })
    Assert-Insufficient '大文字と小文字だけが違う NIC 名' 'FieldInvalid:Before' (Invoke-Case { $b.Adapters[0].Name = 'LAN'; $b.Adapters[1].Name = 'lan' })
    Assert-Insufficient '計測の NIC 名の重複' 'FieldInvalid:Measurement' (Invoke-Case { $m.Candidates[1].Name = $m.Candidates[0].Name; $row.PerNic[1].Nic = $m.Candidates[0].Name })

    # --- 送出判定、8 接続・60 秒 ---
    $r = Invoke-Case { $row.PerNic[0].CounterSentMB = 100; Update-Totals $m }
    Assert-Created '送出 FAIL' 'FAIL' $r
    Assert-Equal 'FAIL True True' "$($r.Saved.Resend.SendCheck) $($r.Saved.Resend.Ok) $($r.Saved.Redetect.Ok)" '送出 FAIL: 接続と再検出は成功のまま'
    $r = Invoke-Case { $row.PerNic[1].CounterSentMB = $null; Update-Totals $m }
    Assert-Created '送出 NOT_OBSERVABLE' 'PARTIAL' $r
    Assert-Equal 'NOT_OBSERVABLE' $r.Saved.Resend.SendCheck '送出 NOT_OBSERVABLE: 記録'
    $r = Invoke-Case { $row.PerNic[0].CounterSentMB = 100; $row.PerNic[1].CounterSentMB = $null; Update-Totals $m }
    Assert-Created '送出 FAIL と NOT_OBSERVABLE' 'FAIL' $r
    Assert-Created '閾値ちょうど' 'PASS' (Invoke-Case { $row.PerNic[0].CounterSentMB = 14400; Update-Totals $m })
    $r = Invoke-Case -Measurement (New-Measurement 2 3)
    Assert-Created '6 接続' 'PARTIAL' $r
    Assert-Equal 6 $r.Saved.Resend.Connections '6 接続: 記録'
    $r = Invoke-Case -Measurement (New-Measurement 2 4 30)
    Assert-Created '30 秒' 'PARTIAL' $r
    Assert-Equal 30 $r.Saved.Resend.DurationSec '30 秒: 記録'
    Assert-Created '59 秒' 'PARTIAL' (Invoke-Case -Measurement (New-Measurement 2 4 59))
    Assert-Created '対象が 1 本' 'PARTIAL' (Invoke-Case { foreach ($x in $b, $a) { $x.Adapters = @(, $x.Adapters[0]); Update-Summary $x } } -Measurement (New-Measurement 1 8))

    # --- 接続の失敗（確認できた失敗）---
    $r = Invoke-Case { $row.Connections[0].Error = 'reset'; $row.Connections[0].Seconds = 3.5; Update-Totals $m }
    Assert-Created '1 接続の失敗' 'FAIL' $r
    Assert-Equal 'False 8 29360128000' "$($r.Saved.Resend.Ok) $($r.Saved.Resend.Connections) $($r.Saved.Resend.BytesWritten)" '1 接続の失敗: 失敗した接続の転送量は数えない'
    Assert-Created '転送量 0 の接続' 'FAIL' (Invoke-Case { $row.Connections[0].BytesWritten = 0; Update-Totals $m })
    foreach ($counter in 0, $null) {
        $r = Invoke-Case { foreach ($c in $row.Connections) { $c.Error = 'timeout'; $c.Seconds = 10.0; $c.BytesWritten = 0 }; foreach ($n in $row.PerNic) { $n.CounterSentMB = $counter }; Update-Totals $m }
        Assert-Created "全接続の失敗（カウンタ '$counter'）" 'FAIL' $r
        Assert-Equal 'False 0' "$($r.Saved.Resend.Ok) $($r.Saved.Resend.BytesWritten)" "全接続の失敗（カウンタ '$counter'）: 記録"
    }

    # --- 計測の選び方 ---
    Assert-Insufficient '別のモード' 'MeasurementUnsuited:Measurement' (Invoke-Case { $m.Parameters.Mode = 'Both' })
    Assert-Insufficient '複数回の計測' 'MeasurementUnsuited:Measurement' (Invoke-Case { $m.Parameters.Runs = 3; $m.Results = @($row, $row, $row) })
    Assert-Insufficient '緩めた閾値' 'MeasurementUnsuited:Measurement' (Invoke-Case { $m.Parameters.MinSentRatio = 0.5 })
    Assert-Insufficient '結果の重複' 'FieldInvalid:Measurement' (Invoke-Case { $m.Results = @($row, $row) })
    Assert-Insufficient '結果がない' 'FieldInvalid:Measurement' (Invoke-Case { $m.Results = @() })
    Assert-Insufficient 'ファイル名の変更' 'FieldInvalid:Measurement' (Invoke-Case -Stamp '20270102-100200')
    Assert-Insufficient 'ファイル名の時刻が不正' 'FieldInvalid:Measurement' (Invoke-Case -Stamp '20270102_106200')

    # --- 欠損、重複、矛盾、型の違い。集計値が正しくても証跡にしない ---
    foreach ($case in @(
            @('接続の欠落', { $row.Connections = @($row.Connections[0..6]) }), @('接続がない', { $row.Connections = @() }), @('接続が null', { $row.Connections = $null }),
            @('接続の欠落に集計も合わせた記録', { $row.Connections = @($row.Connections[0..6]); Update-Totals $m }),
            @('接続の偏りに集計も合わせた記録', { $row.Connections[4] = $row.Connections[0]; $row.PerNic[1].CounterSentMB = 20000; $row.PerNic[0].CounterSentMB = 30000; Update-Totals $m }),
            @('接続の余分', { $row.Connections += $row.Connections[0] }), @('接続が片方の NIC に偏る', { $row.Connections[4] = $row.Connections[0] }),
            @('知らない ifIndex', { $row.Connections[0].IfIndex = 99 }), @('接続の BindIp が違う', { $row.Connections[0].BindIp = '192.0.2.2' }),
            @('60 秒の設定で接続は 59 秒', { $row.Connections[0].Seconds = 59.0 }), @('転送量が集計と違う', { $row.Connections[0].BytesWritten = 1 }),
            @('転送量が文字列', { $row.Connections[0].BytesWritten = '4194304000' }), @('負の転送量', { $row.Connections[0].BytesWritten = -1 }),
            @('Error が空文字', { $row.Connections[0].Error = '' }), @('集計にないエラー', { $row.Connections[0].Error = 'x' }),
            @('NIC 別の欠落', { $row.PerNic = @(, $row.PerNic[0]) }), @('NIC 別の重複', { $row.PerNic = @($row.PerNic[0], $row.PerNic[0]) }),
            @('NIC 別の名前が違う', { $row.PerNic[0].Nic = 'x' }), @('NIC 別の接続数が違う', { $row.PerNic[0].Connections = 3 }), @('NIC 別の転送量が違う', { $row.PerNic[0].AppMB = 1 }),
            @('未知の SendCheck', { $row.PerNic[0].SendCheck = 'OK'; $row.PerNic[0].Ok = $false }), @('小文字の SendCheck', { $row.PerNic[0].SendCheck = 'pass' }),
            @('PASS なのに比が不足', { $row.PerNic[0].CounterSentMB = 8000; $row.PerNic[0].SentRatio = 0.5 }), @('比だけ書き換え', { $row.PerNic[0].CounterSentMB = 8000 }),
            @('PASS なのにカウンタがない', { $row.PerNic[0].CounterSentMB = $null; $row.PerNic[0].SentRatio = $null }),
            @('比は十分なのに FAIL', { $row.PerNic[0].SendCheck = 'FAIL'; $row.PerNic[0].Ok = $false; $row.Verified = $false }),
            @('カウンタがあるのに NOT_OBSERVABLE', { $row.PerNic[0].SendCheck = 'NOT_OBSERVABLE'; $row.PerNic[0].Ok = $false; $row.Verified = $false }),
            @('Ok の矛盾', { $row.PerNic[0].Ok = $false }), @('Verified の矛盾', { $row.Verified = $false }), @('Verified が文字列', { $row.Verified = 'True' }),
            @('AllConnectionsCarried の矛盾', { $row.AllConnectionsCarried = $false }), @('AllNicsCarried の矛盾', { $row.AllNicsCarried = $false }),
            @('ConnectionErrors の矛盾', { $row.ConnectionErrors = 1 }), @('ExpectedConnections の矛盾', { $row.ExpectedConnections = 4 }),
            @('合計の帯域が違う', { $row.TotalBitsPerSecond = 1 }), @('表示の帯域が違う', { $row.TotalGbps = 9.9 }), @('合計の転送量が違う', { $row.AppMB = 1 }),
            @('別のモードの行', { $row.Mode = 'Aggregate' }), @('Run が 2', { $row.Run = 2 }), @('宛先が違う', { $row.ServerIp = '192.0.2.101' }),
            @('時間が設定と違う', { $row.DurationSec = 90 }), @('設定の接続数が違う', { $m.Parameters.ConnectionsPerNic = 8 }), @('時間の設定が 0', { $m.Parameters.DurationSec = 0 }),
            @('候補の重複', { $m.Candidates = @($m.Candidates[0], $m.Candidates[0]) }), @('候補がない', { $m.Candidates = @() }),
            @('終了時刻がない', { $row.Timestamp = $null }))) {
        Assert-Insufficient $case[0] 'FieldInvalid:Measurement' (Invoke-Case $case[1])
    }
    foreach ($name in 'GeneratedAt', 'Parameters', 'Candidates', 'Results') { Assert-Insufficient "計測の $name の欠損" 'FieldInvalid:Measurement' (Invoke-Case { $m.PSObject.Properties.Remove($name) }) }
    foreach ($name in 'Mode', 'ServerIp', 'ServerPort', 'DurationSec', 'Runs', 'ConnectionsPerNic', 'MinSentRatio') { Assert-Insufficient "Parameters.$name の欠損" 'FieldInvalid:Measurement' (Invoke-Case { $m.Parameters.PSObject.Properties.Remove($name) }) }
    foreach ($name in 'Timestamp', 'Mode', 'Direction', 'Run', 'ServerIp', 'ServerPort', 'DurationSec', 'TotalBitsPerSecond', 'TotalGbps', 'AppMB', 'PerNic', 'AllNicsCarried', 'Verified',
        'Connections', 'ExpectedConnections', 'ConnectionErrors', 'AllConnectionsCarried') {
        Assert-Insufficient "結果の $name の欠損" 'FieldInvalid:Measurement' (Invoke-Case { $row.PSObject.Properties.Remove($name) })
    }
    foreach ($name in 'BindIp', 'IfIndex', 'BytesWritten', 'Seconds', 'Error') { Assert-Insufficient "接続の $name の欠損" 'FieldInvalid:Measurement' (Invoke-Case { $row.Connections[7].PSObject.Properties.Remove($name) }) }
    foreach ($name in 'Nic', 'ifIndex', 'IPv4', 'Connections', 'AppMB', 'CounterSentMB', 'SentRatio', 'SendCheck', 'Ok') { Assert-Insufficient "NIC 別の $name の欠損" 'FieldInvalid:Measurement' (Invoke-Case { $row.PerNic[1].PSObject.Properties.Remove($name) }) }

    foreach ($name in 'GeneratedAt', 'ComputerName', 'IncludeWifi', 'SampleIntervalSec', 'Summary', 'Adapters') {
        Assert-Insufficient "一覧の $name の欠損" 'FieldInvalid:Before FieldInvalid:After' (Invoke-Case { foreach ($x in $b, $a) { $x.PSObject.Properties.Remove($name) } })
    }
    foreach ($name in 'Name', 'IfIndex', 'Description', 'MacAddress', 'Status', 'Virtual', 'IPv4', 'Candidate') {
        Assert-Insufficient "アダプターの $name の欠損" 'FieldInvalid:After' (Invoke-Case { $a.Adapters[1].PSObject.Properties.Remove($name) })
    }
    foreach ($case in @(
            @('アダプターの行の欠落', { $a.Adapters = @($a.Adapters[0], $a.Adapters[2]) }), @('候補数の矛盾', { $a.Summary.CandidateCount = 1 }), @('アダプターがない', { $a.Adapters = @(); Update-Summary $a }),
            @('ifIndex の重複', { $a.Adapters[1].IfIndex = 11 }), @('Candidate が文字列', { $a.Adapters[1].Candidate = 'True' }), @('Down なのに候補', { $a.Adapters[1].Status = 'Disconnected' }),
            @('IPv4 がないのに候補', { $a.Adapters[1].IPv4 = $null }), @('仮想なのに候補', { $a.Adapters[1].Virtual = $true }), @('Status が空', { $a.Adapters[1].Status = '' }))) {
        Assert-Insufficient $case[0] 'FieldInvalid:After' (Invoke-Case $case[1])
    }

    # --- 壊れた JSON、取り違え ---
    foreach ($case in @(@('切断', { param($t) $t.Substring(0, $t.Length - 9) }), @('空', { param($t) '' }), @('配列', { param($t) "[$t]" }), @('キーの重複', { param($t) '{"GeneratedAt":null,' + $t.TrimStart().Substring(1) }))) {
        foreach ($broken in 'Before', 'After', 'Measurement') {
            Assert-Insufficient "$($case[0]) $broken" "FileUnreadable:$broken" (Invoke-Case -EditText { param($Side, $Text) if ($Side -eq $broken) { & $case[1] $Text } else { $Text } })
        }
    }
    Assert-Insufficient '一覧に計測の JSON' 'FieldInvalid:After' (Invoke-Case { $a = New-Measurement })

    # --- 実行できない指定。既存のファイルは変えない ---
    foreach ($value in '2027-01-02T10:00:00Z', '2027/01/02 10:00:00', '昨日') {
        foreach ($name in 'ResumedAt', 'SleepStartedAt') {
            $threw = $false
            try { [void](Invoke-Case { $o[$name] = $value }) } catch { $threw = $true }
            Assert-Equal $true $threw "$name '$value' → エラー"
        }
    }
    $measurementPath = Join-Path $tempDir "velocix-verify_20270102_100200$runId"
    [System.IO.File]::WriteAllText($measurementPath, (New-Measurement | ConvertTo-Json -Depth 8), $utf8)
    [System.IO.File]::WriteAllText($beforePath, (New-Snapshot '2027-01-02T09:50:00' | ConvertTo-Json -Depth 8), $utf8)
    [System.IO.File]::WriteAllText($afterPath, (New-Snapshot '2027-01-02T10:01:00' | ConvertTo-Json -Depth 8), $utf8)
    [System.IO.File]::WriteAllText($evidencePath, 'keep', $utf8)
    foreach ($path in $evidencePath, $tempDir, (Join-Path $tempDir 'none/t7.json')) {
        $threw = $false
        try { & $target -BeforePath $beforePath -AfterPath $afterPath -MeasurementPath $measurementPath -ResumedAt '2027-01-02T10:00:00' -OutputPath $path } catch { $threw = $true }
        Assert-Equal $true $threw "使えない出力先 → エラー: $(Split-Path -Leaf $path)"
    }
    Assert-Equal 'keep' ([System.IO.File]::ReadAllText($evidencePath)) '既存の証跡を上書きしない'
    $shell = (Get-Process -Id $PID).Path
    foreach ($case in @(@('2027-01-02T10:00:00', 0), @('2027-01-02T10:02:30', 2), @('x', 1))) {
        Remove-Item -LiteralPath $evidencePath -ErrorAction SilentlyContinue
        $ErrorActionPreference = 'Continue'   # 5.1 は子プロセスの標準エラーを例外にする
        & $shell -NoProfile -ExecutionPolicy Bypass -File $target -BeforePath $beforePath -AfterPath $afterPath -MeasurementPath $measurementPath -ResumedAt $case[0] -OutputPath $evidencePath *> $null
        $ErrorActionPreference = 'Stop'
        Assert-Equal $case[1] $LASTEXITCODE "別プロセスの終了コード $($case[1])"
    }

    # --- 採取スクリプトと計測スクリプトの本体との組み合わせ ---
    if (-not ('Velocix.Verify.MultiConn' -as [type])) {
        # 本体は同名の型があれば再定義しない（Test-VerifyBandwidthPorts.ps1 と同じ定義）。送信はしない。
        Add-Type -TypeDefinition @'
using System.Collections.Generic;
namespace Velocix.Verify
{
    public class MultiConnResult
    {
        public string BindIp; public int IfIndex; public long BytesWritten; public double Seconds; public string Error;
    }
    public static class MultiConn
    {
        public static List<int> Ports = new List<int>();
        public static List<MultiConnResult> Run(string serverIp, int port, string[] bindIps, int[] bindIfIndexes,
                                                int connectionsPerBind, int durationSec, int connectTimeoutMs)
        {
            Ports.Add(port);
            var results = new List<MultiConnResult>();
            for (int i = 0; i < bindIps.Length; i++)
                for (int c = 0; c < connectionsPerBind; c++)
                    results.Add(new MultiConnResult { BindIp = bindIps[i], IfIndex = bindIfIndexes[i], BytesWritten = 1048576, Seconds = durationSec });
            return results;
        }
    }
}
'@
    }
    $real = & {
        $clock = @{ Now = [datetime]'2027-01-02T09:50:00' }
        # 計測が終わると時計を 61 秒進める
        function Get-Date {
            param($Format)
            $when = $clock.Now.AddSeconds(61 * [Velocix.Verify.MultiConn]::Ports.Count)
            if ($Format) { return $when.ToString($Format) }
            return $when
        }
        function Get-NetAdapter {
            [CmdletBinding()] param()
            foreach ($i in 1, 2) {
                [PSCustomObject]@{
                    Name = "イーサネット $i"; InterfaceDescription = "Synthetic LAN $i"; ifIndex = 9000 + $i; Status = 'Up'; InterfaceGuid = "{00000000-0000-0000-0000-00000000000$i}"
                    Virtual = $false; PhysicalMediaType = '802.3'; LinkSpeed = '2.5 Gbps'; MacAddress = "02-00-00-00-00-0$i"
                }
            }
        }
        function Get-NetIPAddress {
            [CmdletBinding()] param($InterfaceIndex, $AddressFamily)
            foreach ($i in $(if ($InterfaceIndex) { $InterfaceIndex } else { 9001, 9002 })) { [PSCustomObject]@{ IPAddress = "192.0.2.$($i - 9000)"; PrefixLength = 24; InterfaceIndex = $i; AddressFamily = 'IPv4' } }
        }
        function Get-NetRoute { [CmdletBinding()] param($InterfaceIndex, $DestinationPrefix) }
        function Get-NetIPInterface { [CmdletBinding()] param($AddressFamily) }
        function Get-DnsClientServerAddress { [CmdletBinding()] param() }
        # セレクターのない定義なので、カウンタ採取は「利用不可」になる（実 NIC を読まない）
        function Get-NetAdapterStatistics { param() }
        function Get-CimInstance { [CmdletBinding()] param($ClassName) }
        function Save-Measurement {
            param([string]$Name, [hashtable]$Extra = @{})
            # 置き換えはこの関数の中だけで有効
            function New-Object {
                param([string]$TypeName)
                if ($TypeName -ne 'System.Net.Sockets.TcpClient') { throw "unexpected New-Object $TypeName" }
                $client = [PSCustomObject]@{ Connected = $true; Wait = ([PSCustomObject]@{} | Add-Member -PassThru ScriptMethod WaitOne { $true }) }
                $client | Add-Member ScriptMethod BeginConnect { [PSCustomObject]@{ AsyncWaitHandle = $this.Wait } }
                $client | Add-Member -PassThru ScriptMethod Close { }
            }
            [Velocix.Verify.MultiConn]::Ports.Clear()
            $dir = Join-Path $tempDir $Name
            & (Join-Path $scripts 'verify-bandwidth.ps1') -ServerIp 192.0.2.100 -ServerPort 5301 -Mode MultiConn -ConnectionsPerNic 4 -Runs 1 -DurationSec 60 -OutputDir $dir @Extra 6>$null 3>$null
            return @(Get-ChildItem -LiteralPath $dir -Filter 'velocix-verify_*.json')[0].FullName
        }

        [Velocix.Verify.MultiConn]::Ports.Clear()
        $out = @{}
        foreach ($step in @(@('Before', '2027-01-02T09:50:00'), @('After', '2027-01-02T10:01:00'))) {
            $clock.Now = [datetime]$step[1]
            $dir = Join-Path $tempDir "real-$($step[0])"
            & (Join-Path $scripts 'nic-inventory.ps1') -OutputDir $dir 6>$null 3>$null
            $out[$step[0]] = @(Get-ChildItem -LiteralPath $dir -Filter '*.json')[0].FullName
        }
        $clock.Now = [datetime]'2027-01-02T10:02:00'
        $out.Measurement = Save-Measurement 'real-measurement'
        # 証跡を作り、別の計測に添付する
        $out.Evidence = @{}
        foreach ($kind in 'PARTIAL', 'PASS') {
            $source = $out.Measurement
            if ($kind -eq 'PASS') {
                # 合成 NIC にはカウンタがないため、取得できた場合の値に置き換える
                $data = [System.IO.File]::ReadAllText($source) | ConvertFrom-Json
                foreach ($n in $data.Results[0].PerNic) { $n.CounterSentMB = 4.2; $n.SentRatio = 1.05; $n.SendCheck = 'PASS'; $n.Ok = $true }
                $data.Results[0].Verified = $true
                $data.GeneratedAt = '2027-01-02T10:03:01'; $data.Results[0].Timestamp = '2027-01-02T10:03:01'
                $dir = (New-Item -ItemType Directory -Path (Join-Path $tempDir 'real-pass')).FullName
                $source = Join-Path $dir (Split-Path -Leaf $source)
                [System.IO.File]::WriteAllText($source, ($data | ConvertTo-Json -Depth 10), $utf8)
            }
            $path = Join-Path $tempDir "t7-evidence-$kind.json"
            $made = & $target -BeforePath $out.Before -AfterPath $out.After -MeasurementPath $source -ResumedAt '2027-01-02T10:00:00' -OutputPath $path
            $report = Save-Measurement "attached-$kind" @{ T7EvidenceFile = $path }
            $out.Evidence[$kind] = @{ Made = $made; Report = $report }
        }
        $out
    }
    foreach ($kind in 'PARTIAL', 'PASS') {
        $made = $real.Evidence[$kind].Made
        Assert-Equal "CREATED $kind " "$($made.Status) $($made.EvidenceVerdict) $(Get-ReasonText $made)" "本体が保存した JSON（$kind）→ 証跡を作成"
        $text = [System.IO.File]::ReadAllText($real.Evidence[$kind].Report)
        $t7 = ($text | ConvertFrom-Json).Acceptance.T7
        Assert-Equal "True $kind 8" "$($t7.Executed) $($t7.Verdict) $($t7.Evidence.Resend.Connections)" "-T7EvidenceFile に添付（$kind）→ 同じ判定"
        $check = Test-VelocixVerifyArtifact -Text $text -FileName (Split-Path -Leaf $real.Evidence[$kind].Report)
        Assert-Equal 0 @($check.Findings | Where-Object { $_.Level -eq 'ERROR' }).Count "添付後の成果物検査（$kind）→ エラーなし"
    }

    foreach ($path in $target, $PSCommandPath) {
        Assert-Equal 'EF-BB-BF' ([BitConverter]::ToString([System.IO.File]::ReadAllBytes($path), 0, 3)) "$(Split-Path -Leaf $path) は UTF-8 BOM で始まる"
    }
}
finally { Remove-Item -LiteralPath $tempDir -Recurse -Force }

Write-Host ("結果: {0} 項目中 {1} 合格 / {2} 失敗" -f ($script:Pass + $script:Fail), $script:Pass, $script:Fail)
if ($script:Fail -gt 0) { exit 1 }
exit 0
