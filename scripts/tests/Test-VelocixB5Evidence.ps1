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
      - 両側で同じ欠落・不正（経路行、アダプター項目、DNS の状態と配列）→ Indeterminate
      - ComputerName / IncludeWifi / SampleIntervalSec の不一致・欠落 → Integrity Indeterminate で全スキップ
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
            HasDefaultRoute = $true
            DefaultGateway = '192.168.2.1'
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
            InterfaceMetric = 30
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
            HasDefaultRoute = $true
            DefaultGateway = '192.168.2.1'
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
            InterfaceMetric = 30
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
$pair = New-B5StandardPair -AfterAdapter11 @{ DefaultGateway = '192.168.1.254' } -AfterRoute11 @{ NextHop = '192.168.1.254'; InterfaceMetric = 25; TotalMetric = 35 }
$r = Compare-NicInventoryEvidence -Before $pair[0] -After $pair[1]
$item = (Get-B5TestItem $r 'DefaultRoutes' 'IfIndex 11')[0]
Assert-Equal 'Changed' $item.Verdict 'NextHop 変化: Changed'
Assert-True ($item.Detail -match 'NextHop') 'NextHop 変化: Detail に NextHop'
Assert-Equal 'Changed' (Get-B5TestItem $r 'Adapters' 'IfIndex 11')[0].Verdict 'NextHop 変化: 経路と整合する DefaultGateway の変化は Changed'
Assert-True ($item.Detail -match 'TotalMetric') 'NextHop 変化: Detail に TotalMetric（両差分）'

# ---------------------------------------------------------------------------
# 3) 既定経路の追加・削除 → Changed
# ---------------------------------------------------------------------------
$before = Convert-B5TestThroughJson (New-B5TestReport -Adapters @(
    (New-B5TestAdapter)
) -DefaultRoutes @(
    (New-B5TestRoute),
    (New-B5TestRoute @{ InterfaceIndex = 12; NextHop = '192.168.2.1'; InterfaceMetric = 30; TotalMetric = 40 })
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
    GeneratedAt = '2027-01-02T02:00:00+09:00'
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
# 15) 両側に同じ欠落・不正がある入力を一致にしない（PR #253 レビュー指摘）
#     Mutate は before / after の両方に適用し、JSON の往復後に比較する。
# ---------------------------------------------------------------------------
function Get-B5MutatedResult {
    param([scriptblock]$Mutate, [switch]$AfterOnly)
    $pair = New-B5StandardPair
    if (-not $AfterOnly) { & $Mutate $pair[0] }
    & $Mutate $pair[1]
    return Compare-NicInventoryEvidence -Before (Convert-B5TestThroughJson $pair[0]) -After (Convert-B5TestThroughJson $pair[1])
}

function Assert-B5Indeterminate {
    <# 対象項目が Indeterminate で、他の項目は影響を受けないこと（Unchanged の件数で確認）。 #>
    param([string]$Name, [string]$Domain, [string]$Key, [int]$Unchanged, [scriptblock]$Mutate)
    $r = Get-B5MutatedResult $Mutate
    $found = @(Get-B5TestItem $r $Domain $Key)
    Assert-True ($found.Count -ge 1 -and @($found | Where-Object { $_.Verdict -ne 'Indeterminate' }).Count -eq 0) "${Name}: $Domain / $Key は Indeterminate"
    Assert-Equal 0 $r.Summary.Changed "${Name}: Changed 0 件"
    Assert-Equal $Unchanged $r.Summary.Unchanged "${Name}: 影響を受けない項目は Unchanged のまま"
}

# 指摘 1: 既定経路
$r = Get-B5MutatedResult { param($s) $s.DefaultRoutes = @([PSCustomObject]@{}) }
Assert-Equal 0 @($r.Items | Where-Object { $_.Domain -eq 'DefaultRoutes' -and $_.Verdict -ne 'Indeterminate' }).Count '経路 [{}]: 経路項目はすべて Indeterminate'
Assert-Equal 2 @($r.Items | Where-Object { $_.Domain -eq 'DefaultRoutes' }).Count '経路 [{}]: 両側の無効行を 1 件ずつ報告'
Assert-Equal 'Indeterminate' (Get-B5TestItem $r 'Adapters' 'IfIndex 11')[0].Verdict '経路 [{}]: 経路から派生する項目も Indeterminate'

Assert-B5Indeterminate '経路リスト内の null 行' 'DefaultRoutes' '(無効な経路行)' 8 { param($s) $s.DefaultRoutes = @($s.DefaultRoutes) + @($null) }
foreach ($field in @('NextHop', 'RouteMetric', 'InterfaceMetric', 'TotalMetric', 'MetricStatus', 'DestinationPrefix')) {
    Assert-B5Indeterminate "経路 $field 欠落" 'DefaultRoutes' '(無効な経路行)' 6 { param($s) $s.DefaultRoutes[0].PSObject.Properties.Remove($field) }
    Assert-B5Indeterminate "経路 $field null" 'DefaultRoutes' '(無効な経路行)' 6 { param($s) $s.DefaultRoutes[0].$field = $null }
}
foreach ($bad in @($null, '', 'abc', 0, -1)) {
    Assert-B5Indeterminate "経路 InterfaceIndex '$bad'" 'DefaultRoutes' '(無効な経路行)' 6 { param($s) $s.DefaultRoutes[0].InterfaceIndex = $bad }
}
Assert-B5Indeterminate '経路 既定以外のプレフィックス' 'DefaultRoutes' '(無効な経路行)' 6 { param($s) $s.DefaultRoutes[0].DestinationPrefix = '10.0.0.0/8' }
Assert-B5Indeterminate '経路 NextHop 不正' 'DefaultRoutes' '(無効な経路行)' 6 { param($s) $s.DefaultRoutes[0].NextHop = 'gateway' }
Assert-B5Indeterminate '経路 メトリクス非数値' 'DefaultRoutes' '(無効な経路行)' 6 { param($s) $s.DefaultRoutes[0].RouteMetric = 'abc' }
Assert-B5Indeterminate '経路 未知の MetricStatus' 'DefaultRoutes' '(無効な経路行)' 6 { param($s) $s.DefaultRoutes[0].MetricStatus = 'Unknown' }
Assert-B5Indeterminate '経路 採取側のメトリクス欠測' 'DefaultRoutes' 'IfIndex 11' 7 { param($s) $s.DefaultRoutes[0].MetricStatus = 'InterfaceMetricMissing'; $s.DefaultRoutes[0].InterfaceMetric = $null; $s.DefaultRoutes[0].TotalMetric = $null }
Assert-B5Indeterminate '有効行と同じキーの無効行' 'DefaultRoutes' 'IfIndex 11' 7 { param($s) $s.DefaultRoutes = @($s.DefaultRoutes) + @([PSCustomObject]@{ InterfaceIndex = 11 }) }

# 片側だけ壊れた経路を「削除」と断定しない
$r = Get-B5MutatedResult -AfterOnly { param($s) $s.DefaultRoutes[0].InterfaceIndex = $null }
Assert-Equal 'Indeterminate' (Get-B5TestItem $r 'DefaultRoutes' 'IfIndex 11')[0].Verdict '片側の InterfaceIndex 欠落: 削除と断定しない'
Assert-Equal 'Unchanged' (Get-B5TestItem $r 'DefaultRoutes' 'IfIndex 12')[0].Verdict '片側の InterfaceIndex 欠落: 他の経路は比較を続ける'

# 指摘 2: アダプター（無効な経路行が IfIndex 11 のものなら、上のとおりアダプター 11 も照合不能になる）
foreach ($field in @('Status', 'LinkSpeed', 'LinkSpeedMbps', 'IPv4', 'PrefixLength', 'HasDefaultRoute', 'DefaultGateway', 'IPv6', 'IPv6Status')) {
    Assert-B5Indeterminate "アダプター $field 欠落" 'Adapters' 'IfIndex 11' 7 { param($s) $s.Adapters[0].PSObject.Properties.Remove($field) }
    # IfIndex 11 は IPv4・既定経路ありなので、どの項目も null は採取側の「なし」ではない
    Assert-B5Indeterminate "アダプター $field null" 'Adapters' 'IfIndex 11' 7 { param($s) $s.Adapters[0].$field = $null }
}
Assert-B5Indeterminate 'アダプター IPv4 不正' 'Adapters' 'IfIndex 11' 7 { param($s) $s.Adapters[0].IPv4 = '192.168.1.10, x' }
Assert-B5Indeterminate 'アダプター IPv6 Assigned で空' 'Adapters' 'IfIndex 11' 7 { param($s) $s.Adapters[0].IPv6 = @() }
Assert-B5Indeterminate 'アダプター IPv6 Unassigned でアドレスあり' 'Adapters' 'IfIndex 11' 7 { param($s) $s.Adapters[0].IPv6Status = 'Unassigned' }
Assert-B5Indeterminate 'アダプター IPv6 空文字' 'Adapters' 'IfIndex 11' 7 { param($s) $s.Adapters[0].IPv6 = @('') }
Assert-B5Indeterminate 'アダプター 未知の IPv6Status' 'Adapters' 'IfIndex 11' 7 { param($s) $s.Adapters[0].IPv6Status = 'Other' }
Assert-B5Indeterminate 'アダプター 既定経路なしでゲートウェイあり' 'Adapters' 'IfIndex 11' 7 { param($s) $s.Adapters[0].HasDefaultRoute = $false }
foreach ($bad in @($null, 'abc', 0)) {
    Assert-B5Indeterminate "アダプター IfIndex '$bad'" 'Adapters' '(IfIndex 不正)' 5 { param($s) $s.Adapters[0].IfIndex = $bad }
}
Assert-B5Indeterminate 'アダプター一覧内の null 行' 'Adapters' '(IfIndex 不正)' 8 { param($s) $s.Adapters = @($s.Adapters) + @($null) }
Assert-B5Indeterminate 'アダプター一覧 null' 'Adapters' '(アダプターリスト)' 2 { param($s) $s.Adapters = $null }

$r = Get-B5MutatedResult -AfterOnly { param($s) $s.Adapters[0].IfIndex = $null }
Assert-Equal 'Indeterminate' (Get-B5TestItem $r 'Adapters' 'IfIndex 11')[0].Verdict '片側の IfIndex 欠落: 消失と断定しない'

# 採取側の正当な「なし」は値として比較する
$r = Get-B5MutatedResult { param($s)
    $s.Adapters[1].IPv4 = $null; $s.Adapters[1].PrefixLength = $null
    $s.Adapters[1].IPv6 = @(); $s.Adapters[1].IPv6Status = 'Unassigned'
    $s.Adapters[1].LinkSpeed = ''; $s.Adapters[1].LinkSpeedMbps = 0
    $s.Adapters[1].DnsIPv4 = @(); $s.Adapters[1].DnsIPv4Status = 'NotConfigured'
    $s.Adapters[1].DnsIPv6 = @(); $s.Adapters[1].DnsIPv6Status = 'NotReported' }
Assert-Equal 8 $r.Summary.Unchanged '正当な「なし」: 全 8 項目 Unchanged'

# 指摘 3: DNS
foreach ($family in @('IPv4', 'IPv6')) {
    $list = "Dns$family"
    $state = "Dns${family}Status"
    $key = "IfIndex 11 / DNS $family"
    Assert-B5Indeterminate "$list 欠落" 'Dns' $key 7 { param($s) $s.Adapters[0].PSObject.Properties.Remove($list) }
    Assert-B5Indeterminate "$state 欠落" 'Dns' $key 7 { param($s) $s.Adapters[0].PSObject.Properties.Remove($state) }
    Assert-B5Indeterminate "$list null" 'Dns' $key 7 { param($s) $s.Adapters[0].$list = $null }
    Assert-B5Indeterminate "$list Configured で空" 'Dns' $key 7 { param($s) $s.Adapters[0].$list = @() }
    Assert-B5Indeterminate "$list 空文字" 'Dns' $key 7 { param($s) $s.Adapters[0].$list = @('') }
    Assert-B5Indeterminate "$list null 要素の混入" 'Dns' $key 7 { param($s) $s.Adapters[0].$list = @($s.Adapters[0].$list) + @($null) }
    Assert-B5Indeterminate "$list 不正なアドレス" 'Dns' $key 7 { param($s) $s.Adapters[0].$list = @('dns.example') }
    Assert-B5Indeterminate "$list NotConfigured でサーバーあり" 'Dns' $key 7 { param($s) $s.Adapters[0].$state = 'NotConfigured' }
    Assert-B5Indeterminate "$list NotReported でサーバーあり" 'Dns' $key 7 { param($s) $s.Adapters[0].$state = 'NotReported' }
    Assert-B5Indeterminate "$list NotConfigured で null" 'Dns' $key 7 { param($s) $s.Adapters[0].$state = 'NotConfigured'; $s.Adapters[0].$list = $null }
    Assert-B5Indeterminate "$list 未知の状態" 'Dns' $key 7 { param($s) $s.Adapters[0].$state = 'Other' }
}

# 型の不正: 文字列化・配列化すると正常に見える値を一致にしない（PR #253 再レビュー指摘）
$typeCases = @(
    @('Status', 123), @('Status', @('Up')), @('LinkSpeed', [PSCustomObject]@{ invalid = 1 }), @('LinkSpeed', 2500),
    @('LinkSpeedMbps', '2500'), @('LinkSpeedMbps', 2.5), @('LinkSpeedMbps', $true), @('IPv4', @('192.168.1.10')),
    @('PrefixLength', '24'), @('HasDefaultRoute', 'True'), @('DefaultGateway', @('192.168.1.1')),
    @('IPv6', 'fe80::1/64'), @('IPv6Status', @('Assigned')))
foreach ($case in $typeCases) {
    $field = $case[0]; $value = $case[1]
    Assert-B5Indeterminate "アダプター $field の型 ($(ConvertTo-Json $value -Compress))" 'Adapters' 'IfIndex 11' 7 { param($s) $s.Adapters[0].$field = $value }
}
foreach ($case in @(@('DnsIPv4Status', @('Configured')), @('DnsIPv4', '192.168.1.1'), @('DnsIPv4', @(1)))) {
    $field = $case[0]; $value = $case[1]
    Assert-B5Indeterminate "$field の型 ($(ConvertTo-Json $value -Compress))" 'Dns' 'IfIndex 11 / DNS IPv4' 7 { param($s) $s.Adapters[0].$field = $value }
}
$routeCases = @(
    @('InterfaceIndex', '11'), @('InterfaceIndex', @(11)), @('DestinationPrefix', @('0.0.0.0/0')), @('NextHop', @('192.168.1.1')),
    @('RouteMetric', '10'), @('RouteMetric', @(10)), @('MetricStatus', @('Ok')), @('TotalMetric', 999))
foreach ($case in $routeCases) {
    $field = $case[0]; $value = $case[1]
    Assert-B5Indeterminate "経路 $field の型・合計 ($(ConvertTo-Json $value -Compress))" 'DefaultRoutes' '(無効な経路行)' 6 { param($s) $s.DefaultRoutes[0].$field = $value }
}
Assert-B5Indeterminate '経路 欠測なのに合計あり' 'DefaultRoutes' '(無効な経路行)' 6 { param($s) $s.DefaultRoutes[0].MetricStatus = 'InterfaceMetricMissing'; $s.DefaultRoutes[0].InterfaceMetric = $null }
# 経路一覧が使えないと、そこから派生するアダプター 2 件も Indeterminate（DNS 4 件は比較を続ける）
Assert-B5Indeterminate '経路一覧が単一オブジェクト' 'DefaultRoutes' '(経路リスト)' 4 { param($s) $s.DefaultRoutes = $s.DefaultRoutes[0] }
Assert-B5Indeterminate 'アダプター一覧が単一オブジェクト' 'Adapters' '(アダプターリスト)' 2 { param($s) $s.Adapters = $s.Adapters[0] }
Assert-B5Indeterminate 'ComputerName が数値' 'Integrity' 'ComputerName' 0 { param($s) $s.ComputerName = 123 }
Assert-B5Indeterminate 'ComputerName が配列' 'Integrity' 'ComputerName' 0 { param($s) $s.ComputerName = @('TEST-PC') }
Assert-B5Indeterminate 'SampleIntervalSec が文字列' 'Integrity' 'SampleIntervalSec' 0 { param($s) $s.SampleIntervalSec = '5' }
Assert-B5Indeterminate 'IncludeWifi が文字列' 'Integrity' 'IncludeWifi' 0 { param($s) $s.IncludeWifi = 'True' }

# NIC 行と経路一覧の矛盾（採取側は同じ経路一覧から両方を作る）
Assert-B5Indeterminate '経路があるのに HasDefaultRoute=False' 'Adapters' 'IfIndex 11' 7 { param($s) $s.Adapters[0].HasDefaultRoute = $false; $s.Adapters[0].DefaultGateway = $null }
Assert-B5Indeterminate 'DefaultGateway が NextHop と不一致' 'Adapters' 'IfIndex 11' 7 { param($s) $s.Adapters[0].DefaultGateway = '192.0.2.2' }
Assert-B5Indeterminate 'DefaultGateway が別の IfIndex の NextHop' 'Adapters' 'IfIndex 11' 7 { param($s) $s.Adapters[0].DefaultGateway = '192.168.2.1' }
Assert-B5Indeterminate '経路がないのに HasDefaultRoute=True' 'Adapters' 'IfIndex 12' 6 { param($s) $s.DefaultRoutes = @($s.DefaultRoutes[0]) }
Assert-B5Indeterminate 'キー不明の経路行があり、既定経路なしを確認できない' 'Adapters' 'IfIndex 12' 6 { param($s)
    $s.DefaultRoutes[1].InterfaceIndex = $null; $s.Adapters[1].HasDefaultRoute = $false; $s.Adapters[1].DefaultGateway = $null }
$r = Get-B5MutatedResult -AfterOnly { param($s) $s.Adapters[0].DefaultGateway = '192.0.2.2' }
Assert-Equal 'Indeterminate' (Get-B5TestItem $r 'Adapters' 'IfIndex 11')[0].Verdict '片側だけの矛盾: Changed と断定しない'
$r = Get-B5MutatedResult { param($s) $s.DefaultRoutes = @($s.DefaultRoutes[0]); $s.Adapters[1].HasDefaultRoute = $false; $s.Adapters[1].DefaultGateway = $null }
Assert-Equal 7 $r.Summary.Unchanged '既定経路のない NIC が経路一覧と整合: 全 7 項目 Unchanged'
$r = Get-B5MutatedResult { param($s) $extra = $s.DefaultRoutes[0].PSObject.Copy(); $extra.NextHop = '192.168.1.254'; $s.DefaultRoutes = @($extra) + @($s.DefaultRoutes) }
Assert-Equal 'Unchanged' (Get-B5TestItem $r 'Adapters' 'IfIndex 11')[0].Verdict '同じ IfIndex の経路が複数: どれかと一致すれば NIC 側は矛盾としない'
Assert-Equal 'Indeterminate' (Get-B5TestItem $r 'DefaultRoutes' 'IfIndex 11')[0].Verdict '同じ IfIndex の経路が複数: 曖昧さは経路側で報告'

# 採取側の Convert-LinkSpeedToMbps は Double を返す（PowerShell 7 の JSON では 2500.0）
$r = Get-B5MutatedResult { param($s) $s.Adapters[0].LinkSpeedMbps = [double]2500; $s.DefaultRoutes[0].RouteMetric = [decimal]10 }
Assert-Equal 8 $r.Summary.Unchanged '整数値を持つ Double / Decimal: 全 8 項目 Unchanged'

# 要素が同じで順序だけが違う DNS は Changed（既存の順序テストは要素数も変わる）
$pair = New-B5StandardPair -AfterAdapter12 @{ DnsIPv4 = @('8.8.8.8', '192.168.2.1') }
$r = Compare-NicInventoryEvidence -Before $pair[0] -After $pair[1]
Assert-Equal 'Changed' (Get-B5TestItem $r 'Dns' 'IfIndex 12 / DNS IPv4')[0].Verdict 'DNS 順序のみ変化: Changed'

# 指摘 4: 採取条件
$r = Get-B5MutatedResult -AfterOnly { param($s) $s.SampleIntervalSec = 30 }
Assert-Equal 1 @($r.Items).Count 'SampleIntervalSec 5 → 30: 項目は Integrity の 1 件のみ'
Assert-Equal 'SampleIntervalSec' $r.Items[0].Key 'SampleIntervalSec 5 → 30: 理由は SampleIntervalSec'
Assert-Equal 'Indeterminate' $r.Items[0].Verdict 'SampleIntervalSec 5 → 30: Indeterminate'
foreach ($bad in @($null, '', 'abc', -1)) {
    Assert-B5Indeterminate "SampleIntervalSec '$bad'" 'Integrity' 'SampleIntervalSec' 0 { param($s) $s.SampleIntervalSec = $bad }
}
Assert-B5Indeterminate 'IncludeWifi 空文字' 'Integrity' 'IncludeWifi' 0 { param($s) $s.IncludeWifi = '' }

# ---------------------------------------------------------------------------
# 16) CLI（compare-nic-inventory.ps1）の終了コード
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
    $pair2 = New-B5StandardPair -AfterAdapter11 @{ DefaultGateway = '192.168.1.254' } -AfterRoute11 @{ NextHop = '192.168.1.254' }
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

    # 採取条件: 値の不一致 → 1 / プロパティ欠落 → 2
    $pair3 = New-B5StandardPair
    $pair3[1].SampleIntervalSec = 30
    $pair3[1] | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $afterFile -Encoding UTF8
    & $psExe -NoProfile -File $cliPath -BeforePath $beforeFile -AfterPath $afterFile | Out-Null
    Assert-Equal 1 $LASTEXITCODE 'CLI SampleIntervalSec 不一致: 終了コード 1'
    $pair3[1].PSObject.Properties.Remove('SampleIntervalSec')
    $pair3[1] | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $afterFile -Encoding UTF8
    & $psExe -NoProfile -File $cliPath -BeforePath $beforeFile -AfterPath $afterFile | Out-Null
    Assert-Equal 2 $LASTEXITCODE 'CLI SampleIntervalSec 欠落: 終了コード 2'

    # レビューで一致扱いになった入力は、StrictMode で動く CLI でも終了コード 1
    foreach ($mutate in @(
            { param($s) $s.DefaultRoutes = @([PSCustomObject]@{}) },
            { param($s) foreach ($f in 'Status', 'LinkSpeed', 'LinkSpeedMbps', 'IPv6', 'IPv6Status') { $s.Adapters[0].PSObject.Properties.Remove($f) } },
            { param($s) $s.Adapters[0].PSObject.Properties.Remove('DnsIPv4') },
            { param($s) $s.Adapters[0].Status = 123 },
            { param($s) $s.Adapters[0].LinkSpeed = [PSCustomObject]@{ invalid = 1 } },
            { param($s) $s.DefaultRoutes[0].TotalMetric = 999 },
            { param($s) $s.ComputerName = 123 },
            { param($s) $s.Adapters[0].HasDefaultRoute = $false; $s.Adapters[0].DefaultGateway = $null },
            { param($s) $s.Adapters[0].DefaultGateway = '192.0.2.2' },
            { param($s) $s.DefaultRoutes = $s.DefaultRoutes[0] },
            { param($s) $s.Adapters = $s.Adapters[0] },
            { param($s) $s.SampleIntervalSec = '5' })) {
        $broken = (New-B5StandardPair)[0]
        & $mutate $broken
        $broken | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $sameFile -Encoding UTF8
        $output = & $psExe -NoProfile -File $cliPath -BeforePath $sameFile -AfterPath $sameFile | Out-String
        Assert-Equal 1 $LASTEXITCODE 'CLI レビュー入力: 終了コード 1'
        Assert-True ($output -match 'Changed=0 / Indeterminate=[1-9]') 'CLI レビュー入力: 例外ではなく Indeterminate として報告'
    }

    # 最上位が配列の JSON → 終了コード 2
    '[' + ((New-B5StandardPair)[0] | ConvertTo-Json -Depth 10) + ']' | Set-Content -LiteralPath $badFile -Encoding UTF8
    & $psExe -NoProfile -File $cliPath -BeforePath $badFile -AfterPath $badFile | Out-Null
    Assert-Equal 2 $LASTEXITCODE 'CLI 最上位が配列: 終了コード 2'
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