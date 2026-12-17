<#
.SYNOPSIS
    VELOCIX — lib/VelocixAcceptance.ps1 のロジック検証（クロスプラットフォーム・VELO-8）

.DESCRIPTION
    scripts/lib/VelocixAcceptance.ps1 の純粋関数を合成データで検証する
    テストハーネス。Windows 固有情報を一切使わないため macOS / Linux の
    pwsh 7 でも実行でき、CI (scripts/build.ps1 の構文チェック後) にも組み込める。

    検証対象:
      - Convert-LinkSpeedToMbps       : bps 数値 / "2.5 Gbps" 文字列変換
      - Get-AdapterExclusionReason    : 物理候補 vs 除外判定（仮想/VPN/無線/状態/IPv4）
      - Test-NicFilterAmbiguity       : multilan transfer --nic 部分一致の曖昧性検出
      - Test-NicExactNameAmbiguity    : multilan transfer --nic-exact 完全一致の名前重複検出（VELO-12）
      - Get-EffectiveQuietThresholdMB : 静寂閾値（固定 vs 転送量比）
      - Test-CounterVerification      : NIC カウンタ vs アプリ転送量の整合
      - Get-Median / Get-Cov / Get-StatisticsSummary : 統計の正しさ
      - ConvertFrom-TransferStats     : multilan transfer --json パース + 異常系
      - ConvertFrom-AdapterListJson   : multilan list --json パース + 異常系

    注意（誠実な報告）:
      このテストは「スクリプトのロジック」を検証するもので、
      実機での帯域計測・NIC カウンタ整合・Windows 固有情報の取得を
      検証するものではない。それらは docs/BUILD_GUIDE.md セクション 9 の
      実機ゲート手順（Windows 11 実機で実施）が正本。
      期待値はすべて合成データ由来（実測値ではない）。

.EXAMPLE
    pwsh -File scripts/tests/Test-VelocixAcceptance.ps1
    pwsh -File scripts/tests/Test-VelocixAcceptance.ps1 -Verbose

.NOTES
    作成: opencode-mac (QA / 補助実装) / 2026-12-17 (VELO-8)
    実行: pwsh 7 推奨（PowerShell 5.1 でも動作する想定）。
    終了コード: 0 = 全パス / 1 = 失敗あり。
#>

[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot '../lib/VelocixAcceptance.ps1')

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
    $eq = ($null -eq $Expected -and $null -eq $Actual) -or ($null -ne $Expected -and $null -ne $Actual -and $Expected -eq $Actual)
    if ($eq) {
        $script:Pass++
        Write-Verbose "PASS: $Name"
    }
    else {
        $script:Fail++
        Write-Host "FAIL: $Name (期待: '$Expected' / 実際: '$Actual')" -ForegroundColor Red
    }
}

function Assert-Throws {
    param([scriptblock]$Block, [string]$Name)
    try {
        & $Block | Out-Null
        $script:Fail++
        Write-Host "FAIL: $Name (例外が投げられませんでした)" -ForegroundColor Red
    }
    catch {
        $script:Pass++
        Write-Verbose "PASS: $Name"
    }
}

Write-Host '=== lib/VelocixAcceptance.ps1 ロジック検証（合成データ）===' -ForegroundColor Cyan

# ---------------------------------------------------------------------------
# Convert-LinkSpeedToMbps
# ---------------------------------------------------------------------------
Assert-Equal 2500 (Convert-LinkSpeedToMbps ([long]2500000000)) 'LinkSpeed 数値 bps → 2500 Mbps'
Assert-Equal 1000 (Convert-LinkSpeedToMbps ([long]1000000000)) 'LinkSpeed 数値 bps 1G → 1000 Mbps'
Assert-Equal 2500 (Convert-LinkSpeedToMbps '2.5 Gbps') 'LinkSpeed 文字列 "2.5 Gbps" → 2500 Mbps'
Assert-Equal 1000 (Convert-LinkSpeedToMbps '1 Gbps') 'LinkSpeed 文字列 "1 Gbps" → 1000 Mbps'
Assert-Equal 100 (Convert-LinkSpeedToMbps '100 Mbps') 'LinkSpeed 文字列 "100 Mbps" → 100 Mbps'
Assert-Equal 1000 (Convert-LinkSpeedToMbps '1.0 Gbps') 'LinkSpeed 文字列 "1.0 Gbps" → 1000 Mbps'
Assert-Equal 0 (Convert-LinkSpeedToMbps $null) 'LinkSpeed null → 0（不明）'
Assert-Equal 0 (Convert-LinkSpeedToMbps '') 'LinkSpeed 空文字 → 0（不明）'
Assert-Equal 0 (Convert-LinkSpeedToMbps 'Unknown') 'LinkSpeed 不正値 → 0（不明）'

# ---------------------------------------------------------------------------
# Get-AdapterExclusionReason（物理候補の判定基準）
# ---------------------------------------------------------------------------
$reason = Get-AdapterExclusionReason -Name 'Ethernet' -Description 'Killer E3100G 2.5GbE' -Virtual $false `
    -PhysicalMediaType '802.3' -Status 'Up' -IPv4 '192.168.1.10'
Assert-True ($null -eq $reason) '有線 物理 NIC (802.3/Up/IPv4 あり) → 候補'

$reason = Get-AdapterExclusionReason -Name 'Tailscale' -Description 'Tailscale Tunnel' -Virtual $false `
    -PhysicalMediaType '802.3' -Status 'Up' -IPv4 '100.64.0.1'
Assert-Equal '仮想/VPN/Tailscale 名パターン一致' $reason 'Tailscale 名前 → 除外'

$reason = Get-AdapterExclusionReason -Name 'vEthernet (WSL)' -Description 'Hyper-V Virtual Ethernet Adapter' -Virtual $true `
    -PhysicalMediaType '802.3' -Status 'Up' -IPv4 '172.20.0.1'
Assert-Equal '仮想アダプター (Virtual=True)' $reason 'Virtual=True → 除外（Virtual 判定が最優先）'

$reason = Get-AdapterExclusionReason -Name 'Wi-Fi' -Description 'Intel Wi-Fi 6' -Virtual $false `
    -PhysicalMediaType '802.11' -Status 'Up' -IPv4 '192.168.1.11'
Assert-True ($reason -like '無線*') '無線 (802.11) → 除外（既定）'

$reason = Get-AdapterExclusionReason -Name 'Wi-Fi' -Description 'Intel Wi-Fi 6' -Virtual $false `
    -PhysicalMediaType '802.11' -IncludeWifi:$true -Status 'Up' -IPv4 '192.168.1.11'
Assert-True ($null -eq $reason) '無線 + -IncludeWifi → 候補'

$reason = Get-AdapterExclusionReason -Name 'Ethernet 2' -Description 'USB 2.5GbE' -Virtual $false `
    -PhysicalMediaType '802.3' -Status 'Disconnected' -IPv4 $null
Assert-True ($reason -like 'Status=*') 'Disconnected → 除外'

$reason = Get-AdapterExclusionReason -Name 'Ethernet 3' -Description 'Killer E3100G' -Virtual $false `
    -PhysicalMediaType '802.3' -Status 'Up' -IPv4 $null
Assert-Equal 'IPv4 アドレスなし' $reason 'IPv4 なし → 除外'

$reason = Get-AdapterExclusionReason -Name 'WireGuard Tunnel' -Description 'WireGuard' -Virtual $false `
    -PhysicalMediaType '802.3' -Status 'Up' -IPv4 '10.0.0.2'
Assert-Equal '仮想/VPN/Tailscale 名パターン一致' $reason 'WireGuard 名前 → 除外'

# ---------------------------------------------------------------------------
# Test-NicFilterAmbiguity（--nic 部分一致の曖昧性 — VELO-8 で確認した既知の制限）
# ---------------------------------------------------------------------------
$names = @('Ethernet', 'Ethernet 2', 'Tailscale', 'Wi-Fi')
$amb = Test-NicFilterAmbiguity -TargetName 'Ethernet' -AllNames $names
Assert-True $amb.Ambiguous '"Ethernet" は "Ethernet 2" にも部分一致 → 曖昧'
Assert-Equal 2 $amb.Matches.Count '曖昧一致は 2 件（Ethernet, Ethernet 2）'

$amb = Test-NicFilterAmbiguity -TargetName 'Ethernet 2' -AllNames $names
Assert-True (-not $amb.Ambiguous) '"Ethernet 2" は一意 → 非曖昧'
Assert-Equal 1 $amb.Matches.Count '非曖昧一致は 1 件'

$amb = Test-NicFilterAmbiguity -TargetName 'Realtek' -AllNames @('Killer E3100G', 'USB 2.5GbE NIC')
Assert-True (-not $amb.Ambiguous) '部分一致なし → 非曖昧（一致 0 件）'
Assert-Equal 0 $amb.Matches.Count '一致 0 件'

$amb = Test-NicFilterAmbiguity -TargetName 'Ethernet' -AllNames @('Killer E3100G', 'USB 2.5GbE NIC')
Assert-True (-not $amb.Ambiguous) '他名に部分一致しない → 非曖昧（一致 0 件でも曖昧ではない）'

$amb = Test-NicFilterAmbiguity -TargetName 'ETHERNET' -AllNames @('Ethernet', 'Other')
Assert-True (-not $amb.Ambiguous) '大文字小文字を無視しても 1 件 → 非曖昧'

# ---------------------------------------------------------------------------
# Test-NicExactNameAmbiguity（--nic-exact 完全一致の名前重複 — VELO-12）
# ---------------------------------------------------------------------------
$names = @('Ethernet', 'Ethernet 2', 'Tailscale', 'Wi-Fi')

# 部分一致では曖昧（Ethernet ⊂ Ethernet 2）だが、完全一致では一意 —
# これが VELO-12（--nic-exact）で解消する主要ケース。
$amb = Test-NicExactNameAmbiguity -TargetName 'Ethernet' -AllNames $names
Assert-True (-not $amb.Ambiguous) '"Ethernet" は完全一致では 1 件（"Ethernet 2" は部分一致のみ）→ 非曖昧'
Assert-Equal 1 $amb.Matches.Count '完全一致は 1 件（Ethernet のみ）'
Assert-Equal 'Ethernet' $amb.Matches[0] '完全一致の対象はターゲット名自身の行'

# 部分一致検出（対照群: Test-NicFilterAmbiguity は曖昧と判定する）
$partial = Test-NicFilterAmbiguity -TargetName 'Ethernet' -AllNames $names
Assert-True $partial.Ambiguous '（対照）同じデータで部分一致検出は曖昧 → 完全一致と判定が異なる'

# 同名の重複 → 曖昧（CLI はこのケースで送信前に exit 2 する）
$amb = Test-NicExactNameAmbiguity -TargetName 'Ethernet' -AllNames @('Ethernet', 'Ethernet', 'Ethernet 2')
Assert-True $amb.Ambiguous '同名 "Ethernet" が 2 本 → 曖昧（--nic-exact は exit 2）'
Assert-Equal 2 $amb.Matches.Count '曖昧一致は 2 件'

# 大文字小文字を区別しない完全一致（CLI の OrdinalIgnoreCase と同じ）
$amb = Test-NicExactNameAmbiguity -TargetName 'ETHERNET' -AllNames @('Ethernet', 'Other')
Assert-True (-not $amb.Ambiguous) '大文字違い "ETHERNET" vs "Ethernet" → 完全一致 1 件 → 非曖昧'

$amb = Test-NicExactNameAmbiguity -TargetName 'Ethernet' -AllNames @('Ethernet', 'ethernet')
Assert-True $amb.Ambiguous '"Ethernet" と "ethernet" の重複 → 大文字小文字を無視して 2 件 → 曖昧'

# 部分一致は誤検出しない（"Ethernet 2" だけの手動構成で "Ethernet" は一致 0 件）
$amb = Test-NicExactNameAmbiguity -TargetName 'Ethernet' -AllNames @('Ethernet 2')
Assert-True (-not $amb.Ambiguous) '"Ethernet 2" のみ → 完全一致 0 件 → 非曖昧（部分一致と違い誤検出しない）'
Assert-Equal 0 $amb.Matches.Count '完全一致 0 件'

# 空白はトリムしない（CLI と同じ完全一致）
$amb = Test-NicExactNameAmbiguity -TargetName ' Ethernet ' -AllNames @('Ethernet', ' Ethernet ')
Assert-True (-not $amb.Ambiguous) '前後空白ありはトリムされず 1 件 → 非曖昧（"Ethernet" 行とは別文字列）'

# ---------------------------------------------------------------------------
# Get-EffectiveQuietThresholdMB
# ---------------------------------------------------------------------------
$thr = Get-EffectiveQuietThresholdMB -AppBytes (100MB) -FixedMB 1.0 -RelativePercent 0.5
Assert-Equal 1.0 $thr '転送 100MB x 0.5% = 0.5MB < 固定 1MB → 固定値採用'

$thr = Get-EffectiveQuietThresholdMB -AppBytes (10GB) -FixedMB 1.0 -RelativePercent 0.5
# 10 GiB = 10240 MiB、0.5% = 51.2 MiB > 固定 1 MiB → 相対値採用
Assert-Equal 51.2 $thr '転送 10GiB x 0.5% = 51.2MiB > 固定 1MiB → 相対値採用'

# ---------------------------------------------------------------------------
# Test-CounterVerification（実送出 NIC 確認の中核ロジック）
# ---------------------------------------------------------------------------
$ver = Test-CounterVerification -AppBytes (1000MB) -CounterDeltaBytes (999MB)
Assert-True $ver.Ok 'カウンタ 999MB / アプリ 1000MB (比 0.999) → OK'
Assert-True ($ver.Ratio -eq 0.999) 'Ratio = 0.999'

$ver = Test-CounterVerification -AppBytes (1000MB) -CounterDeltaBytes (500MB)
Assert-True (-not $ver.Ok) 'カウンタ 500MB / アプリ 1000MB (比 0.5) → NG'

$ver = Test-CounterVerification -AppBytes 0 -CounterDeltaBytes 500MB
Assert-True (-not $ver.Ok) 'アプリ転送 0 → NG（無意味な整合）'

$ver = Test-CounterVerification -AppBytes (1000MB) -CounterDeltaBytes (-5MB)
Assert-True (-not $ver.Ok) 'カウンタ増分負（リセット等）→ NG'

$ver = Test-CounterVerification -AppBytes (1000MB) -CounterDeltaBytes (1000MB) -MinRatio 0.9
Assert-True $ver.Ok 'カウンタ = アプリ（比 1.0, 閾値 0.9）→ OK'

# ---------------------------------------------------------------------------
# 統計: Get-Median / Get-Cov / Get-StatisticsSummary
# ---------------------------------------------------------------------------
Assert-Equal 3 (Get-Median @(1, 5, 3)) 'Median 奇数件'
Assert-Equal 4 (Get-Median @(1, 3, 5, 7)) 'Median 偶数件（中央 2 件の平均）'
Assert-Equal 0 (Get-Median @()) 'Median 空 → 0'

Assert-Equal 0 (Get-Cov @(5)) 'CoV 1 標本 → 0'
Assert-Equal 0 (Get-Cov @()) 'CoV 空 → 0'
Assert-True ($null -eq (Get-Cov @(0, 0, 0))) 'CoV 平均 0 → null（JSON 安全）'
$cov = Get-Cov @(10, 20)
# 期待: 平均 15 / 不偏分散 ((15^2+5^2)... 実際は (10-15)^2+(20-15)^2)/1 = 50 / sqrt(50)/15 = 0.4714
Assert-True ([math]::Abs($cov - 0.4714) -lt 0.0001) "CoV [10,20] = 0.4714（実際: $cov）"
$cov = Get-Cov @(1, 1, 1)
Assert-True ($cov -eq 0) 'CoV 定系列 → 0'

$sum = Get-StatisticsSummary @(1.0, 2.0, 3.0)
Assert-Equal 3 $sum.Count 'Summary Count'
Assert-Equal 2 $sum.Mean 'Summary Mean'
Assert-Equal 2 $sum.Median 'Summary Median'
Assert-Equal 1 $sum.Min 'Summary Min'
Assert-Equal 3 $sum.Max 'Summary Max'
$sum = Get-StatisticsSummary @()
Assert-True ($null -eq $sum) 'Summary 空 → null'

# ---------------------------------------------------------------------------
# ConvertFrom-TransferStats（multilan transfer --json スキーマ）
# ---------------------------------------------------------------------------
$transferJson = @'
{
  "GeneratedAtUtc": "2026-12-17T00:00:00Z",
  "Strategy": "rr",
  "Totals": {
    "TotalConnections": 8, "Pending": 0, "Established": 8, "Closed": 0, "Failed": 0, "Cancelled": 0,
    "TotalBytesSent": 67108864, "TotalBytesReceived": 0,
    "AverageConnectLatencyMs": 1.23, "MaxConnectLatencyMs": 3.0
  },
  "PerNic": [
    { "NicName": "Ethernet", "LocalAddress": "192.168.1.10", "InterfaceIndex": 12,
      "ConnectionsEstablished": 4, "ConnectionsClosed": 0, "ConnectionsFailed": 0, "BytesSent": 33554432 },
    { "NicName": "Ethernet 2", "LocalAddress": "192.168.2.10", "InterfaceIndex": 15,
      "ConnectionsEstablished": 4, "ConnectionsClosed": 0, "ConnectionsFailed": 0, "BytesSent": 33554432 }
  ],
  "Failures": [
    { "ConnectionId": 3, "NicName": "Ethernet", "Reason": "timeout" }
  ]
}
'@
$stats = ConvertFrom-TransferStats -Json $transferJson
Assert-Equal 67108864 $stats.TotalBytesSent 'transfer Totals.TotalBytesSent'
Assert-Equal 8 $stats.Established 'transfer Totals.Established'
Assert-Equal 0 $stats.Closed 'transfer Totals.Closed'
Assert-Equal 2 $stats.PerNic.Count 'transfer PerNic 2 件'
Assert-Equal 'Ethernet' $stats.PerNic[0].NicName 'transfer PerNic[0].NicName'
Assert-Equal 12 $stats.PerNic[0].InterfaceIndex 'transfer PerNic[0].InterfaceIndex'
Assert-Equal 33554432 $stats.PerNic[1].BytesSent 'transfer PerNic[1].BytesSent'
Assert-Equal 4 $stats.PerNic[0].ConnectionsEstablished 'transfer PerNic[0].ConnectionsEstablished'
Assert-Equal 0 $stats.PerNic[1].ConnectionsClosed 'transfer PerNic[1].ConnectionsClosed'
Assert-Equal 1 $stats.Failures.Count 'transfer Failures 1 件'
Assert-Equal 'timeout' $stats.Failures[0].Reason 'transfer Failures[0].Reason'

# 実 CLI（macOS 上の multilan, loopback, 2026-12-17 取得）の完了後スナップショット:
# 全接続が正常完了すると Established=0・Closed=N になる（時点値）。パーサーは
# この形状でも TotalBytesSent / PerNic[].BytesSent を正しく読むこと。
$transferJsonCompleted = @'
{
  "GeneratedAtUtc": "2026-12-16T21:06:25.331073+00:00",
  "Strategy": "RoundRobin",
  "Totals": {
    "TotalConnections": 2, "Pending": 0, "Established": 0, "Closed": 2, "Failed": 0, "Cancelled": 0,
    "TotalBytesSent": 2097152, "TotalBytesReceived": 0,
    "AverageConnectLatencyMs": 5.1789, "MaxConnectLatencyMs": 8.7487
  },
  "PerNic": [
    { "NicName": "en29", "LocalAddress": "192.168.0.53", "InterfaceIndex": 31,
      "ConnectionsEstablished": 0, "ConnectionsClosed": 1, "ConnectionsFailed": 0,
      "ConnectionsCancelled": 0, "ConnectAttempts": 1, "BytesSent": 1048576, "BytesReceived": 0,
      "AverageConnectLatencyMs": 8.7487, "MaxConnectLatencyMs": 8.7487 },
    { "NicName": "bridge100", "LocalAddress": "192.168.64.1", "InterfaceIndex": 62,
      "ConnectionsEstablished": 0, "ConnectionsClosed": 1, "ConnectionsFailed": 0,
      "ConnectionsCancelled": 0, "ConnectAttempts": 2, "BytesSent": 1048576, "BytesReceived": 0,
      "AverageConnectLatencyMs": 1.6092, "MaxConnectLatencyMs": 1.6092 }
  ],
  "Failures": []
}
'@
$stats = ConvertFrom-TransferStats -Json $transferJsonCompleted
Assert-Equal 2097152 $stats.TotalBytesSent 'transfer(実 CLI 形状) TotalBytesSent'
Assert-Equal 0 $stats.Established 'transfer(実 CLI 形状) Established=0（完了済み）'
Assert-Equal 2 $stats.Closed 'transfer(実 CLI 形状) Closed=2'
Assert-Equal 0 $stats.PerNic[0].ConnectionsEstablished 'transfer(実 CLI 形状) PerNic 完了接続 0'
Assert-Equal 1 $stats.PerNic[0].ConnectionsClosed 'transfer(実 CLI 形状) PerNic Closed=1'
Assert-Equal 1048576 $stats.PerNic[0].BytesSent 'transfer(実 CLI 形状) PerNic BytesSent'
Assert-Equal 0 $stats.Failures.Count 'transfer(実 CLI 形状) Failures 0 件'

Assert-Throws { ConvertFrom-TransferStats -Json '' } 'transfer 空 JSON → 例外'
Assert-Throws { ConvertFrom-TransferStats -Json 'not json' } 'transfer 不正 JSON → 例外'
Assert-Throws { ConvertFrom-TransferStats -Json '{"PerNic": []}' } 'transfer Totals 欠如 → 例外'
Assert-Throws { ConvertFrom-TransferStats -Json '{"Totals": {"TotalBytesSent": 1, "Established": 1, "Failed": 0}}' } 'transfer PerNic 欠如 → 例外'
Assert-Throws { ConvertFrom-TransferStats -Json '{"Totals": {"TotalBytesSent": 1, "Established": 1, "Failed": 0}, "PerNic": [{"NicName": "x"}]}' } 'transfer PerNic エントリに InterfaceIndex 欠如 → 例外'

# ---------------------------------------------------------------------------
# ConvertFrom-AdapterListJson（multilan list --json スキーマ）
# ---------------------------------------------------------------------------
$listJson = @'
[
  { "Name": "Ethernet", "Description": "Killer E3100G", "Id": "{...}",
    "IPv4InterfaceIndex": 12, "InterfaceType": "Physical", "Status": "Up",
    "LinkSpeedBps": 2500000000, "Mtu": 1500, "MacAddress": "AA-BB-CC-DD-EE-FF",
    "IsCandidate": true, "IsVirtual": false, "ExclusionReason": "",
    "UnicastAddresses": [ { "Address": "fe80::1", "PrefixLength": 64 },
                          { "Address": "192.168.1.10", "PrefixLength": 24 } ],
    "Gateways": [], "Dns": [] },
  { "Name": "Tailscale", "Description": "Tailscale Tunnel", "Id": "{...}",
    "IPv4InterfaceIndex": 20, "InterfaceType": "Other", "Status": "Up",
    "LinkSpeedBps": 0, "Mtu": 1280, "MacAddress": "",
    "IsCandidate": false, "IsVirtual": false, "ExclusionReason": "virtual adapter name",
    "UnicastAddresses": [ { "Address": "100.64.0.1", "PrefixLength": 10 } ],
    "Gateways": [], "Dns": [] },
  { "Name": "Ethernet 3", "Description": "未接続", "Id": "{...}",
    "IPv4InterfaceIndex": 0, "InterfaceType": "Physical", "Status": "Disconnected",
    "LinkSpeedBps": 0, "Mtu": 1500, "MacAddress": "11-22-33-44-55-66",
    "IsCandidate": false, "IsVirtual": false, "ExclusionReason": "no IPv4",
    "UnicastAddresses": [ { "Address": "169.254.1.2", "PrefixLength": 16 } ],
    "Gateways": [], "Dns": [] }
]
'@
$rows = ConvertFrom-AdapterListJson -Json $listJson
Assert-Equal 3 $rows.Count 'list 3 件'
Assert-Equal 'Ethernet' $rows[0].Name 'list [0].Name'
Assert-Equal 12 $rows[0].IfIndex 'list [0].IfIndex'
Assert-Equal 2500 $rows[0].LinkSpeedMbps 'list [0].LinkSpeed 2500 Mbps'
Assert-Equal '192.168.1.10' $rows[0].IPv4 'list [0].IPv4（最初の有効 IPv4）'
Assert-True $rows[0].IsCandidate 'list [0].IsCandidate'
Assert-Equal '100.64.0.1' $rows[1].IPv4 'list [1].IPv4 (Tailscale 行)'
Assert-Equal $null $rows[2].IPv4 'list [2] 169.254.* は無効 → null'

Assert-Throws { ConvertFrom-AdapterListJson -Json '' } 'list 空 JSON → 例外'
Assert-Throws { ConvertFrom-AdapterListJson -Json '[{"IsCandidate": true}]' } 'list Name 欠如 → 例外'
Assert-Throws { ConvertFrom-AdapterListJson -Json '[{"Name": "x"}]' } 'list IsCandidate 欠如 → 例外'

# ---------------------------------------------------------------------------
# 結果
# ---------------------------------------------------------------------------
Write-Host ''
Write-Host "=== 結果: PASS $script:Pass / FAIL $script:Fail ===" -ForegroundColor $(if ($script:Fail -eq 0) { 'Green' } else { 'Red' })
Write-Host '注: このテストは合成データによるロジック検証です。実機での帯域計測は'
Write-Host '    docs/BUILD_GUIDE.md セクション 9 のゲート手順（Windows 実機）が正本。'

if ($script:Fail -gt 0) { exit 1 }
exit 0