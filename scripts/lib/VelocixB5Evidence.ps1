<#
.SYNOPSIS
    VELOCIX — B5 証拠比較ライブラリ: nic-inventory.ps1 JSON 2 件（サービス停止前後）の比較（VELO-318）

.DESCRIPTION
    純粋関数のみ。ネットワーク取得・OS 設定変更を行わず、OS 非依存
    （PowerShell が動く任意の OS で動作）。次の 2 経路から dot-source して使う:
      - scripts/compare-nic-inventory.ps1 （CLI）
      - scripts/tests/Test-VelocixB5Evidence.ps1 （合成回帰テスト）

    nic-inventory.ps1 -OutputDir が保存する JSON スナップショット 2 件のうち、
    次の 3 領域を安定識別子（既定経路 = InterfaceIndex、アダプター = IfIndex）で照合する:
      1. 既定経路（DefaultRoutes）
      2. アダプター構成項目（Adapters の Status / LinkSpeed / IPv4 / PrefixLength /
         DefaultGateway / HasDefaultRoute / IPv6 など）
      3. DNS サーバーとその順序（DnsIPv4 / DnsIPv6 — 順序は照会優先順位そのもの）

    項目ごとの判定は次の 3 値のいずれか:
      Unchanged      — 両側とも取得が成功しており、比較した値がすべて一致
      Changed        — 値の変更が確認された
      Indeterminate  — 取得失敗・データ欠落・曖昧な重複など。一致としては数えない

    1 項目内に「確認済み変更 (Changed)」と「判定不能な部分 (Indeterminate)」が
    混在する場合、Changed を優先する（H4 の Compare-DefaultRouteSnapshot と同じ
    慣例）。判定不能な部分は Detail に記載する。

    このライブラリは B5 全体の合否を出力しない。判定対象は JSON の既定経路
    リストに載っている項目のみ。B5 の実機受入は別途の手順
    （docs/ACCEPTANCE_RUNBOOK.md セクション 6）。

.EXAMPLE
    . ./VelocixB5Evidence.ps1
    $result = Compare-NicInventoryEvidence -Before $before -After $after
    $result.Items | Format-Table Domain, Key, Verdict, Detail -AutoSize
    $result.Summary

.NOTES
    比較から除外する項目（意図的）:
      - GeneratedAt（タイムスタンプ — 毎回異なる）
      - Summary / Tailscale（派生・文脈情報 — 実体は DefaultRoutes / Adapters で比較）
      - SampleIntervalSec（カウンター計測間隔 — カウンターは比較対象外。ただし収集条件の
        同一性確認には使う: どちらかの側が欠落・不正、または不一致なら Integrity の Indeterminate で
        比較をすべてスキップする）
      - アダプターの Name / MacAddress / Description / PhysicalMediaType / Virtual /
        HwInterface / Connector（表示名・ハードウェア文脈 — 安定識別子は IfIndex）
      - Candidate / ExcludedReason（収集側の派生判定）
      - CounterSource / SentDeltaBytes / ReceivedDeltaBytes（トラフィックカウンター — 対象外）
      - 既定経路の DestinationPrefix（クエリが 0.0.0.0/0 に固定 — 比較前に 0.0.0.0/0
        であることを検証する）
      - 既定経路の InterfaceAlias（表示名 — リネームで変動する。安定識別子は InterfaceIndex）

    採取の限界に関する注記:
      - 既定経路リストが空のスナップショットは「取得成功の証拠」としない。
        空リストは比較の一致根拠に使わず、その領域を Indeterminate にする。
      - IPv4 は Get-NetIPAddress -AddressFamily IPv4 が -ErrorAction SilentlyContinue のため、
        スナップショット内の IPv4 がすべて null の場合は「クエリ失敗」と「アドレス未割り当て」を
        区別できない。片側でも 1 件でも非 null の IPv4 があれば、個々の null は有効な
        「なし」として比較する（すべて null 側は IPv4/PrefixLength を Indeterminate に）。
      - HasDefaultRoute / DefaultGateway はランク付き経路リストから派生するため、
        どちらかの側で経路リストが空なら Indeterminate にする。
      - IPv6Status が QueryFailed のアダプターは、その側が取得失敗の証拠を持つ
        （IPv6 比較は Indeterminate）。
      - DNS の QueryFailed / Ambiguous はいずれかの側にある場合、一致として数えない。
        Configured は妥当なアドレスを 1 件以上持つ配列、NotConfigured / NotReported は
        空配列であること。状態と配列の矛盾、配列の欠落・null、未知の状態は Indeterminate。
      - 既定経路の行は、InterfaceIndex が正の整数、DestinationPrefix が 0.0.0.0/0、
        NextHop が IPv4 アドレス、MetricStatus が既知の値で、メトリクス 3 種が記録されている
        （Ok なら非負整数で、合計が一致する）ものだけを照合に使う。それ以外の行は Indeterminate。
        MetricStatus が Ok 以外の行は一致にしない（NextHop が変われば Changed）。
      - アダプターの比較フィールドは採取側が必ず書き出す。欠落、型の不正、対になる項目の
        矛盾（IPv4 と PrefixLength、HasDefaultRoute と DefaultGateway、IPv6Status と IPv6）、
        同じスナップショットの経路一覧と HasDefaultRoute / DefaultGateway の食い違いや照合不能が
        あれば、他の項目が変化していても Indeterminate。採取側の「なし」（IPv4 /
        PrefixLength / DefaultGateway の null、IPv6 の空配列）は値として比較する。

      - 型は文字列化・配列化の前に検査する。採取側が文字列で書く項目の数値、数値で書く
        項目の文字列、一覧の代わりの単一オブジェクトは、両側で同じでも一致にしない。

    終了コードや B5 合否はここでは扱わない（CLI 側の責務）。

    作成: Qwen4-mac / 2027-01-02 (VELO-318)
    エンコーディング: UTF-8 (BOM 付き) / LF — 日本語 Windows の PowerShell 5.1 で必要。
#>

# --- 内部ヘルパー（B5 プレフィックス — 他のライブラリとの衝突を避ける） ---

function Get-B5PropertyValue {
    <# プロパティ値の安全な取得。不存在なら $null。
       配列は展開せずに返す（[10] を 10 と取り違えると、型の検査をすり抜けるため）。 #>
    param([object]$InputObject, [string]$Name)
    if ($null -eq $InputObject) { return $null }
    $prop = $InputObject.PSObject.Properties[$Name]
    if ($null -eq $prop) { return $null }
    return , $prop.Value
}

function Test-B5PropertyExists {
    <# プロパティの存在のみを判定する（値の null / 空とは別 — プロパティ欠落は改ざん・破損の証拠）。 #>
    param([object]$InputObject, [string]$Name)
    if ($null -eq $InputObject) { return $false }
    return ($null -ne $InputObject.PSObject.Properties[$Name])
}

function Test-B5ScalarEqual {
    <# null セーフなスカラー同値判定（Ordinal 文字列比較 — 大文字小文字も厳密に扱う）。 #>
    param($Left, $Right)
    if ($null -eq $Left -and $null -eq $Right) { return $true }
    if ($null -eq $Left -or $null -eq $Right) { return $false }
    return [string]::Equals([string]$Left, [string]$Right, [StringComparison]::Ordinal)
}

function Format-B5Value {
    <# Detail 表示用の値整形。null → '(null)'、配列 → '[a, b]'。 #>
    param($Value)
    if ($null -eq $Value) { return '(null)' }
    if ($Value -is [array]) {
        if (@($Value).Count -eq 0) { return '[]' }
        return '[' + ((@($Value) | ForEach-Object { [string]$_ }) -join ', ') + ']'
    }
    return [string]$Value
}

function New-B5StringList {
    <# 値を文字列配列に正規化（null 要素除去）。 #>
    param($Value)
    if ($null -eq $Value) { return @() }
    return @(@($Value) | Where-Object { $null -ne $_ } | ForEach-Object { [string]$_ })
}

function Split-B5CsvList {
    <# カンマ区切り文字列（アダプターの IPv4 など）を配列に分割。 #>
    param($Value)
    if ($null -eq $Value) { return @() }
    $s = ([string]$Value).Trim()
    if ($s.Length -eq 0) { return @() }
    return @($s -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_.Length -gt 0 })
}

function Compare-B5OrderedStringList {
    <# 順序まで厳密に比較する（DNS サーバー — 順序は照会優先順位）。 #>
    param($Left, $Right)
    $l = @(New-B5StringList $Left)
    $r = @(New-B5StringList $Right)
    if ($l.Count -ne $r.Count) { return $false }
    for ($i = 0; $i -lt $l.Count; $i++) {
        if (-not [string]::Equals([string]$l[$i], [string]$r[$i], [StringComparison]::Ordinal)) { return $false }
    }
    return $true
}

function Compare-B5UnorderedStringList {
    <# 集合として比較する（IPv4 / IPv6 アドレス一覧 — 順序は意味を持たない）。 #>
    param($Left, $Right)
    $l = [string[]]@(New-B5StringList $Left)
    $r = [string[]]@(New-B5StringList $Right)
    if ($l.Count -ne $r.Count) { return $false }
    [Array]::Sort($l, [StringComparer]::Ordinal)
    [Array]::Sort($r, [StringComparer]::Ordinal)
    for ($i = 0; $i -lt $l.Count; $i++) {
        if (-not [string]::Equals($l[$i], $r[$i], [StringComparison]::Ordinal)) { return $false }
    }
    return $true
}

function New-B5Item {
    param([string]$Domain, [string]$Key, [string]$Verdict, [string]$Detail)
    return [PSCustomObject]@{
        Domain  = $Domain
        Key     = $Key
        Verdict = $Verdict
        Detail  = $Detail
    }
}

function New-B5Result {
    param([object[]]$Items)
    $items = @($Items)
    return [PSCustomObject]@{
        Items = $items
        Summary = [PSCustomObject]@{
            Unchanged     = @($items | Where-Object { $_.Verdict -eq 'Unchanged' }).Count
            Changed       = @($items | Where-Object { $_.Verdict -eq 'Changed' }).Count
            Indeterminate = @($items | Where-Object { $_.Verdict -eq 'Indeterminate' }).Count
        }
    }
}

function Get-B5SortedKeys {
    <# 2 つのキー集合の和集合を、数値キーは数値順・その他は末尾の決定的な順で返す。 #>
    param([string[]]$Left, [string[]]$Right)
    $all = @($Left) + @($Right) | Sort-Object -Unique
    return @($all | Sort-Object {
        $n = 0L
        if ([long]::TryParse([string]$_, [ref]$n)) { '{0:D10}' -f $n } else { 'Z' + [string]$_ }
    })
}

function Get-B5Rows {
    <# 一覧プロパティの行を返す。null の行は捨てずに残す（壊れた行として報告するため）。
       採取側は必ず配列で書き出す。Recorded = $false は、一覧が欠落しているか配列ではないことを示す。 #>
    param([object]$Report, [string]$Name)
    $value = Get-B5PropertyValue $Report $Name
    if ($value -isnot [array]) { return [PSCustomObject]@{ Recorded = $false; Rows = @() } }
    return [PSCustomObject]@{ Recorded = $true; Rows = $value }
}

function Test-B5Integer {
    <# 値が Min 以上 Max 以下の整数値を持つ数値か。文字列・真偽値・配列は不可。
       JSON の読み込み方により Int32 / Int64 / Double / Decimal のどれにもなるため、型は数値であればよい。
       既定の Max は Double で正確に表せる整数の上限（2^53 - 1）。 #>
    param($Value, [long]$Min = 0, [long]$Max = 9007199254740991)
    if ($null -eq $Value) { return $false }
    $code = [int][Type]::GetTypeCode($Value.GetType())
    if ($code -lt [int][TypeCode]::SByte -or $code -gt [int][TypeCode]::Decimal) { return $false }
    $n = [double]$Value
    return ($n -eq [math]::Floor($n) -and $n -ge $Min -and $n -le $Max)
}

function Test-B5IpAddress {
    <# 値が指定ファミリーの IP アドレス文字列か。IPv4 は "1" のような省略表記を認めない。 #>
    param($Value, [string]$Family)
    if ($Value -isnot [string]) { return $false }
    $ip = [System.Net.IPAddress]::None
    if (-not [System.Net.IPAddress]::TryParse([string]$Value, [ref]$ip)) { return $false }
    if ($Family -eq 'IPv4') {
        return ($ip.AddressFamily -eq [System.Net.Sockets.AddressFamily]::InterNetwork -and $ip.ToString() -eq $Value)
    }
    return ($ip.AddressFamily -eq [System.Net.Sockets.AddressFamily]::InterNetworkV6)
}

function Get-B5RowKey {
    <# 照合キー（InterfaceIndex / IfIndex）。正の整数でなければ $null。
       0 は採取側の [int]$null と区別できないため、有効なキーとして扱わない。 #>
    param($Row, [string]$Name)
    $value = Get-B5PropertyValue $Row $Name
    if (-not (Test-B5Integer $value 1)) { return $null }
    return [string][long]$value
}

function Get-B5RouteIssue {
    <# 既定経路の行が比較の証拠として使えない理由。問題がなければ $null。 #>
    param($Row)
    if ($null -eq $Row) { return '行が null です' }
    if ($null -eq (Get-B5RowKey $Row 'InterfaceIndex')) {
        return "InterfaceIndex が正の整数ではありません ('$(Format-B5Value (Get-B5PropertyValue $Row 'InterfaceIndex'))')"
    }
    $prefix = Get-B5PropertyValue $Row 'DestinationPrefix'
    if ($prefix -isnot [string] -or $prefix -cne '0.0.0.0/0') {
        return "DestinationPrefix が 0.0.0.0/0 ではありません ('$(Format-B5Value $prefix)')"
    }
    $nextHop = Get-B5PropertyValue $Row 'NextHop'
    if (-not (Test-B5IpAddress $nextHop 'IPv4')) {
        return "NextHop が IPv4 アドレスではありません ('$(Format-B5Value $nextHop)')"
    }
    $status = Get-B5PropertyValue $Row 'MetricStatus'
    if ($status -isnot [string] -or @('Ok', 'RouteMetricMissing', 'InterfaceMetricMissing', 'InterfaceMetricAmbiguous') -cnotcontains $status) {
        return "MetricStatus が既知の値ではありません ('$(Format-B5Value $status)')"
    }
    foreach ($field in @('RouteMetric', 'InterfaceMetric', 'TotalMetric')) {
        if (-not (Test-B5PropertyExists $Row $field)) { return "$field が記録されていません" }
        $value = Get-B5PropertyValue $Row $field
        # Ok 以外の null は採取側の「欠測」
        if (-not (Test-B5Integer $value) -and ($status -ceq 'Ok' -or $null -ne $value)) {
            return "MetricStatus=$status ですが $field が非負整数ではありません ('$(Format-B5Value $value)')"
        }
    }
    if ($status -ceq 'Ok') {
        if ([double]$Row.RouteMetric + [double]$Row.InterfaceMetric -ne [double]$Row.TotalMetric) {
            return "TotalMetric が RouteMetric + InterfaceMetric と一致しません ($($Row.RouteMetric) + $($Row.InterfaceMetric) / $($Row.TotalMetric))"
        }
    }
    elseif ($null -ne $Row.TotalMetric) { return "MetricStatus=$status ですが TotalMetric があります" }
    return $null
}

function Get-B5RouteIndex {
    <# 経路行を検証し、有効な行を InterfaceIndex ごとにまとめる。 #>
    param([object[]]$Rows)
    $map = @{}
    $invalidKeys = @{}
    $unattributed = $false
    $issues = @()
    foreach ($row in $Rows) {
        $k = Get-B5RowKey $row 'InterfaceIndex'
        $issue = Get-B5RouteIssue $row
        if ($null -ne $issue) {
            $issues += $issue
            if ($null -eq $k) { $unattributed = $true } else { $invalidKeys[$k] = $true }
            continue
        }
        if (-not $map.ContainsKey($k)) { $map[$k] = @() }
        $map[$k] = @($map[$k]) + @($row)
    }
    return [PSCustomObject]@{ Map = $map; InvalidKeys = $invalidKeys; Unattributed = $unattributed; Issues = $issues }
}

function Get-B5GatewayIssue {
    <# HasDefaultRoute / DefaultGateway が、同じスナップショットの経路一覧と合わない理由。
       採取側は同じ経路一覧からこの 2 項目を作るため、食い違いは証拠の破損を示す。
       問題がなければ何も出力しない。同じ IfIndex の経路が複数あれば、どれかと一致すればよい
       （曖昧さは既定経路の項目で報告する）。 #>
    param($Row, $RouteIndex)
    $k = Get-B5RowKey $Row 'IfIndex'
    $hops = @()
    if ($RouteIndex.Map.ContainsKey($k)) { $hops = @($RouteIndex.Map[$k] | ForEach-Object { $_.NextHop }) }
    if ($Row.HasDefaultRoute -and $hops -ccontains $Row.DefaultGateway) { return }
    if ($RouteIndex.InvalidKeys.ContainsKey($k) -or $RouteIndex.Unattributed) {
        return 'HasDefaultRoute / DefaultGateway を経路一覧と照合できません（無効な経路行があります）'
    }
    if ($Row.HasDefaultRoute) {
        return "DefaultGateway $($Row.DefaultGateway) が経路一覧の同じ IfIndex の NextHop と一致しません ($(Format-B5Value $hops))"
    }
    if ($hops.Count -gt 0) { return "HasDefaultRoute=False ですが経路一覧に同じ IfIndex の既定経路があります ($(Format-B5Value $hops))" }
}

function Get-B5AdapterIssues {
    <# アダプター行の比較フィールドが、採取側（nic-inventory.ps1）の書き出す形になっていない箇所。
       採取側の「なし」（IPv4 / PrefixLength / DefaultGateway の null、IPv6 の空配列）は正常。 #>
    param($Row, $RouteIndex)
    $issues = @()
    foreach ($field in @('Status', 'LinkSpeed', 'LinkSpeedMbps', 'IPv4', 'PrefixLength', 'HasDefaultRoute', 'DefaultGateway', 'IPv6', 'IPv6Status')) {
        if (-not (Test-B5PropertyExists $Row $field)) { $issues += "$field が記録されていません" }
    }
    if ($issues.Count -gt 0) { return $issues }

    if ($Row.Status -isnot [string] -or [string]::IsNullOrWhiteSpace($Row.Status)) { $issues += 'Status が空、または文字列ではありません' }
    if ($Row.LinkSpeed -isnot [string]) { $issues += 'LinkSpeed が文字列ではありません' }
    if (-not (Test-B5Integer $Row.LinkSpeedMbps)) { $issues += 'LinkSpeedMbps が非負整数ではありません' }

    if ($null -eq $Row.IPv4) {
        if ($null -ne $Row.PrefixLength) { $issues += 'IPv4 がないのに PrefixLength があります' }
    }
    elseif ($Row.IPv4 -isnot [string]) { $issues += 'IPv4 が文字列ではありません' }
    else {
        $addresses = @($Row.IPv4 -split ',' | ForEach-Object { $_.Trim() })
        if (@($addresses | Where-Object { -not (Test-B5IpAddress $_ 'IPv4') }).Count -gt 0) { $issues += 'IPv4 に不正なアドレスがあります' }
        if (-not (Test-B5Integer $Row.PrefixLength 0 32)) { $issues += 'PrefixLength が 0～32 の整数ではありません' }
    }

    if ($Row.HasDefaultRoute -isnot [bool]) { $issues += 'HasDefaultRoute が真偽値ではありません' }
    elseif ($Row.HasDefaultRoute) {
        if (-not (Test-B5IpAddress $Row.DefaultGateway 'IPv4')) { $issues += 'HasDefaultRoute=True ですが DefaultGateway が IPv4 アドレスではありません' }
        else { $issues += @(Get-B5GatewayIssue $Row $RouteIndex) }
    }
    elseif ($null -ne $Row.DefaultGateway) { $issues += 'HasDefaultRoute=False ですが DefaultGateway があります' }
    else { $issues += @(Get-B5GatewayIssue $Row $RouteIndex) }

    if ($Row.IPv6Status -isnot [string] -or @('Assigned', 'Unassigned', 'QueryFailed') -cnotcontains $Row.IPv6Status) {
        $issues += "IPv6Status が既知の値ではありません ('$(Format-B5Value $Row.IPv6Status)')"
    }
    elseif ($Row.IPv6 -isnot [array]) { $issues += 'IPv6 が配列ではありません' }
    elseif ($Row.IPv6Status -ceq 'Assigned') {
        if ($Row.IPv6.Count -eq 0) { $issues += 'IPv6Status=Assigned ですが IPv6 が空です' }
        foreach ($entry in $Row.IPv6) {
            $parts = @(([string]$entry) -split '/')
            if ($entry -isnot [string] -or $parts.Count -ne 2 -or -not (Test-B5IpAddress $parts[0] 'IPv6') -or
                $parts[1] -notmatch '^[0-9]{1,3}$' -or [int]$parts[1] -gt 128) {
                $issues += "IPv6 に不正なアドレスがあります ('$(Format-B5Value $entry)')"
            }
        }
    }
    elseif ($Row.IPv6Status -ceq 'Unassigned' -and $Row.IPv6.Count -gt 0) { $issues += 'IPv6Status=Unassigned ですが IPv6 が空ではありません' }
    return $issues
}

function Get-B5DnsIssue {
    <# DNS の取得状態とサーバー配列が比較の証拠として使えない理由。問題がなければ何も出力しない。
       Configured は 1 件以上、NotConfigured / NotReported は空配列でなければならない。 #>
    param($Row, [string]$Family)
    foreach ($field in @("Dns${Family}Status", "Dns$Family")) {
        if (-not (Test-B5PropertyExists $Row $field)) { return "$field が記録されていません" }
    }
    $status = $Row."Dns${Family}Status"
    $servers = $Row."Dns$Family"
    if ($status -isnot [string]) { return "取得状態が文字列ではありません ('$(Format-B5Value $status)')" }
    if (@('QueryFailed', 'Ambiguous') -ccontains $status) { return "取得が失敗または曖昧です (Status=$status)" }
    if (@('Configured', 'NotConfigured', 'NotReported') -cnotcontains $status) {
        return "取得状態が既知の値ではありません ('$(Format-B5Value $status)')"
    }
    if ($servers -isnot [array]) { return 'サーバー一覧が配列ではありません' }
    if ($status -ceq 'Configured') {
        if ($servers.Count -eq 0) { return 'Configured ですがサーバー一覧が空です' }
        foreach ($server in $servers) {
            if (-not (Test-B5IpAddress $server $Family)) { return "サーバー一覧に不正な $Family アドレスがあります ('$(Format-B5Value $server)')" }
        }
    }
    elseif ($servers.Count -gt 0) { return "$status ですがサーバー一覧が空ではありません" }
    return
}

# --- 公開関数 ---

function Compare-NicInventoryEvidence {
    <#
    .SYNOPSIS
        nic-inventory.ps1 JSON スナップショット 2 件を項目単位で比較する。

    .OUTPUTS
        PSCustomObject @{
            Items   = @( @{ Domain; Key; Verdict; Detail } ... )
            Summary = @{ Unchanged; Changed; Indeterminate }
        }
        Domain: 'Integrity' / 'DefaultRoutes' / 'Adapters' / 'Dns'
        Verdict: 'Unchanged' / 'Changed' / 'Indeterminate'
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [AllowNull()]
        $Before,

        [Parameter(Mandatory = $true)]
        [AllowNull()]
        $After
    )

    if ($null -eq $Before -or $null -eq $After) {
        throw 'Compare-NicInventoryEvidence: Before / After は必須です。'
    }

    $items = @()

    # --- 整合性: 同一ホスト・同一収集パラメター ---
    $beforeName = Get-B5PropertyValue $Before 'ComputerName'
    $afterName = Get-B5PropertyValue $After 'ComputerName'
    if ($beforeName -isnot [string] -or $afterName -isnot [string] -or
        [string]::IsNullOrWhiteSpace($beforeName) -or [string]::IsNullOrWhiteSpace($afterName)) {
        $items += New-B5Item 'Integrity' 'ComputerName' 'Indeterminate' 'ComputerName が文字列として記録されていない側があります — 同一ホストか確認できないため、比較をすべてスキップしました。'
        return (New-B5Result $items)
    }
    if (-not [string]::Equals($beforeName, $afterName, [StringComparison]::OrdinalIgnoreCase)) {
        $items += New-B5Item 'Integrity' 'ComputerName' 'Indeterminate' ("2 件のスナップショットの ComputerName が異なります (Before='$beforeName' / After='$afterName') — 同一ホストか確認できないため、比較をすべてスキップしました。")
        return (New-B5Result $items)
    }

    $beforeWifi = Get-B5PropertyValue $Before 'IncludeWifi'
    $afterWifi = Get-B5PropertyValue $After 'IncludeWifi'
    if ($beforeWifi -isnot [bool] -or $afterWifi -isnot [bool]) {
        $items += New-B5Item 'Integrity' 'IncludeWifi' 'Indeterminate' '収集パラメター IncludeWifi が真偽値として記録されていない側があります — 収集条件の同一性を確認できないため、比較をすべてスキップしました。'
        return (New-B5Result $items)
    }
    if (-not (Test-B5ScalarEqual $beforeWifi $afterWifi)) {
        $items += New-B5Item 'Integrity' 'IncludeWifi' 'Indeterminate' ("収集パラメターが異なります (IncludeWifi Before=$beforeWifi / After=$afterWifi) — アダプター集合を直接比較できないため、比較をすべてスキップしました。")
        return (New-B5Result $items)
    }

    # SampleIntervalSec は収集条件の同一性確認に使う（カウンター自体は比較対象外）。
    $beforeInterval = Get-B5PropertyValue $Before 'SampleIntervalSec'
    $afterInterval = Get-B5PropertyValue $After 'SampleIntervalSec'
    if (-not (Test-B5Integer $beforeInterval 0 3600) -or -not (Test-B5Integer $afterInterval 0 3600)) {
        $items += New-B5Item 'Integrity' 'SampleIntervalSec' 'Indeterminate' '収集条件 SampleIntervalSec が 0～3600 の整数として記録されていない側があります — 採取条件の同一性を確認できないため、比較をすべてスキップしました。'
        return (New-B5Result $items)
    }
    if (-not (Test-B5ScalarEqual $beforeInterval $afterInterval)) {
        $items += New-B5Item 'Integrity' 'SampleIntervalSec' 'Indeterminate' ("収集条件が異なります (SampleIntervalSec Before=$beforeInterval / After=$afterInterval) — 採取条件の同一性を確認できないため、比較をすべてスキップしました。")
        return (New-B5Result $items)
    }

    $beforeAdapterList = Get-B5Rows $Before 'Adapters'
    $afterAdapterList = Get-B5Rows $After 'Adapters'
    $beforeAdapters = @($beforeAdapterList.Rows)
    $afterAdapters = @($afterAdapterList.Rows)
    $beforeRoutes = @((Get-B5Rows $Before 'DefaultRoutes').Rows)
    $afterRoutes = @((Get-B5Rows $After 'DefaultRoutes').Rows)

    # --- 1) 既定経路（キー: InterfaceIndex） ---
    # 検証を通過した行だけを照合に使い、不正な行は 1 行ごとに Indeterminate とする。
    $beforeRouteIndex = Get-B5RouteIndex $beforeRoutes
    $afterRouteIndex = Get-B5RouteIndex $afterRoutes
    $beforeRouteMap = $beforeRouteIndex.Map
    $afterRouteMap = $afterRouteIndex.Map
    if ($beforeRoutes.Count -eq 0 -or $afterRoutes.Count -eq 0) {
        $items += New-B5Item 'DefaultRoutes' '(経路リスト)' 'Indeterminate' 'どちらか一方のスナップショットで既定経路リストが空、または配列として記録されていません — 取得が成功した保証ができません（空リストは一致の証拠にしないため）、経路比較をスキップしました。'
    }
    else {
        foreach ($issue in $beforeRouteIndex.Issues) {
            $items += New-B5Item 'DefaultRoutes' '(無効な経路行)' 'Indeterminate' "Before スナップショットに無効な既定経路行があります ($issue) — 比較の証拠にしません。"
        }
        foreach ($issue in $afterRouteIndex.Issues) {
            $items += New-B5Item 'DefaultRoutes' '(無効な経路行)' 'Indeterminate' "After スナップショットに無効な既定経路行があります ($issue) — 比較の証拠にしません。"
        }

        foreach ($k in (Get-B5SortedKeys @($beforeRouteMap.Keys) @($afterRouteMap.Keys))) {
            $bl = @()
            $al = @()
            if ($beforeRouteMap.ContainsKey($k)) { $bl = @($beforeRouteMap[$k]) }
            if ($afterRouteMap.ContainsKey($k)) { $al = @($afterRouteMap[$k]) }

            if ($bl.Count -gt 1 -or $al.Count -gt 1) {
                $items += New-B5Item 'DefaultRoutes' "IfIndex $k" 'Indeterminate' ("同一 InterfaceIndex の既定経路が複数あります (Before $($bl.Count) 件 / After $($al.Count) 件) — 証拠が曖昧なため判定できません。")
                continue
            }
            # 同じ InterfaceIndex の無効行があると、どの行が正しい記録か決められない。
            # 片側にしかない行は、相手側にキー不明の無効行があれば追加・削除とも言えない。
            if ($beforeRouteIndex.InvalidKeys.ContainsKey($k) -or $afterRouteIndex.InvalidKeys.ContainsKey($k) -or
                ($bl.Count -eq 0 -and $beforeRouteIndex.Unattributed) -or ($al.Count -eq 0 -and $afterRouteIndex.Unattributed)) {
                $items += New-B5Item 'DefaultRoutes' "IfIndex $k" 'Indeterminate' '同じ InterfaceIndex、または InterfaceIndex 不明の無効な経路行があります — 変化かデータの破損か判定できません。'
                continue
            }
            if ($bl.Count -eq 0) {
                $items += New-B5Item 'DefaultRoutes' "IfIndex $k" 'Changed' ("既定経路が After スナップショットにのみ存在します（追加）: NextHop $(Format-B5Value (Get-B5PropertyValue $al[0] 'NextHop'))")
                continue
            }
            if ($al.Count -eq 0) {
                $items += New-B5Item 'DefaultRoutes' "IfIndex $k" 'Changed' ("既定経路が Before スナップショットにのみ存在します（削除）: NextHop $(Format-B5Value (Get-B5PropertyValue $bl[0] 'NextHop'))")
                continue
            }

            $br = $bl[0]
            $ar = $al[0]
            $brStatus = $br.MetricStatus
            $arStatus = $ar.MetricStatus
            if ($brStatus -ne 'Ok' -or $arStatus -ne 'Ok') {
                # MetricStatus が Ok 以外の行はメトリクスの完全な証拠がない → 一致にしない。
                # ただし NextHop の変化は確認できるため、変化が確認できる場合は Changed とする。
                $brHop = Get-B5PropertyValue $br 'NextHop'
                $arHop = Get-B5PropertyValue $ar 'NextHop'
                if (-not (Test-B5ScalarEqual $brHop $arHop)) {
                    $items += New-B5Item 'DefaultRoutes' "IfIndex $k" 'Changed' ("NextHop: $(Format-B5Value $brHop) → $(Format-B5Value $arHop)（MetricStatus が Ok ではないためメトリクスの完全な証拠はありません: Before=$brStatus / After=$arStatus）")
                }
                else {
                    $items += New-B5Item 'DefaultRoutes' "IfIndex $k" 'Indeterminate' ("MetricStatus が Ok ではありません (Before=$brStatus / After=$arStatus) — メトリクスの完全な証拠がないため一致とはみなしません。")
                }
                continue
            }
            $diffs = @()
            foreach ($field in @('NextHop', 'RouteMetric', 'InterfaceMetric', 'TotalMetric', 'MetricStatus')) {
                if (-not (Test-B5ScalarEqual (Get-B5PropertyValue $br $field) (Get-B5PropertyValue $ar $field))) {
                    $diffs += ("{0}: {1} → {2}" -f $field, (Format-B5Value (Get-B5PropertyValue $br $field)), (Format-B5Value (Get-B5PropertyValue $ar $field)))
                }
            }
            if ($diffs.Count -eq 0) {
                $items += New-B5Item 'DefaultRoutes' "IfIndex $k" 'Unchanged' '比較した項目はすべて一致（NextHop / RouteMetric / InterfaceMetric / TotalMetric / MetricStatus）。'
            }
            else {
                $items += New-B5Item 'DefaultRoutes' "IfIndex $k" 'Changed' ($diffs -join ' / ')
            }
        }
    }

    # --- 2) アダプター構成項目 + 3) DNS（キー: IfIndex） ---

    # IPv4 の証拠有効性: 片側でも非 null の IPv4 が 1 件あれば、個々の null は有効な「なし」。
    # どちらかの側がすべて null ならクエリ失敗と区別できない → IPv4/PrefixLength は Indeterminate。
    $ipv4EvidenceBefore = $false
    foreach ($row in $beforeAdapters) {
        $v = Get-B5PropertyValue $row 'IPv4'
        if ($null -ne $v -and ([string]$v).Trim().Length -gt 0) { $ipv4EvidenceBefore = $true }
    }
    $ipv4EvidenceAfter = $false
    foreach ($row in $afterAdapters) {
        $v = Get-B5PropertyValue $row 'IPv4'
        if ($null -ne $v -and ([string]$v).Trim().Length -gt 0) { $ipv4EvidenceAfter = $true }
    }
    $ipv4Comparable = $ipv4EvidenceBefore -and $ipv4EvidenceAfter

    # HasDefaultRoute / DefaultGateway は経路リストから派生 → 検証を通過した経路行が
    # どちらかの側に 1 件もなければ比較しない（無効行のみは証拠にならない）。
    $routeEvidenceValid = ($beforeRouteMap.Count -gt 0 -and $afterRouteMap.Count -gt 0)

    # アダプター行を IfIndex で索引（IfIndex が不正な行・同一スナップショット内重複は曖昧として扱う）。
    $beforeAdapterMap = @{}
    $afterAdapterMap = @{}
    $beforeUnkeyed = @()
    $afterUnkeyed = @()
    foreach ($row in $beforeAdapters) {
        $k = Get-B5RowKey $row 'IfIndex'
        if ($null -eq $k) { $beforeUnkeyed += $row; continue }
        if (-not $beforeAdapterMap.ContainsKey($k)) { $beforeAdapterMap[$k] = @() }
        $beforeAdapterMap[$k] = @($beforeAdapterMap[$k]) + @($row)
    }
    foreach ($row in $afterAdapters) {
        $k = Get-B5RowKey $row 'IfIndex'
        if ($null -eq $k) { $afterUnkeyed += $row; continue }
        if (-not $afterAdapterMap.ContainsKey($k)) { $afterAdapterMap[$k] = @() }
        $afterAdapterMap[$k] = @($afterAdapterMap[$k]) + @($row)
    }
    foreach ($row in $beforeUnkeyed) {
        $items += New-B5Item 'Adapters' '(IfIndex 不正)' 'Indeterminate' "Before スナップショットに有効な IfIndex のないアダプター行があります (Name '$(Format-B5Value (Get-B5PropertyValue $row 'Name'))') — 照合できません。"
    }
    foreach ($row in $afterUnkeyed) {
        $items += New-B5Item 'Adapters' '(IfIndex 不正)' 'Indeterminate' "After スナップショットに有効な IfIndex のないアダプター行があります (Name '$(Format-B5Value (Get-B5PropertyValue $row 'Name'))') — 照合できません。"
    }

    if (-not $beforeAdapterList.Recorded -or -not $afterAdapterList.Recorded) {
        $items += New-B5Item 'Adapters' '(アダプターリスト)' 'Indeterminate' 'どちらか一方のスナップショットにアダプター一覧が配列として記録されていません — 比較できません。'
    }
    elseif ($beforeAdapters.Count -eq 0 -and $afterAdapters.Count -eq 0) {
        $items += New-B5Item 'Adapters' '(アダプターリスト)' 'Indeterminate' 'どちらのスナップショットにもアダプターが記録されていません — 取得が成功した保証ができません。'
    }
    else {
        foreach ($k in (Get-B5SortedKeys @($beforeAdapterMap.Keys) @($afterAdapterMap.Keys))) {
            $bl = @()
            $al = @()
            if ($beforeAdapterMap.ContainsKey($k)) { $bl = @($beforeAdapterMap[$k]) }
            if ($afterAdapterMap.ContainsKey($k)) { $al = @($afterAdapterMap[$k]) }

            if ($bl.Count -gt 1 -or $al.Count -gt 1) {
                $items += New-B5Item 'Adapters' "IfIndex $k" 'Indeterminate' ("同一 IfIndex のアダプター行が複数あります (Before $($bl.Count) 件 / After $($al.Count) 件) — 証拠が曖昧なため判定できません。")
                continue
            }

            if ($bl.Count -eq 0 -or $al.Count -eq 0) {
                # 存在変更: Get-NetAdapter は SilentlyContinue なし → JSON にある = 列挙成功。
                # 一方にのみ存在するのは実際の変化として Changed。DNS は証拠欠落 → Indeterminate。
                $only = if ($bl.Count -eq 0) { 'After' } else { 'Before' }
                $row = if ($bl.Count -eq 0) { $al[0] } else { $bl[0] }
                $missingSideUnkeyed = if ($bl.Count -eq 0) { $beforeUnkeyed } else { $afterUnkeyed }
                if (@($missingSideUnkeyed).Count -gt 0) {
                    $items += New-B5Item 'Adapters' "IfIndex $k" 'Indeterminate' "アダプターが $only スナップショットにのみ見つかりましたが、相手側に IfIndex の不正な行があります — 存在の変化かデータの破損か判定できません。"
                }
                else {
                    $items += New-B5Item 'Adapters' "IfIndex $k" 'Changed' ("アダプターが $only スナップショットにのみ存在します（Name '$(Format-B5Value (Get-B5PropertyValue $row 'Name'))'）— 存在の変化です。構成項目は比較できません。")
                }
                $items += New-B5Item 'Dns' "IfIndex $k / DNS IPv4" 'Indeterminate' "アダプターが $only スナップショットにのみ存在します — DNS サーバーの証拠が欠落しています。"
                $items += New-B5Item 'Dns' "IfIndex $k / DNS IPv6" 'Indeterminate' "アダプターが $only スナップショットにのみ存在します — DNS サーバーの証拠が欠落しています。"
                continue
            }

            $b = $bl[0]
            $a = $al[0]
            $groups = @()

            # 採取側が必ず書き出す項目の欠落や矛盾があれば、値が両側で同じでも一致の根拠にしない。
            $adapterFieldIssues = @(
                Get-B5AdapterIssues $b $beforeRouteIndex | ForEach-Object { "Before: $_" }
                Get-B5AdapterIssues $a $afterRouteIndex | ForEach-Object { "After: $_" }
            )

            # Status
            if (Test-B5ScalarEqual (Get-B5PropertyValue $b 'Status') (Get-B5PropertyValue $a 'Status')) {
                $groups += @{ Verdict = 'Unchanged'; Text = '' }
            }
            else {
                $groups += @{ Verdict = 'Changed'; Text = ("Status: {0} → {1}" -f (Format-B5Value (Get-B5PropertyValue $b 'Status')), (Format-B5Value (Get-B5PropertyValue $a 'Status'))) }
            }

            # LinkSpeed / LinkSpeedMbps
            $lsB = Get-B5PropertyValue $b 'LinkSpeed'
            $lsA = Get-B5PropertyValue $a 'LinkSpeed'
            $lmB = Get-B5PropertyValue $b 'LinkSpeedMbps'
            $lmA = Get-B5PropertyValue $a 'LinkSpeedMbps'
            if ((Test-B5ScalarEqual $lsB $lsA) -and (Test-B5ScalarEqual $lmB $lmA)) {
                $groups += @{ Verdict = 'Unchanged'; Text = '' }
            }
            else {
                $groups += @{ Verdict = 'Changed'; Text = ("LinkSpeed: {0} → {1} (LinkSpeedMbps: {2} → {3})" -f (Format-B5Value $lsB), (Format-B5Value $lsA), (Format-B5Value $lmB), (Format-B5Value $lmA)) }
            }

            # IPv4 / PrefixLength（証拠が欠落している側では比較しない）
            if (-not $ipv4Comparable) {
                $groups += @{ Verdict = 'Indeterminate'; Text = 'IPv4/PrefixLength: 判定不能 — どちらか一方のスナップショットで IPv4 の取得証拠がありません（クエリ失敗とアドレス未割り当てを区別できない）。' }
            }
            else {
                $ipB = Split-B5CsvList (Get-B5PropertyValue $b 'IPv4')
                $ipA = Split-B5CsvList (Get-B5PropertyValue $a 'IPv4')
                $plB = Get-B5PropertyValue $b 'PrefixLength'
                $plA = Get-B5PropertyValue $a 'PrefixLength'
                $ipText = ''
                if (-not (Compare-B5UnorderedStringList $ipB $ipA)) {
                    $ipText = "IPv4: $(Format-B5Value $ipB) → $(Format-B5Value $ipA)"
                }
                $plText = ''
                if (-not (Test-B5ScalarEqual $plB $plA)) {
                    $plText = "PrefixLength: $(Format-B5Value $plB) → $(Format-B5Value $plA)"
                }
                if ($ipText.Length -eq 0 -and $plText.Length -eq 0) {
                    $groups += @{ Verdict = 'Unchanged'; Text = '' }
                }
                else {
                    $text = $ipText
                    if ($plText.Length -gt 0) {
                        if ($text.Length -gt 0) { $text += ' / ' }
                        $text += $plText
                    }
                    $groups += @{ Verdict = 'Changed'; Text = $text }
                }
            }

            # HasDefaultRoute / DefaultGateway（経路リストが空側では比較しない）
            if (-not $routeEvidenceValid) {
                $groups += @{ Verdict = 'Indeterminate'; Text = 'DefaultGateway/HasDefaultRoute: 判定不能 — どちらか一方のスナップショットに有効な既定経路行がありません（取得失敗と既定経路なしを区別できない）。' }
            }
            else {
                $hrB = Get-B5PropertyValue $b 'HasDefaultRoute'
                $hrA = Get-B5PropertyValue $a 'HasDefaultRoute'
                $gwB = Get-B5PropertyValue $b 'DefaultGateway'
                $gwA = Get-B5PropertyValue $a 'DefaultGateway'
                if ((Test-B5ScalarEqual $hrB $hrA) -and (Test-B5ScalarEqual $gwB $gwA)) {
                    $groups += @{ Verdict = 'Unchanged'; Text = '' }
                }
                else {
                    $groups += @{ Verdict = 'Changed'; Text = ("HasDefaultRoute: {0} → {1} / DefaultGateway: {2} → {3}" -f (Format-B5Value $hrB), (Format-B5Value $hrA), (Format-B5Value $gwB), (Format-B5Value $gwA)) }
                }
            }

            # IPv6 / IPv6Status（QueryFailed 側は取得失敗の証拠 → 一致にしない）
            $v6StatusB = Get-B5PropertyValue $b 'IPv6Status'
            $v6StatusA = Get-B5PropertyValue $a 'IPv6Status'
            if ([string]$v6StatusB -eq 'QueryFailed' -or [string]$v6StatusA -eq 'QueryFailed') {
                $groups += @{ Verdict = 'Indeterminate'; Text = "IPv6: 判定不能 — どちらか一方のスナップショットで IPv6 アドレス取得が失敗しています (IPv6Status Before=$v6StatusB / After=$v6StatusA)。" }
            }
            else {
                $v6B = New-B5StringList (Get-B5PropertyValue $b 'IPv6')
                $v6A = New-B5StringList (Get-B5PropertyValue $a 'IPv6')
                if (-not (Test-B5ScalarEqual $v6StatusB $v6StatusA) -or -not (Compare-B5UnorderedStringList $v6B $v6A)) {
                    $v6Text = ''
                    if (-not (Test-B5ScalarEqual $v6StatusB $v6StatusA)) {
                        $v6Text = "IPv6Status: $(Format-B5Value $v6StatusB) → $(Format-B5Value $v6StatusA)"
                    }
                    if (-not (Compare-B5UnorderedStringList $v6B $v6A)) {
                        if ($v6Text.Length -gt 0) { $v6Text += ' / ' }
                        $v6Text += "IPv6: $(Format-B5Value $v6B) → $(Format-B5Value $v6A)"
                    }
                    $groups += @{ Verdict = 'Changed'; Text = $v6Text }
                }
                else {
                    $groups += @{ Verdict = 'Unchanged'; Text = '' }
                }
            }

            # 項目判定: Changed > Indeterminate > Unchanged（H4 と同じ慣例）。
            # ただし比較対象プロパティの欠落・破損がある場合、グループ結果に関わらず
            # Indeterminate を強制する（「比較した値がすべて一致」は一致の証拠にならない）。
            $verdicts = @($groups | ForEach-Object { $_.Verdict })
            if ($adapterFieldIssues.Count -gt 0) {
                $verdict = 'Indeterminate'
                $detail = "アダプターの証拠が不完全です ($($adapterFieldIssues -join '; ')) — 一致とはみなしません。"
            }
            else {
                if ($verdicts -contains 'Changed') { $verdict = 'Changed' }
                elseif ($verdicts -contains 'Indeterminate') { $verdict = 'Indeterminate' }
                else { $verdict = 'Unchanged' }
                $detail = @($groups | Where-Object { $_.Text.Length -gt 0 } | ForEach-Object { $_.Text }) -join ' / '
                if ($detail.Length -eq 0) { $detail = '比較した項目はすべて一致。' }
            }
            $items += New-B5Item 'Adapters' "IfIndex $k" $verdict $detail

            # --- DNS（IPv4 / IPv6 — 順序は照会優先順位のまま厳密比較） ---
            foreach ($family in @('IPv4', 'IPv6')) {
                $dnsIssues = @(
                    Get-B5DnsIssue $b $family | ForEach-Object { "Before: $_" }
                    Get-B5DnsIssue $a $family | ForEach-Object { "After: $_" }
                )
                if ($dnsIssues.Count -gt 0) {
                    $items += New-B5Item 'Dns' "IfIndex $k / DNS $family" 'Indeterminate' "DNS $family の証拠を比較に使えません ($($dnsIssues -join '; ')) — 一致として数えません。"
                    continue
                }
                $stB = $b."Dns${family}Status"
                $stA = $a."Dns${family}Status"
                $srvB = $b."Dns$family"
                $srvA = $a."Dns$family"
                if (-not (Test-B5ScalarEqual $stB $stA)) {
                    $items += New-B5Item 'Dns' "IfIndex $k / DNS $family" 'Changed' "DNS $family の取得状態: $stB → $stA"
                    continue
                }
                if (-not (Compare-B5OrderedStringList $srvB $srvA)) {
                    $items += New-B5Item 'Dns' "IfIndex $k / DNS $family" 'Changed' "DNS $family サーバー（順序 = 照会優先順位）: $(Format-B5Value $srvB) → $(Format-B5Value $srvA)"
                }
                else {
                    $items += New-B5Item 'Dns' "IfIndex $k / DNS $family" 'Unchanged' "DNS $family サーバー（順序含む）が一致: $(Format-B5Value $srvB)"
                }
            }
        }
    }

    return (New-B5Result $items)
}