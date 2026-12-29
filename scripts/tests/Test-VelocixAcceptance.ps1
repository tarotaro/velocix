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
      - Get-SendVerificationOutcome   : 送出検証の PASS / FAIL / NOT_OBSERVABLE 分類（VELO-20）
      - Get-DirectionalCounterOutcome : iperf3 正本用の方向別三値判定（VELO-27）
      - Get-Iperf3AggregatePorts      : Aggregate の NIC 別 iperf3 ポート割り当て（VELO-27）
      - Get-M1GateVerdict             : M1 総合判定 PASS/PASS_WITH_NOTE/PARTIAL/FAIL（VELO-27）
      - Get-IterationStats            : 反復統計 + 必要反復数充足（5 回未満の検出 — VELO-93）
      - Get-T2bDistributionStats      : T2b 接続単位分散統計（同一宛先への分散証跡 — VELO-93）
      - Get-T2bVerdict                : T2b 判定 PASS/FAIL/PARTIAL/NOT_EXECUTED（VELO-93）
      - Get-T7EvidenceOutcome         : T7 証跡スキーマ検証 + 判定（VELO-93）
      - Get-M1AcceptanceVerdict       : M1 受入総合判定（未実施・不足を PASS にしない — VELO-93）
      - Resolve-AdapterPerfCounterInstance : パフォーマンスカウンターインスタンスの厳密解決（VELO-20）
      - Get-AdapterStatisticsGetterText    : 共有ガッター本文の構造（VELO-20）
      - Get-Median / Get-Cov / Get-StatisticsSummary : 統計の正しさ
      - ConvertFrom-TransferStats     : multilan transfer --json パース + 異常系
      - ConvertFrom-AdapterListJson   : multilan list --json パース + 異常系
      - accept-physical-nics.ps1 の H4 DNS プローブ : DnsDetail が空にならないこと（VELO-85）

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
    更新: VELO-93 レビュー修正（Claude-mac 独立レビュー）— Get-T2bVerdict の
     criteria（NIC 数 / 接続数/NIC / 継続時間）、Get-T7EvidenceOutcome の厳密
     bool・NIC 消失・必須フィールド・不変カルチャ解析、Get-M1AcceptanceVerdict
     の whitelist・Iterations 空の回帰テストを追加（2026-12-24）。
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

# VELO-140: 表示は 0.9 でも、未丸めの比 0.8996 は不合格
$ver = Test-CounterVerification -AppBytes 1000000 -CounterDeltaBytes 899600
Assert-Equal 0.9 $ver.Ratio '送出検証: 比 0.8996 の表示値は 0.9'
Assert-Equal $false $ver.Ok '送出検証: 比 0.8996 は丸めで 0.9 に達しても不合格'
Assert-Equal $true (Test-CounterVerification -AppBytes 1000000 -CounterDeltaBytes 900000).Ok '送出検証: 比 0.9 ちょうどは合格'

$ver = Test-CounterVerification -AppBytes 0 -CounterDeltaBytes 500MB
Assert-True (-not $ver.Ok) 'アプリ転送 0 → NG（無意味な整合）'

$ver = Test-CounterVerification -AppBytes (1000MB) -CounterDeltaBytes (-5MB)
Assert-True (-not $ver.Ok) 'カウンタ増分負（リセット等）→ NG'

$ver = Test-CounterVerification -AppBytes (1000MB) -CounterDeltaBytes (1000MB) -MinRatio 0.9
Assert-True $ver.Ok 'カウンタ = アプリ（比 1.0, 閾値 0.9）→ OK'

# ---------------------------------------------------------------------------
# Get-SendVerificationOutcome（送出検証の三値分類 — VELO-20）
#   「カウンタ取得不能」（NOT_OBSERVABLE = 環境制限）と「増分不足」
#   （FAIL = 実失敗信号）を混同しないための分類。
# ---------------------------------------------------------------------------
$out = Get-SendVerificationOutcome -CounterDeltaBytes $null -AppBytes (1000MB)
Assert-Equal 'NOT_OBSERVABLE' $out.Outcome 'カウンタ増分 $null（取得成功なし）→ NOT_OBSERVABLE'
Assert-True ($null -eq $out.Verification) 'NOT_OBSERVABLE 時 Verification = $null'
Assert-True (-not [string]::IsNullOrWhiteSpace($out.Reason)) 'NOT_OBSERVABLE 時 Reason が空でない（取得不能である明示）'

$out = Get-SendVerificationOutcome -CounterDeltaBytes (999MB) -AppBytes (1000MB)
Assert-Equal 'PASS' $out.Outcome 'カウンタ 999MB / アプリ 1000MB (比 0.999) → PASS'
Assert-True ($null -ne $out.Verification -and $out.Verification.Ok) 'PASS 時 Verification.Ok = true'
Assert-Equal '' $out.Reason 'PASS 時 Reason は空文字'

$out = Get-SendVerificationOutcome -CounterDeltaBytes (500MB) -AppBytes (1000MB)
Assert-Equal 'FAIL' $out.Outcome 'カウンタ 500MB / アプリ 1000MB (比 0.5) → FAIL（実失敗信号）'
Assert-True ($null -ne $out.Verification -and -not $out.Verification.Ok) 'FAIL 時 Verification.Ok = false'
Assert-True (-not [string]::IsNullOrWhiteSpace($out.Reason)) 'FAIL 時 Reason が空でない'

$out = Get-SendVerificationOutcome -CounterDeltaBytes 0 -AppBytes (1000MB)
Assert-Equal 'FAIL' $out.Outcome 'カウンタ増分 0（カウンタは取れたが未送出）→ FAIL（NOT_OBSERVABLE ではない）'

$out = Get-SendVerificationOutcome -CounterDeltaBytes (-5MB) -AppBytes (1000MB)
Assert-Equal 'FAIL' $out.Outcome 'カウンタ増分負（リセット等）→ FAIL'

$out = Get-SendVerificationOutcome -CounterDeltaBytes (1000MB) -AppBytes 0
Assert-Equal 'FAIL' $out.Outcome 'アプリ転送 0 + カウンタ増分あり → FAIL（Test-CounterVerification の判定を継承）'

# 閾値の委譲（MinRatio が Test-CounterVerification へ渡る）
$out = Get-SendVerificationOutcome -CounterDeltaBytes (950MB) -AppBytes (1000MB) -MinRatio 0.99
Assert-Equal 'FAIL' $out.Outcome '比 0.95 < 閾値 0.99 → FAIL（MinRatio 委譲）'
$out = Get-SendVerificationOutcome -CounterDeltaBytes (950MB) -AppBytes (1000MB) -MinRatio 0.9
Assert-Equal 'PASS' $out.Outcome '比 0.95 >= 閾値 0.9 → PASS'

# --- VELO-143 回帰: 閾値判定は丸め前の比で行う（Ratio の 3 桁丸めは表示専用）---
#   旧実装は 0.8996 を 0.9 に丸めてから比較し、下限未満を PASS にしていた。
#   Get-DirectionalCounterOutcome（verify-bandwidth.ps1）と
#   Get-SendVerificationOutcome（accept-physical-nics.ps1）の両経路で確認する。
$boundaryCases = @(
    @{ Delta = 8996;       App = 10000;       Min = 0.9;   Ratio = 0.9;   Outcome = 'FAIL'; Name = '下限未満（丸めると 0.9）' }
    @{ Delta = 8999;       App = 10000;       Min = 0.9;   Ratio = 0.9;   Outcome = 'FAIL'; Name = '下限の 1 byte 下' }
    @{ Delta = 9000;       App = 10000;       Min = 0.9;   Ratio = 0.9;   Outcome = 'PASS'; Name = '下限と一致' }
    @{ Delta = 9001;       App = 10000;       Min = 0.9;   Ratio = 0.9;   Outcome = 'PASS'; Name = '下限の 1 byte 上' }
    @{ Delta = 8999999999; App = 10000000000; Min = 0.9;   Ratio = 0.9;   Outcome = 'FAIL'; Name = '10 GB で下限の 1 byte 下' }
    @{ Delta = 9000000000; App = 10000000000; Min = 0.9;   Ratio = 0.9;   Outcome = 'PASS'; Name = '10 GB で下限と一致' }
    @{ Delta = 9000000001; App = 10000000000; Min = 0.9;   Ratio = 0.9;   Outcome = 'PASS'; Name = '10 GB で下限の 1 byte 上' }
    # 逆向き: 丸めで比が下がっても、閾値を満たす増分を FAIL にしない
    @{ Delta = 90040;      App = 100000;      Min = 0.9004; Ratio = 0.9;  Outcome = 'PASS'; Name = '4 桁の閾値と一致' }
    @{ Delta = 0;          App = 0;           Min = 0.9;   Ratio = 0;     Outcome = 'FAIL'; Name = '転送量・増分とも 0' }
    @{ Delta = 9000;       App = 0;           Min = 0.9;   Ratio = 0;     Outcome = 'FAIL'; Name = '転送量 0' }
    @{ Delta = -1;         App = 10000;       Min = 0.9;   Ratio = 0;     Outcome = 'FAIL'; Name = '負の増分（カウンターリセット）' }
    @{ Delta = -1;         App = 10000;       Min = 0;     Ratio = 0;     Outcome = 'FAIL'; Name = '負の増分は閾値 0 でも通さない' }
)
foreach ($case in $boundaryCases) {
    $label = "VELO-143 $($case.Name)（$($case.Delta) / $($case.App), 閾値 $($case.Min)）"

    $ver = Test-CounterVerification -AppBytes $case.App -CounterDeltaBytes $case.Delta -MinRatio $case.Min
    Assert-Equal ($case.Outcome -eq 'PASS') $ver.Ok "${label}: Ok"
    Assert-Equal $case.Ratio $ver.Ratio "${label}: Ratio の表示は小数 3 桁のまま"

    $out = Get-SendVerificationOutcome -CounterDeltaBytes $case.Delta -AppBytes $case.App -MinRatio $case.Min
    Assert-Equal $case.Outcome $out.Outcome "${label}: 送出検証"

    # 検証対象でない方向は常に逆の結果になる増分にし、方向の取り違えも検出する
    $other = if ($case.Outcome -eq 'PASS') { 0 } else { 20000000000 }
    foreach ($direction in @('Upload', 'Download')) {
        $sent = if ($direction -eq 'Upload') { $case.Delta } else { $other }
        $received = if ($direction -eq 'Upload') { $other } else { $case.Delta }
        $before = [PSCustomObject]@{ SentBytes = [long]1000; ReceivedBytes = [long]1000; Source = 'Synthetic' }
        $after = [PSCustomObject]@{ SentBytes = [long](1000 + $sent); ReceivedBytes = [long](1000 + $received); Source = 'Synthetic' }
        $o = Get-DirectionalCounterOutcome -Before $before -After $after -Direction $direction -AppBytes $case.App -MinRatio $case.Min
        Assert-Equal $case.Outcome $o.Outcome "${label}: $direction"
    }
}
# 欠測は、増分 0 の FAIL と区別したまま
$out = Get-SendVerificationOutcome -CounterDeltaBytes $null -AppBytes 10000 -MinRatio 0.9
Assert-Equal 'NOT_OBSERVABLE' $out.Outcome 'VELO-143 欠測 → NOT_OBSERVABLE（送出検証）'
$o = Get-DirectionalCounterOutcome -Before $null -After $null -Direction Upload -AppBytes 10000 -MinRatio 0.9
Assert-Equal 'NOT_OBSERVABLE' $o.Outcome 'VELO-143 欠測 → NOT_OBSERVABLE（方向別）'

# ---------------------------------------------------------------------------
# Resolve-AdapterPerfCounterInstance（パフォーマンスカウンターインスタンス解決 — VELO-20）
#   実測（MURAKUMO Windows 11）のインスタンス名形状を使用:
#   説明 'Killer(R) ... (210NGW) #2' → インスタンス 'Killer[R] ... [210NGW] _2'
# ---------------------------------------------------------------------------
$instances = @(
    'Killer E3100G 2.5 Gigabit Ethernet Controller',
    'USB Ethernet',
    'Killer[R] Wi-Fi 6E AX1675x 160MHz Wireless Network Adapter [210NGW] _2'
)

$r = Resolve-AdapterPerfCounterInstance -Description 'USB Ethernet' -InstanceNames $instances
Assert-True $r.Matched '説明とインスタンス名完全一致 → Matched（USB Ethernet 実例）'
Assert-Equal 'USB Ethernet' $r.InstanceName 'Matched 時 InstanceName = 一致インスタンス'

$r = Resolve-AdapterPerfCounterInstance -Description 'Killer E3100G 2.5 Gigabit Ethernet Controller' -InstanceNames $instances
Assert-True $r.Matched 'Killer E3100G 完全一致 → Matched'
Assert-Equal 'Killer E3100G 2.5 Gigabit Ethernet Controller' $r.InstanceName 'Killer E3100G InstanceName'

# 置換規則の適用（実測: ( → [ / ) → ] / # → _）
$r = Resolve-AdapterPerfCounterInstance `
    -Description 'Killer(R) Wi-Fi 6E AX1675x 160MHz Wireless Network Adapter (210NGW) #2' `
    -InstanceNames $instances
Assert-True $r.Matched '置換後一致: (R)/(210NGW)/#2 → [R]/[210NGW]/_2（Wi-Fi 実例）→ Matched'
Assert-Equal 'Killer[R] Wi-Fi 6E AX1675x 160MHz Wireless Network Adapter [210NGW] _2' $r.InstanceName '置換後一致の InstanceName'

# 大文字小文字を無視
$r = Resolve-AdapterPerfCounterInstance -Description 'usb ethernet' -InstanceNames $instances
Assert-True $r.Matched '大文字小文字無視: usb ethernet → USB Ethernet → Matched'

# 不一致 → Matched=$false + 理由（推測で他のインスタンスに寄せつけない）
$r = Resolve-AdapterPerfCounterInstance -Description 'Realtek USB GbE Family Controller' -InstanceNames $instances
Assert-True (-not $r.Matched) '一致なし（Realtek 説明）→ Matched=$false'
Assert-True ($null -eq $r.InstanceName) '不一致時 InstanceName = $null'
Assert-True (-not [string]::IsNullOrWhiteSpace($r.Reason)) '不一致時 Reason が空でない'

# 曖昧（同一インスタンス名の重複）→ 不採用
$r = Resolve-AdapterPerfCounterInstance -Description 'USB Ethernet' -InstanceNames @('USB Ethernet', 'USB Ethernet')
Assert-True (-not $r.Matched) 'インスタンス名重複（曖昧）→ Matched=$false（推測しない）'
Assert-True ($r.Reason -like '*複数件*') '曖昧時 Reason に「複数件」'

# 空入力
$r = Resolve-AdapterPerfCounterInstance -Description '' -InstanceNames $instances
Assert-True (-not $r.Matched) '説明空 → Matched=$false'
$r = Resolve-AdapterPerfCounterInstance -Description $null -InstanceNames $instances
Assert-True (-not $r.Matched) '説明 $null → Matched=$false'
$r = Resolve-AdapterPerfCounterInstance -Description 'USB Ethernet' -InstanceNames @()
Assert-True (-not $r.Matched) 'インスタンス一覧空 → Matched=$false'
$r = Resolve-AdapterPerfCounterInstance -Description 'USB Ethernet' -InstanceNames $null
Assert-True (-not $r.Matched) 'インスタンス一覧 $null → Matched=$false'

# ---------------------------------------------------------------------------
# Get-AdapterStatisticsGetterText（共有ガッター本文 — VELO-20・構造検証のみ）
#   実行はしない（Windows 固有情報を含む）。本文の構造と構文のみ検証する。
# ---------------------------------------------------------------------------
$getterText = Get-AdapterStatisticsGetterText
Assert-True (-not [string]::IsNullOrWhiteSpace($getterText)) 'ガッター本文が空でない'
Assert-True ($getterText -notmatch '^\s*\{') 'ガッター本文は外側波括弧で包まない（[scriptblock]::Create 契約）'
$parsed = $null
$parseFailed = $false
try { $parsed = [scriptblock]::Create($getterText) } catch { $parseFailed = $true }
Assert-True (-not $parseFailed) 'ガッター本文は構文解析できる（[scriptblock]::Create が成功）'
foreach ($required in @('Get-NetAdapterStatistics', 'Win32_PerfRawData_Tcpip_NetworkInterface', 'PerfInstanceName', 'NetAdapterStatistics', 'PerfCounterRaw', 'NoData', 'Reason')) {
    Assert-True ($getterText.Contains($required)) "ガッター本文に '$required' を含む（フォールバック + Source + NoData 理由）"
}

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
# Get-DirectionalCounterOutcome（iperf3 正本用・方向別三値判定 — VELO-27）
# ---------------------------------------------------------------------------
$b = @{ SentBytes = [long]1000; ReceivedBytes = [long]5000; Source = 'NetAdapterStatistics' }
$a = @{ SentBytes = [long](1000 + 1000MB); ReceivedBytes = [long](5000 + 10MB); Source = 'NetAdapterStatistics' }
$o = Get-DirectionalCounterOutcome -Before $b -After $a -Direction Upload -AppBytes (1000MB)
Assert-Equal 'PASS' $o.Outcome 'Upload: 送信増分 1000MB / アプリ 1000MB → PASS'
Assert-Equal 'NetAdapterStatistics' $o.CounterSource 'Upload: CounterSource を記録'
Assert-Equal ([long]1000MB) $o.SentDeltaBytes 'Upload: SentDeltaBytes を記録'
Assert-Equal ([long]10MB) $o.ReceivedDeltaBytes 'Upload: ReceivedDeltaBytes も記録'

$o = Get-DirectionalCounterOutcome -Before $b -After $a -Direction Download -AppBytes (1000MB)
Assert-Equal 'FAIL' $o.Outcome 'Download: 受信増分 10MB / アプリ 1000MB → FAIL（送信増分では判定しない）'
Assert-True (-not [string]::IsNullOrWhiteSpace($o.Reason)) 'Download FAIL: Reason あり'

$a2 = @{ SentBytes = [long]2000; ReceivedBytes = [long](5000 + 980MB); Source = 'NetAdapterStatistics' }
$o = Get-DirectionalCounterOutcome -Before $b -After $a2 -Direction Download -AppBytes (1000MB)
Assert-Equal 'PASS' $o.Outcome 'Download: 受信増分 980MB / アプリ 1000MB (比 0.98) → PASS'

$o = Get-DirectionalCounterOutcome -Before $null -After $a -Direction Upload -AppBytes (1000MB)
Assert-Equal 'NOT_OBSERVABLE' $o.Outcome '測定前スナップショットなし → NOT_OBSERVABLE（FAIL にしない）'
Assert-True ($null -eq $o.SentDeltaBytes) 'NOT_OBSERVABLE: 増分は $null（0 と偽らない）'
Assert-True ($null -eq $o.CounterSource) 'NOT_OBSERVABLE: CounterSource は $null'

$o = Get-DirectionalCounterOutcome -Before $b -After $null -Direction Download -AppBytes (1000MB)
Assert-Equal 'NOT_OBSERVABLE' $o.Outcome '測定後スナップショットなし → NOT_OBSERVABLE'

$a3 = @{ SentBytes = [long](1000 + 1000MB); ReceivedBytes = [long]5000; Source = 'PerfCounterRaw' }
$o = Get-DirectionalCounterOutcome -Before $b -After $a3 -Direction Upload -AppBytes (1000MB)
Assert-Equal 'NOT_OBSERVABLE' $o.Outcome '前後で取得元が変化 → NOT_OBSERVABLE（比較不能）'
Assert-True ($o.Reason -like '*NetAdapterStatistics*PerfCounterRaw*') '取得元変化: Reason に前後ソースを明記'

$bp = @{ SentBytes = [long]0; ReceivedBytes = [long]0; Source = 'PerfCounterRaw' }
$ap = @{ SentBytes = [long]1037MB; ReceivedBytes = [long]1MB; Source = 'PerfCounterRaw' }
$o = Get-DirectionalCounterOutcome -Before $bp -After $ap -Direction Upload -AppBytes (1000MB)
Assert-Equal 'PASS' $o.Outcome 'PerfCounterRaw フォールバック同士 → 比較可能・PASS'
Assert-Equal 'PerfCounterRaw' $o.CounterSource 'PerfCounterRaw: CounterSource を記録'

$o = Get-DirectionalCounterOutcome -Before $b -After $a -Direction Upload -AppBytes 0
Assert-Equal 'FAIL' $o.Outcome 'アプリ転送 0 → FAIL（観測可能だが転送なし）'

# ---------------------------------------------------------------------------
# Get-Iperf3AggregatePorts（Aggregate の NIC 別ポート — VELO-27）
# ---------------------------------------------------------------------------
$ports = @(Get-Iperf3AggregatePorts -BasePort 5201 -Count 2)
Assert-Equal 2 $ports.Count 'ポート 2 件'
Assert-Equal 5201 $ports[0] 'NIC0 → 5201'
Assert-Equal 5202 $ports[1] 'NIC1 → 5202（同一ポート共有しない）'
$ports = @(Get-Iperf3AggregatePorts -BasePort 6000 -Count 3)
Assert-Equal '6000,6001,6002' ($ports -join ',') '3 NIC → 連番'
$ports = @(Get-Iperf3AggregatePorts -BasePort 5201 -Count 1)
Assert-Equal 1 $ports.Count '1 NIC → 1 件'
Assert-Throws { Get-Iperf3AggregatePorts -BasePort 65535 -Count 2 } 'ポート範囲超過 → 例外'

# ---------------------------------------------------------------------------
# Get-M1GateVerdict（M1 総合判定・三値反映 — VELO-27）
# ---------------------------------------------------------------------------
Assert-Equal 'PASS' (Get-M1GateVerdict -RatioOk $true -CovOk $true -SendOutcomes @('PASS', 'PASS') -CandidateCount 2) '全条件充足 2 NIC → PASS'
Assert-Equal 'PASS_WITH_NOTE' (Get-M1GateVerdict -RatioOk $true -CovOk $true -SendOutcomes @('PASS') -CandidateCount 3) '全条件充足 3 NIC → PASS_WITH_NOTE'
Assert-Equal 'PARTIAL' (Get-M1GateVerdict -RatioOk $true -CovOk $true -SendOutcomes @('PASS', 'NOT_OBSERVABLE') -CandidateCount 2) 'NOT_OBSERVABLE 混在 → PARTIAL（成功扱いしない）'
Assert-Equal 'FAIL' (Get-M1GateVerdict -RatioOk $true -CovOk $true -SendOutcomes @('NOT_OBSERVABLE', 'FAIL') -CandidateCount 2) 'FAIL があれば NOT_OBSERVABLE より FAIL 優先'
Assert-Equal 'FAIL' (Get-M1GateVerdict -RatioOk $false -CovOk $true -SendOutcomes @('PASS') -CandidateCount 2) '合算比未達 → FAIL'
Assert-Equal 'FAIL' (Get-M1GateVerdict -RatioOk $true -CovOk $false -SendOutcomes @('PASS') -CandidateCount 2) 'CoV 超過 → FAIL'
Assert-Equal 'FAIL' (Get-M1GateVerdict -RatioOk $true -CovOk $true -AllRunsComplete $false -SendOutcomes @('PASS') -CandidateCount 2) '未完了 run あり → FAIL'
Assert-Equal 'PARTIAL' (Get-M1GateVerdict -RatioOk $true -CovOk $true -SendOutcomes @() -CandidateCount 2) '送出検証材料なし → PARTIAL'

# ---------------------------------------------------------------------------
# H4 DNS プローブの DnsDetail（accept-physical-nics.ps1 — VELO-85）
#   スクリプト本体は実行せず、AST から H4 の if ブロックだけを取り出して実行する。
#   IP リテラルは GetHostAddresses が名前解決せずに返すため、DNS 通信は発生しない。
# ---------------------------------------------------------------------------
$acceptPath = Join-Path $PSScriptRoot '../accept-physical-nics.ps1'
$parseErrors = $null
$acceptAst = [System.Management.Automation.Language.Parser]::ParseInput(
    (Get-Content -LiteralPath $acceptPath -Raw -Encoding UTF8), [ref]$null, [ref]$parseErrors)
Assert-Equal 0 @($parseErrors).Count 'accept-physical-nics.ps1: 構文エラーなし'
$h4Blocks = @($acceptAst.FindAll({
            param($n)
            $n -is [System.Management.Automation.Language.IfStatementAst] -and
            $n.Clauses[0].Item1.Extent.Text -eq '$RestoreProbeDomain' -and
            $n.Extent.Text -like '*GetHostAddresses*'
        }, $true))
Assert-Equal 1 $h4Blocks.Count 'H4 DNS プローブのブロックを 1 件特定'

if ($h4Blocks.Count -eq 1) {
    $h4Probe = [scriptblock]::Create(
        'param($RestoreProbeDomain) $dnsOk = $null; $dnsDetail = ''''; ' + $h4Blocks[0].Extent.Text +
        '; [PSCustomObject]@{ Ok = $dnsOk; Detail = $dnsDetail }')

    $r = & $h4Probe '192.0.2.1'
    Assert-Equal $true $r.Ok 'H4: IPv4 → DnsOk'
    Assert-Equal '192.0.2.1' $r.Detail 'H4: IPv4 → DnsDetail にアドレス'
    $r = & $h4Probe '2001:db8::1'
    Assert-Equal $true $r.Ok 'H4: IPv6 → DnsOk'
    Assert-Equal '2001:db8::1' $r.Detail 'H4: IPv6 → DnsDetail にアドレス'

    # 255 文字超のホスト名は名前解決の前に引数検証で例外になる（失敗経路・DNS 通信なし）
    $r = & $h4Probe ('a' * 300)
    Assert-Equal $false $r.Ok 'H4: 例外 → DnsOk = false'
    Assert-True (-not [string]::IsNullOrWhiteSpace($r.Detail)) 'H4: 例外 → DnsDetail に理由'

    $r = & $h4Probe ''
    Assert-Equal $null $r.Ok 'H4: 未指定 → スキップ (DnsOk = null)'

    # 複数アドレスの連結は、実際の代入式に合成アドレスを与えて検証する
    $joinAsts = @($h4Blocks[0].FindAll({
                param($n)
                $n -is [System.Management.Automation.Language.AssignmentStatementAst] -and
                $n.Left.Extent.Text -eq '$dnsDetail' -and $n.Right.Extent.Text -like '*$addrs*'
            }, $true))
    Assert-Equal 1 $joinAsts.Count 'H4: DnsDetail のアドレス連結式を 1 件特定'
    if ($joinAsts.Count -eq 1) {
        $joinExpr = [scriptblock]::Create('param($addrs) ' + $joinAsts[0].Right.Extent.Text)
        $joined = & $joinExpr @([System.Net.IPAddress]::Parse('192.0.2.1'), [System.Net.IPAddress]::Parse('2001:db8::1'))
        Assert-Equal '192.0.2.1, 2001:db8::1' $joined 'H4: 複数アドレス → カンマ区切り'
    }
}

# ---------------------------------------------------------------------------
# Get-IterationStats（反復統計 + 必要反復数充足 — VELO-93）
#   issue VELO-93 回帰要点: 「5 回未満を PASS にしない」の統計側根拠。
# ---------------------------------------------------------------------------
$s = Get-IterationStats -Values @(2.0, 2.1, 1.9, 2.05, 1.95) -RequiredCount 5
Assert-Equal 5 $s.Count '反復統計: 5 値 → Count=5'
Assert-Equal 2.0 $s.Mean '反復統計: 平均 2.0'
Assert-Equal 0.079 $s.StdDev '反復統計: 標本標準偏差 0.079（n-1）'
Assert-Equal 0.0395 $s.CoV '反復統計: CoV 0.0395'
Assert-Equal $true $s.RunsSufficient '反復統計: 5/5 → RunsSufficient'

$s = Get-IterationStats -Values @(2.0, 2.1, 1.9) -RequiredCount 5
Assert-Equal 3 $s.Count '反復統計: 3 値 → Count=3'
Assert-Equal $false $s.RunsSufficient '反復統計: 3 < 5 → RunsSufficient=false（5 回未満）'

$s = Get-IterationStats -Values @(2.0) -RequiredCount 5
Assert-Equal $null $s.StdDev '反復統計: 1 値 → StdDev=null（変動は定義できない）'
Assert-Equal $null $s.CoV '反復統計: 1 値 → CoV=null（0 と誤読させない）'
Assert-Equal $false $s.RunsSufficient '反復統計: 1 < 5 → RunsSufficient=false'

$s = Get-IterationStats -Values @() -RequiredCount 5
Assert-Equal 0 $s.Count '反復統計: 空 → Count=0'
Assert-Equal $false $s.RunsSufficient '反復統計: 0 回 → RunsSufficient=false'

$s = Get-IterationStats -Values @(0.0, 0.0) -RequiredCount 2
Assert-Equal $null $s.CoV '反復統計: 平均<=0 → CoV=null（Get-Cov 契約 — 成功扱いしない）'
Assert-Equal $true $s.RunsSufficient '反復統計: 2/2 → RunsSufficient（統計は充足でも CoV は null）'

# VELO-140: 表示は 0.1 でも、未丸めの CoV 0.10004 は不合格
$s = Get-IterationStats -Values @(0.929261, 1.070739) -RequiredCount 2
Assert-Equal 0.1 $s.CoV '反復統計: CoV 0.10004 の表示値は 0.1'
Assert-Equal $true ($s.CoVUnrounded -gt 0.10) '反復統計: 未丸めの CoV は 0.10 超'
$s | Add-Member -NotePropertyName Group -NotePropertyValue 'Single/nic-a'
$a = Get-M1AcceptanceVerdict -CoreVerdict 'PASS' -Iterations @($s) -T2bVerdict 'PASS' -T7Verdict 'PASS'
Assert-Equal 'FAIL' $a.Verdict 'M1 受入: CoV 0.10004 は丸めで 0.1 になっても不合格'

# ---------------------------------------------------------------------------
# Get-T2bDistributionStats（T2b 接続単位分散統計 — VELO-93）
# ---------------------------------------------------------------------------
$d = Get-T2bDistributionStats -Values @(100.0, 100.0, 0.0, 50.0)
Assert-Equal 4 $d.Count 'T2b 分散: 4 接続 → Count=4'
Assert-Equal $false $d.AllPositive 'T2b 分散: 待機接続（0）あり → AllPositive=false'
Assert-Equal $null $d.ImbalanceRatio 'T2b 分散: Min=0 → ImbalanceRatio=null'

$d = Get-T2bDistributionStats -Values @(100.0, 102.0)
Assert-Equal $true $d.AllPositive 'T2b 分散: 全接続転送 → AllPositive=true'
Assert-Equal 1.02 $d.ImbalanceRatio 'T2b 分散: ImbalanceRatio=Max/Min=1.02'
Assert-Equal 1.414 $d.StdDev 'T2b 分散: StdDev=1.414（n-1）'

$d = Get-T2bDistributionStats -Values @()
Assert-Equal 0 $d.Count 'T2b 分散: 空 → Count=0'
Assert-Equal $false $d.AllPositive 'T2b 分散: 空 → AllPositive=false'

# ---------------------------------------------------------------------------
# Get-T2bVerdict（T2b 判定 — VELO-93 / M1 ゲート条件 4）
# ---------------------------------------------------------------------------
Assert-Equal 'NOT_EXECUTED' (Get-T2bVerdict -Executed $false) 'T2b: 未実行 → NOT_EXECUTED（PASS にしない）'
Assert-Equal 'PASS' (Get-T2bVerdict -Executed $true -Runs 3 -SendOutcomes @('PASS', 'PASS', 'PASS') -NicCount 2 -ConnectionsPerNic 4 -DurationSec 30 -MinSentRatio 0.9) 'T2b: 3 回 + criteria 充足 + 全 NIC 転送 + 送出 PASS → PASS'
Assert-Equal 'PARTIAL' (Get-T2bVerdict -Executed $true -Runs 3 -SendOutcomes @('PASS', 'PASS', 'PASS')) 'T2b: criteria 未提示（既定 0）→ PARTIAL（通常実行 -DurationSec 5 の偽 PASS 防止 — レビュー修正）'
Assert-Equal 'PARTIAL' (Get-T2bVerdict -Executed $true -Runs 2 -SendOutcomes @('PASS', 'PASS') -NicCount 2 -ConnectionsPerNic 4 -DurationSec 30) 'T2b: 2 回 < 3 → PARTIAL（反復不足）'
Assert-Equal 'FAIL' (Get-T2bVerdict -Executed $true -Runs 3 -SendOutcomes @('PASS', 'FAIL')) 'T2b: 送出 FAIL → FAIL'
Assert-Equal 'FAIL' (Get-T2bVerdict -Executed $true -Runs 3 -AllNicsCarried $false -SendOutcomes @('PASS')) 'T2b: NIC 未転送 → FAIL'
Assert-Equal 'FAIL' (Get-T2bVerdict -Executed $true -Runs 3 -AllConnectionsCarried $false -SendOutcomes @('PASS')) 'T2b: 待機/エラー接続 → FAIL'
Assert-Equal 'PARTIAL' (Get-T2bVerdict -Executed $true -Runs 3 -SendOutcomes @('PASS', 'NOT_OBSERVABLE') -NicCount 2 -ConnectionsPerNic 4 -DurationSec 30) 'T2b: NOT_OBSERVABLE → PARTIAL（成功扱いしない）'
Assert-Equal 'PARTIAL' (Get-T2bVerdict -Executed $true -Runs 3 -SendOutcomes @() -NicCount 2 -ConnectionsPerNic 4 -DurationSec 30) 'T2b: 送出検証材料なし → PARTIAL'
# criteria 未充足 → PARTIAL（レビュー修正 — 実測失敗は FAIL が優先）
Assert-Equal 'PARTIAL' (Get-T2bVerdict -Executed $true -Runs 3 -SendOutcomes @('PASS', 'PASS', 'PASS') -NicCount 1 -ConnectionsPerNic 4 -DurationSec 30) 'T2b: NIC 数 1 < 2 → PARTIAL（criteria 未充足 — レビュー修正）'
Assert-Equal 'PARTIAL' (Get-T2bVerdict -Executed $true -Runs 3 -SendOutcomes @('PASS', 'PASS', 'PASS') -NicCount 2 -ConnectionsPerNic 2 -DurationSec 30) 'T2b: 接続数/NIC 2 < 4 → PARTIAL（criteria 未充足 — レビュー修正）'
Assert-Equal 'PARTIAL' (Get-T2bVerdict -Executed $true -Runs 3 -SendOutcomes @('PASS', 'PASS', 'PASS') -NicCount 2 -ConnectionsPerNic 4 -DurationSec 10) 'T2b: 継続時間 10 秒 < 30 秒 → PARTIAL（criteria 未充足 — レビュー修正）'
Assert-Equal 'FAIL' (Get-T2bVerdict -Executed $true -Runs 3 -SendOutcomes @('PASS', 'FAIL') -NicCount 1 -ConnectionsPerNic 1 -DurationSec 5) 'T2b: 実測失敗（送出 FAIL）は criteria 未充足より優先 → FAIL'
# VELO-93 再レビュー修正（Claude-mac）: MinSentRatio（条件 7: >= 0.9）も criteria。
# 実行時 -MinSentRatio の緩和では SendCheck 自体が緩むため PASS にしない。
Assert-Equal 'PARTIAL' (Get-T2bVerdict -Executed $true -Runs 3 -SendOutcomes @('PASS', 'PASS', 'PASS') -NicCount 2 -ConnectionsPerNic 4 -DurationSec 30 -MinSentRatio 0.1) 'T2b: MinSentRatio 0.1 < 0.9 → PARTIAL（送出検証の緩和は criteria 未充足 — 再レビュー修正）'
Assert-Equal 'PARTIAL' (Get-T2bVerdict -Executed $true -Runs 3 -SendOutcomes @('PASS', 'PASS', 'PASS') -NicCount 2 -ConnectionsPerNic 4 -DurationSec 30) 'T2b: MinSentRatio 未提示（既定 0）→ PARTIAL（未提示 = 未充足 — 再レビュー修正）'
Assert-Equal 'PASS' (Get-T2bVerdict -Executed $true -Runs 3 -SendOutcomes @('PASS', 'PASS', 'PASS') -NicCount 2 -ConnectionsPerNic 4 -DurationSec 30 -MinSentRatio 0.95) 'T2b: MinSentRatio 0.95 >= 0.9 + criteria 充足 → PASS（再レビュー修正）'
Assert-Equal 'FAIL' (Get-T2bVerdict -Executed $true -Runs 3 -SendOutcomes @('PASS', 'FAIL') -MinSentRatio 0.1) 'T2b: 実測失敗（送出 FAIL）は MinSentRatio 未充足より優先 → FAIL（再レビュー修正）'

# ---------------------------------------------------------------------------
# Get-T7EvidenceOutcome（T7 証跡のスキーマ + 意味検証 — VELO-93）
# ---------------------------------------------------------------------------
$t7Good = [PSCustomObject]@{
    Executed  = $true
    ResumedAt = '2026-12-24T10:00:00'
    Redetect  = [PSCustomObject]@{ Ok = $true; NicsBefore = @('Ethernet', 'Ethernet 2'); NicsAfter = @('Ethernet', 'Ethernet 2'); Missing = @() }
    Resend    = [PSCustomObject]@{ Ok = $true; ServerIp = '192.168.0.53'; Mode = 'MultiConn'; Connections = 8; DurationSec = 60; BytesWritten = 30000000000; Gbps = 4.0; SendCheck = 'PASS' }
}
$o = Get-T7EvidenceOutcome -Evidence $t7Good
Assert-Equal $true $o.Valid 'T7: 完全な証跡 → Valid'
Assert-Equal 'PASS' $o.Verdict 'T7: 完全な証跡 → PASS'
Assert-Equal $true $o.SpecMatch 'T7: 8 接続 / 60 秒 → SpecMatch'

$o = Get-T7EvidenceOutcome -Evidence $null
Assert-Equal $false $o.Valid 'T7: null 証跡 → INVALID'
Assert-Equal 'INVALID' $o.Verdict 'T7: null 証跡 → INVALID（PASS にしない）'

$o = Get-T7EvidenceOutcome -Evidence ([PSCustomObject]@{ Executed = $false; ResumedAt = '2026-12-24T10:00:00' })
Assert-Equal 'INVALID' $o.Verdict 'T7: Executed=false → INVALID（未実施の PASS 化を構造で拒否）'

$o = Get-T7EvidenceOutcome -Evidence ([PSCustomObject]@{ Executed = $true; ResumedAt = '昨日' })
Assert-Equal 'INVALID' $o.Verdict 'T7: ResumedAt 解析不能 → INVALID'

$o = Get-T7EvidenceOutcome -Evidence ([PSCustomObject]@{ Executed = $true; ResumedAt = '2026-12-24T10:00:00' })
Assert-Equal 'INVALID' $o.Verdict 'T7: Redetect/Resend 欠落 → INVALID'
Assert-True ($o.Errors.Count -ge 2) 'T7: 構造エラーを列挙'

$oBadEnum = [PSCustomObject]@{
    Executed = $true; ResumedAt = '2026-12-24T10:00:00'
    Redetect = [PSCustomObject]@{ Ok = $true; NicsBefore = @('A'); NicsAfter = @('A'); Missing = @() }
    Resend   = [PSCustomObject]@{ Ok = $true; Connections = 8; DurationSec = 60; BytesWritten = 1; Gbps = 0.1; SendCheck = 'MAYBE' }
}
Assert-Equal 'INVALID' (Get-T7EvidenceOutcome -Evidence $oBadEnum).Verdict 'T7: SendCheck 不正 enum → INVALID'

$oSmall = [PSCustomObject]@{
    Executed = $true; ResumedAt = '2026-12-24T10:00:00'
    Redetect = [PSCustomObject]@{ Ok = $true; NicsBefore = @('A'); NicsAfter = @('A'); Missing = @() }
    Resend   = [PSCustomObject]@{ Ok = $true; Connections = 0; DurationSec = 0; BytesWritten = 1; Gbps = 0.0; SendCheck = 'PASS' }
}
Assert-Equal 'INVALID' (Get-T7EvidenceOutcome -Evidence $oSmall).Verdict 'T7: Connections/DurationSec < 1 → INVALID'

$oRedetectFail = [PSCustomObject]@{
    Executed = $true; ResumedAt = '2026-12-24T10:00:00'
    Redetect = [PSCustomObject]@{ Ok = $false; NicsBefore = @('Ethernet', 'Ethernet 2'); NicsAfter = @(); Missing = @('Ethernet 2') }
    Resend   = [PSCustomObject]@{ Ok = $true; Connections = 8; DurationSec = 60; BytesWritten = 1; Gbps = 0.1; SendCheck = 'PASS' }
}
Assert-Equal 'FAIL' (Get-T7EvidenceOutcome -Evidence $oRedetectFail).Verdict 'T7: 再検出失敗 / NIC 欠落 → FAIL'

$oResendFail = [PSCustomObject]@{
    Executed = $true; ResumedAt = '2026-12-24T10:00:00'
    Redetect = [PSCustomObject]@{ Ok = $true; NicsBefore = @('A', 'B'); NicsAfter = @('A', 'B'); Missing = @() }
    Resend   = [PSCustomObject]@{ Ok = $false; Connections = 8; DurationSec = 60; BytesWritten = 0; Gbps = 0.0; SendCheck = 'FAIL' }
}
Assert-Equal 'FAIL' (Get-T7EvidenceOutcome -Evidence $oResendFail).Verdict 'T7: 再送出失敗 / 転送量ゼロ / SendCheck=FAIL → FAIL'

$oUnobs = [PSCustomObject]@{
    Executed = $true; ResumedAt = '2026-12-24T10:00:00'
    Redetect = [PSCustomObject]@{ Ok = $true; NicsBefore = @('A', 'B'); NicsAfter = @('A', 'B'); Missing = @() }
    Resend   = [PSCustomObject]@{ Ok = $true; Connections = 8; DurationSec = 60; BytesWritten = 100; Gbps = 0.5; SendCheck = 'NOT_OBSERVABLE' }
}
Assert-Equal 'PARTIAL' (Get-T7EvidenceOutcome -Evidence $oUnobs).Verdict 'T7: SendCheck=NOT_OBSERVABLE → PARTIAL（成功扱いしない）'

$oSpecShort = [PSCustomObject]@{
    Executed = $true; ResumedAt = '2026-12-24T10:00:00'
    Redetect = [PSCustomObject]@{ Ok = $true; NicsBefore = @('A', 'B'); NicsAfter = @('A', 'B'); Missing = @() }
    Resend   = [PSCustomObject]@{ Ok = $true; Connections = 4; DurationSec = 30; BytesWritten = 100; Gbps = 0.5; SendCheck = 'PASS' }
}
$oSpecShortResult = Get-T7EvidenceOutcome -Evidence $oSpecShort
Assert-Equal 'PARTIAL' $oSpecShortResult.Verdict 'T7: マトリクスパラメータ（8 接続 / 60 秒）未達 → PARTIAL'
Assert-Equal $false $oSpecShortResult.SpecMatch 'T7: SpecMatch=false を報告'

# --- VELO-93 レビュー修正の回帰（偽 PASS 防止） -------------------------------
# NIC 消失: NicsBefore 2 → NicsAfter 1 + Missing:[] は FAIL（旧実装は PASS）
$oNicLost = [PSCustomObject]@{
    Executed = $true; ResumedAt = '2026-12-24T10:00:00'
    Redetect = [PSCustomObject]@{ Ok = $true; NicsBefore = @('Ethernet', 'Ethernet 2'); NicsAfter = @('Ethernet'); Missing = @() }
    Resend   = [PSCustomObject]@{ Ok = $true; Connections = 8; DurationSec = 60; BytesWritten = 100; Gbps = 0.5; SendCheck = 'PASS' }
}
Assert-Equal 'FAIL' (Get-T7EvidenceOutcome -Evidence $oNicLost).Verdict 'T7: NIC 消失（2→1 + Missing:[]）→ FAIL（レビュー修正 — 旧実装の偽 PASS をふさぐ）'

# 厳密 bool: [bool] キャストは "false" 文字列を $true に化けさせる → 拒否
$oStrExec = [PSCustomObject]@{
    Executed = 'false'; ResumedAt = '2026-12-24T10:00:00'
    Redetect = [PSCustomObject]@{ Ok = $true; NicsBefore = @('A'); NicsAfter = @('A'); Missing = @() }
    Resend   = [PSCustomObject]@{ Ok = $true; Connections = 8; DurationSec = 60; BytesWritten = 1; Gbps = 0.1; SendCheck = 'PASS' }
}
Assert-Equal 'INVALID' (Get-T7EvidenceOutcome -Evidence $oStrExec).Verdict 'T7: Executed="false"（文字列）→ INVALID（厳密 bool — レビュー修正）'
$oStrOk = [PSCustomObject]@{
    Executed = $true; ResumedAt = '2026-12-24T10:00:00'
    Redetect = [PSCustomObject]@{ Ok = 'false'; NicsBefore = @('A'); NicsAfter = @('A'); Missing = @() }
    Resend   = [PSCustomObject]@{ Ok = $true; Connections = 8; DurationSec = 60; BytesWritten = 1; Gbps = 0.1; SendCheck = 'PASS' }
}
Assert-Equal 'INVALID' (Get-T7EvidenceOutcome -Evidence $oStrOk).Verdict 'T7: Redetect.Ok="false"（文字列）→ INVALID（厳密 bool — レビュー修正）'

# 必須フィールド欠落 → INVALID（旧実装は @($null).Count = 1 の trap で見逃し）
$oNoNicsAfter = [PSCustomObject]@{
    Executed = $true; ResumedAt = '2026-12-24T10:00:00'
    Redetect = [PSCustomObject]@{ Ok = $true; NicsBefore = @('A'); Missing = @() }
    Resend   = [PSCustomObject]@{ Ok = $true; Connections = 8; DurationSec = 60; BytesWritten = 1; Gbps = 0.1; SendCheck = 'PASS' }
}
Assert-Equal 'INVALID' (Get-T7EvidenceOutcome -Evidence $oNoNicsAfter).Verdict 'T7: Redetect.NicsAfter 欠落 → INVALID（必須フィールド — レビュー修正）'
$oNoNicsBefore = [PSCustomObject]@{
    Executed = $true; ResumedAt = '2026-12-24T10:00:00'
    Redetect = [PSCustomObject]@{ Ok = $true; NicsAfter = @('A'); Missing = @() }
    Resend   = [PSCustomObject]@{ Ok = $true; Connections = 8; DurationSec = 60; BytesWritten = 1; Gbps = 0.1; SendCheck = 'PASS' }
}
Assert-Equal 'INVALID' (Get-T7EvidenceOutcome -Evidence $oNoNicsBefore).Verdict 'T7: Redetect.NicsBefore 欠落 → INVALID（必須フィールド — レビュー修正）'

# VELO-93 再レビュー修正（Claude-mac）: NicsBefore の空配列 / 1 本では PASS にしない
# （手書き JSON の記入漏れで起こり得る — T7 手順は 2 NIC × 4 接続、runbook §4.2）。
$oEmptyNicsBefore = [PSCustomObject]@{
    Executed = $true; ResumedAt = '2026-12-24T10:00:00'
    Redetect = [PSCustomObject]@{ Ok = $true; NicsBefore = @(); NicsAfter = @('A'); Missing = @() }
    Resend   = [PSCustomObject]@{ Ok = $true; Connections = 8; DurationSec = 60; BytesWritten = 1; Gbps = 0.1; SendCheck = 'PASS' }
}
Assert-Equal 'INVALID' (Get-T7EvidenceOutcome -Evidence $oEmptyNicsBefore).Verdict 'T7: NicsBefore:[]（空）→ INVALID（復帰前の NIC 記録なし — 再検出を確認できない — 再レビュー修正）'
$oOneNicBefore = [PSCustomObject]@{
    Executed = $true; ResumedAt = '2026-12-24T10:00:00'
    Redetect = [PSCustomObject]@{ Ok = $true; NicsBefore = @('A'); NicsAfter = @('A'); Missing = @() }
    Resend   = [PSCustomObject]@{ Ok = $true; Connections = 8; DurationSec = 60; BytesWritten = 1; Gbps = 0.1; SendCheck = 'PASS' }
}
$oOneNicResult = Get-T7EvidenceOutcome -Evidence $oOneNicBefore
Assert-Equal 'PARTIAL' $oOneNicResult.Verdict 'T7: NicsBefore 1 本 → PARTIAL（2 NIC 手順未達 — 再レビュー修正、1 本でも PASS にならない）'
Assert-True (@($oOneNicResult.Errors | Where-Object { $_ -like '*NicsBefore*' }).Count -ge 1) 'T7: NicsBefore 1 本の理由を Errors に記録'

# 数値フィールドの解釈不能 → INVALID（例外ではなく）
$oBadNumeric = [PSCustomObject]@{
    Executed = $true; ResumedAt = '2026-12-24T10:00:00'
    Redetect = [PSCustomObject]@{ Ok = $true; NicsBefore = @('A'); NicsAfter = @('A'); Missing = @() }
    Resend   = [PSCustomObject]@{ Ok = $true; Connections = '八'; DurationSec = 60; BytesWritten = 1; Gbps = 0.1; SendCheck = 'PASS' }
}
Assert-Equal 'INVALID' (Get-T7EvidenceOutcome -Evidence $oBadNumeric).Verdict 'T7: Connections が数値解釈不能 → INVALID（クラッシュしない — レビュー修正）'

# ResumedAt: 'Z' サフィックス（ISO 8601 / datetimeoffset 補完）と不変カルチャ解析
$oZulu = [PSCustomObject]@{
    Executed = $true; ResumedAt = '2026-12-24T09:00:00Z'
    Redetect = [PSCustomObject]@{ Ok = $true; NicsBefore = @('Ethernet', 'Ethernet 2'); NicsAfter = @('Ethernet', 'Ethernet 2'); Missing = @() }
    Resend   = [PSCustomObject]@{ Ok = $true; Connections = 8; DurationSec = 60; BytesWritten = 100; Gbps = 0.5; SendCheck = 'PASS' }
}
Assert-Equal 'PASS' (Get-T7EvidenceOutcome -Evidence $oZulu).Verdict 'T7: ResumedAt に Z サフィックス → 解析成功（ISO 8601 — レビュー修正）'
$prevCulture = [System.Globalization.CultureInfo]::CurrentCulture
try {
    [System.Globalization.CultureInfo]::CurrentCulture = [System.Globalization.CultureInfo]::GetCultureInfo('de-DE')
    # VELO-93 再レビュー修正: 2 NIC（NicsBefore 1 本は PARTIAL のため PASS
    # fixture は 2 NIC を使う — T7 手順は 2 NIC × 4 接続）。
    $oUSDate = [PSCustomObject]@{
        Executed = $true; ResumedAt = '12/24/2026'
        Redetect = [PSCustomObject]@{ Ok = $true; NicsBefore = @('A', 'B'); NicsAfter = @('A', 'B'); Missing = @() }
        Resend   = [PSCustomObject]@{ Ok = $true; Connections = 8; DurationSec = 60; BytesWritten = 1; Gbps = 0.1; SendCheck = 'PASS' }
    }
    # 不変カルチャ（M/d/y）で解析される — CurrentCulture（de-DE）に依存しない
    Assert-Equal 'PASS' (Get-T7EvidenceOutcome -Evidence $oUSDate).Verdict 'T7: ResumedAt は不変カルチャで解析（CurrentCulture 非依存 — レビュー修正）'
}
finally {
    [System.Globalization.CultureInfo]::CurrentCulture = $prevCulture
}

# ---------------------------------------------------------------------------
# Get-M1AcceptanceVerdict（M1 受入総合判定 — VELO-93）
#   issue VELO-93 回帰要点: 未実施（T2b / T7）・反復不足・CoV 超過を
#   PASS にしない。実測失敗は不足より優先（FAIL）。
# ---------------------------------------------------------------------------
$accGroups = @(
    [PSCustomObject]@{ Group = 'Single/Ethernet'; Count = 5; CoV = 0.02; RequiredCount = 5; RunsSufficient = $true; DurationSufficient = $true },
    [PSCustomObject]@{ Group = 'Aggregate/ALL'; Count = 5; CoV = 0.03; RequiredCount = 5; RunsSufficient = $true; DurationSufficient = $true }
)
$a = Get-M1AcceptanceVerdict -CoreVerdict 'PASS' -Iterations $accGroups -T2bVerdict 'PASS' -T7Verdict 'PASS'
Assert-Equal 'PASS' $a.Verdict '受入判定: すべて充足 → PASS'
Assert-Equal 0 $a.Reasons.Count '受入判定: PASS → Reasons 空'

$a = Get-M1AcceptanceVerdict -CoreVerdict 'PASS' -Iterations $accGroups -T2bVerdict 'NOT_EXECUTED' -T7Verdict 'NOT_EXECUTED'
Assert-Equal 'PARTIAL' $a.Verdict '受入判定: T2b/T7 未実施 → PARTIAL（PASS にしない — VELO-93 回帰要点）'
Assert-True (($a.Reasons -join ' ') -match 'T2b') '受入判定: T2b 未実施の理由を記録'
Assert-True (($a.Reasons -join ' ') -match 'T7') '受入判定: T7 未実施の理由を記録'

$a = Get-M1AcceptanceVerdict -CoreVerdict 'NOT_EVALUATED' -Iterations @() -T2bVerdict 'PASS' -T7Verdict 'NOT_EXECUTED'
Assert-Equal 'PARTIAL' $a.Verdict '受入判定: 中核未評価（MultiConn のみ実行）→ PARTIAL'

$a = Get-M1AcceptanceVerdict -CoreVerdict 'PASS_WITH_NOTE' -Iterations $accGroups -T2bVerdict 'PASS' -T7Verdict 'PASS'
Assert-Equal 'PARTIAL' $a.Verdict '受入判定: 中核 PASS_WITH_NOTE → PARTIAL'

$a = Get-M1AcceptanceVerdict -CoreVerdict 'PARTIAL' -Iterations $accGroups -T2bVerdict 'PASS' -T7Verdict 'PASS'
Assert-Equal 'PARTIAL' $a.Verdict '受入判定: 中核 PARTIAL → PARTIAL'

$shortGroups = @([PSCustomObject]@{ Group = 'Single/Ethernet'; Count = 3; CoV = 0.02; RequiredCount = 5; RunsSufficient = $false; DurationSufficient = $true })
$a = Get-M1AcceptanceVerdict -CoreVerdict 'PASS' -Iterations $shortGroups -T2bVerdict 'PASS' -T7Verdict 'PASS'
Assert-Equal 'PARTIAL' $a.Verdict '受入判定: 反復不足（3 < 5）→ PARTIAL（VELO-93 回帰要点）'
Assert-True (($a.Reasons -join ' ') -match '反復不足') '受入判定: 反復不足の理由を記録'

$shortDurGroups = @([PSCustomObject]@{ Group = 'Single/Ethernet'; Count = 5; CoV = 0.02; RequiredCount = 5; RunsSufficient = $true; DurationSufficient = $false })
$a = Get-M1AcceptanceVerdict -CoreVerdict 'PASS' -Iterations $shortDurGroups -T2bVerdict 'PASS' -T7Verdict 'PASS'
Assert-Equal 'PARTIAL' $a.Verdict '受入判定: 測定時間不足（30 秒未満）→ PARTIAL'

$covHighGroups = @([PSCustomObject]@{ Group = 'Aggregate/ALL'; Count = 5; CoV = 0.25; RequiredCount = 5; RunsSufficient = $true; DurationSufficient = $true })
$a = Get-M1AcceptanceVerdict -CoreVerdict 'PASS' -Iterations $covHighGroups -T2bVerdict 'PASS' -T7Verdict 'PASS'
Assert-Equal 'FAIL' $a.Verdict '受入判定: CoV 0.25 > 0.10 → FAIL（閾値超過 — VELO-93 回帰要点）'
Assert-True (($a.Reasons -join ' ') -match 'CoV') '受入判定: CoV 超過の理由を記録'

$covNullGroups = @([PSCustomObject]@{ Group = 'Aggregate/ALL'; Count = 5; CoV = $null; RequiredCount = 5; RunsSufficient = $true; DurationSufficient = $true })
$a = Get-M1AcceptanceVerdict -CoreVerdict 'PASS' -Iterations $covNullGroups -T2bVerdict 'PASS' -T7Verdict 'PASS'
Assert-Equal 'FAIL' $a.Verdict '受入判定: CoV 未定義（Count>=2）→ FAIL（成功扱いしない）'

$a = Get-M1AcceptanceVerdict -CoreVerdict 'FAIL' -Iterations $accGroups -T2bVerdict 'PASS' -T7Verdict 'PASS'
Assert-Equal 'FAIL' $a.Verdict '受入判定: 中核 FAIL → FAIL'
$a = Get-M1AcceptanceVerdict -CoreVerdict 'PASS' -Iterations $accGroups -T2bVerdict 'FAIL' -T7Verdict 'PASS'
Assert-Equal 'FAIL' $a.Verdict '受入判定: T2b FAIL → FAIL'
$a = Get-M1AcceptanceVerdict -CoreVerdict 'PASS' -Iterations $accGroups -T2bVerdict 'PASS' -T7Verdict 'FAIL'
Assert-Equal 'FAIL' $a.Verdict '受入判定: T7 FAIL → FAIL'

# 実測失敗が不足より優先: CoV 超過 + T7 未実施 → FAIL（PARTIAL ではなく）
$a = Get-M1AcceptanceVerdict -CoreVerdict 'PASS' -Iterations $covHighGroups -T2bVerdict 'NOT_EXECUTED' -T7Verdict 'NOT_EXECUTED'
Assert-Equal 'FAIL' $a.Verdict '受入判定: 実測失敗（CoV）は不足より優先 → FAIL'

$a = Get-M1AcceptanceVerdict -CoreVerdict 'PASS' -Iterations $accGroups -T2bVerdict 'PASS' -T7Verdict 'PASS' -ExtraReasons @('手動メモ')
Assert-Equal 'PASS' $a.Verdict '受入判定: ExtraReasons は INFO（判定を変えない）'
Assert-Equal 1 $a.Reasons.Count '受入判定: ExtraReasons を Reasons に含む'

$a = Get-M1AcceptanceVerdict -CoreVerdict 'GREEN' -Iterations $accGroups -T2bVerdict 'PASS' -T7Verdict 'PASS'
Assert-Equal 'PARTIAL' $a.Verdict '受入判定: 不正な中核 verdict → PARTIAL（成功扱いしない）'

# --- VELO-93 レビュー修正（軽微項目）の回帰: whitelist + Iterations 空 ---------
$a = Get-M1AcceptanceVerdict -CoreVerdict 'PASS' -Iterations @() -T2bVerdict 'PASS' -T7Verdict 'PASS'
Assert-Equal 'PARTIAL' $a.Verdict '受入判定: Iterations 空 → PARTIAL（充足の証跡がない — レビュー修正: 旧実装はループが回らず PASS になり得た）'
$a = Get-M1AcceptanceVerdict -CoreVerdict 'PASS' -Iterations $accGroups -T2bVerdict '' -T7Verdict 'PASS'
Assert-Equal 'PARTIAL' $a.Verdict '受入判定: T2b verdict 空文字 → PARTIAL（whitelist — レビュー修正）'
$a = Get-M1AcceptanceVerdict -CoreVerdict 'PASS' -Iterations $accGroups -T2bVerdict 'PASS' -T7Verdict 'UNKNOWN'
Assert-Equal 'PARTIAL' $a.Verdict '受入判定: T7 verdict 不正値 → PARTIAL（whitelist — レビュー修正）'

# ---------------------------------------------------------------------------
# 結果
# ---------------------------------------------------------------------------
Write-Host ''
Write-Host "=== 結果: PASS $script:Pass / FAIL $script:Fail ===" -ForegroundColor $(if ($script:Fail -eq 0) { 'Green' } else { 'Red' })
Write-Host '注: このテストは合成データによるロジック検証です。実機での帯域計測は'
Write-Host '    docs/BUILD_GUIDE.md セクション 9 のゲート手順（Windows 実機）が正本。'

if ($script:Fail -gt 0) { exit 1 }
exit 0