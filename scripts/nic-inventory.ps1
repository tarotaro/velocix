<#
.SYNOPSIS
    VELOCIX — Windows 物理 NIC 診断インベントリ（読み取り専用・VELO-8）

.DESCRIPTION
    Windows 11 実機の受入ゲート前に、 NIC 状態を第三者が再現可能な形で収集する
    診断スクリプト。以下を 1 つの JSON/CSV にまとめる:

      - 全アダプター（物理 + 仮想/VPN/Tailscale）の
        名前 / InterfaceIndex / 説明 / MAC / Status / リンク速度 /
        Virtual・HardwareInterface・ConnectorPresent（取得できる場合）
      - IPv4 アドレス（169.254.* 除外）と既定ルート (0.0.0.0/0) の保持 IF
        （RouteMetric / InterfaceMetric / 合計メトリックによる順位 — VELO-118）
      - IPv6 アドレスとプレフィックス長（CIDR 形式。JSON は配列、CSV はカンマ区切り）。
        IPv6Status は Assigned / Unassigned / QueryFailed。
      - Get-NetAdapterStatistics のカウンタ（絶対値。
        -SampleIntervalSec 指定時は 2 回サンプリングした差分）
      - Tailscale アダプター / Tailscale ルート (100.64.*, fd7a:*) の存在
      - IPv4 / IPv6 の DNS サーバー（取得順。JSON は配列、CSV はカンマ区切り — VELO-165）。
        DnsIPv4Status / DnsIPv6Status は Configured / NotConfigured（未設定）/
        QueryFailed（取得失敗）/ NotReported（該当行なし）/ Ambiguous（行の食い違い）
      - 候補判定: 物理候補 vs 除外（理由付き。lib/VelocixAcceptance.ps1 の
        Get-AdapterExclusionReason — verify-bandwidth.ps1 と同じ判定基準）

    Get-NetAdapterStatistics の環境差吸収（VELO-18）+ フォールバックソース（VELO-20）:
      - パラメーターセットは Windows のバージョン / NetAdapter モジュールの個体により
        異なる（実測: NetAdapter 2.0.0.0 には -InterfaceIndex が存在せず -Name /
        -InterfaceDescription のみ。-InterfaceIndex を渡すと ParameterBindingException
        — -ErrorAction では抑止できない終了時エラー — となる）。本スクリプトは
        (Get-Command Get-NetAdapterStatistics).Parameters.Keys から使うセレクターを
        計画し（優先順 InterfaceIndex > Name > InterfaceDescription）、サポート
        範囲外の場合もインベントリ生成は継続する（カウンタは null + 診断表示）。
      - 各アダプターの取得は子ランスペース + タイムアウト（既定 10 秒/アダプター）で
        実行し、WMI/CIM 応答スタールによる無期限ハングを防止する（打ち切った
        アダプターは Timeout として診断に表示し、スクリプトは完走する）。
      - 「統計インスタンスなし」（CmdletizationQuery_NotFound* — 仮想・USB NIC 等で
        正常的な状態。実測: MURAKUMO の USB Ethernet）は VELO-20 以降、
        Win32_PerfRawData_Tcpip_NetworkInterface の累積バイト（BytesSentPersec /
        BytesReceivedPersec — 実測で Get-NetAdapterStatistics のカウンタと一致を
        確認）へフォールバックする。取得元は CounterSource 列 / 診断表示に記録する
        （NetAdapterStatistics / PerfCounterRaw）。フォールバックもできない場合は
        取得不能（NoData + 理由）として診断サマリーに記録する。予期しないエラー /
        タイムアウトはアダプター名付きで警告する。
      - 出力スキーマ: VELO-20 で CounterSource 列（CSV）/ プロパティ（JSON）を
        追加した（既存列は不変・加算のみの変更）。

    位置づけ:
      - multilan list（製品側の AdapterFilter）とは独立した診断ビュー。
        両者の判定差はエラーではなく情報として扱う
        （accept-physical-nics.ps1 が cross-check を実施）。
      - 受入ゲート手順全体は docs/BUILD_GUIDE.md セクション 9。

    安全性:
      - 管理者権限不要。読み取り専用 — ネットワーク設定の変更・ドライバー導入・
        トラフィック生成は一切行わない。

.PARAMETER IncludeWifi
    候補判定で無線 (802.11) を除外しない。既定は除外。

.PARAMETER SampleIntervalSec
    Get-NetAdapterStatistics をこの秒数の間隔で 2 回サンプリングし、
    カウンタ差分 (SentDeltaBytes / ReceivedDeltaBytes) 含める。
    0（既定）は 1 回のみ（差分なし）。

.PARAMETER OutputDir
    指定すると JSON + CSV をこのディレクトリに保存する。
    既定は保存なし（コンソール表示のみ）。

.EXAMPLE
    .\nic-inventory.ps1
    全アダプター・候補判定・カウンタ・Tailscale 状態をコンソール表示。

.EXAMPLE
    .\nic-inventory.ps1 -SampleIntervalSec 10 -OutputDir .\artifacts\inventory
    10 秒間のカウンタ差分を採取し、JSON/CSV を artifacts\inventory に保存。

.NOTES
    作成: opencode-mac (QA / 補助実装) / 2026-12-17 (VELO-8)
    修正: Qwen4-win (Windows/QA) / 2026-12-17 (VELO-18) —
      Get-NetAdapterStatistics の環境差（-InterfaceIndex 非対応 / WMI ストールによる
      ハング）への対応。パラメーター検出 + フォールバック + アダプター別タイムアウト。
    修正: Qwen4-win (Windows/QA) / 2026-12-18 (VELO-20) —
      統計インスタンスなしのアダプター（実測: USB Ethernet）向けに
      Win32_PerfRawData_Tcpip_NetworkInterface フォールバックを追加
      （CounterSource 列 / 診断表示。ガッターは lib 共有に移動）。
    修正: Claude-win / 2026-12-27 (VELO-118) —
      既定経路の順位を RouteMetric のみから RouteMetric + InterfaceMetric
      （Get-NetIPInterface を InterfaceIndex + AddressFamily で照合）の合計へ修正。
      同値・欠測は一意の最有力として断定しない（DefaultRouteChoice.Status =
      Unique / Tie / Indeterminate / NoDefaultRoute。コンソールと JSON は同じ判定）。
    必要環境: Windows 10/11 + NetAdapter モジュール（標準同梱）。
      PowerShell 5.1 以上（7 推奨 — 5.1 のコンソールでは日本語が
      コードページにより文字化けすることがある）。
    検証状況: VELO-8 は macOS 環境で作成のため Windows 実機未実行だったが、
    VELO-18 で Windows 11 実機での実行検証を実施済み（docs/BUILD_GUIDE.md
    セクション 6.3 参照 — 帯域合算などの実機受入項目は VELO-10 の範囲であり
    本修正では成功扱いしていない）。ロジック部分の静的検証は
    scripts/tests/Test-VelocixAcceptance.ps1 / Test-NicInventoryStatistics.ps1、
    構文チェックは scripts/build.ps1（CI 含む）で実施。
    エンコーディング: UTF-8 (BOM 付き) / LF — 日本語 Windows の PowerShell 5.1 で必要 (VELO-166)。
#>

[CmdletBinding()]
param(
    # 候補判定で無線 (802.11) を除外しない
    [switch]$IncludeWifi,

    # Get-NetAdapterStatistics の 2 回サンプリング間隔（秒）。0 = 1 回のみ
    [ValidateRange(0, 3600)]
    [int]$SampleIntervalSec = 0,

    # JSON/CSV の保存先ディレクトリ（省略時は保存しない）
    [string]$OutputDir
)

$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'lib/VelocixAcceptance.ps1')

if (-not (Get-Command Get-NetAdapter -ErrorAction SilentlyContinue)) {
    throw 'Get-NetAdapter が見つかりません。NetAdapter モジュール（Windows 10/11 標準）が必要です。本スクリプトは Windows 専用です。'
}

# ---------------------------------------------------------------------------
# Get-NetAdapterStatistics 互換性計画（VELO-18）+ フォールバックソース（VELO-20）
#   パラメーターセットは個体により異なる: -InterfaceIndex を持たない環境では
#   ParameterBindingException（-ErrorAction では抑止できない終了時エラー）になる。
#   サポートされるパラメーターからセレクターを計画し（優先順
#   InterfaceIndex > Name > InterfaceDescription）、非対応でもインベントリは継続する。
#   統計インスタンスなしのアダプター（実測: USB Ethernet）は
#   Win32_PerfRawData_Tcpip_NetworkInterface の累積バイトへフォールバックする
#   （ガッター = lib の Get-AdapterStatisticsGetterText。インスタンス名は
#   Resolve-AdapterPerfCounterInstance で厳密解決し、アダプターに注記する）。
# ---------------------------------------------------------------------------
$script:StatisticsTimeoutSec = 10

$statsCommand = Get-Command Get-NetAdapterStatistics -ErrorAction SilentlyContinue
$script:StatisticsPlan = Get-NetAdapterStatisticsPlan `
    -SupportedParameters $(if ($statsCommand) { @($statsCommand.Parameters.Keys) } else { $null })
$script:StatisticsGetterText = Get-AdapterStatisticsGetterText

$script:PerfInstanceNames = @()
$script:PerfInstanceQueryError = $null
try {
    $script:PerfInstanceNames = @(Get-CimInstance -ClassName Win32_PerfRawData_Tcpip_NetworkInterface -ErrorAction Stop |
        ForEach-Object { [string]$_.Name })
}
catch {
    $script:PerfInstanceQueryError = $_.Exception.Message
}

if (-not $script:StatisticsPlan.Available) {
    Write-Warning "NIC カウンタの採取をスキップします: $($script:StatisticsPlan.Reason)"
    Write-Warning 'インベントリの生成は継続します（SentBytes / ReceivedBytes / 増分列は null になります）。'
}
if ($null -ne $script:PerfInstanceQueryError) {
    Write-Warning "Win32_PerfRawData_Tcpip_NetworkInterface のクエリに失敗しました（フォールバックソース利用不可）: $($script:PerfInstanceQueryError)"
}

# ---------------------------------------------------------------------------
# カウンタ スナップショット（ifIndex -> SentBytes/ReceivedBytes + 取得元）+ 診断
#   （VELO-18 / VELO-20）
#   各アダプターの取得は子ランスペース + タイムアウト（$script:StatisticsTimeoutSec）
#   で実行する — Get-NetAdapterStatistics の環境差 / WMI ストールによる無期限
#   ハングからスクリプト完走を守る。Snapshot は従来と同じ hashtable
#   （ifIndex -> @{SentBytes; ReceivedBytes; Source}）、Diagnostics はアダプター
#   ごとの記録配列（入力順保持）。統計インスタンスなし（仮想 / 一部非対応アダプター
#   で正常な状態）はフォールバックソースへ続行し、それでも取得できない場合のみ
#   呼び出し側で警告ではなくサマリーに回す。
# ---------------------------------------------------------------------------
function Get-CounterSnapshot {
    if (-not $script:StatisticsPlan.Available) {
        return [PSCustomObject]@{ Snapshot = @{}; Diagnostics = @() }
    }
    # アダプターにパフォーマンスカウンターインスタンス名を注記する（厳密解決 —
    # 不一致 / 曖昧な場合は $null のまま = フォールバック使わず NotObservable 側）
    $adapters = @(Get-NetAdapter | ForEach-Object {
            $resolve = Resolve-AdapterPerfCounterInstance `
                -Description ([string]$_.InterfaceDescription) `
                -InstanceNames $script:PerfInstanceNames
            [PSCustomObject]@{
                ifIndex              = [int]$_.ifIndex
                Name                 = [string]$_.Name
                InterfaceDescription = [string]$_.InterfaceDescription
                PerfInstanceName     = $(if ($resolve.Matched) { $resolve.InstanceName } else { $null })
            }
        })
    $records = @(Invoke-AdapterStatisticsSnapshot `
            -Adapters $adapters `
            -StatisticsGetterText $script:StatisticsGetterText `
            -SelectorName $script:StatisticsPlan.Selector `
            -TimeoutSec $script:StatisticsTimeoutSec)
    $snapshot = @{}
    foreach ($r in $records) {
        if ($r.Ok) {
            $snapshot[[int]$r.IfIndex] = @{
                SentBytes     = [long]$r.SentBytes
                ReceivedBytes = [long]$r.ReceivedBytes
                Source        = [string]$r.Source
            }
        }
    }
    return [PSCustomObject]@{ Snapshot = $snapshot; Diagnostics = $records }
}

# ---------------------------------------------------------------------------
# Tailscale 情報（アダプター + CGNAT/ULA ルート数）
# ---------------------------------------------------------------------------
function Get-TailscaleInfo {
    $tsAdapters = @(Get-NetAdapter -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -like '*Tailscale*' -or $_.InterfaceDescription -like '*Tailscale*' -or $_.InterfaceDescription -like '*Wintun*' })

    $routes = @(Get-NetRoute -ErrorAction SilentlyContinue)
    $cgnatRoutes = @($routes | Where-Object { $_.DestinationPrefix -like '100.64.*' })
    $ulaRoutes = @($routes | Where-Object { $_.DestinationPrefix -like 'fd7a:*' })

    return [PSCustomObject]@{
        AdapterCount   = $tsAdapters.Count
        Adapters       = @($tsAdapters | ForEach-Object {
                [PSCustomObject]@{
                    Name        = $_.Name
                    IfIndex     = [int]$_.ifIndex
                    Status      = [string]$_.Status
                    Description = [string]$_.InterfaceDescription
                }
            })
        CgnatRouteCount = $cgnatRoutes.Count
        UlaRouteCount   = $ulaRoutes.Count
    }
}

# ---------------------------------------------------------------------------
# インベントリ収集
# ---------------------------------------------------------------------------
function Get-AdapterInventory {
    param([bool]$IncludeWifi)

    $adapters = @(Get-NetAdapter)
    $allIpv4 = @(Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue |
        Where-Object { $_.IPAddress -notlike '169.254.*' })
    # Enumerate without a family selector so an empty IPv6 result is a
    # successful empty inventory, including on IPv4-only systems.
    $ipv6QueryFailed = $false
    try {
        $allIpv6 = @(Get-NetIPAddress -ErrorAction Stop | Where-Object { $_.AddressFamily -eq 'IPv6' })
    }
    catch {
        $ipv6QueryFailed = $true
        $allIpv6 = @()
    }
    # VELO-118: Windows の経路選択は RouteMetric + InterfaceMetric（同じアドレス
    # ファミリーの IP インターフェース）の合計で決まる。RouteMetric だけで並べると
    # インターフェースのメトリック差で順位が逆転するため、Get-NetIPInterface の
    # InterfaceMetric を (InterfaceIndex, AddressFamily) で照合して順位付けする
    # （lib の Get-DefaultRouteRanking — 同値・欠測は一意の最有力として断定しない）。
    $rawDefaultRoutes = @(Get-NetRoute -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue)
    $ipInterfaces = @(Get-NetIPInterface -AddressFamily IPv4 -ErrorAction SilentlyContinue |
        ForEach-Object {
            [PSCustomObject]@{
                InterfaceIndex  = [int]$_.InterfaceIndex
                AddressFamily   = [string]$_.AddressFamily
                InterfaceMetric = $_.InterfaceMetric
            }
        })
    $ranking = Get-DefaultRouteRanking -AddressFamily IPv4 -Interfaces $ipInterfaces -Routes @(
        $rawDefaultRoutes | ForEach-Object {
            [PSCustomObject]@{
                DestinationPrefix = [string]$_.DestinationPrefix
                NextHop           = [string]$_.NextHop
                InterfaceIndex    = [int]$_.InterfaceIndex
                InterfaceAlias    = [string]$_.InterfaceAlias
                AddressFamily     = [string]$_.AddressFamily
                RouteMetric       = $_.RouteMetric
            }
        })
    $defaultRoutes = @($ranking.Routes)

    $rows = @()
    foreach ($a in $adapters) {
        $ipv4Addrs = @($allIpv4 | Where-Object { [int]$_.InterfaceIndex -eq [int]$a.ifIndex })
        $primary = $ipv4Addrs | Select-Object -First 1
        $ipv6 = @($allIpv6 | Where-Object { [int]$_.InterfaceIndex -eq [int]$a.ifIndex } |
            ForEach-Object { '{0}/{1}' -f $_.IPAddress, $_.PrefixLength })
        $primaryIp = if ($primary) { [string]$primary.IPAddress } else { $null }

        $reason = Get-AdapterExclusionReason `
            -Name ([string]$a.Name) `
            -Description ([string]$a.InterfaceDescription) `
            -Virtual $a.Virtual `
            -PhysicalMediaType ([string]$a.PhysicalMediaType) `
            -IncludeWifi:$IncludeWifi `
            -Status ([string]$a.Status) `
            -IPv4 $primaryIp

        # 物理性の補助シグナル（プロパティが存在する個体のみ）
        $hwIf = $null
        $conn = $null
        if ($a.PSObject.Properties.Name -contains 'HardwareInterface') { $hwIf = $a.HardwareInterface }
        if ($a.PSObject.Properties.Name -contains 'ConnectorPresent') { $conn = $a.ConnectorPresent }

        $gw = @($defaultRoutes | Where-Object { [int]$_.InterfaceIndex -eq [int]$a.ifIndex } |
            Select-Object -First 1)

        $rows += [PSCustomObject]@{
            Name            = [string]$a.Name
            IfIndex         = [int]$a.ifIndex
            Description     = [string]$a.InterfaceDescription
            MacAddress      = [string]$a.MacAddress
            Status          = [string]$a.Status
            LinkSpeed       = [string]$a.LinkSpeed
            LinkSpeedMbps   = Convert-LinkSpeedToMbps $a.LinkSpeed
            PhysicalMediaType = [string]$a.PhysicalMediaType
            Virtual         = $a.Virtual
            HwInterface     = $hwIf
            Connector       = $conn
            IPv4            = $(if ($ipv4Addrs.Count -gt 0) { ($ipv4Addrs | ForEach-Object { $_.IPAddress }) -join ', ' } else { $null })
            PrefixLength    = $(if ($primary) { $primary.PrefixLength } else { $null })
            HasDefaultRoute = ($gw.Count -gt 0)
            DefaultGateway  = $(if ($gw.Count -gt 0) { [string]($gw[0]).NextHop } else { $null })
            Candidate       = ($null -eq $reason)
            ExcludedReason  = $reason
            IPv6            = $ipv6
            IPv6Status      = $(if ($ipv6QueryFailed) { 'QueryFailed' } elseif ($ipv6.Count) { 'Assigned' } else { 'Unassigned' })
        }
    }
    return [PSCustomObject]@{
        Rows               = $rows
        # 合計メトリック昇順（欠測は末尾）。VELO-118 で InterfaceMetric / TotalMetric /
        # MetricStatus を追加（既存プロパティは不変・加算のみ。RouteMetric は欠測時 null）。
        DefaultRoutes      = @($defaultRoutes | ForEach-Object {
                [PSCustomObject]@{
                    DestinationPrefix = $_.DestinationPrefix
                    NextHop           = $_.NextHop
                    InterfaceIndex    = $_.InterfaceIndex
                    InterfaceAlias    = $_.InterfaceAlias
                    RouteMetric       = $_.RouteMetric
                    InterfaceMetric   = $_.InterfaceMetric
                    TotalMetric       = $_.TotalMetric
                    MetricStatus      = $_.MetricStatus
                }
            })
        DefaultRouteChoice = $ranking.Best
    }
}

# ===========================================================================
# メイン
# ===========================================================================

Write-Host '=== VELOCIX NIC 診断インベントリ (nic-inventory.ps1) ===' -ForegroundColor Cyan
Write-Host "Computer: $env:COMPUTERNAME / 取得: $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')"

$beforeResult = Get-CounterSnapshot
$before = $beforeResult.Snapshot
$statsDiagnostics = @($beforeResult.Diagnostics)
$inv = Get-AdapterInventory -IncludeWifi:$IncludeWifi
$after = $null
if ($SampleIntervalSec -gt 0) {
    Write-Host "${SampleIntervalSec} 秒後にカウンタを再サンプリングします（この間は何も送信しません）..." -ForegroundColor Yellow
    Start-Sleep -Seconds $SampleIntervalSec
    $after = (Get-CounterSnapshot).Snapshot
}

$tsInfo = Get-TailscaleInfo

# VELO-165: DNS サーバーを (InterfaceIndex, AddressFamily) で照合して各行の末尾に追加する
$dnsSnapshot = Get-DnsServerSnapshot
if ($null -ne $dnsSnapshot.QueryError) {
    Write-Warning "DNS サーバーの取得に失敗しました（取得できなかった行は QueryFailed。インベントリは継続します）: $($dnsSnapshot.QueryError)"
}
foreach ($row in $inv.Rows) {
    foreach ($family in 'IPv4', 'IPv6') {
        $dns = Resolve-AdapterDnsServers -InterfaceIndex $row.IfIndex -AddressFamily $family -Snapshot $dnsSnapshot
        $row | Add-Member -NotePropertyName "Dns$family" -NotePropertyValue $dns.Servers
        $row | Add-Member -NotePropertyName "Dns${family}Status" -NotePropertyValue $dns.Status
    }
}

# VELO-118: コンソール表示と JSON 要約は同じ判定（$inv.DefaultRouteChoice）と
# 同じラベル（$bestRouteName）を使う。同値・欠測は一意の最有力として表示しない。
function Format-RouteInterfaceLabel {
    param([int]$IfIndex)
    $row = $inv.Rows | Where-Object { $_.IfIndex -eq $IfIndex } | Select-Object -First 1
    $route = $inv.DefaultRoutes | Where-Object { $_.InterfaceIndex -eq $IfIndex } | Select-Object -First 1
    $name = if ($row) { $row.Name } elseif ($route) { $route.InterfaceAlias } else { '' }
    return "ifIndex $IfIndex ($name)"
}
$choice = $inv.DefaultRouteChoice
$choiceLabels = @($choice.InterfaceIndexes | ForEach-Object { Format-RouteInterfaceLabel -IfIndex $_ })
$bestRouteName = switch ($choice.Status) {
    'Unique'        { "$($choiceLabels[0]) / 合計メトリック $($choice.TotalMetric)" }
    'Tie'           { "同値のため一意に決定できません: $($choiceLabels -join ', ') / 合計メトリック $($choice.TotalMetric)" }
    'Indeterminate' { 'メトリック欠測のため判定できません' }
    default         { 'なし' }
}

foreach ($row in $inv.Rows) {
    # VELO-20: 取得元（Source）を記録する。前後で取得元が異なる場合は累積値の
    # 起点が異なるため増分を比較不能 → null（accept-physical-nics.ps1 の
    # NOT_OBSERVABLE 判定と同じ方針）。
    $row | Add-Member -NotePropertyName CounterSource `
        -NotePropertyValue $(if ($before[$row.IfIndex]) { $before[$row.IfIndex].Source } else { $null })
    if ($after) {
        $b = $before[$row.IfIndex]
        $a = $after[$row.IfIndex]
        if ($b -and $a -and $b.Source -eq $a.Source) {
            $row | Add-Member -NotePropertyName SentDeltaBytes -NotePropertyValue ($a.SentBytes - $b.SentBytes)
            $row | Add-Member -NotePropertyName ReceivedDeltaBytes -NotePropertyValue ($a.ReceivedBytes - $b.ReceivedBytes)
        }
        else {
            $row | Add-Member -NotePropertyName SentDeltaBytes -NotePropertyValue $null
            $row | Add-Member -NotePropertyName ReceivedDeltaBytes -NotePropertyValue $null
        }
    }
}

Write-Host ''
Write-Host '--- アダプター一覧 ---'
$inv.Rows |
    Format-Table Name, IfIndex, Status, LinkSpeedMbps, Virtual, Candidate, IPv4, DefaultGateway, ExcludedReason -AutoSize |
    Out-String -Width 240 | Write-Host

Write-Host '--- 既定ルート (0.0.0.0/0) ---'
if ($inv.DefaultRoutes.Count -gt 0) {
    $inv.DefaultRoutes |
        Format-Table InterfaceIndex, InterfaceAlias, NextHop, RouteMetric, InterfaceMetric, TotalMetric, MetricStatus -AutoSize |
        Out-String -Width 200 | Write-Host
    Write-Host "最有力（合計メトリック = RouteMetric + InterfaceMetric が最小）: $bestRouteName"
    Write-Host "  判定: $($choice.Status) / $($choice.Reason)"
}
else {
    Write-Host '既定ルートなし'
}

Write-Host ''
Write-Host "Tailscale: アダプター $($tsInfo.AdapterCount) 個 / CGNAT(100.64.*) ルート $($tsInfo.CgnatRouteCount) 本 / ULA(fd7a:*) ルート $($tsInfo.UlaRouteCount) 本"
foreach ($ta in $tsInfo.Adapters) {
    Write-Host "  - $($ta.Name) (ifIndex $($ta.IfIndex)): $($ta.Status)"
}

$candidates = @($inv.Rows | Where-Object { $_.Candidate })
Write-Host ''
Write-Host ("候補（物理）NIC: {0} 個 / 全アダプター: {1} 個" -f $candidates.Count, $inv.Rows.Count)
if ($candidates.Count -lt 2) {
    Write-Warning '候補 NIC が 2 未満です。帯域合算の受入ゲート（2 NIC 比較）には 2 本以上の物理 NIC が必要です。アダプター状態・除外理由を確認してください。'
}
foreach ($c in $candidates) {
    if ($c.HwInterface -eq $false) {
        Write-Warning "NIC '$($c.Name)' は HardwareInterface=False です。物理 NIC 判定を確認してください。"
    }
}

# ---------------------------------------------------------------------------
# NIC カウンタ サンプリング診断（VELO-18 / VELO-20）
#   VELO-20 以降、ガッターは「統計インスタンスなし」（CmdletizationQuery_NotFound* —
#   仮想・USB NIC 等で正常的な状態）をエラーとして昇格させず、
#   Win32_PerfRawData_Tcpip_NetworkInterface へのフォールバックを内部で行う。
#   したがって記録は次のいずれかになる:
#     Ok（Source=NetAdapterStatistics / PerfCounterRaw）— 取得成功
#     NoData（Detail=理由）— 統計インスタンスなし かつ フォールバックも不可
#     Timeout / Error — 予期しない状態（アダプター名付きで警告）
#   カウンタが取得できなかった候補 NIC は、カウンタ検証（送出検証 — VELO-10 /
#   VELO-20: NOT_OBSERVABLE）ができないため個別に警告する。
# ---------------------------------------------------------------------------
if ($script:StatisticsPlan.Available) {
    Write-Host ''
    Write-Host '--- NIC カウンタ サンプリング診断 (Get-NetAdapterStatistics + フォールバック) ---'
    Write-Host "モード: -$($script:StatisticsPlan.Selector) / アダプターごとタイムアウト: $($script:StatisticsTimeoutSec) 秒"
    Write-Host "理由: $($script:StatisticsPlan.Reason)"

    $okRecords        = @($statsDiagnostics | Where-Object { $_.Ok })
    $timeoutRecords   = @($statsDiagnostics | Where-Object { $_.Failure -eq 'Timeout' })
    $errorRecords     = @($statsDiagnostics | Where-Object { $_.Failure -eq 'Error' })
    $noDataRecords    = @($statsDiagnostics | Where-Object { $_.Failure -eq 'NoData' })
    # 取得元の内訳（VELO-20: 統計インスタンスあり vs パフォーマンスカウンターフォールバック）
    $nasRecords       = @($okRecords | Where-Object { $_.Source -eq 'NetAdapterStatistics' })
    $perfRecords      = @($okRecords | Where-Object { $_.Source -eq 'PerfCounterRaw' })

    $okNames = if ($okRecords.Count -gt 0) { ' (' + (($okRecords | ForEach-Object { $_.Name }) -join ', ') + ')' } else { '' }
    Write-Host ("取得: {0}/{1} アダプター{2}" -f $okRecords.Count, $statsDiagnostics.Count, $okNames)
    Write-Host ("  取得元内訳: NetAdapterStatistics {0} 個 / PerfCounterRaw（フォールバック） {1} 個" -f $nasRecords.Count, $perfRecords.Count)
    foreach ($pr in $perfRecords) {
        Write-Host ("  [フォールバック] {0} (ifIndex {1}): 統計インスタンスなし → Win32_PerfRawData_Tcpip_NetworkInterface" -f $pr.Name, $pr.IfIndex)
    }
    Write-Host ("タイムアウト: {0} / エラー: {1} / データなし（取得不能）: {2}" -f `
            $timeoutRecords.Count, $errorRecords.Count, $noDataRecords.Count)

    foreach ($t in $timeoutRecords) {
        Write-Warning "アダプター '$($t.Name)' (ifIndex $($t.IfIndex)): $($t.Detail)"
    }
    foreach ($e in $errorRecords) {
        Write-Warning "アダプター '$($e.Name)' (ifIndex $($e.IfIndex)): カウンタ取得失敗 [$($e.ErrorId) / $($e.ErrorCategory)]: $($e.Detail)"
    }
    foreach ($nd in $noDataRecords) {
        Write-Host ("  [取得不能] {0} (ifIndex {1}): {2}" -f $nd.Name, $nd.IfIndex, $nd.Detail)
    }
    if ($statsDiagnostics.Count -gt 0 -and $okRecords.Count -eq 0) {
        Write-Warning 'NIC カウンタのサンプリングが全アダプターで失敗しました — 環境差の可能性があります。インベントリ自体は有効です（カウンタは null）。'
    }

    foreach ($c in $candidates) {
        if (-not $before.ContainsKey($c.IfIndex)) {
            Write-Warning "候補 NIC '$($c.Name)' (ifIndex $($c.IfIndex)) はカウンタを取得できていません — この NIC のカウンタ検証（送出検証 — VELO-10 / VELO-20: NOT_OBSERVABLE）はできません。詳細は scripts/diagnose-nic-statistics.ps1 で確認できます。"
        }
    }
}

# ---------------------------------------------------------------------------
# 出力（JSON / CSV）
# ---------------------------------------------------------------------------
if ($OutputDir) {
    $directory = (New-Item -ItemType Directory -Path $OutputDir -Force).FullName
    $stamp = Get-Date -Format 'yyyyMMdd_HHmmss'
    $stem = "nic-inventory_${stamp}_$([guid]::NewGuid().ToString('N'))"
    $jsonPath = Join-Path $directory "$stem.json"
    $csvPath = Join-Path $directory "$stem.csv"

    $report = [PSCustomObject]@{
        GeneratedAt       = (Get-Date).ToString('s')
        ComputerName      = $env:COMPUTERNAME
        IncludeWifi       = [bool]$IncludeWifi
        SampleIntervalSec = $SampleIntervalSec
        Summary           = [PSCustomObject]@{
            TotalAdapters        = $inv.Rows.Count
            CandidateCount       = $candidates.Count
            DefaultRouteInterface = $bestRouteName
            # VELO-118: 構造化された判定（Status = Unique / Tie / Indeterminate /
            # NoDefaultRoute）。DefaultRouteInterface はコンソールと同じ表示ラベル。
            DefaultRouteChoice    = $choice
            TailscaleAdapterCount = $tsInfo.AdapterCount
        }
        Adapters          = $inv.Rows
        DefaultRoutes     = $inv.DefaultRoutes
        Tailscale         = $tsInfo
    }

    $csvRows = foreach ($row in $inv.Rows) {
        [PSCustomObject]@{
            Name            = $row.Name
            IfIndex         = $row.IfIndex
            Status          = $row.Status
            LinkSpeedMbps   = $row.LinkSpeedMbps
            PhysicalMediaType = $row.PhysicalMediaType
            Virtual         = $row.Virtual
            HwInterface     = $row.HwInterface
            Connector       = $row.Connector
            IPv4            = $row.IPv4
            PrefixLength    = $row.PrefixLength
            HasDefaultRoute = $row.HasDefaultRoute
            DefaultGateway  = $row.DefaultGateway
            Candidate       = $row.Candidate
            ExcludedReason  = $row.ExcludedReason
            SentBytes       = $(if ($before[$row.IfIndex]) { $before[$row.IfIndex].SentBytes } else { $null })
            ReceivedBytes   = $(if ($before[$row.IfIndex]) { $before[$row.IfIndex].ReceivedBytes } else { $null })
            CounterSource   = $row.CounterSource
            SentDeltaBytes  = $row.SentDeltaBytes
            ReceivedDeltaBytes = $row.ReceivedDeltaBytes
            IPv6            = $row.IPv6 -join ', '
            IPv6Status      = $row.IPv6Status
        }
    }
    # VELO-165: DNS 列は既存列の後ろに追加する（順序は JSON の配列と同じ）
    foreach ($csvRow in $csvRows) {
        $row = $inv.Rows | Where-Object { $_.IfIndex -eq $csvRow.IfIndex } | Select-Object -First 1
        foreach ($family in 'IPv4', 'IPv6') {
            $csvRow | Add-Member -NotePropertyName "Dns$family" -NotePropertyValue ($row."Dns$family" -join ', ')
            $csvRow | Add-Member -NotePropertyName "Dns${family}Status" -NotePropertyValue $row."Dns${family}Status"
        }
    }
    # Publish the discoverable JSON last. File.Move never overwrites existing evidence.
    $stage = (New-Item -ItemType Directory -Path (Join-Path $directory "$stem.tmp")).FullName
    $stageJson = Join-Path $stage 'report.json'
    $stageCsv = Join-Path $stage 'report.csv'
    try {
        $report | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $stageJson -Encoding UTF8
        $csvRows | Export-Csv -LiteralPath $stageCsv -NoTypeInformation -Encoding UTF8
        [IO.File]::Move($stageCsv, $csvPath)
        try {
            [IO.File]::Move($stageJson, $jsonPath)
        }
        catch {
            [IO.File]::Delete($csvPath)
            throw
        }
    }
    finally {
        [IO.File]::Delete($stageCsv)
        [IO.File]::Delete($stageJson)
        [IO.Directory]::Delete($stage)
    }

    Write-Host ''
    Write-Host "JSON: $jsonPath"
    Write-Host "CSV : $csvPath"
}

Write-Host ''
Write-Host '完了（読み取りのみ。ネットワーク設定の変更・トラフィック生成は行っていません）。'
