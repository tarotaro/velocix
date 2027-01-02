<#
.SYNOPSIS
    VELOCIX — compare-tailscale-evidence.ps1 の合成回帰テスト（VELO-332）

.DESCRIPTION
    一時ディレクトリの合成データだけを使う（ネットワーク通信、Tailscale の操作、昇格なし）。
    H3 / T5 / B4 の実機検証ではない。verify-bandwidth.ps1 本体が保存した JSON との組み合わせは
    Test-TailscaleEvidence.ps1 で確認する。Test-VerifyBandwidthPorts.ps1 からも実行される。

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

$target = Join-Path (Split-Path -Parent $PSScriptRoot) 'compare-tailscale-evidence.ps1'
$utf8 = New-Object System.Text.UTF8Encoding($false)
$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ('velocix-tailscale-compare-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempDir | Out-Null
$jsonPath = Join-Path $tempDir 'velocix-verify_[test].json'   # 角括弧はワイルドカードとして扱わない
$tsGuid = '{37217669-42DA-4657-A55B-0D995D328250}'
$otherGuid = '{00000000-0000-0000-0000-000000000001}'

function New-Route {
    param([string]$Prefix, [string]$NextHop = '0.0.0.0', $Metric = 0)
    [PSCustomObject]@{ DestinationPrefix = $Prefix; NextHop = $NextHop; RouteMetric = $Metric }
}
function New-Adapter {
    param([string]$Guid = $tsGuid, [object[]]$Routes = @((New-Route '100.64.0.1/32' '0.0.0.0' 256), (New-Route '100.64.0.2/32'), (New-Route 'fd7a:115c:a1e0::/48' 'fd7a:115c:a1e0::53')))
    [PSCustomObject]@{
        Name = 'Tailscale'; InterfaceDescription = 'Tailscale Tunnel'; InterfaceGuid = $Guid; InterfaceIndex = 12; Status = 'Up'
        Identity = 'Tailscale'; IdentityBasis = @($(if ($Guid -eq $tsGuid) { 'InterfaceGuid' }); 'InterfaceDescription'; 'Name'); RouteStatus = 'Ok'; RouteDetail = ''; Routes = $Routes
    }
}
function New-Side {
    param([string]$At, [object[]]$Adapters)
    [PSCustomObject]@{ CapturedAt = $At; IsElevated = $false; Status = 'Ok'; Detail = ''; ScannedAdapterCount = 5; Adapters = $Adapters }
}
# 前後が同じ内容の結果 JSON を作り、Edit で変える。$b / $a は前後の証跡、$r は全体。
function New-Json {
    param([scriptblock]$Edit = {}, [switch]$Empty)
    $b = New-Side '2027-01-02T01:00:00.0000000Z' $(if ($Empty) { , @() } else { , @(New-Adapter) })
    $a = New-Side '2027-01-02T01:05:00.0000000Z' $(if ($Empty) { , @() } else { , @(New-Adapter) })
    $r = [PSCustomObject]@{
        TailscaleBefore = 'Tailscale: Up'; TailscaleAfter = 'Tailscale: Up'
        TailscaleEvidence = [PSCustomObject]@{ SchemaVersion = 1; Before = $b; After = $a }
    }
    . $Edit
    return ($r | ConvertTo-Json -Depth 10)
}
function Invoke-Saved {
    param([string]$Path)
    $result = & $target -Path $Path
    $result | Add-Member -NotePropertyName ExitCode -NotePropertyValue $LASTEXITCODE
    return $result
}
function Invoke-Target {
    param([string]$Json)
    [System.IO.File]::WriteAllText($jsonPath, $Json, $utf8)
    return (Invoke-Saved $jsonPath)
}
function Get-ReasonText { param($Result) return (@($Result.Reasons | ForEach-Object { "$($_.Code):$($_.Side)" }) -join ' ') }
function Get-DiffText { param($Result) return (@($Result.Differences | ForEach-Object { "$($_.Kind) $($_.Field)[$($_.Before)>$($_.After)]" } | Sort-Object) -join ' ') }
function Assert-Insufficient {
    param([string]$Name, [string]$Json, [string]$Reasons)
    $r = Invoke-Target $Json
    Assert-Equal 'INSUFFICIENT 2 NOT_EVALUATED' "$($r.Status) $($r.ExitCode) $($r.AcceptanceVerdict)" "$Name → 判定不能"
    Assert-Equal $Reasons (Get-ReasonText $r) "$Name → Reasons"
    Assert-Equal 'True True' "$($null -eq $r.Differences) $($null -eq $r.DifferenceCounts)" "$Name → 差分は空ではなく null"
    Assert-Equal 'False' ("$($r.Reasons | ConvertTo-Json -Depth 4)" -match '100\.64\.|fd7a:') "$Name → 理由にアドレスを含めない"
}
function Assert-Compared {
    param([string]$Name, [string]$Json, [string]$Diff = '')
    $r = Invoke-Target $Json
    $expected = if ($Diff) { 'DIFFERENCE_FOUND 3' } else { 'NO_DIFFERENCE 0' }
    Assert-Equal "$expected NOT_EVALUATED 0" "$($r.Status) $($r.ExitCode) $($r.AcceptanceVerdict) $($r.Reasons.Count)" "$Name → Status"
    Assert-Equal $Diff (Get-DiffText $r) "$Name → Differences"
    $sum = ($r.DifferenceCounts.PSObject.Properties | Measure-Object -Property Value -Sum).Sum
    Assert-Equal @($r.Differences).Count $sum "$Name → 件数の合計"
}

try {
    # --- 差分なし ---
    Assert-Compared '同じ内容' (New-Json)
    $r = Invoke-Target (New-Json)
    Assert-Equal '1 0 3 1 0 3' "$($r.Before.TailscaleAdapterCount) $($r.Before.UnconfirmedAdapterCount) $($r.Before.RouteCount) $($r.After.TailscaleAdapterCount) $($r.After.UnconfirmedAdapterCount) $($r.After.RouteCount)" '同じ内容: 件数'
    Assert-Equal '2027-01-02T01:00:00.0000000Z 2027-01-02T01:05:00.0000000Z' "$($r.Before.CapturedAt) $($r.After.CapturedAt)" '同じ内容: 採取時刻'
    Assert-Equal (Get-FileHash -LiteralPath $jsonPath).Hash $r.Sha256 '入力の SHA-256'
    $saved = $r | ConvertTo-Json -Depth 4 | ConvertFrom-Json
    Assert-Equal 'True True' "$($saved.Reasons -is [array]) $($saved.Differences -is [array])" 'JSON でも空の一覧は配列'

    Assert-Compared '前後とも 0 件' (New-Json -Empty)
    Assert-Equal '0 0' "$((Invoke-Target (New-Json -Empty)).Before.TailscaleAdapterCount) $((Invoke-Target (New-Json -Empty)).After.RouteCount)" '前後とも 0 件: 件数'
    Assert-Compared 'ルートが前後とも 0 件' (New-Json { $b.Adapters[0].Routes = @(); $a.Adapters[0].Routes = @() })
    Assert-Compared '並び替えのみ' (New-Json {
            $b.Adapters = @((New-Adapter), (New-Adapter $otherGuid)); $a.Adapters = @((New-Adapter $otherGuid), (New-Adapter))
            [array]::Reverse($a.Adapters[1].Routes)
        })
    Assert-Compared 'GUID の大文字と小文字' (New-Json { $a.Adapters[0].InterfaceGuid = $tsGuid.ToLowerInvariant() })
    Assert-Compared '管理者権限が不明' (New-Json { $b.IsElevated = $null; $a.IsElevated = $null })
    Assert-Compared 'Count というキーを含む' (New-Json { $r | Add-Member NoteProperty Stats ([PSCustomObject]@{ Mean = 1; Count = 5; Min = 1; Max = 2 }) })
    Assert-Compared 'BOM 付き' ([string][char]0xFEFF + (New-Json))

    # --- 差分あり ---
    $row = '100.64.0.2/32 via 0.0.0.0 metric 0'
    Assert-Compared '同数のルートの入れ替わり' (New-Json { $a.Adapters[0].Routes[1].DestinationPrefix = '100.64.0.9/32' }) "RouteAdded [>100.64.0.9/32 via 0.0.0.0 metric 0] RouteRemoved [$row>]"
    Assert-Compared 'ルートの追加' (New-Json { $a.Adapters[0].Routes += New-Route '100.64.0.9/32' }) 'RouteAdded [>100.64.0.9/32 via 0.0.0.0 metric 0]'
    Assert-Compared 'ルートの削除' (New-Json { $a.Adapters[0].Routes = @($a.Adapters[0].Routes[0, 2]) }) "RouteRemoved [$row>]"
    Assert-Compared '重複するルートの件数' (New-Json { $a.Adapters[0].Routes += New-Route '100.64.0.2/32' }) "RouteAdded [>$row]"
    Assert-Compared 'ネクストホップ' (New-Json { $a.Adapters[0].Routes[1].NextHop = '100.64.0.1' }) "RouteAdded [>100.64.0.2/32 via 100.64.0.1 metric 0] RouteRemoved [$row>]"
    Assert-Compared 'メトリック' (New-Json { $a.Adapters[0].Routes[1].RouteMetric = 5 }) "RouteAdded [>100.64.0.2/32 via 0.0.0.0 metric 5] RouteRemoved [$row>]"
    Assert-Compared 'ルートが別のアダプターへ移動' (New-Json {
            $b.Adapters = @((New-Adapter $tsGuid @(New-Route '100.64.0.2/32')), (New-Adapter $otherGuid @())); $a.Adapters = @((New-Adapter $tsGuid @()), (New-Adapter $otherGuid @(New-Route '100.64.0.2/32')))
        }) "RouteAdded [>$row] RouteRemoved [$row>]"
    Assert-Compared '識別状態' (New-Json { $b.Adapters = @(New-Adapter $otherGuid); $a.Adapters = @(New-Adapter $otherGuid)
            $a.Adapters[0].Identity = 'Unconfirmed'; $a.Adapters[0].IdentityBasis = @('Name', 'WintunDescription'); $a.Adapters[0].InterfaceDescription = 'Wintun' }) `
        'AdapterChanged Identity[Tailscale>Unconfirmed] AdapterChanged InterfaceDescription[Tailscale Tunnel>Wintun]'
    Assert-Compared 'アダプターの状態' (New-Json { $a.Adapters[0].Status = 'Disconnected' }) 'AdapterChanged Status[Up>Disconnected]'
    Assert-Compared 'ifIndex' (New-Json { $a.Adapters[0].InterfaceIndex = 13 }) 'AdapterChanged InterfaceIndex[12>13]'
    Assert-Compared '名前の大文字と小文字' (New-Json { $a.Adapters[0].Name = 'tailscale' }) 'AdapterChanged Name[Tailscale>tailscale]'
    $text = 'Name=Tailscale, InterfaceDescription=Tailscale Tunnel, InterfaceIndex=12, Status=Up, Identity=Tailscale'
    $one = { New-Adapter $tsGuid @(New-Route '100.64.0.2/32') }
    Assert-Compared 'アダプターの追加' (New-Json -Empty { $a.Adapters = @(& $one) }) "AdapterAdded [>$text] RouteAdded [>$row]"
    Assert-Compared 'アダプターの削除' (New-Json -Empty { $b.Adapters = @(& $one) }) "AdapterRemoved [$text>] RouteRemoved [$row>]"
    Assert-Compared 'GUID の変更' (New-Json { $b.Adapters = @(New-Adapter $tsGuid @()); $a.Adapters = @(New-Adapter $otherGuid @()) }) "AdapterAdded [>$text] AdapterRemoved [$text>]"

    # --- 採取失敗、部分取得。もう片側に差分があっても判定しない ---
    $setFailed = { param($s) $s.Status = 'Failed'; $s.Detail = '取得失敗 100.64.0.1'; $s.ScannedAdapterCount = $null; $s.Adapters = $null }
    $setPartial = { param($s) $s.Status = 'Partial'; $s.Detail = '取得失敗 100.64.0.1'; $s.Adapters[0].RouteStatus = 'Failed'; $s.Adapters[0].RouteDetail = 'x'; $s.Adapters[0].Routes = $null }
    Assert-Insufficient '測定前だけ失敗' (New-Json { & $setFailed $b }) 'CaptureFailed:Before'
    Assert-Insufficient '測定後だけ失敗' (New-Json { & $setFailed $a }) 'CaptureFailed:After'
    Assert-Insufficient '両側の失敗' (New-Json { & $setFailed $b; & $setFailed $a }) 'CaptureFailed:Before CaptureFailed:After'
    Assert-Insufficient '0 件と失敗' (New-Json -Empty { & $setFailed $a }) 'CaptureFailed:After'
    Assert-Insufficient '測定前だけ部分取得' (New-Json { & $setPartial $b }) 'CapturePartial:Before'
    Assert-Insufficient '両側の部分取得' (New-Json { & $setPartial $b; & $setPartial $a }) 'CapturePartial:Before CapturePartial:After'
    Assert-Insufficient '失敗と部分取得' (New-Json { & $setFailed $b; & $setPartial $a }) 'CaptureFailed:Before CapturePartial:After'

    # --- 旧形式、別のファイル、未知の版 ---
    Assert-Insufficient '旧形式' (New-Json { $r.PSObject.Properties.Remove('TailscaleEvidence') }) 'LegacyFormat:'
    Assert-Insufficient '別の JSON' '{"Verdict":"PASS"}' 'NotVerifyReport:'
    Assert-Insufficient '未知の SchemaVersion' (New-Json { $r.TailscaleEvidence.SchemaVersion = 2 }) 'UnsupportedSchema:'
    Assert-Insufficient '文字列の SchemaVersion' (New-Json { $r.TailscaleEvidence.SchemaVersion = '1' }) 'FieldInvalid:'
    Assert-Insufficient 'SchemaVersion がない' (New-Json { $r.TailscaleEvidence.PSObject.Properties.Remove('SchemaVersion') }) 'FieldInvalid:'
    Assert-Insufficient 'TailscaleEvidence が null' (New-Json { $r.TailscaleEvidence = $null }) 'FieldInvalid:'

    # --- 項目欠損。前後の両方から同じ項目が消えていても、差分なしにしない ---
    foreach ($side in 'Before', 'After') {
        Assert-Insufficient "$side がない" (New-Json { $r.TailscaleEvidence.PSObject.Properties.Remove($side) }) "FieldInvalid:$side"
        Assert-Insufficient "$side が null" (New-Json { $r.TailscaleEvidence.$side = $null }) "FieldInvalid:$side"
    }
    $paths = @(
        @({ param($s) $s }, @('CapturedAt', 'IsElevated', 'Status', 'Detail', 'ScannedAdapterCount', 'Adapters')),
        @({ param($s) $s.Adapters[0] }, @('Name', 'InterfaceDescription', 'InterfaceGuid', 'InterfaceIndex', 'Status', 'Identity', 'IdentityBasis', 'RouteStatus', 'RouteDetail', 'Routes')),
        @({ param($s) $s.Adapters[0].Routes[1] }, @('DestinationPrefix', 'NextHop', 'RouteMetric')))
    foreach ($entry in $paths) {
        foreach ($name in $entry[1]) {
            Assert-Insufficient "$name の欠損" (New-Json { foreach ($s in $b, $a) { (& $entry[0] $s).PSObject.Properties.Remove($name) } }) 'FieldInvalid:Before FieldInvalid:After'
            if ($name -ne 'IsElevated') { Assert-Insufficient "$name が null" (New-Json { (& $entry[0] $a).$name = $null }) 'FieldInvalid:After' }
        }
    }

    # --- 不正な値、矛盾 ---
    foreach ($case in @(
            @('未知の Status', { $a.Status = 'OK' }), @('Ok なのに Detail がある', { $a.Detail = 'x' }),
            @('IsElevated が文字列', { $a.IsElevated = 'False' }), @('Adapters がオブジェクト', { $a.Adapters = New-Adapter }),
            @('Adapters の要素が null', { $a.Adapters = @($null) }), @('走査数がアダプター数より少ない', { $a.ScannedAdapterCount = 0 }),
            @('CapturedAt が不正', { $a.CapturedAt = 'yesterday' }), @('CapturedAt が UTC ではない', { $a.CapturedAt = '2027-01-02T10:05:00.0000000+09:00' }),
            @('空の名前', { $a.Adapters[0].Name = '' }), @('GUID が不正', { $a.Adapters[0].InterfaceGuid = 'x' }),
            @('GUID の重複', { $a.Adapters = @((New-Adapter), (New-Adapter)) }), @('InterfaceIndex が文字列', { $a.Adapters[0].InterfaceIndex = '12' }),
            @('未知の Identity', { $a.Adapters[0].Identity = 'Other' }), @('Identity と根拠の矛盾', { $a.Adapters[0].Identity = 'Unconfirmed' }),
            @('空の IdentityBasis', { $a.Adapters[0].IdentityBasis = @() }), @('未知の IdentityBasis', { $a.Adapters[0].IdentityBasis = @('InterfaceGuid', 'x') }),
            @('全体は Ok でルートは失敗', { $a.Adapters[0].RouteStatus = 'Failed'; $a.Adapters[0].Routes = $null }),
            @('全体は Ok でルートは部分取得', { $a.Adapters[0].RouteStatus = 'Partial' }), @('RouteDetail がある', { $a.Adapters[0].RouteDetail = 'x' }),
            @('Routes がオブジェクト', { $a.Adapters[0].Routes = New-Route '100.64.0.1/32' }), @('Routes の要素が null', { $a.Adapters[0].Routes = @($null) }),
            @('宛先が不正', { $a.Adapters[0].Routes[1].DestinationPrefix = '100.64.0.2' }), @('ネクストホップが不正', { $a.Adapters[0].Routes[1].NextHop = 'x|y' }),
            @('負のメトリック', { $a.Adapters[0].Routes[1].RouteMetric = -1 }), @('小数のメトリック', { $a.Adapters[0].Routes[1].RouteMetric = 1.5 }))) {
        Assert-Insufficient $case[0] (New-Json $case[1]) 'FieldInvalid:After'
    }
    # 前後に同じ不正値があっても、差分なしにしない。
    foreach ($value in '999.64.0.2/32', '100.64.0.256/32', '100.64.0/24', '100.064.0.2/32', '1/32', '100.64.0.2/33', '100.64.0.2/032', '100.64.0.2/', '/32',
        'fd7a::/129', 'fd7a:::1/64', 'fd7a::1::2/64', '12345::/16', '1:2:3:4:5:6:7:8:9/64', ':/0', '100.64.0.2/32/32') {
        Assert-Insufficient "不正な宛先 $value" (New-Json { foreach ($s in $b, $a) { $s.Adapters[0].Routes[1].DestinationPrefix = $value } }) 'FieldInvalid:Before FieldInvalid:After'
    }
    foreach ($value in '999.0.0.1', '0.0.0', '0', '0.0.0.0.0', '0.0.0.0/0', 'fd7a:::1', '::', "0.0.0.0`n") {
        Assert-Insufficient "不正なネクストホップ $value" (New-Json { foreach ($s in $b, $a) { $s.Adapters[0].Routes[1].NextHop = $value } }) 'FieldInvalid:Before FieldInvalid:After'
    }
    foreach ($pair in @(@('0.0.0.0/0', '255.255.255.255'), @('::/0', 'fe80::1%12'), @('fd7a:115c:a1e0::1/128', '::'), @('::ffff:192.0.2.1/128', '::'))) {
        Assert-Compared "正しいルート $($pair[0])" (New-Json { foreach ($s in $b, $a) { $s.Adapters[0].Routes[1].DestinationPrefix = $pair[0]; $s.Adapters[0].Routes[1].NextHop = $pair[1] } })
    }
    # GUID、説明、名前と、保存された根拠の矛盾。編集内容は前後に同じものを入れる。
    foreach ($case in @(
            @('説明が根拠と違う', $otherGuid, { $x.InterfaceDescription = 'Ordinary VPN' }),
            @('説明だけを根拠とする', $otherGuid, { $x.Name = 'vpn'; $x.InterfaceDescription = 'Ordinary VPN'; $x.IdentityBasis = @('InterfaceDescription') }),
            @('名前が根拠と違う', $otherGuid, { $x.Name = 'vpn' }), @('GUID が根拠と違う', $tsGuid, { $x.InterfaceGuid = $otherGuid }),
            @('固定 GUID が根拠にない', $tsGuid, { $x.IdentityBasis = @('InterfaceDescription', 'Name') }),
            @('Wintun が根拠にない', $otherGuid, { $x.InterfaceDescription = 'Tailscale Wintun' }),
            @('根拠の重複', $otherGuid, { $x.IdentityBasis = @('InterfaceDescription', 'InterfaceDescription') }),
            @('どの根拠もない', $otherGuid, { $x.Name = 'vpn'; $x.InterfaceDescription = 'Ordinary VPN'; $x.Identity = 'Unconfirmed'; $x.IdentityBasis = @() }))) {
        Assert-Insufficient $case[0] (New-Json { foreach ($s in $b, $a) { $s.Adapters = @(New-Adapter $case[1]); $x = $s.Adapters[0]; . $case[2] } }) 'FieldInvalid:Before FieldInvalid:After'
    }
    # 採取時刻は保存された表記のまま検査する（pwsh 7 が DateTime に変える形式も同じ結果になる）。
    foreach ($value in '2027-01-02T01:05:00Z', '2027-01-02T01:05:00.000Z', '2027-01-02T01:05:00.0000000', '2027-01-02T01:05:00.0000000+00:00', '2027-01-02T01:05:00.00000000Z',
        '2027-13-02T01:05:00.0000000Z', '2027-02-30T01:05:00.0000000Z', '2027-01-02 01:05:00.0000000Z', '/Date(1798851900000)/', ' 2027-01-02T01:05:00.0000000Z') {
        Assert-Insufficient "採取時刻 $value" (New-Json { $a.CapturedAt = $value }) 'FieldInvalid:After'
    }
    Assert-Insufficient '\/Date() 形式の採取時刻' ((New-Json { $a.CapturedAt = 'AT' }) -replace '"AT"', '"\/Date(1798851900000)\/"') 'FieldInvalid:After'
    $r = Invoke-Target (New-Json { $a.CapturedAt = '2027-01-02T01:00:00.0000001Z' })
    Assert-Equal 'NO_DIFFERENCE 2027-01-02T01:00:00.0000001Z' "$($r.Status) $($r.After.CapturedAt)" '採取時刻: 小数 7 桁まで比べる'
    Assert-Compared '時刻に見える名前' (New-Json { $a.Adapters[0].Name = '2027-01-02T01:05:00Z Tailscale'; $b.Adapters[0].Name = '2027-01-02T01:05:00Z Tailscale' })
    Assert-Compared '時刻だけの名前' (New-Json {
            foreach ($s in $b, $a) { $s.Adapters[0].Name = '2027-01-02T01:05:00Z'; $s.Adapters[0].IdentityBasis = @('InterfaceGuid', 'InterfaceDescription') }
        })
    Assert-Compared '引用符と逆斜線を含む名前' (New-Json { $a.Adapters[0].Name = 'Tailscale "a:\" :' }) 'AdapterChanged Name[Tailscale>Tailscale "a:\" :]'
    Assert-Insufficient '採取時刻の逆転' (New-Json { $b.CapturedAt = '2027-01-02T02:00:00.0000000Z' }) 'CaptureOrderInvalid:'
    Assert-Insufficient '同じ採取時刻' (New-Json { $a.CapturedAt = $b.CapturedAt }) 'CaptureOrderInvalid:'

    # --- 壊れた JSON ---
    $good = New-Json
    foreach ($case in @(
            @('空のファイル', ''), @('途中で切断', $good.Substring(0, $good.Length - 20)), @('配列', "[$good]"), @('末尾に余分な文字', "$good x"),
            @('キーの重複', ('{"TailscaleEvidence":null,' + $good.TrimStart().Substring(1))))) {
        Assert-Insufficient $case[0] $case[1] 'FileUnreadable:'
    }
    [System.IO.File]::WriteAllBytes($jsonPath, [byte[]](@($utf8.GetBytes($good.Replace('Tailscale Tunnel', 'X'))) -replace '^88$', '255'))
    Assert-Equal 'FileUnreadable:' (Get-ReasonText (Invoke-Saved $jsonPath)) '不正な UTF-8 → Reasons'

    # --- 実行できない入力、文字コード、終了コード ---
    foreach ($path in (Join-Path $tempDir 'none'), $tempDir) {
        $threw = $false
        try { [void](Invoke-Saved $path) } catch { $threw = $true }
        Assert-Equal 'True' $threw "読めない入力 → エラー: $(Split-Path -Leaf $path)"
    }
    $shell = (Get-Process -Id $PID).Path
    foreach ($case in @(@($good, 0), @((New-Json { & $setFailed $a }), 2), @((New-Json { $a.Adapters[0].Status = 'Disconnected' }), 3))) {
        [System.IO.File]::WriteAllText($jsonPath, $case[0], $utf8)
        & $shell -NoProfile -ExecutionPolicy Bypass -File $target -Path $jsonPath | Out-Null
        Assert-Equal $case[1] $LASTEXITCODE "別プロセスの終了コード $($case[1])"
    }
    foreach ($path in $target, $PSCommandPath) {
        Assert-Equal 'EF-BB-BF' ([BitConverter]::ToString([System.IO.File]::ReadAllBytes($path), 0, 3)) "$(Split-Path -Leaf $path) は UTF-8 BOM で始まる"
    }
}
finally { Remove-Item -LiteralPath $tempDir -Recurse -Force }

Write-Host ("結果: {0} 項目中 {1} 合格 / {2} 失敗" -f ($script:Pass + $script:Fail), $script:Pass, $script:Fail)
if ($script:Fail -gt 0) { exit 1 }
exit 0
