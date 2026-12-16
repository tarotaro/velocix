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
      - Get-NetAdapterStatistics のカウンタ（絶対値。
        -SampleIntervalSec 指定時は 2 回サンプリングした差分）
      - Tailscale アダプター / Tailscale ルート (100.64.*, fd7a:*) の存在
      - 候補判定: 物理候補 vs 除外（理由付き。lib/VelocixAcceptance.ps1 の
        Get-AdapterExclusionReason — verify-bandwidth.ps1 と同じ判定基準）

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
    必要環境: Windows 10/11 + NetAdapter モジュール（標準同梱）。
      PowerShell 5.1 以上（7 推奨 — 5.1 のコンソールでは日本語が
      コードページにより文字化けすることがある）。
    このスクリプトは macOS 環境で作成のため Windows 実機未実行（誠実な報告:
    未検証）。ロジック部分の静的検証は scripts/tests/Test-VelocixAcceptance.ps1、
    構文チェックは scripts/build.ps1（CI 含む）で実施。
    エンコーディング: UTF-8 (BOM なし) / LF — scripts/build.ps1 と同じ規約。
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
# カウンタ スナップショット（ifIndex -> SentBytes/ReceivedBytes）
# ---------------------------------------------------------------------------
function Get-CounterSnapshot {
    $snapshot = @{}
    foreach ($a in @(Get-NetAdapter)) {
        $s = Get-NetAdapterStatistics -InterfaceIndex $a.ifIndex -ErrorAction SilentlyContinue
        if ($s) {
            $snapshot[[int]$a.ifIndex] = @{
                SentBytes     = [long]$s.SentBytes
                ReceivedBytes = [long]$s.ReceivedBytes
            }
        }
    }
    return $snapshot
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
    $defaultRoutes = @(Get-NetRoute -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue |
        Sort-Object -Property RouteMetric)

    $rows = @()
    foreach ($a in $adapters) {
        $ipv4Addrs = @($allIpv4 | Where-Object { [int]$_.InterfaceIndex -eq [int]$a.ifIndex })
        $primary = $ipv4Addrs | Select-Object -First 1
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
        }
    }
    return [PSCustomObject]@{
        Rows          = $rows
        DefaultRoutes = @($defaultRoutes | ForEach-Object {
                [PSCustomObject]@{
                    DestinationPrefix = [string]$_.DestinationPrefix
                    NextHop           = [string]$_.NextHop
                    InterfaceIndex    = [int]$_.InterfaceIndex
                    InterfaceAlias    = [string]$_.InterfaceAlias
                    RouteMetric       = [int]$_.RouteMetric
                }
            })
    }
}

# ===========================================================================
# メイン
# ===========================================================================

Write-Host '=== VELOCIX NIC 診断インベントリ (nic-inventory.ps1) ===' -ForegroundColor Cyan
Write-Host "Computer: $env:COMPUTERNAME / 取得: $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')"

$before = Get-CounterSnapshot
$inv = Get-AdapterInventory -IncludeWifi:$IncludeWifi
$after = $null
if ($SampleIntervalSec -gt 0) {
    Write-Host "${SampleIntervalSec} 秒後にカウンタを再サンプリングします（この間は何も送信しません）..." -ForegroundColor Yellow
    Start-Sleep -Seconds $SampleIntervalSec
    $after = Get-CounterSnapshot
}

$tsInfo = Get-TailscaleInfo

$bestRoute = $inv.DefaultRoutes | Select-Object -First 1
$bestRouteName = if ($bestRoute) {
    $alias = $inv.Rows | Where-Object { $_.IfIndex -eq $bestRoute.InterfaceIndex } | Select-Object -First 1
    "ifIndex $($bestRoute.InterfaceIndex) ($(if ($alias) { $alias.Name } else { $bestRoute.InterfaceAlias }))"
} else { 'なし' }

foreach ($row in $inv.Rows) {
    if ($after) {
        $b = $before[$row.IfIndex]
        $a = $after[$row.IfIndex]
        if ($b -and $a) {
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
    $inv.DefaultRoutes | Format-Table -AutoSize | Out-String -Width 200 | Write-Host
    Write-Host "最有力（メトリック最小）: $bestRouteName"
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
# 出力（JSON / CSV）
# ---------------------------------------------------------------------------
if ($OutputDir) {
    if (-not (Test-Path $OutputDir)) { New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null }
    $stamp = Get-Date -Format 'yyyyMMdd_HHmmss'
    $jsonPath = Join-Path $OutputDir "nic-inventory_$stamp.json"
    $csvPath = Join-Path $OutputDir "nic-inventory_$stamp.csv"

    $report = [PSCustomObject]@{
        GeneratedAt       = (Get-Date).ToString('s')
        ComputerName      = $env:COMPUTERNAME
        IncludeWifi       = [bool]$IncludeWifi
        SampleIntervalSec = $SampleIntervalSec
        Summary           = [PSCustomObject]@{
            TotalAdapters        = $inv.Rows.Count
            CandidateCount       = $candidates.Count
            DefaultRouteInterface = $bestRouteName
            TailscaleAdapterCount = $tsInfo.AdapterCount
        }
        Adapters          = $inv.Rows
        DefaultRoutes     = $inv.DefaultRoutes
        Tailscale         = $tsInfo
    }
    $report | ConvertTo-Json -Depth 10 | Set-Content -Path $jsonPath -Encoding UTF8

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
            SentDeltaBytes  = $row.SentDeltaBytes
            ReceivedDeltaBytes = $row.ReceivedDeltaBytes
        }
    }
    $csvRows | Export-Csv -Path $csvPath -NoTypeInformation -Encoding UTF8

    Write-Host ''
    Write-Host "JSON: $jsonPath"
    Write-Host "CSV : $csvPath"
}

Write-Host ''
Write-Host '完了（読み取りのみ。ネットワーク設定の変更・トラフィック生成は行っていません）。'
