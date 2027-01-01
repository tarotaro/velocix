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
      - SampleIntervalSec（カウンター計測間隔 — カウンターは比較対象外）
      - アダプターの Name / MacAddress / Description / PhysicalMediaType / Virtual /
        HwInterface / Connector（表示名・ハードウェア文脈 — 安定識別子は IfIndex）
      - Candidate / ExcludedReason（収集側の派生判定）
      - CounterSource / SentDeltaBytes / ReceivedDeltaBytes（トラフィックカウンター — 対象外）
      - 既定経路の DestinationPrefix（クエリが 0.0.0.0/0 に固定）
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

    終了コードや B5 合否はここでは扱わない（CLI 側の責務）。

    作成: Qwen4-mac / 2027-01-02 (VELO-318)
    エンコーディング: UTF-8 (BOM 付き) / LF — 日本語 Windows の PowerShell 5.1 で必要。
#>

# --- 内部ヘルパー（B5 プレフィックス — 他のライブラリとの衝突を避ける） ---

function Get-B5PropertyValue {
    <# プロパティ存在確認付きの安全な値取得。不存在なら $null。StrictMode 非依存。 #>
    param([object]$InputObject, [string]$Name)
    if ($null -eq $InputObject) { return $null }
    $prop = $InputObject.PSObject.Properties[$Name]
    if ($null -eq $prop) { return $null }
    return $prop.Value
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
    $beforeName = [string](Get-B5PropertyValue $Before 'ComputerName')
    $afterName = [string](Get-B5PropertyValue $After 'ComputerName')
    if ([string]::IsNullOrWhiteSpace($beforeName) -or [string]::IsNullOrWhiteSpace($afterName)) {
        $items += New-B5Item 'Integrity' 'ComputerName' 'Indeterminate' 'どちらか一方のスナップショットに ComputerName がありません — 同一ホストか確認できないため、比較をすべてスキップしました。'
        return (New-B5Result $items)
    }
    if (-not [string]::Equals($beforeName, $afterName, [StringComparison]::OrdinalIgnoreCase)) {
        $items += New-B5Item 'Integrity' 'ComputerName' 'Indeterminate' ("2 件のスナップショットの ComputerName が異なります (Before='$beforeName' / After='$afterName') — 同一ホストか確認できないため、比較をすべてスキップしました。")
        return (New-B5Result $items)
    }

    $beforeWifi = Get-B5PropertyValue $Before 'IncludeWifi'
    $afterWifi = Get-B5PropertyValue $After 'IncludeWifi'
    if ($null -eq $beforeWifi -or $null -eq $afterWifi) {
        $items += New-B5Item 'Integrity' 'IncludeWifi' 'Indeterminate' '収集パラメター IncludeWifi がどちらか一方に記録されていません — 収集条件の同一性を確認できないため、比較をすべてスキップしました。'
        return (New-B5Result $items)
    }
    if (-not (Test-B5ScalarEqual $beforeWifi $afterWifi)) {
        $items += New-B5Item 'Integrity' 'IncludeWifi' 'Indeterminate' ("収集パラメターが異なります (IncludeWifi Before=$beforeWifi / After=$afterWifi) — アダプター集合を直接比較できないため、比較をすべてスキップしました。")
        return (New-B5Result $items)
    }

    $beforeAdapters = @(Get-B5PropertyValue $Before 'Adapters' | Where-Object { $null -ne $_ })
    $afterAdapters = @(Get-B5PropertyValue $After 'Adapters' | Where-Object { $null -ne $_ })
    $beforeRoutes = @(Get-B5PropertyValue $Before 'DefaultRoutes' | Where-Object { $null -ne $_ })
    $afterRoutes = @(Get-B5PropertyValue $After 'DefaultRoutes' | Where-Object { $null -ne $_ })

    # --- 1) 既定経路（キー: InterfaceIndex） ---
    if ($beforeRoutes.Count -eq 0 -or $afterRoutes.Count -eq 0) {
        $items += New-B5Item 'DefaultRoutes' '(経路リスト)' 'Indeterminate' 'どちらか一方のスナップショットで既定経路リストが空です — 取得が成功した保証ができません（空リストは一致の証拠にしないため）、経路比較をスキップしました。'
    }
    else {
        $beforeRouteMap = @{}
        foreach ($r in $beforeRoutes) {
            $k = [string](Get-B5PropertyValue $r 'InterfaceIndex')
            if (-not $beforeRouteMap.ContainsKey($k)) { $beforeRouteMap[$k] = @() }
            $beforeRouteMap[$k] = @($beforeRouteMap[$k]) + @($r)
        }
        $afterRouteMap = @{}
        foreach ($r in $afterRoutes) {
            $k = [string](Get-B5PropertyValue $r 'InterfaceIndex')
            if (-not $afterRouteMap.ContainsKey($k)) { $afterRouteMap[$k] = @() }
            $afterRouteMap[$k] = @($afterRouteMap[$k]) + @($r)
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

    # HasDefaultRoute / DefaultGateway は経路リストから派生 → 経路リストが空側では比較しない。
    $routeEvidenceValid = ($beforeRoutes.Count -gt 0 -and $afterRoutes.Count -gt 0)

    # アダプター行を IfIndex で索引（IfIndex 欠落行・同一スナップショット内重複は曖昧として扱う）。
    $beforeAdapterMap = @{}
    $afterAdapterMap = @{}
    $beforeUnkeyed = @()
    $afterUnkeyed = @()
    foreach ($row in $beforeAdapters) {
        $k = [string](Get-B5PropertyValue $row 'IfIndex')
        if ($k.Trim().Length -eq 0) { $beforeUnkeyed += $row; continue }
        if (-not $beforeAdapterMap.ContainsKey($k)) { $beforeAdapterMap[$k] = @() }
        $beforeAdapterMap[$k] = @($beforeAdapterMap[$k]) + @($row)
    }
    foreach ($row in $afterAdapters) {
        $k = [string](Get-B5PropertyValue $row 'IfIndex')
        if ($k.Trim().Length -eq 0) { $afterUnkeyed += $row; continue }
        if (-not $afterAdapterMap.ContainsKey($k)) { $afterAdapterMap[$k] = @() }
        $afterAdapterMap[$k] = @($afterAdapterMap[$k]) + @($row)
    }
    foreach ($row in $beforeUnkeyed) {
        $items += New-B5Item 'Adapters' '(IfIndex 欠落)' 'Indeterminate' "Before スナップショットに IfIndex のないアダプター行があります (Name '$(Format-B5Value (Get-B5PropertyValue $row 'Name'))') — 照合できません。"
    }
    foreach ($row in $afterUnkeyed) {
        $items += New-B5Item 'Adapters' '(IfIndex 欠落)' 'Indeterminate' "After スナップショットに IfIndex のないアダプター行があります (Name '$(Format-B5Value (Get-B5PropertyValue $row 'Name'))') — 照合できません。"
    }

    if ($beforeAdapters.Count -eq 0 -and $afterAdapters.Count -eq 0) {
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
                $items += New-B5Item 'Adapters' "IfIndex $k" 'Changed' ("アダプターが $only スナップショットにのみ存在します（Name '$(Format-B5Value (Get-B5PropertyValue $row 'Name'))'）— 存在の変化です。構成項目は比較できません。")
                $items += New-B5Item 'Dns' "IfIndex $k / DNS IPv4" 'Indeterminate' "アダプターが $only スナップショットにのみ存在します — DNS サーバーの証拠が欠落しています。"
                $items += New-B5Item 'Dns' "IfIndex $k / DNS IPv6" 'Indeterminate' "アダプターが $only スナップショットにのみ存在します — DNS サーバーの証拠が欠落しています。"
                continue
            }

            $b = $bl[0]
            $a = $al[0]
            $groups = @()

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
                $groups += @{ Verdict = 'Indeterminate'; Text = 'DefaultGateway/HasDefaultRoute: 判定不能 — どちらか一方のスナップショットで既定経路リストが空です（取得失敗と既定経路なしを区別できない）。' }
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
                $groups += @{ Verdict = 'Indeterminate'; Text = 'IPv6: 判定不能 — どちらか一方のスナップショットで IPv6 アドレス取得が失敗しています (IPv6Status Before=$v6StatusB / After=$v6StatusA)。' }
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

            # 項目判定: Changed > Indeterminate > Unchanged（H4 と同じ慣例）
            $verdicts = @($groups | ForEach-Object { $_.Verdict })
            if ($verdicts -contains 'Changed') { $verdict = 'Changed' }
            elseif ($verdicts -contains 'Indeterminate') { $verdict = 'Indeterminate' }
            else { $verdict = 'Unchanged' }
            $detail = @($groups | Where-Object { $_.Text.Length -gt 0 } | ForEach-Object { $_.Text }) -join ' / '
            if ($detail.Length -eq 0) { $detail = '比較した項目はすべて一致。' }
            $items += New-B5Item 'Adapters' "IfIndex $k" $verdict $detail

            # --- DNS（IPv4 / IPv6 — 順序は照会優先順位のまま厳密比較） ---
            foreach ($family in @('IPv4', 'IPv6')) {
                $stB = Get-B5PropertyValue $b "Dns${family}Status"
                $stA = Get-B5PropertyValue $a "Dns${family}Status"
                $srvB = Get-B5PropertyValue $b "Dns$family"
                $srvA = Get-B5PropertyValue $a "Dns$family"
                if ($null -eq $stB -or $null -eq $stA -or ([string]$stB).Length -eq 0 -or ([string]$stA).Length -eq 0) {
                    $items += New-B5Item 'Dns' "IfIndex $k / DNS $family" 'Indeterminate' "DNS $family の取得状態が記録されていません — 証拠が欠落しています。"
                    continue
                }
                if ([string]$stB -eq 'QueryFailed' -or [string]$stA -eq 'QueryFailed' -or [string]$stB -eq 'Ambiguous' -or [string]$stA -eq 'Ambiguous') {
                    $items += New-B5Item 'Dns' "IfIndex $k / DNS $family" 'Indeterminate' "DNS $family の取得が失敗または曖昧です (Status Before=$stB / After=$stA) — 一致として数えません。"
                    continue
                }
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