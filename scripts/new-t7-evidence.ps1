<#
.SYNOPSIS
    VELOCIX — 保存済みの NIC 一覧と帯域計測 JSON から、M1 T7（スリープ復帰後）の受入証跡を作る（VELO-333）

.DESCRIPTION
    復帰前後の nic-inventory.ps1 の JSON と、復帰後に実施した verify-bandwidth.ps1 -Mode MultiConn の JSON を照合し、
    verify-bandwidth.ps1 -T7EvidenceFile に渡す証跡（SchemaVersion 1）を書き出す。ファイルを読み書きするだけで、
    スリープ、計測、設定変更は行わない。証跡の判定は既存の Get-T7EvidenceOutcome をそのまま使う。

    Status:
      CREATED       証跡を書き出した。EvidenceVerdict は PASS / PARTIAL / FAIL
      INSUFFICIENT  入力の不足や矛盾（Reasons）のため、証跡を書き出していない。T7 の FAIL ではない

    時刻の前提（すべて同じ PC のローカル時刻、秒単位）:
      復帰前の一覧 <= スリープ開始（省略可） < 復帰 <= 復帰後の一覧 <= 計測の開始 <= 計測の終了
      計測の開始には、保存時のファイル名 velocix-verify_<yyyyMMdd_HHmmss>_<ID>.json の時刻を使う。ファイル名を変えないこと。
      一覧は -SampleIntervalSec なし（0）で採取する。間隔を空けた採取では、一覧の時刻が GeneratedAt より古くなるため。

    NIC の照合:
      対象は、復帰前の一覧で Candidate=true の全 NIC。復帰前後は MAC アドレスで対応付ける（仮想アダプターを除く）。
      復帰後の一覧にない、または Status が Up ではない NIC を Missing にする。名前や ifIndex の変化は欠落としない。
      証跡の NIC 名には復帰前の名前を使う。復帰後の一覧と計測は、名前、ifIndex、IPv4 で対応付ける。

    計測レコード:
      -Mode MultiConn -Runs 1 の結果だけを受け付ける（複数回の結果から都合のよい回を選ばない）。
      接続数、時間、転送量は接続ごとの記録から求め、NIC 別の値、合計、実行パラメーターと一致することを確かめる。
      失敗した接続や転送量 0 の接続があれば Resend.Ok=false。SendCheck は NIC 別の結果に FAIL があれば FAIL、
      なければ NOT_OBSERVABLE があれば NOT_OBSERVABLE、すべて PASS なら PASS。

    Reasons の Code（Side は Before / After / Measurement、複数の入力にまたがる理由では null）:
      FileUnreadable       UTF-8 の JSON オブジェクトとして読めない、またはキーが重複
      FieldInvalid         必要な項目がない、型や値が不正、または同じファイルの項目どうしが矛盾する
      CaptureMismatch      復帰前後で PC か採取条件が違う
      TimeOrderInvalid     時刻が上の順序になっていない（復帰前の計測を含む）
      NoTarget             復帰前の一覧に候補 NIC がない
      NicIdentityUnclear   同じ NIC かどうかを決められない（MAC アドレスの欠損や重複、名前や説明だけの一致）
      NicUnusable          復帰後に Up だが候補ではない（IPv4 アドレスがない、など）。欠落とも正常とも言えない
      MeasurementUnsuited  MultiConn の 1 回の結果ではない、または送出判定の閾値が受入基準の 0.9 ではない
      TargetMismatch       計測した NIC が、復帰後に確認できた対象 NIC と一致しない
      EvidenceInvalid      既存の判定関数が証跡を受け付けない

    限界:
      - 実際にスリープしたこと、ResumedAt の正しさは確認できない。Windows のイベントログなどと照合すること。
      - 帯域計測の JSON には PC 名がない。復帰後の一覧と同じ PC の計測かは、NIC の名前、ifIndex、IPv4 でしか確かめられない。
      - 時計の変更や夏時間の切り替えを挟んだ記録は正しく比べられない。入力ファイルの改変も検出できない。
      - 接続ごとの時間には、接続の確立にかかった時間が含まれる。

.PARAMETER BeforePath
    スリープ前に nic-inventory.ps1 -OutputDir で保存した JSON。

.PARAMETER AfterPath
    復帰後、計測の前に同じ方法で保存した JSON。

.PARAMETER MeasurementPath
    復帰後の計測の velocix-verify_<stamp>.json（保存時のファイル名のまま渡す）。

.PARAMETER ResumedAt
    復帰した時刻。この PC のローカル時刻で yyyy-MM-ddTHH:mm:ss。

.PARAMETER OutputPath
    書き出す証跡。既存のファイルは上書きしない。

.PARAMETER SleepStartedAt
    スリープを始めた時刻（省略可）。形式は ResumedAt と同じ。

.PARAMETER Notes
    証跡の Notes に残す実施環境や物理操作の記録（省略可）。入力ファイルの名前と SHA-256 は自動で付く。

.EXAMPLE
    .\scripts\new-t7-evidence.ps1 -BeforePath .\artifacts\t7\before\nic-inventory_<stamp>.json `
        -AfterPath .\artifacts\t7\after\nic-inventory_<stamp>.json `
        -MeasurementPath .\artifacts\t7\velocix-verify_<stamp>.json `
        -ResumedAt 2027-01-02T10:00:00 -OutputPath .\artifacts\t7-evidence.json

.NOTES
    終了コード: 0 = PASS の証跡を作成 / 1 = 実行できない / 2 = INSUFFICIENT / 3 = FAIL の証跡を作成 / 4 = PARTIAL の証跡を作成。
    PowerShell 5.1 以上。エンコーディング: UTF-8 (BOM 付き) / LF。
    テスト: scripts/tests/Test-NewT7Evidence.ps1（合成データのみ）。
#>

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$BeforePath,
    [Parameter(Mandatory = $true)][string]$AfterPath,
    [Parameter(Mandatory = $true)][string]$MeasurementPath,
    [Parameter(Mandatory = $true)][string]$ResumedAt,
    [Parameter(Mandatory = $true)][string]$OutputPath,
    [string]$SleepStartedAt,
    [string]$Notes
)

$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'lib/VelocixAcceptance.ps1')
. (Join-Path $PSScriptRoot 'lib/VelocixSampleReader.ps1')

$requiredMinSentRatio = 0.9   # 受入の固定基準（VALIDATION_PLAN §3.3 の条件 7）
$timeFormat = "yyyy-MM-dd'T'HH:mm:ss"
$reasons = New-Object System.Collections.ArrayList

function Add-Reason {
    param([string]$Code, $Side, [string]$Detail)
    [void]$reasons.Add([PSCustomObject][ordered]@{ Code = $Code; Side = $Side; Detail = $Detail })
}

# -eq は NUL などの不可視文字を無視するため、序数で比べる。
function Test-SameText { param($A, $B) return [string]::Equals([string]$A, [string]$B, [StringComparison]::Ordinal) }
function Test-Text { param($Value) return ($Value -is [string] -and $Value.Trim().Length -gt 0) }
function Test-Count { param($Value, [long]$Minimum = 0) return ((Test-JsonInteger $Value) -and $Value -ge $Minimum) }
function Test-Number {
    param($Value)
    return (((Test-JsonInteger $Value) -or $Value -is [double] -or $Value -is [decimal]) -and -not [double]::IsInfinity([double]$Value))
}
function Test-Near { param($A, $B, [double]$Tolerance) return ((Test-Number $A) -and [math]::Abs([double]$A - [double]$B) -le $Tolerance) }
function Assert-Field { param([bool]$Valid, [string]$Name) if (-not $Valid) { throw "$Name がない、不正、または他の記録と矛盾しています。" } }

# ドット区切りの IPv4 アドレスか。-Usable では、NIC の送信元にならない範囲（0/8、127/8、169.254/16、224 以上）も除く。
function Test-IPv4 {
    param($Value, [switch]$Usable)
    if ($Value -isnot [string] -or $Value -cnotmatch '^(?:(?:25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9]?[0-9])(?:\.(?!\z)|\z)){4}\z') { return $false }
    return (-not $Usable -or $Value -cnotmatch '^(?:0|127|169\.254|22[4-9]|2[3-5][0-9])\.')
}

function ConvertTo-LocalTime {
    param($Value, [string]$Name, [string]$Format = $timeFormat)
    $parsed = [DateTime]::MinValue
    if ($Value -isnot [string] -or -not [DateTime]::TryParseExact($Value, $Format, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::None, [ref]$parsed)) {
        throw "$Name は $($Format.Replace("'", '')) 形式の時刻ではありません。"
    }
    return $parsed
}

function Read-Report {
    param([string]$Path, [string]$Side)
    $item = Get-Item -LiteralPath $Path
    if ($item -isnot [System.IO.FileInfo]) { throw "ファイルではありません: $Path" }
    $bytes = [System.IO.File]::ReadAllBytes($item.FullName)
    $data = $null
    try {
        $text = (New-Object System.Text.UTF8Encoding($false, $true)).GetString($bytes).TrimStart([char]0xFEFF)
        Assert-StrictJsonObject $text
        $data = Remove-TextMark (Add-TextMark $text | ConvertFrom-Json)
    }
    catch { Add-Reason FileUnreadable $Side 'UTF-8 の JSON オブジェクトとして読めないか、キーが重複している' }
    return [PSCustomObject]@{
        Data = $data; Name = $item.Name; Path = $item.FullName
        Sha256 = (Get-FileHash -InputStream ([System.IO.MemoryStream]::new($bytes)) -Algorithm SHA256).Hash
    }
}

# nic-inventory.ps1 の JSON を確認し、照合に使う形で返す。
function Read-Snapshot {
    param($Data, [string]$Side)
    try {
        Assert-JsonObject $Data @('GeneratedAt', 'ComputerName', 'IncludeWifi', 'SampleIntervalSec', 'Summary', 'Adapters') 'NIC 一覧'
        $at = ConvertTo-LocalTime $Data.GeneratedAt 'GeneratedAt'
        Assert-Field (Test-Text $Data.ComputerName) 'ComputerName'
        Assert-Field ($Data.IncludeWifi -is [bool]) 'IncludeWifi'
        Assert-Field ((Test-Count $Data.SampleIntervalSec) -and $Data.SampleIntervalSec -eq 0) 'SampleIntervalSec（0 で採取する）'
        Assert-JsonObject $Data.Summary @('TotalAdapters', 'CandidateCount') 'Summary'
        Assert-Field ($Data.Adapters -is [array] -and $Data.Adapters.Count -gt 0) 'Adapters'
        $indexes = @{}
        $names = @()
        $addresses = @()   # 候補 NIC の IPv4
        for ($i = 0; $i -lt $Data.Adapters.Count; $i++) {
            $name = "Adapters[$i]"
            $a = $Data.Adapters[$i]
            Assert-JsonObject $a @('Name', 'IfIndex', 'Description', 'MacAddress', 'Status', 'Virtual', 'IPv4', 'Candidate') $name
            # 証跡は NIC を名前で記録する。判定関数と同じ比べ方（大文字と小文字を区別しない）で重複を調べる。
            Assert-Field ((Test-Text $a.Name) -and $names -notcontains $a.Name) "$name.Name（重複を含む）"
            $names += $a.Name
            Assert-Field ((Test-Count $a.IfIndex 1) -and -not $indexes.ContainsKey("$($a.IfIndex)")) "$name.IfIndex（重複を含む）"
            $indexes["$($a.IfIndex)"] = $true
            foreach ($field in 'Description', 'MacAddress') { Assert-Field ($a.$field -is [string]) "$name.$field" }
            Assert-Field (Test-Text $a.Status) "$name.Status"
            Assert-Field ($null -eq $a.Virtual -or $a.Virtual -is [bool]) "$name.Virtual"
            $own = @(if ($null -ne $a.IPv4) { "$($a.IPv4)" -split ', ' })
            Assert-Field (($null -eq $a.IPv4 -or $a.IPv4 -is [string]) -and @($own | Where-Object { -not (Test-IPv4 $_) }).Count -eq 0) "$name.IPv4"
            Assert-Field ($a.Candidate -is [bool]) "$name.Candidate"
            Assert-Field (-not $a.Candidate -or ((Test-SameText $a.Status 'Up') -and $own.Count -gt 0 -and $a.Virtual -ne $true)) "$name.Candidate"
            if ($a.Candidate) {
                Assert-Field (@($own | Where-Object { -not (Test-IPv4 $_ -Usable) -or $addresses -ccontains $_ }).Count -eq 0) "$name.IPv4（候補 NIC どうしの重複を含む）"
                $addresses += $own
            }
        }
        Assert-Field ((Test-JsonInteger $Data.Summary.TotalAdapters) -and $Data.Summary.TotalAdapters -eq $Data.Adapters.Count) 'Summary.TotalAdapters'
        Assert-Field ((Test-JsonInteger $Data.Summary.CandidateCount) -and $Data.Summary.CandidateCount -eq @($Data.Adapters | Where-Object { $_.Candidate }).Count) 'Summary.CandidateCount'
        return [PSCustomObject]@{ At = $at; ComputerName = $Data.ComputerName; IncludeWifi = $Data.IncludeWifi; Adapters = $Data.Adapters }
    }
    catch { Add-Reason FieldInvalid $Side $_.Exception.Message }
}

# 有効な MAC アドレスなら比較用の表記、違えば $null。
function Get-MacKey {
    param([string]$Value)
    $hex = ($Value -replace '[-:]', '').ToUpperInvariant()
    if ($hex -cmatch '^[0-9A-F]{12}\z' -and $hex -cne '000000000000') { return $hex }
    return $null
}

# 復帰前の候補 NIC を復帰後の一覧から探す。State は Present / Missing / Unclear / Unusable。
function Get-TargetNics {
    param($Before, $After)
    foreach ($old in @($Before.Adapters | Where-Object { $_.Candidate })) {
        $key = Get-MacKey $old.MacAddress
        $sameMac = { param($Side) @($Side.Adapters | Where-Object { $_.Virtual -ne $true -and $null -ne $key -and (Get-MacKey $_.MacAddress) -ceq $key }) }
        $found = @(& $sameMac $After)
        $new = $null
        $state = 'Present'
        if ($null -eq $key -or @(& $sameMac $Before).Count -ne 1 -or $found.Count -gt 1) {
            $state = 'Unclear'
            Add-Reason NicIdentityUnclear $null "'$($old.Name)' の MAC アドレスが無効か、同じ値の NIC が複数ある"
        }
        elseif ($found.Count -eq 0) {
            $state = 'Missing'
            # 説明と名前は Windows が重複しないように付ける。どちらかが残っていれば、NIC が消えたとは言い切れない。
            $similar = @($After.Adapters | Where-Object { (Test-SameText $_.Name $old.Name) -or ($old.Description -and (Test-SameText $_.Description $old.Description)) })
            if ($similar.Count) {
                $state = 'Unclear'
                Add-Reason NicIdentityUnclear $null "'$($old.Name)' と名前か説明が同じで、MAC アドレスが違う NIC が復帰後にある"
            }
        }
        else {
            $new = $found[0]
            if (-not (Test-SameText $new.Status 'Up')) { $state = 'Missing' }
            elseif (-not $new.Candidate) {
                $state = 'Unusable'
                Add-Reason NicUnusable After "'$($old.Name)' は Up だが候補ではない（$($new.ExcludedReason)）"
            }
        }
        [PSCustomObject]@{ Old = $old; New = $new; State = $state }
    }
}

# MultiConn 1 回の結果を、接続ごとの記録から求め直して確認する。
function Read-Measurement {
    param($Data, [string]$FileName)
    $side = 'Measurement'
    try {
        if ($FileName -cnotmatch '^velocix-verify_([0-9]{8}_[0-9]{6})_[0-9a-f]{32}\.json\z') { throw 'ファイル名が保存時の形式（velocix-verify_<時刻>_<ID>.json）ではありません。' }
        $startedAt = ConvertTo-LocalTime $Matches[1] 'ファイル名の時刻' 'yyyyMMdd_HHmmss'
        Assert-JsonObject $Data @('GeneratedAt', 'Parameters', 'Candidates', 'Results') '帯域計測'
        $p = $Data.Parameters
        Assert-JsonObject $p @('Mode', 'ServerIp', 'ServerPort', 'DurationSec', 'Runs', 'ConnectionsPerNic', 'MinSentRatio') 'Parameters'
        Assert-Field (Test-Text $p.Mode) 'Parameters.Mode'
        Assert-Field (Test-Count $p.Runs 1) 'Parameters.Runs'
        Assert-Field ($Data.Results -is [array]) 'Results'
        if ($p.Mode -cne 'MultiConn' -or $p.Runs -ne 1) {
            Add-Reason MeasurementUnsuited $side "Mode=$($p.Mode)、Runs=$($p.Runs)。-Mode MultiConn -Runs 1 の結果が必要"
            return
        }
        Assert-Field (Test-Number $p.MinSentRatio) 'Parameters.MinSentRatio'
        if ([double]$p.MinSentRatio -ne $requiredMinSentRatio) {
            Add-Reason MeasurementUnsuited $side "MinSentRatio=$($p.MinSentRatio)。受入の判定には $requiredMinSentRatio での計測が必要"
            return
        }
        Assert-Field (Test-Text $p.ServerIp) 'Parameters.ServerIp'
        foreach ($field in 'ServerPort', 'DurationSec', 'ConnectionsPerNic') { Assert-Field (Test-Count $p.$field 1) "Parameters.$field" }

        if ($Data.Results.Count -ne 1) { throw "Results が $($Data.Results.Count) 件です（1 回の計測なので 1 件のはず）。" }
        $row = $Data.Results[0]
        Assert-JsonObject $row @('Timestamp', 'Mode', 'Direction', 'Run', 'ServerIp', 'ServerPort', 'DurationSec', 'TotalBitsPerSecond', 'TotalGbps', 'AppMB', 'PerNic',
            'AllNicsCarried', 'Verified', 'Connections', 'ExpectedConnections', 'ConnectionErrors', 'AllConnectionsCarried') 'Results[0]'
        Assert-Field ((Test-SameText $row.Mode 'MultiConn') -and (Test-SameText $row.Direction 'Upload')) 'Results[0].Mode / Direction'
        Assert-Field ((Test-JsonInteger $row.Run) -and $row.Run -eq 1) 'Results[0].Run'
        Assert-Field (Test-SameText $row.ServerIp $p.ServerIp) 'Results[0].ServerIp'
        foreach ($field in 'ServerPort', 'DurationSec') { Assert-Field ((Test-JsonInteger $row.$field) -and $row.$field -eq $p.$field) "Results[0].$field" }

        # --- 計測した NIC ---
        Assert-Field ($Data.Candidates -is [array] -and $Data.Candidates.Count -gt 0) 'Candidates'
        $nics = @{}
        foreach ($c in $Data.Candidates) {
            Assert-JsonObject $c @('Name', 'ifIndex', 'IPv4') 'Candidates の要素'
            Assert-Field ((Test-Text $c.Name) -and (Test-Count $c.ifIndex 1) -and (Test-IPv4 $c.IPv4 -Usable) -and -not $nics.ContainsKey("$($c.ifIndex)") -and
                @($nics.Values | Where-Object { $_.Name -eq $c.Name -or $_.IPv4 -ceq $c.IPv4 }).Count -eq 0) 'Candidates の要素（重複を含む）'
            $nics["$($c.ifIndex)"] = [PSCustomObject]@{ Name = $c.Name; IfIndex = $c.ifIndex; IPv4 = $c.IPv4; Recorded = 0; Good = 0; Bytes = [long]0; Seen = $false }
        }

        # --- 接続ごとの記録 ---
        $expected = $nics.Count * $p.ConnectionsPerNic
        Assert-Field ($row.Connections -is [array]) 'Results[0].Connections'
        $failed = 0
        $idle = 0
        $maxSeconds = 0.0
        foreach ($c in $row.Connections) {
            Assert-JsonObject $c @('BindIp', 'IfIndex', 'BytesWritten', 'Seconds', 'Error') 'Connections の要素'
            $nic = if (Test-JsonInteger $c.IfIndex) { $nics["$($c.IfIndex)"] }
            Assert-Field ($null -ne $nic -and (Test-SameText $c.BindIp $nic.IPv4)) 'Connections の要素の IfIndex / BindIp'
            Assert-Field (Test-Count $c.BytesWritten) 'Connections の要素の BytesWritten'
            Assert-Field ((Test-Number $c.Seconds) -and $c.Seconds -ge 0) 'Connections の要素の Seconds'
            Assert-Field ($null -eq $c.Error -or (Test-Text $c.Error)) 'Connections の要素の Error'
            $nic.Recorded++
            $maxSeconds = [math]::Max($maxSeconds, [double]$c.Seconds)
            if ($null -ne $c.Error) { $failed++; continue }
            # エラーのない接続は、指定の時間が過ぎるまで終わらない。
            Assert-Field ($c.Seconds -ge $p.DurationSec) "Connections の要素の Seconds（エラーがないのに $($p.DurationSec) 秒未満）"
            $nic.Good++
            $nic.Bytes += $c.BytesWritten
            if ($c.BytesWritten -eq 0) { $idle++ }
        }
        foreach ($nic in $nics.Values) { Assert-Field ($nic.Recorded -eq $p.ConnectionsPerNic) "'$($nic.Name)' の接続の記録（$($p.ConnectionsPerNic) 件のはず）" }

        # --- NIC 別の結果 ---
        Assert-Field ($row.PerNic -is [array] -and $row.PerNic.Count -eq $nics.Count) 'Results[0].PerNic（件数を含む）'
        $checks = @()
        foreach ($n in $row.PerNic) {
            Assert-JsonObject $n @('Nic', 'ifIndex', 'IPv4', 'Connections', 'AppMB', 'CounterSentMB', 'SentRatio', 'SendCheck', 'Ok') 'PerNic の要素'
            $nic = if (Test-JsonInteger $n.ifIndex) { $nics["$($n.ifIndex)"] }
            Assert-Field ($null -ne $nic -and -not $nic.Seen -and (Test-SameText $n.Nic $nic.Name) -and (Test-SameText $n.IPv4 $nic.IPv4)) 'PerNic の要素の NIC（重複を含む）'
            $nic.Seen = $true
            $at = "'$($nic.Name)' の"
            $appMB = $nic.Bytes / 1MB
            Assert-Field ((Test-JsonInteger $n.Connections) -and $n.Connections -eq $nic.Good) "$at Connections"
            Assert-Field (Test-Near $n.AppMB $appMB 0.006) "$at AppMB"
            Assert-Field ($n.Ok -is [bool] -and $n.Ok -eq (Test-SameText $n.SendCheck 'PASS')) "$at Ok"
            if (Test-SameText $n.SendCheck 'NOT_OBSERVABLE') {
                Assert-Field ($null -eq $n.CounterSentMB -and $null -eq $n.SentRatio) "$at SendCheck（カウンタの値があるのに NOT_OBSERVABLE）"
            }
            else {
                # 記録は丸めてあるため、閾値ちょうどの付近では SendCheck の判定を優先する。
                Assert-Field ((Test-Number $n.CounterSentMB) -and (Test-Number $n.SentRatio)) "$at CounterSentMB / SentRatio"
                $ratio = if ($appMB -gt 0) { [double]$n.CounterSentMB / $appMB } else { 0 }
                Assert-Field (Test-Near $n.SentRatio $ratio 0.006) "$at SentRatio"
                Assert-Field (((Test-SameText $n.SendCheck 'PASS') -and $appMB -gt 0 -and $n.SentRatio -ge $requiredMinSentRatio) -or
                    ((Test-SameText $n.SendCheck 'FAIL') -and $n.SentRatio -le $requiredMinSentRatio)) "$at SendCheck"
            }
            $checks += $n.SendCheck
        }

        # --- 合計と時刻 ---
        $bytes = [long]0
        foreach ($nic in $nics.Values) { $bytes += $nic.Bytes }
        $bitsPerSecond = [double]$bytes * 8 / $p.DurationSec
        $carried = $failed -eq 0 -and $idle -eq 0
        $nicsCarried = @($nics.Values | Where-Object { $_.Bytes -eq 0 }).Count -eq 0
        Assert-Field ((Test-JsonInteger $row.ExpectedConnections) -and $row.ExpectedConnections -eq $expected) 'Results[0].ExpectedConnections'
        Assert-Field ((Test-JsonInteger $row.ConnectionErrors) -and $row.ConnectionErrors -eq $failed) 'Results[0].ConnectionErrors'
        Assert-Field ($row.AllConnectionsCarried -is [bool] -and $row.AllConnectionsCarried -eq $carried) 'Results[0].AllConnectionsCarried'
        Assert-Field ($row.AllNicsCarried -is [bool] -and $row.AllNicsCarried -eq $nicsCarried) 'Results[0].AllNicsCarried'
        Assert-Field ($row.Verified -is [bool] -and $row.Verified -eq ($nicsCarried -and @($checks | Where-Object { $_ -cne 'PASS' }).Count -eq 0)) 'Results[0].Verified'
        Assert-Field (Test-Near $row.AppMB ($bytes / 1MB) 0.006) 'Results[0].AppMB'
        Assert-Field (Test-Near $row.TotalBitsPerSecond $bitsPerSecond ($bitsPerSecond * 1e-9)) 'Results[0].TotalBitsPerSecond'
        Assert-Field (Test-Near $row.TotalGbps ($bitsPerSecond / 1e9) 0.0006) 'Results[0].TotalGbps'
        $endedAt = ConvertTo-LocalTime $row.Timestamp 'Results[0].Timestamp'
        $savedAt = ConvertTo-LocalTime $Data.GeneratedAt 'GeneratedAt'
        # どちらの時刻も秒未満を切り捨てているため、差は実際より最大 1 秒短い。
        Assert-Field ($endedAt -ge $startedAt -and ($endedAt - $startedAt).TotalSeconds + 1 -ge $maxSeconds -and $endedAt -le $savedAt) '計測の時刻（ファイル名、Timestamp、接続の Seconds、GeneratedAt）'

        return [PSCustomObject]@{
            StartedAt = $startedAt; EndedAt = $endedAt; Nics = @($nics.Values); Failed = $failed; Idle = $idle
            Resend = [PSCustomObject][ordered]@{
                Ok = $carried; ServerIp = $p.ServerIp; Mode = 'MultiConn'; Connections = $row.Connections.Count
                DurationSec = $p.DurationSec; BytesWritten = $bytes; Gbps = [math]::Round($bitsPerSecond / 1e9, 3)
                SendCheck = $(if ($checks -ccontains 'FAIL') { 'FAIL' } elseif ($checks -ccontains 'NOT_OBSERVABLE') { 'NOT_OBSERVABLE' } else { 'PASS' })
            }
        }
    }
    catch { Add-Reason FieldInvalid $side $_.Exception.Message }
}

# --- 実行できない指定は、入力を読む前に例外にする ---
$resumed = ConvertTo-LocalTime $ResumedAt '-ResumedAt'
$slept = if ($SleepStartedAt) { ConvertTo-LocalTime $SleepStartedAt '-SleepStartedAt' }
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
if (Test-Path -LiteralPath $output) { throw "出力先がすでにあります（上書きしません）: $output" }
if (-not (Test-Path -LiteralPath (Split-Path -Parent $output) -PathType Container)) { throw "出力先のディレクトリがありません: $output" }

# --- 読み取りと照合 ---
$files = [ordered]@{
    Before = Read-Report $BeforePath 'Before'; After = Read-Report $AfterPath 'After'; Measurement = Read-Report $MeasurementPath 'Measurement'
}
$before = if ($null -ne $files.Before.Data) { Read-Snapshot $files.Before.Data 'Before' }
$after = if ($null -ne $files.After.Data) { Read-Snapshot $files.After.Data 'After' }
$measurement = if ($null -ne $files.Measurement.Data) { Read-Measurement $files.Measurement.Data $files.Measurement.Name }

if ($slept -and $slept -ge $resumed) { Add-Reason TimeOrderInvalid $null 'スリープ開始が復帰より前ではない' }
if ($before -and ($before.At -ge $resumed -or ($slept -and $before.At -gt $slept))) { Add-Reason TimeOrderInvalid Before '復帰前の一覧が、スリープより前に採取されていない' }
if ($after -and $after.At -lt $resumed) { Add-Reason TimeOrderInvalid After '復帰後の一覧が、復帰より前に採取されている' }
if ($measurement) {
    if ($measurement.StartedAt -lt $resumed) { Add-Reason TimeOrderInvalid Measurement '計測が、復帰より前に始まっている' }
    elseif ($after -and $measurement.StartedAt -lt $after.At) { Add-Reason TimeOrderInvalid Measurement '計測が、復帰後の一覧の採取より前に始まっている' }
}

$targets = @()
if ($before -and $after) {
    if (-not [string]::Equals($before.ComputerName, $after.ComputerName, [StringComparison]::OrdinalIgnoreCase) -or $before.IncludeWifi -ne $after.IncludeWifi) {
        Add-Reason CaptureMismatch $null 'ComputerName か IncludeWifi が復帰前後で違う'
    }
    else {
        $targets = @(Get-TargetNics $before $after)
        if ($targets.Count -eq 0) { Add-Reason NoTarget Before '候補 NIC（Candidate=true）がない' }
    }
}
$present = @($targets | Where-Object { $_.State -eq 'Present' })
$missing = @($targets | Where-Object { $_.State -eq 'Missing' })
if ($measurement -and $targets.Count -gt 0 -and $present.Count + $missing.Count -eq $targets.Count) {
    $matched = @($measurement.Nics | Where-Object {
            $nic = $_
            @($present | Where-Object { $_.New.IfIndex -eq $nic.IfIndex -and (Test-SameText $_.New.Name $nic.Name) -and ($_.New.IPv4 -split ', ') -ccontains $nic.IPv4 }).Count -eq 1
        })
    if ($matched.Count -ne $measurement.Nics.Count -or $matched.Count -ne $present.Count) {
        Add-Reason TargetMismatch $null ("計測した NIC は {0}、復帰後に確認できた対象 NIC は {1}" -f `
            (@($measurement.Nics | ForEach-Object { "'$($_.Name)' (ifIndex $($_.IfIndex))" }) -join ', '),
            $(if ($present.Count) { @($present | ForEach-Object { "'$($_.New.Name)' (ifIndex $($_.New.IfIndex))" }) -join ', ' } else { 'なし' }))
    }
}

# --- 証跡の作成。書き出す JSON そのものを既存の関数で判定する ---
$outcome = $null
if ($reasons.Count -eq 0) {
    $noteLines = @(
        if ($Notes) { $Notes }
        "作成: new-t7-evidence.ps1。計測 $($measurement.StartedAt.ToString($timeFormat)) から $($measurement.EndedAt.ToString($timeFormat))、接続エラー $($measurement.Failed) 件、転送なし $($measurement.Idle) 件"
        foreach ($side in $files.Keys) { "${side}: $($files[$side].Name) SHA256=$($files[$side].Sha256)" }
    )
    $evidence = [ordered]@{ SchemaVersion = 1; Executed = $true; ResumedAt = $resumed.ToString($timeFormat) }
    if ($slept) { $evidence.SleepStartedAt = $slept.ToString($timeFormat) }
    $evidence.Redetect = [ordered]@{
        Ok = ($missing.Count -eq 0); NicsBefore = @($targets | ForEach-Object { $_.Old.Name })
        NicsAfter = @($present | ForEach-Object { $_.Old.Name }); Missing = @($missing | ForEach-Object { $_.Old.Name })
    }
    $evidence.Resend = $measurement.Resend
    $evidence.Notes = $noteLines -join "`n"
    $json = $evidence | ConvertTo-Json -Depth 5
    $outcome = Get-T7EvidenceOutcome -Evidence ($json | ConvertFrom-Json)
    if ($outcome.Verdict -eq 'INVALID') {
        Add-Reason EvidenceInvalid $null ($outcome.Errors -join ' / ')
        $outcome = $null
    }
    else {
        $bytes = (New-Object System.Text.UTF8Encoding($false)).GetBytes($json)
        $stream = [System.IO.File]::Open($output, [System.IO.FileMode]::CreateNew)   # 確認後に作られたファイルも上書きしない
        try { $stream.Write($bytes, 0, $bytes.Length) } finally { $stream.Dispose() }
    }
}

# --- 出力 ---
[PSCustomObject][ordered]@{
    Status            = $(if ($outcome) { 'CREATED' } else { 'INSUFFICIENT' })
    AcceptanceVerdict = 'NOT_EVALUATED'
    EvidenceVerdict   = $(if ($outcome) { $outcome.Verdict })
    EvidenceFindings  = $(if ($outcome) { , @($outcome.Errors) })
    Reasons           = @($reasons)
    Nics              = @($targets | ForEach-Object {
            [PSCustomObject][ordered]@{
                Name = $_.Old.Name; State = $_.State; IfIndex = $_.Old.IfIndex
                NameAfter = $(if ($_.New) { $_.New.Name }); IfIndexAfter = $(if ($_.New) { $_.New.IfIndex }); StatusAfter = $(if ($_.New) { $_.New.Status })
            }
        })
    OutputPath        = $(if ($outcome) { $output })
    Files             = @(foreach ($side in $files.Keys) { [PSCustomObject][ordered]@{ Side = $side; Path = $files[$side].Path; Sha256 = $files[$side].Sha256 } })
}

if (-not $outcome) { exit 2 }
exit @{ PASS = 0; FAIL = 3; PARTIAL = 4 }[$outcome.Verdict]
