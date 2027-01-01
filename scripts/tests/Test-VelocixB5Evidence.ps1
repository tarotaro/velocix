<#
.SYNOPSIS
    VELOCIX — B5 証拠比較（lib/VelocixB5Evidence.ps1）の合成回帰テスト（VELO-318）

.DESCRIPTION
    nic-inventory.ps1 -OutputDir が保存する JSON と同じ形（ConvertTo-Json /
    ConvertFrom-Json の往復を経由）の合成データで、Compare-NicInventoryEvidence を検証する:
      - 同一内容 → 全項目 Unchanged（GeneratedAt の違いは無視されること）
      - 実差分（既定経路の NextHop / メトリクス、ルートの追加・削除）→ Changed
      - DNS サーバーの順序変化 → Changed（順序は照会優先順位）
      - DNS の取得失敗・曖昧（QueryFailed / Ambiguous）→ Indeterminate（一致にしない）
      - 取得失敗・データ欠落・曖昧な重複・空の既定経路リスト → Indeterminate
      - アダプターが一方にのみ存在 → Adapters Changed + DNS 2 件 Indeterminate
      - 行順の入れ替わり / トラフィックカウンター / 表示名の差 → 無視（Unchanged）
      - ComputerName / IncludeWifi の不一致・欠落 → Integrity Indeterminate で全スキップ
      - CLI（compare-nic-inventory.ps1）の終了コード: 0 / 1 / 2

    ネットワーク設定の変更・サービス操作・実測は行わない。合成データのみ。
    B5 の実機受入の代わりにはならない（docs/ACCEPTANCE_RUNBOOK.md セクション 6）。

.EXAMPLE
    pwsh -File scripts/tests/Test-VelocixB5Evidence.ps1 -Verbose

.NOTES
    終了コード: 0 = 全パス / 1 = 失敗あり。
    エンコーディング: UTF-8 (BOM 付き) / LF — 日本語 Windows の PowerShell 5.1 で必要。

    作成: Qwen4-mac / 2027-01-02 (VELO-318)
#>

[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot '../lib/VelocixB5Evidence.ps1')

$script:Pass = 0
$script:Fail = 0

function Assert-True {
    param([bool]$Condition, [string]$Name)
    if ($Condition) {
        $script:Pass++
        Write-Verbose "PASS: $Name"
    }
    else {
        $script:Fail++
        Write-Host "FAIL: $Name" -ForegroundColor Red
    }
}

function Assert-Equal {
    param($Expected, $Actual, [string]$Name)
    $eq = ($null -eq $Expected -and $null -eq $Actual) -or
        ($null -ne $Expected -and $null -ne $Actual -and $Expected -eq $Actual)
    Assert-True $eq "$Name (期待: '$Expected' / 実際: '$Actual')"
}

function Get-B5TestItem {
    param($Result, [string]$Domain, [string]$Key)
    return @($Result.Items | Where-Object { $_.Domain -eq $Domain -and $_.Key -eq $Key })
}

function New-B5TestAdapter {
    param([hashtable]$Overrides = @{})
    $row = [PSCustomObject]@{
        Name               = 'Ethernet'
        IfIndex            = 11
        Description        = 'Intel(R) Ethernet'
        MacAddress         = 'AA-BB-CC-DD-EE-FF'
        Status             = 'Up'
        LinkSpeed          = '2.5 Gbps'
        LinkSpeedMbps      = 2500000000
        PhysicalMediaType  = '802.3'
        Virtual            = $false
        HwInterface        = '{00000000-0000-0000-0000-000000000000}'
        Connector          = 'RJ45'
        IPv4               = '192.168.1.10'
        PrefixLength       = 24
        HasDefaultRoute    = $true
        DefaultGateway     = '192.168.1.1'
        Candidate          = $true
        ExcludedReason     = ''
        IPv6               = @('fe80::1111:2222:3333:4444/64')
        IPv6Status         = 'Assigned'
        CounterSource      = 'Get-Counter'
        SentDeltaBytes     = 1000
        ReceivedDeltaBytes = 2000
        DnsIPv4            = @('192.168.1.1')
        DnsIPv4Status      = 'Configured'
        DnsIPv6            = @('fe80::1')
        DnsIPv6Status      = 'Configured'
    }
    foreach ($key in $Overrides.Keys) {
        $row.PSObject.Properties[$key].Value = $Overrides[$key]
    }
    return $row
}

function New-B5TestRoute {
    param([hashtable]$Overrides = @{})
    $row = [PSCustomObject]@{
        DestinationPrefix = '0.0.0.0/0'
        NextHop           = '192.168.1.1'
        InterfaceIndex    = 11
        InterfaceAlias    = 'Ethernet'
        RouteMetric       = 10
        InterfaceMetric   = 20
        TotalMetric       = 30
        MetricStatus      = 'Ok'
    }
    foreach ($key in $Overrides.Keys) {
        $row.PSObject.Properties[$key].Value = $Overrides[$key]
    }
    return $row
}

function New-B5TestReport {
    param(
        [object[]]$Adapters = @(),
        [object[]]$DefaultRoutes = @(),
        [hashtable]$Overrides = @{}
    )
    $report = [PSCustomObject]@{
        GeneratedAt       = '2027-01-02T00:00:00+09:00'
        ComputerName      = 'TEST-PC'
        IncludeWifi       = $true
        SampleIntervalSec = 5
        Summary           = [PSCustomObject]@{ TotalAdapters = @($Adapters).Count }
        Adapters          = @($Adapters)
        DefaultRoutes     = @($DefaultRoutes)
        Tailscale         = [PSCustomObject]@{ AdapterCount = 0 }
    }
    foreach ($key in $Overrides.Keys) {
        $report.PSObject.Properties[$key].Value = $Overrides[$key]
    }
    return $report
}

function Convert-B5TestThroughJson {
    <# 実 JSON 証拠と同じ形に往復させる（配列・null の挙動を再現）。 #>
    param($Report)
    $json = $Report | ConvertTo-Json -Depth 10
    return $json | ConvertFrom-Json
}

function New-B5StandardPair {
    <# 同一内容の before / after を作る（after だけ GeneratedAt が違う）。
       引数のオーバーライドは after 側の指定アダプター / ルートにだけ適用する。 #>
    param(
        [hashtable]$AfterAdapter11 = @{},
        [hashtable]$AfterAdapter12 = @{},
        [hashtable]$AfterRoute11 = @{},
        [hashtable]$AfterRoute12 = @{}
    )
    $beforeAdapters = @(
        (New-B5TestAdapter),
        (New-B5TestAdapter @{
            IfIndex        = 12
            Name           = 'Wi-Fi'
            IPv4           = '192.168.2.20'
            PrefixLength   = 24
            HasDefaultRoute = $false
            DefaultGateway = $null
            IPv6           = @('fe80::aaaa:bbbb:cccc:dddd/64')
            DnsIPv4        = @('192.168.2.1', '8.8.8.8')
        })
    )
    $beforeRoutes = @(
        (New-B5TestRoute),
        (New-B5TestRoute @{
            InterfaceIndex  = 12
            NextHop         = '192.168.2.1'
            InterfaceAlias  = 'Wi-Fi'
            TotalMetric     = 40
        })
    )
    $afterAdapters = @(
        (New-B5TestAdapter $AfterAdapter11),
        (New-B5TestAdapter @{
            IfIndex        = 12
            Name           = 'Wi-Fi'
            IPv4           = '192.168.2.20'
            PrefixLength   = 24
            HasDefaultRoute = $false
            DefaultGateway = $null
            IPv6           = @('fe80::aaaa:bbbb:cccc:dddd/64')
            DnsIPv4        = @('192.168.2.1', '8.8.8.8')
        })
    )
    foreach ($key in $AfterAdapter12.Keys) {
        $afterAdapters[1].PSObject.Properties[$key].Value = $AfterAdapter12[$key]
    }
    $afterRoutes = @(
        (New-B5TestRoute $AfterRoute11),
        (New-B5TestRoute @{
            InterfaceIndex  = 12
            NextHop         = '192.168.2.1'
            InterfaceAlias  = 'Wi-Fi'
            TotalMetric     = 40
        })
    )
    foreach ($key in $AfterRoute12.Keys) {
        $afterRoutes[1].PSObject.Properties[$key].Value = $AfterRoute12[$key]
    }
    $before = Convert-B5TestThroughJson (New-B5TestReport -Adapters $beforeAdapters -DefaultRoutes $beforeRoutes)
    $after = Convert-B5TestThroughJson (New-B5TestReport -Adapters $afterAdapters -DefaultRoutes $afterRoutes -Overrides @{ GeneratedAt = '2027-01-02T01:00:00+09:00' })
    return @($before, $after)
}

# ---------------------------------------------------------------------------
# 1) 同一内容 → 全項目 Unchanged（GeneratedAt の違いは無視）
# ---------------------------------------------------------------------------
$pair = New-B5StandardPair
$r = Compare-NicInventoryEvidence -Before $pair[0] -After $pair[1]
Assert-Equal 0 $r.Summary.Changed '同一内容: Changed 0 件'
Assert-Equal 0 $r.Summary.Indeterminate '同一内容: Indeterminate 0 件'
Assert-Equal 8 $r.Summary.Unchanged '同一内容: 全 8 項目 Unchanged（経路 2 + アダプター 2 + DNS 4、GeneratedAt 無視）'
Assert-Equal 'Unchanged' (Get-B5TestItem $r 'DefaultRoutes' 'IfIndex 11')[0].Verdict '同一内容: 既定経路 IfIndex 11'
Assert-Equal 'Unchanged' (Get-B5TestItem $r 'Adapters' 'IfIndex 12')[0].Verdict '同一内容: アダプター IfIndex 12'
Assert-Equal 'Unchanged' (Get-B5TestItem $r 'Dns' 'IfIndex 11 / DNS IPv4')[0].Verdict '同一内容: DNS IPv4'

# ---------------------------------------------------------------------------
# 2) 実差分: 既定経路の NextHop / メトリクス変化 → Changed
# ---------------------------------------------------------------------------
$pair = New-B5StandardPair -AfterRoute11 @{ NextHop = '192.168.1.254'; TotalMetric = 35 }
$r = Compare-NicInventoryEvidence -Before $pair[0] -After $pair[1]
$item = (Get-B5TestItem $r 'DefaultRoutes' 'IfIndex 11')[0]
Assert-Equal 'Changed' $item.Verdict 'NextHop 変化: Changed'
Assert-True ($item.Detail -match 'NextHop') 'NextHop 変化: Detail に NextHop'
Assert-True ($item.Detail -match 'TotalMetric') 'NextHop 変化: Detail に TotalMetric（両差分）'

# ---------------------------------------------------------------------------
# 3) 既定経路の追加・削除 → Changed
# ---------------------------------------------------------------------------
$before = Convert-B5TestThroughJson (New-B5TestReport -Adapters @(
    (New-B5TestAdapter)
) -DefaultRoutes @(
    (New-B5TestRoute),
    (New-B5TestRoute @{ InterfaceIndex = 12; NextHop = '192.168.2.1'; TotalMetric = 40 })
))
$after = Convert-B5TestThroughJson (New-B5TestReport -Adapters @(
    (New-B5TestAdapter)
) -DefaultRoutes @(
    (New-B5TestRoute)
))
$r = Compare-NicInventoryEvidence -Before $before -After $after
$item = (Get-B5TestItem $r 'DefaultRoutes' 'IfIndex 12')[0]
Assert-Equal 'Changed' $item.Verdict 'ルート削除: Changed'
$r = Compare-NicInventoryEvidence -Before $after -After $before
$item = (Get-B5TestItem $r 'DefaultRoutes' 'IfIndex 12')[0]
Assert-Equal 'Changed' $item.Verdict 'ルート追加: Changed'

# ---------------------------------------------------------------------------
# 4) DNS サーバーの順序変化 → Changed（順序は照会優先順位）
# ---------------------------------------------------------------------------
$pair = New-B5StandardPair -AfterAdapter11 @{ DnsIPv4 = @('192.168.1.2', '192.168.1.1') }
$r = Compare-NicInventoryEvidence -Before $pair[0] -After $pair[1]
$item = (Get-B5TestItem $r 'Dns' 'IfIndex 11 / DNS IPv4')[0]
Assert-Equal 'Changed' $item.Verdict 'DNS 順序変化: Changed'

# IPv6 DNS の要素変更も Changed
$pair = New-B5StandardPair -AfterAdapter11 @{ DnsIPv6 = @('fe80::2') }
$r = Compare-NicInventoryEvidence -Before $pair[0] -After $pair[1]
$item = (Get-B5TestItem $r 'Dns' 'IfIndex 11 / DNS IPv6')[0]
Assert-Equal 'Changed' $item.Verdict 'DNS IPv6 要素変化: Changed'

# ---------------------------------------------------------------------------
# 5) DNS の取得失敗・曖昧 → Indeterminate（一致にしない）
# ---------------------------------------------------------------------------
$pair = New-B5StandardPair -AfterAdapter11 @{ DnsIPv4Status = 'QueryFailed'; DnsIPv4 = @() }
$r = Compare-NicInventoryEvidence -Before $pair[0] -After $pair[1]
$item = (Get-B5TestItem $r 'Dns' 'IfIndex 11 / DNS IPv4')[0]
Assert-Equal 'Indeterminate' $item.Verdict 'DNS QueryFailed: Indeterminate'

$pair = New-B5StandardPair -AfterAdapter11 @{ DnsIPv4Status = 'QueryFailed' }
$pair[1].Adapters[0].DnsIPv4Status = 'QueryFailed'
$r = Compare-NicInventoryEvidence -Before $pair[0] -After $pair[1]
$item = (Get-B5TestItem $r 'Dns' 'IfIndex 11 / DNS IPv4')[0]
Assert-Equal 'Indeterminate' $item.Verdict 'DNS 両側 QueryFailed: Indeterminate（一致にしない）'

$pair = New-B5StandardPair
$pair[0].Adapters[0].DnsIPv6Status = 'Ambiguous'
$pair[1].Adapters[0].DnsIPv6Status = 'Ambiguous'
$r = Compare-NicInventoryEvidence -Before $pair[0] -After $pair[1]
$item = (Get-B5TestItem $r 'Dns' 'IfIndex 11 / DNS IPv6')[0]
Assert-Equal 'Indeterminate' $item.Verdict 'DNS 両側 Ambiguous: Indeterminate'

# ---------------------------------------------------------------------------
# 6) DNS 状態の変化（NotReported ↔ Configured）→ Changed / 両側 NotReported → Unchanged
# ---------------------------------------------------------------------------
$pair = New-B5StandardPair -AfterAdapter11 @{ DnsIPv4Status = 'NotReported'; DnsIPv4 = @() }
$r = Compare-NicInventoryEvidence -Before $pair[0] -After $pair[1]
$item = (Get-B5TestItem $r 'Dns' 'IfIndex 11 / DNS IPv4')[0]
Assert-Equal 'Changed' $item.Verdict 'DNS Configured → NotReported: Changed'

$pair = New-B5StandardPair -AfterAdapter11 @{ DnsIPv4Status = 'NotReported'; DnsIPv4 = @() }
$pair[0].Adapters[0].DnsIPv4Status = 'NotReported'
$pair[0].Adapters[0].DnsIPv4 = @()
$r = Compare-NicInventoryEvidence -Before $pair[0] -After $pair[1]
$item = (Get-B5TestItem $r 'Dns' 'IfIndex 11 / DNS IPv4')[0]
Assert-Equal 'Unchanged' $item.Verdict 'DNS 両側 NotReported: Unchanged'

# ---------------------------------------------------------------------------
# 7) 既定経路リストが空側 → Indeterminate（空リストは一致の証拠にしない）
# ---------------------------------------------------------------------------
$before = Convert-B5TestThroughJson (New-B5TestReport -Adapters @((New-B5TestAdapter)) -DefaultRoutes @((New-B5TestRoute)))
$after = Convert-B5TestThroughJson (New-B5TestReport -Adapters @((New-B5TestAdapter)) -DefaultRoutes @())
$r = Compare-NicInventoryEvidence -Before $before -After $after
Assert-Equal 1 @($r.Items | Where-Object { $_.Domain -eq 'DefaultRoutes' }).Count '空経路リスト: DefaultRoutes 項目は 1 件'
Assert-Equal 'Indeterminate' $r.Items[0].Verdict '空経路リスト: Indeterminate'
$adaptersItem = (Get-B5TestItem $r 'Adapters' 'IfIndex 11')[0]
Assert-Equal 'Indeterminate' $adaptersItem.Verdict '空経路リスト: アダプターのゲート項目も Indeterminate'

# ---------------------------------------------------------------------------
# 8) 同一 InterfaceIndex の重複ルート → Indeterminate
# ---------------------------------------------------------------------------
$before = Convert-B5TestThroughJson (New-B5TestReport -Adapters @((New-B5TestAdapter)) -DefaultRoutes @(
    (New-B5TestRoute),
    (New-B5TestRoute @{ NextHop = '192.168.1.254' })
))
$after = Convert-B5TestThroughJson (New-B5TestReport -Adapters @((New-B5TestAdapter)) -DefaultRoutes @((New-B5TestRoute)))
$r = Compare-NicInventoryEvidence -Before $before -After $after
$item = (Get-B5TestItem $r 'DefaultRoutes' 'IfIndex 11')[0]
Assert-Equal 'Indeterminate' $item.Verdict '重複 ifIndex ルート: Indeterminate'

# ---------------------------------------------------------------------------
# 9) アダプターが一方にのみ存在 → Adapters Changed + DNS 2 件 Indeterminate
# ---------------------------------------------------------------------------
$pair = New-B5StandardPair
$after2 = Convert-B5TestThroughJson (New-B5TestReport -Adapters @($pair[1].Adapters[0]) -DefaultRoutes @($pair[1].DefaultRoutes))
$r = Compare-NicInventoryEvidence -Before $pair[0] -After $after2
$item = (Get-B5TestItem $r 'Adapters' 'IfIndex 12')[0]
Assert-Equal 'Changed' $item.Verdict 'アダプター消失: Adapters Changed'
Assert-Equal 'Indeterminate' (Get-B5TestItem $r 'Dns' 'IfIndex 12 / DNS IPv4')[0].Verdict 'アダプター消失: DNS IPv4 Indeterminate'
Assert-Equal 'Indeterminate' (Get-B5TestItem $r 'Dns' 'IfIndex 12 / DNS IPv6')[0].Verdict 'アダプター消失: DNS IPv6 Indeterminate'

# ---------------------------------------------------------------------------
# 10) 行順の入れ替わり + カウンター / 表示名の差 → 無視（Unchanged）
# ---------------------------------------------------------------------------
$pair = New-B5StandardPair
$beforeReordered = Convert-B5TestThroughJson (New-B5TestReport -Adapters @($pair[0].Adapters[1], $pair[0].Adapters[0]) -DefaultRoutes @($pair[0].DefaultRoutes[1], $pair[0].DefaultRoutes[0]) -Overrides @{
    GeneratedAt       = '2027-01-02T02:00:00+09:00'
    SampleIntervalSec = 7
})
$after2 = Convert-B5TestThroughJson (New-B5TestReport -Adapters @($pair[1].Adapters[1], $pair[1].Adapters[0]) -DefaultRoutes @($pair[1].DefaultRoutes[1], $pair[1].DefaultRoutes[0]))
$after2.Adapters[0].Name = 'renamed-lan'
$after2.Adapters[0].MacAddress = '00-11-22-33-44-55'
$after2.Adapters[0].SentDeltaBytes = 999999
$after2.Adapters[0].ReceivedDeltaBytes = 888888
$after2.Adapters[0].Description = 'different description'
$r = Compare-NicInventoryEvidence -Before $beforeReordered -After $after2
Assert-Equal 0 $r.Summary.Changed '行順・カウンター・表示名の差: Changed 0 件'
Assert-Equal 0 $r.Summary.Indeterminate '行順・カウンター・表示名の差: Indeterminate 0 件'
Assert-Equal 8 $r.Summary.Unchanged '行順・カウンター・表示名の差: 全 8 項目 Unchanged'

# ---------------------------------------------------------------------------
# 11) IPv4 取得証拠の扱い
# ---------------------------------------------------------------------------
# 両側とも全アダプターの IPv4 が null → クエリ失敗と区別できない → Indeterminate
$before = Convert-B5TestThroughJson (New-B5TestReport -Adapters @(
    (New-B5TestAdapter @{ IPv4 = $null; PrefixLength = $null })
) -DefaultRoutes @((New-B5TestRoute)))
$after = Convert-B5TestThroughJson (New-B5TestReport -Adapters @(
    (New-B5TestAdapter @{ IPv4 = $null; PrefixLength = $null })
) -DefaultRoutes @((New-B5TestRoute)))
$r = Compare-NicInventoryEvidence -Before $before -After $after
$item = (Get-B5TestItem $r 'Adapters' 'IfIndex 11')[0]
Assert-Equal 'Indeterminate' $item.Verdict 'IPv4 全 null: Indeterminate'
Assert-Equal 'Unchanged' (Get-B5TestItem $r 'DefaultRoutes' 'IfIndex 11')[0].Verdict 'IPv4 全 null: 経路は引き続き比較'

# 片側でも非 null の IPv4 があれば、個々の null は有効な「なし」として比較
$before = Convert-B5TestThroughJson (New-B5TestReport -Adapters @(
    (New-B5TestAdapter),
    (New-B5TestAdapter @{ IfIndex = 12; Name = 'NoIp'; IPv4 = $null; PrefixLength = $null; HasDefaultRoute = $false; DefaultGateway = $null })
) -DefaultRoutes @((New-B5TestRoute)))
$after = Convert-B5TestThroughJson (New-B5TestReport -Adapters @(
    (New-B5TestAdapter),
    (New-B5TestAdapter @{ IfIndex = 12; Name = 'NoIp'; IPv4 = $null; PrefixLength = $null; HasDefaultRoute = $false; DefaultGateway = $null })
) -DefaultRoutes @((New-B5TestRoute)))
$r = Compare-NicInventoryEvidence -Before $before -After $after
Assert-Equal 'Unchanged' (Get-B5TestItem $r 'Adapters' 'IfIndex 12')[0].Verdict 'IPv4 両側 null（他アダプターに証拠あり）: Unchanged'

# IPv4 の実変化 → Changed
$before = Convert-B5TestThroughJson (New-B5TestReport -Adapters @(
    (New-B5TestAdapter @{ IPv4 = '192.168.1.10,192.168.1.11' })
) -DefaultRoutes @((New-B5TestRoute)))
$after = Convert-B5TestThroughJson (New-B5TestReport -Adapters @(
    (New-B5TestAdapter @{ IPv4 = '192.168.1.10' })
) -DefaultRoutes @((New-B5TestRoute)))
$r = Compare-NicInventoryEvidence -Before $before -After $after
Assert-Equal 'Changed' (Get-B5TestItem $r 'Adapters' 'IfIndex 11')[0].Verdict 'IPv4 要素変化: Changed'

# ---------------------------------------------------------------------------
# 12) IPv6Status / Status / LinkSpeed / PrefixLength の変化
# ---------------------------------------------------------------------------
$pair = New-B5StandardPair -AfterAdapter11 @{ IPv6Status = 'Unassigned'; IPv6 = @() }
$r = Compare-NicInventoryEvidence -Before $pair[0] -After $pair[1]
Assert-Equal 'Changed' (Get-B5TestItem $r 'Adapters' 'IfIndex 11')[0].Verdict 'IPv6Status Assigned → Unassigned: Changed'

$pair = New-B5StandardPair -AfterAdapter11 @{ IPv6Status = 'QueryFailed' }
$r = Compare-NicInventoryEvidence -Before $pair[0] -After $pair[1]
Assert-Equal 'Indeterminate' (Get-B5TestItem $r 'Adapters' 'IfIndex 11')[0].Verdict 'IPv6Status QueryFailed: Indeterminate'

$pair = New-B5StandardPair -AfterAdapter11 @{ Status = 'Disabled'; LinkSpeed = '1 Gbps'; LinkSpeedMbps = 1000000000; PrefixLength = 16 }
$r = Compare-NicInventoryEvidence -Before $pair[0] -After $pair[1]
$item = (Get-B5TestItem $r 'Adapters' 'IfIndex 11')[0]
Assert-Equal 'Changed' $item.Verdict 'Status / LinkSpeed / PrefixLength 変化: Changed'
Assert-True ($item.Detail -match 'Status' -and $item.Detail -match 'LinkSpeed' -and $item.Detail -match 'PrefixLength') 'Status / LinkSpeed / PrefixLength: Detail にすべて記載'

# IPv6 一覧の順序のみ変化 → Unchanged（集合比較）
$pair = New-B5StandardPair
$pair[0].Adapters[0].IPv6 = @('fe80::1/64', 'fe80::2/64')
$pair[1].Adapters[0].IPv6 = @('fe80::2/64', 'fe80::1/64')
$r = Compare-NicInventoryEvidence -Before $pair[0] -After $pair[1]
Assert-Equal 'Unchanged' (Get-B5TestItem $r 'Adapters' 'IfIndex 11')[0].Verdict 'IPv6 順序のみ変化: Unchanged'

# ---------------------------------------------------------------------------
# 13) 整合性ゲート: ComputerName / IncludeWifi
# ---------------------------------------------------------------------------
$pair = New-B5StandardPair
$pair[1].ComputerName = 'OTHER-PC'
$r = Compare-NicInventoryEvidence -Before $pair[0] -After $pair[1]
Assert-Equal 1 $r.Items.Count 'ComputerName 不一致: 項目は Integrity の 1 件のみ（全スキップ）'
Assert-Equal 'Indeterminate' $r.Items[0].Verdict 'ComputerName 不一致: Indeterminate'

$pair = New-B5StandardPair
$pair[1].IncludeWifi = $false
$r = Compare-NicInventoryEvidence -Before $pair[0] -After $pair[1]
Assert-Equal 1 $r.Items.Count 'IncludeWifi 不一致: 項目は Integrity の 1 件のみ（全スキップ）'
Assert-Equal 'Indeterminate' $r.Items[0].Verdict 'IncludeWifi 不一致: Indeterminate'

$pair = New-B5StandardPair
$pair[1].IncludeWifi = $null
$r = Compare-NicInventoryEvidence -Before $pair[0] -After $pair[1]
Assert-Equal 'Indeterminate' $r.Items[0].Verdict 'IncludeWifi 欠落: Indeterminate'

# ---------------------------------------------------------------------------
# 14) アダプターリストが両側とも空 → Indeterminate
# ---------------------------------------------------------------------------
$before = Convert-B5TestThroughJson (New-B5TestReport -Adapters @() -DefaultRoutes @())
$after = Convert-B5TestThroughJson (New-B5TestReport -Adapters @() -DefaultRoutes @())
$r = Compare-NicInventoryEvidence -Before $before -After $after
$adapterItems = @($r.Items | Where-Object { $_.Domain -eq 'Adapters' })
Assert-Equal 1 $adapterItems.Count 'アダプター両側空: Adapters 項目は 1 件'
Assert-Equal 'Indeterminate' $adapterItems[0].Verdict 'アダプター両側空: Indeterminate'

# ---------------------------------------------------------------------------
# 15) CLI（compare-nic-inventory.ps1）の終了コード
# ---------------------------------------------------------------------------
$cliPath = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../compare-nic-inventory.ps1'))
$psExe = (Get-Process -Id $PID).Path
$tmpDir = Join-Path ([System.IO.Path]::GetTempPath()) ('velocix-b5evidence-test-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tmpDir | Out-Null
try {
    $pair = New-B5StandardPair
    $sameFile = Join-Path $tmpDir 'same.json'
    $beforeFile = Join-Path $tmpDir 'before.json'
    $afterFile = Join-Path $tmpDir 'after.json'
    $badFile = Join-Path $tmpDir 'bad.json'
    $pair[0] | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $sameFile -Encoding UTF8
    $pair[1] | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $sameFile -Encoding UTF8

    # 同一内容 → 終了コード 0
    & $psExe -NoProfile -File $cliPath -BeforePath $sameFile -AfterPath $sameFile | Out-Null
    Assert-Equal 0 $LASTEXITCODE 'CLI 同一内容: 終了コード 0'

    # 実差分 → 終了コード 1
    $pair[0] | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $beforeFile -Encoding UTF8
    $pair2 = New-B5StandardPair -AfterRoute11 @{ NextHop = '192.168.1.254' }
    $pair2[1] | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $afterFile -Encoding UTF8
    & $psExe -NoProfile -File $cliPath -BeforePath $beforeFile -AfterPath $afterFile | Out-Null
    Assert-Equal 1 $LASTEXITCODE 'CLI 実差分: 終了コード 1'

    # ファイルなし → 終了コード 2
    & $psExe -NoProfile -File $cliPath -BeforePath (Join-Path $tmpDir 'missing.json') -AfterPath $afterFile | Out-Null
    Assert-Equal 2 $LASTEXITCODE 'CLI ファイルなし: 終了コード 2'

    # JSON 不正 → 終了コード 2
    'not json' | Set-Content -LiteralPath $badFile -Encoding UTF8
    & $psExe -NoProfile -File $cliPath -BeforePath $badFile -AfterPath $afterFile | Out-Null
    Assert-Equal 2 $LASTEXITCODE 'CLI JSON 不正: 終了コード 2'

    # 必須プロパティ欠落 → 終了コード 2
    $emptyFile = Join-Path $tmpDir 'empty.json'
    '{}' | Set-Content -LiteralPath $emptyFile -Encoding UTF8
    & $psExe -NoProfile -File $cliPath -BeforePath $emptyFile -AfterPath $afterFile | Out-Null
    Assert-Equal 2 $LASTEXITCODE 'CLI 必須プロパティ欠落: 終了コード 2'
}
finally {
    Remove-Item -LiteralPath $tmpDir -Recurse -Force -ErrorAction SilentlyContinue
}

# ---------------------------------------------------------------------------
Write-Host ""
Write-Host ("結果: Pass={0} / Fail={1}" -f $script:Pass, $script:Fail)
if ($script:Fail -gt 0) {
    Write-Host "FAIL: 失敗あり" -ForegroundColor Red
    exit 1
}
Write-Host "PASS: 全テスト成功" -ForegroundColor Green
exit 0