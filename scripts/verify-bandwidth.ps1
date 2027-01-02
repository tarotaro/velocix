<#
.SYNOPSIS
    VELOCIX Network Accelerator — ユーザーモード帯域合算検証スクリプト (Phase 1 / M1 ゲート)

.DESCRIPTION
    Windows 11 x64 上で、物理 NIC ごとの明示バインドによる通信と、
    複数 NIC 同時通信の合計スループットを比較し、帯域合算の実現性を検証する。

    役割は 3 つ:
      1. 検証クライアント (既定): NIC を動的検出 (仮想/VPN は既定除外) し、
         iperf3 -B で NIC バインドした Single / Aggregate / MultiConn を測定する。
      2. TCP シンク (-Sink): LAN 内サーバー側で多重 TCP 接続を受け流す簡易レシーバー。
         MultiConn モード (同一宛先への複数接続を NIC 分散する製品機構の最小実証) 用。
      3. 事前確認 (-ListOnly): トラフィックなしで NIC 検出・候補判定・Tailscale 状態を表示。

    測定モード:
      Single    — NIC ごとに逐次で単独テスト (ベースライン)。
      Aggregate — 全 NIC に iperf3 を同時起動し、合計スループットを測定。
                  ※ 各 NIC が別パイプで流れる「並走」の検証。
      MultiConn — 同一 iperf3 サーバーの単一宛先 (server:port) に対し、
                  接続ごとに NIC のソース IP を変えて複数接続を張る
                  「接続単位分散」の最小実証 (製品 ConnectionPlanner の機構検証)。
                  製品機構に合わせ、各ソケットは Connect 送出前に IPv4
                  IP_UNICAST_IF (ifIndex をネットワークバイトオーダで) を適用する (B1)。
                  IPv4 のみ対応 (N5 / リスク R5: IPv6 は Phase 1 後半で個別検証)。
                  スループット値は補助。合格判定は NIC ごとの送出検証 (カウンタ) が主。

    送出検証 (F1): 各測定の前後で NIC カウンタ増分を採取し (VELO-27: accept-physical-nics.ps1
      と同じ VELO-18/20 機構。統計インスタンスのない USB NIC は PerfCounterRaw にフォールバック。
      取得不能は NOT_OBSERVABLE とし、FAIL にも成功にも読み替えない。総合判定は PARTIAL)、
      対象 NIC の増分 >= MinSentRatio x アプリ転送量 (既定 0.9) を必須とする。
      Single モードでは対象外 NIC の増分が有効閾値（N3: max(QuietThresholdMB,
      対象転送量 x QuietRelativePercent%)、既定 1 MB / 0.5%）以下であることをも必須とする。
      (bind だけでは送出経路は保証されないため — R1)

    定量ゲート (F3/N1): 2 NIC 構成の合算実証は以下を全て満たす必要あり:
      - Aggregate 平均 >= MinAggregationRatio x 最速単独 NIC の平均 (既定 1.8)。
        ※ N1: 基準は NIC 混在の総平均ではなく最速単独 NIC（非対称 NIC 構成での
          誤 PASS を防止）。合算効率 (Aggregate / Σ各 NIC 単独平均) も併記報告。
      - 5 回反復の CoV (標準偏差/平均) <= MaxCoV (既定 0.10)
      - 全テストの送出検証合格
      - ゲート根拠（チェック一覧・数値・総合判定）は出力および結果 JSON に永続化 (N2)。
      ※ M1 ゲートは LAN 内 10GbE サーバー構成を前提とする。
        この検証は「リンク合算の実証」であり「インターネット速度が倍になる」実証ではない。

    M1 受入判定 (VELO-93): 上記の定量中核ゲート（4 項目）に加え、結果 JSON の
      Acceptance ブロックへ以下の機械判定項目を永続化する。未実施・不足を
      PASS にしないことが不変条件（判定は lib/VelocixAcceptance.ps1 の純粋関数）:
      - T2b（MultiConn）: 同一宛先への接続単位分散の証跡（接続ごとの転送量 +
        分散統計 + NIC ごとの送出検証）。3 回以上 / 30 秒（VALIDATION_PLAN §3.2）。
      - T7（スリープ復帰後）: 復帰後の再検出・再送出確認。スクリプト本体は
        スリープ復帰操作を実施しないため、-T7EvidenceFile で証跡 JSON
        （runbook §10 の手順）を添付しない限り NOT_EXECUTED として記録される。
      - 反復（Iterations）: グループごとの平均 / 標準偏差 / CoV / 試行数。
        Single は NIC ごと。Single/Aggregate は 5 回 / 30 秒（条件 6: CoV <= 0.10）、
        MultiConn は 3 回 / 30 秒が必要（5 回未満を PASS にしない）。
      ※ Acceptance の判定範囲は「単一実行で判定できる範囲」。9 条件の完全充足は
        upload / download / MultiConn / T7 の成果物一式で構成する
        （runbook §4.4 / 付録F.2・validate-artifacts.ps1 の構成チェック）。

    Tailscale の証跡 (VELO-331): 結果 JSON の TailscaleEvidence に、測定前後のアダプターと
      ルートを記録する。判定には使わない。照合方法と確認できる範囲は runbook §4.3 を参照。

    物理 NIC 判定 (F5): MSFT_NetAdapter の Virtual / ConnectorPresent / HardwareInterface
      プロパティを主判定に使い、名前文字列一致は補助とする。
      PhysicalMediaType は USB NIC で 802.3 を返さない個体があるため、
      有線既定フィルタは「802.11 (無線) の除外」として実装する (USB NIC の誤除外防止)。
      初回は必ず -ListOnly で Killer E3100G と USB 2.5GbE が候補に入ることを確認すること。

    受信方向 (F6): -Reverse を指定すると iperf3 -R (download) で Single / Aggregate を
      実行し、ReceivedBytes 増分を検証する。MultiConn は upload のみ対応。

    必要環境:
      - Windows 11 x64 (NetAdapter モジュールが必要。通常は管理者権限不要)。
      - iperf3 が PATH 上にあること、または -Iperf3Path で指定すること。
      - LAN 内で許可された iperf3 サーバー。NIC 数ぶんのポートで起動する (VELO-27)。
        例 (2 NIC): iperf3 -s -p 5201 と iperf3 -s -p 5202
        Single / MultiConn は -ServerPort のみ、Aggregate は NIC i が -ServerPort + i に接続する
        (標準 iperf3 サーバーは同時 1 テストのみ。同一ポート共有では 2 本目が失敗)。
      - MultiConn 用: -Sink モードを LAN 内サーバー側で実行 (tcp-sink 代替不要、本スクリプト単体)。

.EXAMPLE
    .\verify-bandwidth.ps1 -ServerIp 192.168.1.50 -ListOnly
    トラフィックを流さずに NIC 検出・候補判定・Tailscale 状態を表示する。

.EXAMPLE
    .\verify-bandwidth.ps1 -ServerIp 192.168.1.50 -Mode Both -ParallelStreams 4 -DurationSec 30 -Runs 5
    NIC 単独と全 NIC 同時を NIC ごとに 5 回ずつ測定し、artifacts\ に出力する。

.EXAMPLE
    .\verify-bandwidth.ps1 -ServerIp 192.168.1.50 -Mode MultiConn -ConnectionsPerNic 4 -Runs 3
    単一宛先への複数接続を NIC 分散する機構を検証する (要: サーバー側で -Sink 起動)。

.EXAMPLE
    # VELO-93: T2b + T7 を同一成果物に記録する（T7 は runbook §10 の手順で
    # 証跡 JSON を作成してから添付する。未添付なら T7 は NOT_EXECUTED のまま）:
    .\verify-bandwidth.ps1 -ServerIp 192.168.1.50 -Mode MultiConn -ServerPort 5301 -ConnectionsPerNic 4 -Runs 3 -T7EvidenceFile .\artifacts\t7-evidence.json

.EXAMPLE
    # LAN 内サーバー側 (事前準備・別マシン):
    .\verify-bandwidth.ps1 -Sink -ListenPort 5201

.NOTES
    作成: opencode-win (Research & QA) / 2026-12-16
    Rev 2: Claude 独立レビュー (2026-12-16) の F1–F6 を反映。
    Rev 3: PR #1 コードレビュー (Claude, 2026-12-16) の B1（MultiConn に
      Connect 前の IPv4 IP_UNICAST_IF を適用）と N1–N5 を反映。
    VELO-93 (2026-12-24, Qwen4-mac): Acceptance ブロック（T2b / T7 / 反復充足）
      を追加 — 未実施を PASS にしない機械判定。判定ロジックは
      lib/VelocixAcceptance.ps1 の純粋関数（macOS/Linux クロスプラットフォーム
      テスト済み・CI 組み込み）。実機での受入実施自体は未行 —
      runbook 付録F.2 の解除条件のまま。
    注意: 本スクリプトは macOS 環境で作成のため未実行。Windows 11 での初回実行時に
    アダプター除外パターン等が必要に応じて調整すること。
    第三者 Speedtest 等への自動大量通信は行わない。測定先は許可された iperf3 サーバーのみ。
#>

[CmdletBinding()]
param(
    [Parameter(Mandatory = $false)]
    [string]$ServerIp,

    [ValidateSet('Single', 'Aggregate', 'MultiConn', 'Both')]
    [string]$Mode = 'Both',

    [string]$Iperf3Path = 'iperf3',

    [int]$ServerPort = 5201,

    [int]$ParallelStreams = 4,

    [ValidateRange(5, 3600)]
    [int]$DurationSec = 30,

    [ValidateRange(1, 100)]
    [int]$Runs = 5,

    [string]$OutputDir = '.\artifacts',

    # Wi-Fi アダプターも候補に含める（既定は有線のみ: 802.11 を除外）
    [switch]$IncludeWifi,

    # 計測せず NIC 検出・候補判定・経路・Tailscale 状態のみ表示
    [switch]$ListOnly,

    # F6: iperf3 -R (download 方向) で実行し、受信カウンタを検証する
    [switch]$Reverse,

    # F1: 送出検証のしきい値。対象 NIC のカウンタ増分 >= MinSentRatio x アプリ転送量
    #     を必須とする。VELO-93: このノブを緩めても M1 受入判定は緩めない —
    #     受入は固定基準 0.9（条件 7）で判定する（runbook §4.4）。
    [double]$MinSentRatio = 0.9,

    # F1: Single モードで対象外 NIC の増分がこれ以下 (MB) であることを要求。
    #     N3: 有効閾値は max(QuietThresholdMB, 対象転送量 x QuietRelativePercent%)
    #     VELO-93: このノブを緩めても（値を大きくしても）M1 受入判定は緩めない —
    #     受入は固定基準 1.0 MB（条件 7）で判定する（runbook §4.4）。
    [double]$QuietThresholdMB = 1.0,

    # N3: 対象外 NIC 静寂閾値の対象転送量比 (%)。QuietThresholdMB と大きい方を採用
    #     VELO-93: このノブを緩めても（値を大きくしても）M1 受入判定は緩めない —
    #     受入は固定基準 0.5%（条件 7）で判定する（runbook §4.4）。
    [double]$QuietRelativePercent = 0.5,

    # F2: MultiConn モードで NIC ごとの接続数
    [int]$ConnectionsPerNic = 4,

    # F3: 合算判定ゲート。Aggregate 平均 >= MinAggregationRatio x Single 平均。
    #     VELO-93: このノブを緩めても M1 受入判定は緩めない — 受入は固定基準
    #     1.8（条件 5）で判定する（runbook §4.4）。
    [double]$MinAggregationRatio = 1.8,

    # F3: 合算判定ゲート。反復の CoV (標準偏差/平均) 的上限
    [double]$MaxCoV = 0.10,

    # F2: TCP シンクモード (LAN 内サーバー側で多重接続を受け流す)
    [switch]$Sink,

    [int]$ListenPort = 5201,

    # VELO-93: T7（スリープ復帰後）証跡 JSON のパス（runbook §10 / §4.2 の手順で作成）。
    #     未指定なら Acceptance.T7 は NOT_EXECUTED として記録される（PASS にはならない）。
    #     スキーマと判定は lib/VelocixAcceptance.ps1 の Get-T7EvidenceOutcome（純粋関数・
    #     クロスプラットフォームテスト済み）。構造不正の証跡は例外で拒否する。
    [AllowNull()][string]$T7EvidenceFile
)

$ErrorActionPreference = 'Stop'

# VELO-27: accept-physical-nics.ps1 と同じ NIC カウンタ採取機構（VELO-18 / VELO-20）と
# 三値送出判定を共有する。Get-NetAdapterStatistics に統計インスタンスがない NIC
# （実測: USB Ethernet）は PerfCounterRaw にフォールバックし、取得不能は
# NOT_OBSERVABLE として扱う（旧版は増分 0 として FAIL / 黙ってスキップしていた）。
. (Join-Path $PSScriptRoot 'lib/VelocixAcceptance.ps1')
. (Join-Path $PSScriptRoot 'lib/VelocixTailscaleEvidence.ps1')

# ---------------------------------------------------------------------------
# 除外パターン: 仮想 / VPN / 疑似アダプター（指示書の既定除外リスト・補助判定）
# ---------------------------------------------------------------------------
$script:ExcludePatterns = @(
    'Tailscale', 'TUN', 'Wintun', 'TAP', 'WireGuard', 'Hyper-V', 'WSL',
    'VMware', 'VirtualBox', 'Docker', 'Bluetooth', 'Loopback', 'WAN Miniport',
    'ZeroTier', 'Npcap', 'Solarize', 'Radmin', 'Hamachi'
)

function Test-ExcludedAdapter {
    param($Adapter)
    $text = "{0} {1}" -f $Adapter.Name, $Adapter.InterfaceDescription
    foreach ($p in $script:ExcludePatterns) {
        if ($text -like "*$p*") { return $true }
    }
    return $false
}

# LinkSpeed は Windows 11 で "2.5 Gbps" のような文字列で返る場合がある
function Convert-LinkSpeedToMbps {
    param($LinkSpeed)
    if ($null -eq $LinkSpeed) { return 0 }
    if ($LinkSpeed -is [long] -or $LinkSpeed -is [int]) {
        # 旧形式: bits/sec
        return [math]::Round($LinkSpeed / 1e6)
    }
    if ($LinkSpeed -match '^\s*([\d\.]+)\s*([KMG])bps\s*$') {
        $value = [double]$Matches[1]
        switch ($Matches[2]) {
            'K' { return [math]::Round($value / 1e3) }
            'M' { return [math]::Round($value) }
            'G' { return [math]::Round($value * 1e3) }
        }
    }
    return 0
}

# F5: 物理 NIC 判定を MSFT_NetAdapter プロパティ主・文字列一致補助に変更。
# PhysicalMediaType は USB NIC で 802.3 を返さない個体があるため、有線既定は
# 「802.11 (無線) 除外」として実装する。
function Get-PhysicalCandidateAdapters {
    param([bool]$IncludeWifi)

    $all = Get-NetAdapter | Where-Object { $_.Status -eq 'Up' }

    $candidates = @()
    foreach ($a in $all) {
        $reasons = @()

        # 主判定: MSFT_NetAdapter.Virtual (True = 仮想/エミュレート)
        if ($a.Virtual -eq $true) { $reasons += '仮想アダプター (Virtual=True)' }
        # 補助判定: 名前文字列
        if (Test-ExcludedAdapter -Adapter $a) { $reasons += '仮想/VPN 名パターン一致' }
        # 無線除外 (既定)。-IncludeWifi なら緩和
        if (-not $IncludeWifi -and $a.PhysicalMediaType -match '802\.11') {
            $reasons += "無線 (MediaType=$($a.PhysicalMediaType))"
        }

        $ipv4 = Get-NetIPAddress -InterfaceIndex $a.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue |
            Where-Object { $_.IPAddress -notlike '169.254.*' } | Select-Object -First 1
        if (-not $ipv4) { $reasons += 'IPv4 アドレスなし' }

        $gw = Get-NetRoute -InterfaceIndex $a.ifIndex -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue |
            Sort-Object -Property RouteMetric | Select-Object -First 1

        # 情報表示用 (物理性の補助シグナル)。False の個体は警告するが即除外しない
        $hwIf = $null
        $conn = $null
        if ($a.PSObject.Properties.Name -contains 'HardwareInterface') { $hwIf = $a.HardwareInterface }
        if ($a.PSObject.Properties.Name -contains 'ConnectorPresent') { $conn = $a.ConnectorPresent }

        $candidates += [PSCustomObject]@{
            Name           = $a.Name
            ifIndex        = $a.ifIndex
            Description    = $a.InterfaceDescription
            MacAddress     = $a.MacAddress
            LinkSpeedMbps  = Convert-LinkSpeedToMbps $a.LinkSpeed
            MediaType      = $a.PhysicalMediaType
            Virtual        = $a.Virtual
            HwInterface    = $hwIf
            Connector      = $conn
            IPv4           = if ($ipv4) { $ipv4.IPAddress } else { $null }
            PrefixLength   = if ($ipv4) { $ipv4.PrefixLength } else { $null }
            Gateway        = if ($gw) { $gw.NextHop } else { $null }
            Candidate      = ($reasons.Count -eq 0)
            ExcludedReason = ($reasons -join '; ')
        }
    }
    return $candidates
}

# VELO-27: NIC カウンタ採取（VELO-18 セレクター計画 + アダプターごとタイムアウト +
# VELO-20 PerfCounterRaw フォールバック）。採取機構は accept-physical-nics.ps1 と同一。
$script:StatisticsTimeoutSec = 10
$script:StatisticsPlan = $null
$script:StatisticsGetterText = $null
$script:PerfInstanceNames = @()
$script:PerfInstanceQueryError = $null
$script:CounterDiagnostics = @()

function Initialize-CounterCollection {
    $statsCommand = Get-Command Get-NetAdapterStatistics -ErrorAction SilentlyContinue
    $script:StatisticsPlan = Get-NetAdapterStatisticsPlan `
        -SupportedParameters $(if ($statsCommand) { @($statsCommand.Parameters.Keys) } else { $null })
    $script:StatisticsGetterText = Get-AdapterStatisticsGetterText
    try {
        $script:PerfInstanceNames = @(Get-CimInstance -ClassName Win32_PerfRawData_Tcpip_NetworkInterface -ErrorAction Stop |
            ForEach-Object { [string]$_.Name })
    }
    catch {
        $script:PerfInstanceQueryError = $_.Exception.Message
        $script:PerfInstanceNames = @()
    }
}

# 候補 NIC のカウンタ スナップショット: @{ ifIndex = @{ SentBytes; ReceivedBytes; Source } }
# 取得できなかった NIC はキー自体を持たない（→ NOT_OBSERVABLE）。診断は
# $script:CounterDiagnostics に蓄積し、結果 JSON に永続化する。
function Get-CounterSnapshotMap {
    param([int[]]$IfIndexes, [string]$Label = '')
    $map = @{}
    if ($null -eq $script:StatisticsPlan) { Initialize-CounterCollection }
    if (-not $script:StatisticsPlan.Available) {
        $script:CounterDiagnostics += [PSCustomObject]@{ Label = $Label; IfIndex = $null; Name = $null; Ok = $false; Source = $null; Failure = 'PlanUnavailable'; Detail = $script:StatisticsPlan.Reason }
        return $map
    }
    $adapters = @(Get-NetAdapter | Where-Object { $IfIndexes -contains [int]$_.ifIndex } | ForEach-Object {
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
    foreach ($r in $records) {
        if ($r.Ok) {
            $map[[int]$r.IfIndex] = @{
                SentBytes     = [long]$r.SentBytes
                ReceivedBytes = [long]$r.ReceivedBytes
                Source        = [string]$r.Source
            }
        }
        else {
            $script:CounterDiagnostics += [PSCustomObject]@{ Label = $Label; IfIndex = $r.IfIndex; Name = $r.Name; Ok = $false; Source = $r.Source; Failure = $r.Failure; Detail = $r.Detail }
        }
    }
    return $map
}

# iperf3 クライアントの終了待ち（VELO-27: 無期限待機の防止）。
# iperf3 プロトコルを話さない待ち受け（例: multilan sink）に接続すると iperf3 は
# 応答待ちのまま終了しないため、DurationSec + 余裕で打ち切り、失敗として扱う。
function Wait-Iperf3Process {
    param($Process, [int]$TimeoutSec)
    if ($Process.WaitForExit($TimeoutSec * 1000)) {
        $Process.WaitForExit()   # 非同期リダイレクトのフラッシュ待ち
        return $true
    }
    try { $Process.Kill() } catch { }
    try { $Process.WaitForExit(5000) | Out-Null } catch { }
    return $false
}

function Get-TailscaleState {
    $ts = Get-NetAdapter -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -like '*Tailscale*' -or $_.InterfaceDescription -like '*Tailscale*' -or $_.InterfaceDescription -like '*Wintun*' }
    if (-not $ts) { return 'Tailscale アダプター未検出' }
    $states = ($ts | ForEach-Object { "$($_.Name): $($_.Status)" }) -join ', '
    $routes = Get-NetRoute -ErrorAction SilentlyContinue | Where-Object { $_.DestinationPrefix -like '100.64.*' -or $_.DestinationPrefix -like 'fd7a:*' }
    $routeInfo = if ($routes) { " ($($routes.Count) 件の Tailscale ルート)" } else { '' }
    return "$states$routeInfo"
}

function Test-ServerReachable {
    param([string]$Ip, [int]$Port)
    $client = New-Object System.Net.Sockets.TcpClient
    try {
        $iar = $client.BeginConnect($Ip, $Port, $null, $null)
        $ok = $iar.AsyncWaitHandle.WaitOne(5000)
        if ($ok -and $client.Connected) { return $true }
        return $false
    }
    catch { return $false }
    finally { $client.Close() }
}

# iperf3 プロセスを起動するだけ（待機しない）。Aggregate モードで全 NIC を
# 実質同時に走らせるため、起動と待機を分離している。
function Start-Iperf3Process {
    param(
        [string]$Exe,
        [string]$ServerIp,
        [int]$ServerPort,
        [string]$BindIp,
        [int]$Streams,
        [int]$Duration,
        [string]$OutFile,
        [switch]$Reverse
    )
    $argList = @(
        '-c', $ServerIp,
        '-p', "$ServerPort",
        '-B', $BindIp,
        '-P', "$Streams",
        '-t', "$Duration",
        '-O', '3',          # 最初の 3 秒はウォームアップとして除外
        '-J'
    )
    if ($Reverse) { $argList += '-R' }   # F6: download 方向
    $p = Start-Process -FilePath $Exe -PassThru -WindowStyle Hidden `
        -ArgumentList $argList `
        -RedirectStandardOutput $OutFile -RedirectStandardError "$OutFile.err"
    # VELO-27: プロセスハンドルを即座にキャッシュする。Start-Process -PassThru の
    # Process は、ハンドル未取得のまま終了すると ExitCode が $null になり得る。
    $null = $p.Handle
    return $p
}

function Read-Iperf3Json {
    param([string]$OutFile)
    try {
        # VELO-93 再レビュー指摘: iperf3 -J の出力（UTF-8）を BOM なし UTF-8 として
        # 読む（PS 5.1 の既定エンコーディングによる化け防止）。
        $json = Get-Content $OutFile -Raw -Encoding UTF8 -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
    }
    catch {
        Write-Warning "iperf3 JSON の読み取りに失敗: $OutFile ($_)"
        return $null
    }
    # VELO-27: iperf3 -J の集計は end.sum_sent / end.sum_received にある
    # （旧版はトップレベルを参照しており、常に 0 Gbps / 0 bytes を返していた）。
    if ($json.PSObject.Properties['error'] -and $json.error) {
        Write-Warning "iperf3 がエラーを報告: $OutFile ($($json.error))"
        return $null
    }
    $end = $json.end
    # VELO-146: 送受の集計があっても、必須値の欠落・null・不正値は測定失敗とする
    # （数値変換すると欠測が実測 0 に化ける）。数値の 0 は有効な実測値
    if ($null -ne $end.sum_sent -and $null -ne $end.sum_received) {
        # 配列は要素のプロパティが列挙されて有効に見えるため、オブジェクトに限る
        $isObject = { param($Value) $Value -is [System.Management.Automation.PSCustomObject] }
        $invalidFields = @(
            if (-not (& $isObject $end)) { 'end' }
            else {
                foreach ($sum in 'sum_sent', 'sum_received') {
                    $summary = $end.$sum
                    if (-not (& $isObject $summary)) { "end.$sum"; continue }
                    foreach ($field in 'bytes', 'bits_per_second') {
                        $value = $summary.$field
                        $valid = ($value -is [int] -or $value -is [long] -or $value -is [double] -or $value -is [decimal]) -and
                            $value -ge 0 -and -not [double]::IsInfinity([double]$value)
                        # bytes は後で [long] に変換する。整数型はそのまま有効とし（double を経由すると
                        # Int64 最大値が 2^63 に丸まる）、それ以外は整数値かつ範囲内に限る
                        if ($valid -and $field -eq 'bytes') {
                            if ($value -is [double]) { $valid = $value -lt [math]::Pow(2, 63) -and [math]::Floor($value) -eq $value }
                            elseif ($value -is [decimal]) { $valid = $value -le [long]::MaxValue -and [math]::Floor($value) -eq $value }
                        }
                        if (-not $valid) { "end.$sum.$field" }
                    }
                }
            }
        )
        if ($invalidFields.Count -gt 0) {
            Write-Warning "iperf3 JSON の必須測定値が欠落または不正です ($($invalidFields -join ', ')): $OutFile"
            return $null
        }
    }
    if ($null -eq $end -or $null -eq $end.sum_sent -or $null -eq $end.sum_received) {
        Write-Warning "iperf3 JSON に end.sum_sent / end.sum_received がありません: $OutFile"
        return $null
    }
    $sentBps = [double]$end.sum_sent.bits_per_second
    $recvBps = [double]$end.sum_received.bits_per_second
    # VELO-116: 再送回数・損失率は実測 0 と欠測（$null）を区別する
    $transport = Get-Iperf3TransportMetrics -End $end
    return [PSCustomObject]@{
        SentBytes   = [long]$end.sum_sent.bytes
        RecvBytes   = [long]$end.sum_received.bytes
        # VELO-140: 判定は未丸めの観測値（*BitsPerSecond）を使う。*Gbps は表示用の丸め値
        SentBitsPerSecond = $sentBps
        RecvBitsPerSecond = $recvBps
        SentGbps    = $(if ($null -ne $sentBps) { [math]::Round($sentBps / 1e9, 3) } else { $null })
        RecvGbps    = $(if ($null -ne $recvBps) { [math]::Round($recvBps / 1e9, 3) } else { $null })
        Retransmits = $transport.Retransmits
        LostPercent = $transport.LostPercent
    }
}

# VELO-116: コンソール表示用。欠測を空白や 0 に見せない
function Format-TransportMetrics {
    param($Metrics)
    return '再送 {0}, ロス {1}' -f `
        $(if ($null -ne $Metrics.Retransmits) { $Metrics.Retransmits } else { 'n/a' }),
        $(if ($null -ne $Metrics.LostPercent) { "$($Metrics.LostPercent)%" } else { 'n/a' })
}

function Get-StatsDelta {
    param($Before, $After)
    if ($null -eq $Before -or $null -eq $After) { return $null }
    return [PSCustomObject]@{
        SentDelta     = $After.SentBytes - $Before.SentBytes
        ReceivedDelta = $After.ReceivedBytes - $Before.ReceivedBytes
    }
}

function Get-Median {
    param([double[]]$Values)
    $sorted = $Values | Sort-Object
    $n = $sorted.Count
    if ($n -eq 0) { return 0 }
    if ($n % 2 -eq 1) { return $sorted[[int](($n - 1) / 2)] }
    return ($sorted[$n / 2 - 1] + $sorted[$n / 2]) / 2
}

function Get-Cov {
    param([double[]]$Values)
    if ($Values.Count -lt 2) { return 0 }
    $mean = ($Values | Measure-Object -Average).Average
    if ($mean -le 0) { return [double]::PositiveInfinity }
    $var = (($Values | ForEach-Object { ($_ - $mean) * ($_ - $mean) } | Measure-Object -Sum).Sum) / ($Values.Count - 1)
    return [math]::Sqrt($var) / $mean
}

# ---------------------------------------------------------------------------
# F2: MultiConn モード用 C# (Add-Type でその場コンパイル。外部依存なし)
# ---------------------------------------------------------------------------
$script:MultiConnSource = @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace Velocix.Verify
{
    public class MultiConnResult
    {
        public string BindIp;
        public int IfIndex;
        public long BytesWritten;
        public double Seconds;
        public string Error;
    }

    public static class MultiConn
    {
        // winsock の IPPROTO_IP レベルオプション IP_UNICAST_IF = 31。
        // .NET には名前付き定数がないためキャストして使用します。
        private const int IpUnicastIf = 31;

        // 単一宛先 (serverIp:port) に対し、bindIps ごとに connectionsPerBind 本
        // の TCP 接続を張り、durationSec 間データを書き込む。
        // 接続ごとにソース IP (＝NIC) が異なるため、製品 ConnectionPlanner の
        // 「同一宛先への接続単位 NIC 分散」の最小実証になる。
        //
        // B1: 製品機構（bind + IP_UNICAST_IF + Connect）に合わせ、各ソケットで
        //     Connect 送出前に IPv4 IP_UNICAST_IF を適用する。値は ifIndex を
        //     ネットワークバイトオーダにしたもの（IPAddress.HostToNetworkOrder）。
        //     bind のままだと送信元 IP だけで、同一サブネット構成で OS が
        //     送出 NIC を寄せる可能性があるため、H2b の実証に必須。
        //
        // N4: Connect には明示タイムアウト（connectTimeoutMs）を適用する。
        // N5: IPv4 のみ対応（AddressFamily.InterNetwork）。IPv6 は Phase 1 後半
        //     （リスク R5）で個別検証する想定。
        public static List<MultiConnResult> Run(string serverIp, int port, string[] bindIps,
                                                int[] bindIfIndexes, int connectionsPerBind,
                                                int durationSec, int connectTimeoutMs)
        {
            var results = new List<MultiConnResult>();
            var lockObj = new object();
            var threads = new List<Thread>();

            for (int bi = 0; bi < bindIps.Length; bi++)
            {
                string ip = bindIps[bi];
                int ifIndex = bindIfIndexes[bi];
                for (int c = 0; c < connectionsPerBind; c++)
                {
                    Thread t = new Thread(delegate()
                    {
                        MultiConnResult r = new MultiConnResult();
                        r.BindIp = ip;
                        r.IfIndex = ifIndex;
                        Stopwatch sw = Stopwatch.StartNew();
                        Socket sock = null;
                        try
                        {
                            sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                            sock.Bind(new IPEndPoint(IPAddress.Parse(ip), 0));
                            // B1: 送出 NIC の明示指定（Connect 前に適用する）
                            int nbo = IPAddress.HostToNetworkOrder(ifIndex);
                            sock.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)IpUnicastIf, nbo);
                            sock.SendTimeout = 15000;
                            IAsyncResult ar = sock.BeginConnect(serverIp, port, null, null);
                            bool connected = ar.AsyncWaitHandle.WaitOne(connectTimeoutMs);
                            if (!connected)
                            {
                                throw new TimeoutException("connect timeout after " + connectTimeoutMs + " ms");
                            }
                            sock.EndConnect(ar);
                            NetworkStream stream = new NetworkStream(sock, true);
                            byte[] buf = new byte[1024 * 1024];
                            for (int i = 0; i < buf.Length; i++) buf[i] = 0x5A;
                            while (sw.Elapsed.TotalSeconds < durationSec)
                            {
                                stream.Write(buf, 0, buf.Length);
                                r.BytesWritten += buf.Length;
                            }
                        }
                        catch (Exception ex)
                        {
                            r.Error = ex.Message;
                        }
                        finally
                        {
                            r.Seconds = sw.Elapsed.TotalSeconds;
                            if (sock != null) { try { sock.Close(); } catch { } }
                            lock (lockObj) { results.Add(r); }
                        }
                    });
                    t.IsBackground = true;
                    threads.Add(t);
                }
            }
            foreach (Thread t in threads) t.Start();
            foreach (Thread t in threads) t.Join();
            return results;
        }
    }

    public static class TcpSinkStats
    {
        public static long TotalBytes;
        public static int Connections;
    }

    public static class TcpSink
    {
        // LAN 内サーバー側: 多重 TCP 接続を受け取り、データは破棄する。
        // MultiConn モードの測定先として使用する。Ctrl+C で終了。
        public static void Run(int port)
        {
            TcpListener listener = new TcpListener(IPAddress.Any, port);
            listener.Start();
            Console.WriteLine("Velocix TCP sink: listening on 0.0.0.0:" + port + " (Ctrl+C to stop)");
            while (true)
            {
                TcpClient client;
                try { client = listener.AcceptTcpClient(); }
                catch { break; }
                Interlocked.Increment(ref TcpSinkStats.Connections);
                int connNo = TcpSinkStats.Connections;
                Console.WriteLine("connection #" + connNo + " accepted from " +
                    ((IPEndPoint)client.Client.RemoteEndPoint).Address + " (total now " +
                    Interlocked.Read(ref TcpSinkStats.TotalBytes) + " bytes)");
                TcpClient accepted = client;
                ThreadPool.QueueUserWorkItem(delegate(object o)
                {
                    try
                    {
                        using (accepted)
                        {
                            NetworkStream s = accepted.GetStream();
                            byte[] buf = new byte[1024 * 1024];
                            int n;
                            while ((n = s.Read(buf, 0, buf.Length)) > 0)
                            {
                                Interlocked.Add(ref TcpSinkStats.TotalBytes, n);
                            }
                        }
                        Console.WriteLine("connection #" + connNo + " closed (total " +
                            Interlocked.Read(ref TcpSinkStats.TotalBytes) + " bytes)");
                    }
                    catch { }
                });
            }
        }
    }
}
'@

function Add-VelocixVerifyTypes {
    if (-not ('Velocix.Verify.MultiConn' -as [type])) {
        Add-Type -TypeDefinition $script:MultiConnSource -Language CSharp
    }
}

# ===========================================================================
# メイン
# ===========================================================================

# --- TCP シンクモード (F2): LAN 内サーバー側で多重接続を受け流す -----------
if ($Sink) {
    Add-VelocixVerifyTypes
    [Velocix.Verify.TcpSink]::Run($ListenPort)
    return
}

if (-not $ListOnly -and -not $ServerIp) {
    throw '-ServerIp は必須です（-ListOnly / -Sink の場合は不要）。'
}
# VELO-276: 範囲外のポートを「サーバーに接続できない」と誤って報告しない
if (-not $ListOnly -and ($ServerPort -lt 1 -or $ServerPort -gt 65535)) {
    throw "-ServerPort は 1〜65535 で指定してください: $ServerPort"
}

$needsIperf3 = (-not $ListOnly) -and ($Mode -in @('Single', 'Aggregate', 'Both'))
if ($needsIperf3) {
    if (-not (Get-Command $Iperf3Path -ErrorAction SilentlyContinue)) {
        throw "iperf3 が見つかりません: $Iperf3Path 。`n" +
              '公式リリース (https://iperf.fr/iperf-download.php) から入手し、' +
              'PATH に追加するか -Iperf3Path でフルパスを指定してください。'
    }
    if (-not (Test-ServerReachable -Ip $ServerIp -Port $ServerPort)) {
        throw "iperf3 サーバーに接続できません: ${ServerIp}:${ServerPort} 。サーバー起動 (iperf3 -s) とファイアウォールを確認してください。"
    }
}
# Aggregate は NIC ごとに別ポート（ServerPort + i）。到達性は候補 NIC 確定後に確認する。
$iperf3TimeoutSec = $DurationSec + 60

if ($Mode -eq 'MultiConn' -and $Reverse) {
    Write-Warning 'MultiConn モードは upload のみ対応です。-Reverse は無視されます。'
}

if (-not (Test-Path $OutputDir)) { New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null }

Write-Host '=== NIC 検出 ===' -ForegroundColor Cyan
$allAdapters = @(Get-PhysicalCandidateAdapters -IncludeWifi:$IncludeWifi)
$allAdapters |
    Format-Table Name, ifIndex, LinkSpeedMbps, MediaType, Virtual, HwInterface, Connector, IPv4, Gateway, Candidate, ExcludedReason -AutoSize |
    Out-String -Width 240 | Write-Host

$candidates = @($allAdapters | Where-Object { $_.Candidate -and $_.IPv4 })
$tailscaleBefore = Get-TailscaleState
Write-Host "Tailscale 状態: $tailscaleBefore"
Write-Host "候補 NIC 数: $($candidates.Count)"

# F5: 候補に物理 NIC が含まれるかの警告（初回 -ListOnly 確認の補助）
foreach ($c in $candidates) {
    if ($c.HwInterface -eq $false) {
        Write-Warning "NIC '$($c.Name)' は HardwareInterface=False です。物理 NIC 判定要確認 (F5)。"
    }
}

if ($ListOnly) {
    Write-Host 'ListOnly のため計測をスキップします。' -ForegroundColor Yellow
    Write-Host 'M1 ゲート前提: LAN 内 10GbE サーバー構成で実行すること（リンク合算の実証であり、インターネット速度倍増の実証ではない）。' -ForegroundColor Yellow
    return
}

if ($candidates.Count -lt 1) {
    throw '候補 NIC がありません。-IncludeWifi で有線以外を含めるか、アダプター状態を確認してください。'
}

$runModes = @()
if ($Mode -in @('Single', 'Both')) { $runModes += 'Single' }
if ($Mode -in @('Aggregate', 'Both')) { $runModes += 'Aggregate' }
if ($Mode -eq 'MultiConn') { $runModes += 'MultiConn' }

$stamp = '{0}_{1}' -f (Get-Date -Format 'yyyyMMdd_HHmmss'), [guid]::NewGuid().ToString('N')
Write-Host "測定出力先: $((Get-Item -LiteralPath $OutputDir).FullName)  実行 ID: $stamp"
$results = @()
$direction = if ($Reverse) { 'Download (-R)' } else { 'Upload' }
$counterDirection = if ($Reverse) { 'Download' } else { 'Upload' }
$candidateIfIndexes = @($candidates | ForEach-Object { [int]$_.ifIndex })

# VELO-27: 標準 iperf3 サーバーは同時に 1 テストのみ。Aggregate は NIC ごとに
# ServerPort + i を使う（サーバー側で NIC 数ぶん iperf3 -s -p <port> を起動）。
# VELO-276: Single / MultiConn は ServerPort だけを使うため割り当てない（レポートでは空配列）。
$aggregatePorts = @()
if ($runModes -contains 'Aggregate') {
    $aggregatePorts = @(Get-Iperf3AggregatePorts -BasePort $ServerPort -Count $candidates.Count)
    $unreachable = @($aggregatePorts | Where-Object { -not (Test-ServerReachable -Ip $ServerIp -Port $_) })
    if ($unreachable.Count -gt 0) {
        throw ("Aggregate 用 iperf3 サーバーポートに接続できません: ${ServerIp}:" + ($unreachable -join ',') +
            " 。サーバー側で NIC 数ぶん起動してください（例: " +
            (($aggregatePorts | ForEach-Object { "iperf3 -s -p $_" }) -join ' / ') + "）。")
    }
}

# VELO-93 レビュー修正: T7 証跡ファイルの検証（存在 + スキーマ + 判定）を
# 計測開始前に行う。パスのタイプミス / スキーマ不正の証跡が、30 秒 x 5 回の
# 計測を全部回した後に（レポート保存の直前）throw して測定結果ごと破棄する
# 旧挙動をなくす — 無効な証跡は計測前に拒否する（fail-fast を維持）。
$t7EvidenceJson = $null
$t7EvidenceOutcome = $null
if ($T7EvidenceFile) {
    if (-not (Test-Path -LiteralPath $T7EvidenceFile)) {
        throw "T7 証跡ファイルが見つかりません: $T7EvidenceFile"
    }
    # VELO-93 再レビュー指摘: -Encoding UTF8 を明示する（Windows PowerShell 5.1 の
    # Get-Content は BOM なし UTF-8 を ANSI と誤って読み、日本語 NIC 名入り
    # 証跡 JSON の解析に失敗し得る）。
    $t7EvidenceJson = Get-Content -LiteralPath $T7EvidenceFile -Raw -Encoding UTF8 | ConvertFrom-Json
    $t7EvidenceOutcome = Get-T7EvidenceOutcome -Evidence $t7EvidenceJson
    if ($t7EvidenceOutcome.Verdict -eq 'INVALID') {
        throw ("T7 証跡がスキーマ不正です（受入判定に使えない — 修正して再添付してください）: " + ($t7EvidenceOutcome.Errors -join ' / '))
    }
}

# VELO-331: 測定後の証跡と照合する Tailscale のアダプターとルート（判定には使わない）
$tailscaleEvidenceBefore = Get-TailscaleEvidence

Initialize-CounterCollection
Write-Host ("NIC カウンタ採取: セレクター={0}, PerfCounter インスタンス {1} 件{2}" -f `
    $(if ($script:StatisticsPlan.Available) { $script:StatisticsPlan.Selector } else { "利用不可 ($($script:StatisticsPlan.Reason))" }),
    $script:PerfInstanceNames.Count,
    $(if ($script:PerfInstanceQueryError) { " (照会エラー: $($script:PerfInstanceQueryError))" } else { '' }))

# ---------------------------------------------------------------------------
# Single モード: NIC ごとに逐次で単独テスト（他 NIC は使われない）
# F1: 対象 NIC の送出検証 (ratio >= MinSentRatio) + 対象外 NIC の静寂確認
# ---------------------------------------------------------------------------
if ($runModes -contains 'Single') {
    foreach ($c in $candidates) {
        for ($r = 1; $r -le $Runs; $r++) {
            Write-Host ""
            Write-Host "=== [Single/$direction] NIC=$($c.Name) Run $r/$Runs ===" -ForegroundColor Cyan

            $beforeAll = Get-CounterSnapshotMap -IfIndexes $candidateIfIndexes -Label "Single $($c.Name) run$r before"

            $outFile = Join-Path $OutputDir "iperf3_single_if$($c.ifIndex)_run${r}_$stamp.json"
            $proc = Start-Iperf3Process -Exe $Iperf3Path -ServerIp $ServerIp -ServerPort $ServerPort `
                -BindIp $c.IPv4 -Streams $ParallelStreams -Duration $DurationSec -OutFile $outFile -Reverse:$Reverse
            if (-not (Wait-Iperf3Process -Process $proc -TimeoutSec $iperf3TimeoutSec)) {
                Write-Warning "iperf3 タイムアウト (NIC=$($c.Name), ${iperf3TimeoutSec} 秒) — 打ち切り。宛先が iperf3 サーバーか確認してください。"
                continue
            }
            if ($proc.ExitCode -ne 0) {
                $err = if (Test-Path "$outFile.err") { Get-Content "$outFile.err" -Raw } else { '' }
                Write-Warning "iperf3 失敗 (NIC=$($c.Name), exit=$($proc.ExitCode)): $err"
                continue
            }
            $m = Read-Iperf3Json -OutFile $outFile
            if (-not $m) { continue }

            $afterAll = Get-CounterSnapshotMap -IfIndexes $candidateIfIndexes -Label "Single $($c.Name) run$r after"

            # F1: 対象 NIC の検証。upload は SentDelta/SentBytes、download は RecvDelta/RecvBytes
            # VELO-27: 三値判定（カウンタ取得不能は NOT_OBSERVABLE。増分 0 の FAIL にしない）
            $appBytes = if ($Reverse) { [long]$m.RecvBytes } else { [long]$m.SentBytes }
            $co = Get-DirectionalCounterOutcome -Before $beforeAll[[int]$c.ifIndex] -After $afterAll[[int]$c.ifIndex] `
                -Direction $counterDirection -AppBytes $appBytes -MinRatio $MinSentRatio

            # F1: 対象外 NIC の静寂確認（ノイズ閾値以下であること）
            # N3: 固定 MB 閾値はマルチ Gbps 下の Tailscale keepalive / テレメトリ /
            #     ARP ノイズで誤 NG を招き得るため、対象転送量の相対値
            #     （既定 0.5%）と QuietThresholdMB の大きい方を有効閾値とする。
            # VELO-27: 対象外 NIC のカウンタが取得不能なら静寂は未確認（NOT_OBSERVABLE）。
            $effectiveQuietMB = Get-EffectiveQuietThresholdMB -AppBytes $appBytes -FixedMB $QuietThresholdMB -RelativePercent $QuietRelativePercent
            $otherMaxMB = 0.0
            $quietUnchecked = @()
            $quietViolated = @()
            foreach ($x in $candidates) {
                if ($x.ifIndex -eq $c.ifIndex) { continue }
                $b = $beforeAll[[int]$x.ifIndex]; $a = $afterAll[[int]$x.ifIndex]
                if ($null -eq $b -or $null -eq $a -or $b.Source -ne $a.Source) { $quietUnchecked += $x.Name; continue }
                $maxMB = [math]::Max([math]::Abs($a.SentBytes - $b.SentBytes), [math]::Abs($a.ReceivedBytes - $b.ReceivedBytes)) / 1MB
                if ($maxMB -gt $otherMaxMB) { $otherMaxMB = $maxMB }
                if ($maxMB -gt $effectiveQuietMB) { $quietViolated += $x.Name }
            }
            $quietCheck = if ($quietViolated.Count -gt 0) { 'FAIL' } elseif ($quietUnchecked.Count -gt 0) { 'NOT_OBSERVABLE' } else { 'PASS' }
            $verified = ($co.Outcome -eq 'PASS') -and ($quietCheck -eq 'PASS')

            if ($Reverse) {
                Write-Host ("  受信 {0} Gbps / 送信 {1} Gbps, {2}" -f $m.RecvGbps, $m.SentGbps, (Format-TransportMetrics $m))
            }
            else {
                Write-Host ("  送信 {0} Gbps / 受信 {1} Gbps, {2}" -f $m.SentGbps, $m.RecvGbps, (Format-TransportMetrics $m))
            }
            Write-Host ("  {0}検証 [{1}] アプリ転送 {2:N1} MB, ソース {3} {4} / 対象外 NIC 静寂 [{5}] 最大増分 {6:N2} MB (有効閾値 {7:N1} MB){8}" -f `
                $(if ($Reverse) { '受信' } else { '送出' }), $co.Outcome, ($appBytes / 1MB), $co.CounterSource,
                $(if ($co.Verification) { "(カウンタ $($co.Verification.CounterMB) MB, 比 $($co.Verification.Ratio), 閾値 $MinSentRatio)" } else { "($($co.Reason))" }),
                $quietCheck, $otherMaxMB, $effectiveQuietMB,
                $(if ($quietUnchecked.Count -gt 0) { " 未確認: $($quietUnchecked -join ', ')" } else { '' }))

            $results += [PSCustomObject]@{
                Timestamp   = (Get-Date).ToString('s')
                Mode        = 'Single'
                Direction   = $direction
                Nic         = $c.Name
                ifIndex     = $c.ifIndex
                IPv4        = $c.IPv4
                Run         = $r
                ServerIp    = $ServerIp
                ServerPort  = $ServerPort
                Streams     = $ParallelStreams
                DurationSec = $DurationSec
                SentGbps    = $m.SentGbps
                RecvGbps    = $m.RecvGbps
                SentBitsPerSecond = $m.SentBitsPerSecond
                RecvBitsPerSecond = $m.RecvBitsPerSecond
                AppMB       = [math]::Round($appBytes / 1MB, 2)
                NicDeltaMB  = $(if ($co.Verification) { $co.Verification.CounterMB } else { $null })
                NicSentDeltaBytes     = $co.SentDeltaBytes
                NicReceivedDeltaBytes = $co.ReceivedDeltaBytes
                CounterSource = $co.CounterSource
                SentRatio   = $(if ($co.Verification) { $co.Verification.Ratio } else { $null })
                SendCheck   = $co.Outcome
                SendCheckReason = $co.Reason
                Retransmits = $m.Retransmits
                LostPercent = $m.LostPercent
                OthersQuietMB = [math]::Round($otherMaxMB, 2)
                QuietThresholdEffectiveMB = [math]::Round($effectiveQuietMB, 2)
                QuietCheck  = $quietCheck
                QuietUnchecked = $quietUnchecked
                Complete    = $true
                Verified    = $verified
            }
        }
    }
}

# ---------------------------------------------------------------------------
# Aggregate モード: 全 NIC に iperf3 を同時起動し、合計を測定
# F1: 全 NIC の送出検証 (各 NIC のカウンタ増分 >= MinSentRatio x 当該アプリ転送量)
# VELO-27: NIC i は ServerPort + i へ接続（標準 iperf3 サーバーは同時 1 テストのため）。
#          1 NIC でも iperf3 が失敗した run は Complete=$false（合計が過小になるため）。
# ---------------------------------------------------------------------------
if ($runModes -contains 'Aggregate') {
    for ($r = 1; $r -le $Runs; $r++) {
        Write-Host ""
        Write-Host "=== [Aggregate/$direction] Run $r/$Runs （全 $($candidates.Count) NIC 同時、ポート $($aggregatePorts -join ',')） ===" -ForegroundColor Cyan

        $beforeAll = Get-CounterSnapshotMap -IfIndexes $candidateIfIndexes -Label "Aggregate run$r before"

        # 全 NIC の iperf3 を先に起動し、その後でまとめて待機する（同時実行）。
        $procs = @()
        for ($i = 0; $i -lt $candidates.Count; $i++) {
            $c = $candidates[$i]
            $port = $aggregatePorts[$i]
            $outFile = Join-Path $OutputDir "iperf3_aggregate_if$($c.ifIndex)_run${r}_$stamp.json"
            $proc = Start-Iperf3Process -Exe $Iperf3Path -ServerIp $ServerIp -ServerPort $port `
                -BindIp $c.IPv4 -Streams $ParallelStreams -Duration $DurationSec -OutFile $outFile -Reverse:$Reverse
            $procs += [PSCustomObject]@{
                Nic     = $c
                Port    = $port
                OutFile = $outFile
                Process = $proc
            }
        }
        $timedOut = @()
        foreach ($p in $procs) {
            if (-not (Wait-Iperf3Process -Process $p.Process -TimeoutSec $iperf3TimeoutSec)) { $timedOut += $p.Nic.Name }
        }

        $afterAll = Get-CounterSnapshotMap -IfIndexes $candidateIfIndexes -Label "Aggregate run$r after"

        $perNic = @()
        $failedNics = @()
        $totalAppBytes = [long]0
        $totalBitsPerSecond = 0.0
        foreach ($p in $procs) {
            if ($timedOut -contains $p.Nic.Name) {
                Write-Warning "iperf3 タイムアウト (NIC=$($p.Nic.Name), port=$($p.Port), ${iperf3TimeoutSec} 秒) — 打ち切り。"
                $failedNics += $p.Nic.Name
                continue
            }
            if ($p.Process.ExitCode -ne 0) {
                $err = if (Test-Path "$($p.OutFile).err") { Get-Content "$($p.OutFile).err" -Raw } else { '' }
                Write-Warning "iperf3 失敗 (NIC=$($p.Nic.Name), port=$($p.Port), exit=$($p.Process.ExitCode)): $err"
                $failedNics += $p.Nic.Name
                continue
            }
            $m = Read-Iperf3Json -OutFile $p.OutFile
            if (-not $m) { $failedNics += $p.Nic.Name; continue }
            if ($Reverse) { $appBytes = [long]$m.RecvBytes; $appGbps = $m.RecvGbps; $totalBitsPerSecond += $m.RecvBitsPerSecond }
            else { $appBytes = [long]$m.SentBytes; $appGbps = $m.SentGbps; $totalBitsPerSecond += $m.SentBitsPerSecond }
            $totalAppBytes += $appBytes
            $perNic += [PSCustomObject]@{
                Nic         = $p.Nic.Name
                ifIndex     = $p.Nic.ifIndex
                IPv4        = $p.Nic.IPv4
                ServerPort  = $p.Port
                SentGbps    = $m.SentGbps
                RecvGbps    = $m.RecvGbps
                SentBitsPerSecond = $m.SentBitsPerSecond
                RecvBitsPerSecond = $m.RecvBitsPerSecond
                AppGbps     = $appGbps
                AppBytes    = $appBytes
                AppMB       = [math]::Round($appBytes / 1MB, 2)
                Retransmits = $m.Retransmits
                LostPercent = $m.LostPercent
            }
        }
        $complete = ($failedNics.Count -eq 0) -and ($perNic.Count -eq $candidates.Count)

        # F1: 送出 NIC の検証（各 NIC のカウンタ増分と当該アプリ転送量の整合・三値）
        $verification = @()
        foreach ($pn in $perNic) {
            $co = Get-DirectionalCounterOutcome -Before $beforeAll[[int]$pn.ifIndex] -After $afterAll[[int]$pn.ifIndex] `
                -Direction $counterDirection -AppBytes $pn.AppBytes -MinRatio $MinSentRatio
            $verification += [PSCustomObject]@{
                Nic                = $pn.Nic
                ifIndex            = $pn.ifIndex
                SendCheck          = $co.Outcome
                Ok                 = ($co.Outcome -eq 'PASS')
                SentRatio          = $(if ($co.Verification) { $co.Verification.Ratio } else { $null })
                CounterDeltaMB     = $(if ($co.Verification) { $co.Verification.CounterMB } else { $null })
                CounterSource      = $co.CounterSource
                SentDeltaBytes     = $co.SentDeltaBytes
                ReceivedDeltaBytes = $co.ReceivedDeltaBytes
                AppMB              = $pn.AppMB
                Reason             = $co.Reason
            }
        }
        $allVerified = $complete -and ($verification.Count -gt 0) -and (@($verification | Where-Object { -not $_.Ok }).Count -eq 0)

        Write-Host ("  合計 {0:N3} Gbps (アプリ転送 {1:N1} MB){2}" -f ($totalBitsPerSecond / 1e9), ($totalAppBytes / 1MB),
            $(if (-not $complete) { " ※ 未完了 NIC: $($failedNics -join ', ') — この run は不完全" } else { '' }))
        foreach ($pn in $perNic) {
            Write-Host ("  - {0} ({1} → :{2}): 送信 {3} Gbps, 受信 {4} Gbps, {5}" -f $pn.Nic, $pn.IPv4, $pn.ServerPort, $pn.SentGbps, $pn.RecvGbps, (Format-TransportMetrics $pn))
        }
        foreach ($v in $verification) {
            Write-Host ("  {0}検証 [{1}] {2}: アプリ転送 {3} MB, ソース {4} {5}" -f $(if ($Reverse) { '受信' } else { '送出' }), $v.SendCheck, $v.Nic, $v.AppMB, $v.CounterSource,
                $(if ($null -ne $v.SentRatio) { "(カウンタ $($v.CounterDeltaMB) MB, 比 $($v.SentRatio), 閾値 $MinSentRatio)" } else { "($($v.Reason))" }))
        }

        $results += [PSCustomObject]@{
            Timestamp   = (Get-Date).ToString('s')
            Mode        = 'Aggregate'
            Direction   = $direction
            Nic         = 'ALL'
            ifIndex     = $null
            IPv4        = $null
            Run         = $r
            ServerIp    = $ServerIp
            ServerPort  = ($aggregatePorts -join ',')
            Streams     = $ParallelStreams
            DurationSec = $DurationSec
            SentGbps    = $null
            RecvGbps    = $null
            TotalGbps   = [math]::Round($totalBitsPerSecond / 1e9, 3)
            TotalBitsPerSecond = $totalBitsPerSecond
            AppMB       = [math]::Round($totalAppBytes / 1MB, 2)
            Retransmits = $null
            LostPercent = $null
            PerNic      = $perNic
            CounterCheck = $verification
            FailedNics  = $failedNics
            Complete    = $complete
            Verified    = $allVerified
        }
    }
}

# ---------------------------------------------------------------------------
# MultiConn モード (F2): 単一宛先 server:port への複数接続を NIC 分散する
# 機構の最小実証。合格判定は NIC ごとの送出検証（カウンタ）が主。
# ---------------------------------------------------------------------------
if ($runModes -contains 'MultiConn') {
    # N4: MultiConn 宛先の到達性事前チェック（-Sink 未起動時に即失敗する）
    if (-not (Test-ServerReachable -Ip $ServerIp -Port $ServerPort)) {
        throw "MultiConn 宛先に接続できません: ${ServerIp}:${ServerPort} 。サーバー側で -Sink（または iperf3 -s）を起動し、ファイアウォール例外を確認してください。"
    }

    Add-VelocixVerifyTypes
    $bindIps = @($candidates | ForEach-Object { $_.IPv4 })
    # B1: IP_UNICAST_IF に渡す ifIndex 配列（candidates が既に保持）
    $bindIfIndexes = @($candidates | ForEach-Object { [int]$_.ifIndex })

    for ($r = 1; $r -le $Runs; $r++) {
        Write-Host ""
        Write-Host "=== [MultiConn] Run $r/$Runs （単一宛先 ${ServerIp}:${ServerPort} へ $($candidates.Count) NIC x $ConnectionsPerNic 接続） ===" -ForegroundColor Cyan

        $beforeAll = Get-CounterSnapshotMap -IfIndexes $candidateIfIndexes -Label "MultiConn run$r before"

          # B1: 各ソケットは Connect 送出前に IP_UNICAST_IF（htonl(ifIndex)）を適用する
        $mcResults = [Velocix.Verify.MultiConn]::Run($ServerIp, $ServerPort, $bindIps, $bindIfIndexes, $ConnectionsPerNic, $DurationSec, 10000)

        $afterAll = Get-CounterSnapshotMap -IfIndexes $candidateIfIndexes -Label "MultiConn run$r after"

        $errors = @($mcResults | Where-Object { $_.Error })
        if ($errors.Count -gt 0) {
            Write-Warning "接続エラー $($errors.Count) 件: $(($errors | ForEach-Object { $_.Error } | Select-Object -Unique) -join ' | ')"
        }

        $perNic = @()
        $totalBytes = [long]0
        foreach ($c in $candidates) {
            $set = @($mcResults | Where-Object { $_.BindIp -eq $c.IPv4 -and -not $_.Error })
            $bytes = [long]($set | ForEach-Object { $_.BytesWritten } | Measure-Object -Sum).Sum
            $totalBytes += $bytes
            $co = Get-DirectionalCounterOutcome -Before $beforeAll[[int]$c.ifIndex] -After $afterAll[[int]$c.ifIndex] `
                -Direction 'Upload' -AppBytes $bytes -MinRatio $MinSentRatio
            $ok = ($co.Outcome -eq 'PASS')
            $perNic += [PSCustomObject]@{
                Nic          = $c.Name
                ifIndex      = $c.ifIndex
                IPv4         = $c.IPv4
                Connections  = $set.Count
                AppMB        = [math]::Round($bytes / 1MB, 2)
                CounterSentMB = $(if ($null -ne $co.SentDeltaBytes) { [math]::Round($co.SentDeltaBytes / 1MB, 2) } else { $null })
                SentRatio    = $(if ($co.Verification) { $co.Verification.Ratio } else { $null })
                CounterSource = $co.CounterSource
                SendCheck    = $co.Outcome
                SendCheckReason = $co.Reason
                Ok           = $ok
            }
            Write-Host ("  送出検証 [{0}] {1}: アプリ送信 {2:N1} MB, 接続 {3}, ソース {4} {5}" -f $co.Outcome, $c.Name, ($bytes / 1MB), $set.Count, $co.CounterSource,
                $(if ($co.Verification) { "(カウンタ $($co.Verification.CounterMB) MB, 比 $($co.Verification.Ratio), 閾値 $MinSentRatio)" } else { "($($co.Reason))" }))
        }

        # 分散の成立: 全 NIC で転送量が 0 より大きいこと
        $allNicsCarried = (@($perNic | Where-Object { $_.AppMB -le 0 }).Count -eq 0)
        $allVerified = (@($perNic | Where-Object { -not $_.Ok }).Count -eq 0) -and $allNicsCarried

        # VELO-93 (T2b / H2b): 接続単位の分散証跡。同一宛先 server:port への各接続の
        # 転送量を個別に記録する（NIC 別集計だけでは「待機接続」「偏重」を検査できない）。
        # 合格判定は NIC ごとの送出検証（カウンタ）が主（F2）— 分散統計は証跡項目。
        $connRecords = @($mcResults | ForEach-Object {
            [PSCustomObject]@{
                BindIp       = [string]$_.BindIp
                IfIndex      = [int]$_.IfIndex
                BytesWritten = [long]$_.BytesWritten
                Gbps         = $(if ([double]$_.Seconds -gt 0) { [math]::Round(($_.BytesWritten * 8) / ([double]$_.Seconds * 1e9), 3) } else { $null })
                Seconds      = [math]::Round([double]$_.Seconds, 2)
                Error        = $(if ($_.Error) { [string]$_.Error } else { $null })
            }
        })
        $expectedConnections = $candidates.Count * $ConnectionsPerNic
        $connErrors = @($connRecords | Where-Object { $_.Error }).Count
        $connZero = @($connRecords | Where-Object { -not $_.Error -and $_.BytesWritten -le 0 }).Count
        # 全接続が確立し・エラーなし・全接続が転送中（待機接続なし）= 接続単位分散の成立
        $allConnectionsCarried = ($connRecords.Count -eq $expectedConnections) -and ($connErrors -eq 0) -and ($connZero -eq 0)
        $connDist = Get-T2bDistributionStats -Values @($connRecords | Where-Object { -not $_.Error } | ForEach-Object { [double]$_.BytesWritten })

        $elapsed = [math]::Max($DurationSec, 1)
        $aggBitsPerSecond = ($totalBytes * 8) / $elapsed
        $aggGbps = [math]::Round($aggBitsPerSecond / 1e9, 3)
        Write-Host ("  合計 {0:N2} Gbps (アプリ転送 {1:N1} MB) ※ 機構実証。スループット値は補助" -f $aggGbps, ($totalBytes / 1MB))
        Write-Host ("  接続単位分散: 接続 {0}（期待 {1}）, エラー {2}, 待機 {3} — 全接続転送={4}, 分散 CoV={5}" -f `
            $connRecords.Count, $expectedConnections, $connErrors, $connZero, $allConnectionsCarried,
            $(if ($null -ne $connDist.CoV) { $connDist.CoV } else { 'n/a' }))

        $results += [PSCustomObject]@{
            Timestamp   = (Get-Date).ToString('s')
            Mode        = 'MultiConn'
            Direction   = 'Upload'
            Nic         = 'ALL'
            ifIndex     = $null
            IPv4        = $null
            Run         = $r
            ServerIp    = $ServerIp
            ServerPort  = $ServerPort
            Streams     = ($candidates.Count * $ConnectionsPerNic)
            DurationSec = $DurationSec
            TotalGbps   = $aggGbps
            TotalBitsPerSecond = $aggBitsPerSecond
            AppMB       = [math]::Round($totalBytes / 1MB, 2)
            PerNic      = $perNic
            AllNicsCarried = $allNicsCarried
            Verified    = $allVerified
            # VELO-93: 同一宛先への接続単位分散の証跡（T2b 機械検査用）
            Connections           = $connRecords
            ExpectedConnections   = $expectedConnections
            ConnectionErrors      = $connErrors
            AllConnectionsCarried = $allConnectionsCarried
            ConnectionDistribution = $connDist
        }
    }
}

# VELO-331: 最後の測定の直後に採取する（集計・判定中の変化を測定後の状態として残さない）
$tailscaleEvidenceAfter = Get-TailscaleEvidence

# ---------------------------------------------------------------------------
# 統計と出力
# ---------------------------------------------------------------------------
# VELO-140: 平均・比・CoV は未丸めの観測値（bits/s）から求め、Gbps への換算と丸めは表示値を作るときだけ行う
function Get-RowBitsPerSecond {
    param($Row)
    if ($Row.Mode -ne 'Single') { return [double]$Row.TotalBitsPerSecond }
    if ($Row.Direction -like 'Download*') { return [double]$Row.RecvBitsPerSecond }
    return [double]$Row.SentBitsPerSecond
}

$summary = foreach ($m in ($runModes | Select-Object -Unique)) {
    $set = @($results | Where-Object { $_.Mode -eq $m })
    $gbps = @($set | ForEach-Object { (Get-RowBitsPerSecond $_) / 1e9 })
    if ($gbps.Count -eq 0) { continue }
    $mean = [math]::Round(($gbps | Measure-Object -Average).Average, 3)
    [PSCustomObject]@{
        Mode        = $m
        Rows        = $gbps.Count
        MeanGbps    = $mean
        MedianGbps  = [math]::Round((Get-Median $gbps), 3)
        MinGbps     = [math]::Round(($gbps | Measure-Object -Minimum).Minimum, 3)
        MaxGbps     = [math]::Round(($gbps | Measure-Object -Maximum).Maximum, 3)
        CoV         = [math]::Round((Get-Cov $gbps), 4)
        VerifiedAll = (@($set | Where-Object { $_.Verified }).Count -eq $set.Count)
    }
}

Write-Host ''
Write-Host '=== サマリー ===' -ForegroundColor Cyan
$summary | Format-Table -AutoSize | Out-String | Write-Host

# ---------------------------------------------------------------------------
# F3: 定量ゲート判定（M1 ゲート条件）
# N1: 基準を「最速単独 NIC の平均」とする（非対称 NIC 構成での誤 PASS を防止）。
#     合算効率（Aggregate 平均 / Σ各 NIC 単独平均）も併記して報告する。
# N2: ゲート根拠（チェック一覧・数値・総合判定）を表示し、結果 JSON に永続化する。
# ---------------------------------------------------------------------------
Write-Host ''
Write-Host '=== 定量ゲート判定 (F3) ===' -ForegroundColor Cyan
Write-Host '前提: M1 ゲートは LAN 内 10GbE サーバー構成。結果は「リンク合算の実証」であり「インターネット速度が倍になる」実証ではない。' -ForegroundColor Yellow

$singleSet = @($results | Where-Object { $_.Mode -eq 'Single' })
$aggSet = @($results | Where-Object { $_.Mode -eq 'Aggregate' })

# VELO-93: 中核ゲート（4 項目）の verdict を Acceptance 判定へ引き渡すための変数。
# Single+Aggregate が揃わない実行では NOT_EVALUATED のまま。
$coreVerdictForAcceptance = 'NOT_EVALUATED'

# VELO-93 レビュー修正: M1 受入判定の固定基準値（VALIDATION_PLAN §3.2 / §3.3）。
# 実行時パラメータ（判定を緩められる 5 つのしきい値: -MaxCoV / -MinAggregationRatio /
# -MinSentRatio / -QuietThresholdMB / -QuietRelativePercent）を緩めた実行で受入判定が
# PASS にならないようにする（runbook §4.4「実行時パラメータの緩和で受入判定を緩めない」）。
# これらの実行時ノブは中核ゲート (F3 / F1) および行単位の QuietCheck の判定にのみ効き、
# 受入判定（Get-M1AcceptanceVerdict / Get-T2bVerdict / 静的バリデーション）は常に
# 以下の固定値を使う。
$m1RequiredRuns = 5          # VALIDATION_PLAN §3.2: T1/T2/T1d/T2d は 5 回反復（条件 6: CoV <= 0.10）
$m1RequiredDurationSec = 30  # VALIDATION_PLAN §3.2: T1/T2/T1d/T2d/T2b は 30 秒
$t2bRequiredRuns = 3         # VALIDATION_PLAN §3.2: T2b は 3 回以上（条件 4）
$m1MaxCoV = 0.10                    # 条件 6: CoV <= 0.10（-MaxCoV は中核ゲート F3 の実行時ノブ）
$m1RequiredMinAggregationRatio = 1.8  # 条件 5: Aggregate 平均 >= 1.8x 最速単独 NIC（-MinAggregationRatio は同 F3 のノブ）
$m1RequiredMinSentRatio = 0.9         # 条件 7: 対象 NIC カウンタ増分 >= 0.9x アプリ転送量（-MinSentRatio は F1 のノブ）
$m1RequiredQuietThresholdMB = 1.0     # 条件 7: 対象外 NIC 静寂閾値の固定 MB 側（-QuietThresholdMB は F1 のノブ — 緩和 = 値を大きくする）
$m1RequiredQuietRelativePercent = 0.5 # 条件 7: 対象外 NIC 静寂閾値の転送量比側 %（-QuietRelativePercent は同 F1 のノブ）
$t2bRequiredNicCount = 2            # VALIDATION_PLAN §3.2: T2b は NIC ごとに接続分散（>= 2 NIC）
$t2bRequiredConnectionsPerNic = 4   # VALIDATION_PLAN §3.2: ConnectionsPerNic=4/NIC

$gateResult = [PSCustomObject]@{
    Evaluated           = $false
    MinAggregationRatio = $MinAggregationRatio
    MaxCoV              = $MaxCoV
    CandidateNicCount   = $candidates.Count
    Checks              = @()
    Verdict             = 'NOT_EVALUATED'
    Prerequisites       = @('LAN 内 10GbE サーバー構成', 'リンク合算の実証 ≠ インターネット速度倍増の実証')
    # VELO-27: 以下は評価時に代入する。PSCustomObject は未定義プロパティへの代入で
    # 例外になるため（旧版は Windows 実行時に "BestNic が見つかりません" で停止）、事前定義する。
    BestNic                = $null
    BestSingleMeanGbps     = $null
    SumSingleMeanGbps      = $null
    AllSingleMeanGbps      = $null
    AggregateMeanGbps      = $null
    AggregateMedianGbps    = $null
    AggregationRatioVsBest = $null
    # VELO-140: 判定に使った未丸めの比。最速単独 NIC の平均が 0、または単独測定が欠けていれば $null（比は算出不能）
    AggregationRatioVsBestUnrounded = $null
    BestSingleMeanBitsPerSecond = $null
    AggregationEfficiency  = $null
    AggregateCoV           = $null
    PerNicSingleMeanGbps   = $null
    SendCheckCounts        = $null
    RunsComplete           = $null
}

if ($singleSet.Count -gt 0 -and $aggSet.Count -gt 0) {
    $gateResult.Evaluated = $true

    # NIC ごとの単独平均（N1 の基準算出）
    $perNicRows = @{}
    foreach ($row in $singleSet) {
        if (-not $perNicRows.ContainsKey($row.Nic)) { $perNicRows[$row.Nic] = @() }
        $perNicRows[$row.Nic] += (Get-RowBitsPerSecond $row)
    }
    $nicAverages = @{}
    foreach ($k in $perNicRows.Keys) {
        $nicAverages[$k] = ($perNicRows[$k] | Measure-Object -Average).Average
    }
    $bestNic = ($nicAverages.GetEnumerator() | Sort-Object -Property Value -Descending | Select-Object -First 1)
    $bestSingleMeanRaw = [double]$bestNic.Value
    $sumSingleMeanRaw = ($nicAverages.Values | Measure-Object -Sum).Sum
    $aggValues = @($aggSet | ForEach-Object { Get-RowBitsPerSecond $_ })
    $aggMeanRaw = ($aggValues | Measure-Object -Average).Average
    $aggCov = Get-Cov $aggValues

    # N1: 最速単独 NIC 比（ゲート）＋合算効率（併記報告）
    # VELO-140: 比は未丸めで判定する。基準が 0、または単独測定が欠けて最速 NIC を
    # 確定できない場合は、比を主張せず不合格にする
    $missingSingleNics = @($candidates | Where-Object { @($perNicRows[$_.Name]).Count -ne $Runs -or $null -eq $perNicRows[$_.Name] } | ForEach-Object { $_.Name })
    $baselineKnown = ($missingSingleNics.Count -eq 0)
    $ratioBestRaw = $null
    $ratioBest = $null
    $efficiency = $null
    if ($baselineKnown -and $bestSingleMeanRaw -gt 0) {
        $ratioBestRaw = $aggMeanRaw / $bestSingleMeanRaw
        $ratioBest = [math]::Round($ratioBestRaw, 3)
        $efficiency = [math]::Round($aggMeanRaw / $sumSingleMeanRaw, 3)
    }
    $ratioOk = ($null -ne $ratioBestRaw) -and ($ratioBestRaw -ge $MinAggregationRatio)

    # 以下は表示・既存 JSON フィールド用の丸め値
    $bestNicName = if ($null -ne $ratioBestRaw) { $bestNic.Key } else { $null }
    $bestSingleMean = if ($baselineKnown) { [math]::Round($bestSingleMeanRaw / 1e9, 3) } else { $null }
    $sumSingleMean = if ($baselineKnown) { [math]::Round($sumSingleMeanRaw / 1e9, 3) } else { $null }
    $allSingleMean = [math]::Round(($singleSet | ForEach-Object { Get-RowBitsPerSecond $_ } | Measure-Object -Average).Average / 1e9, 3)
    $aggMean = [math]::Round($aggMeanRaw / 1e9, 3)
    foreach ($k in @($nicAverages.Keys)) { $nicAverages[$k] = [math]::Round($nicAverages[$k] / 1e9, 3) }
    $ratioDetail = if ($null -ne $ratioBestRaw) {
        "$ratioBest x（未丸め $ratioBestRaw）(最速 NIC '$bestNicName' $bestSingleMean Gbps / Aggregate $aggMean Gbps)"
    }
    elseif (-not $baselineKnown) { "算出不能: 単独測定が欠けていて最速 NIC を確定できない ($($missingSingleNics -join ', ') / Aggregate $aggMean Gbps)" }
    else { "算出不能: 単独 NIC の平均がすべて 0 Gbps (Aggregate $aggMean Gbps)" }

    # VELO-27: 送出検証は三値（PASS / FAIL / NOT_OBSERVABLE）。NOT_OBSERVABLE は
    # 成功にも未送出 FAIL にも読み替えず、総合判定を PARTIAL 側へ倒す。
    $sendOutcomes = @()
    foreach ($row in $singleSet) { $sendOutcomes += [string]$row.SendCheck; if ($row.QuietCheck -eq 'FAIL') { $sendOutcomes += 'FAIL' } elseif ($row.QuietCheck -eq 'NOT_OBSERVABLE') { $sendOutcomes += 'NOT_OBSERVABLE' } }
    foreach ($row in $aggSet) { foreach ($v in @($row.CounterCheck)) { $sendOutcomes += [string]$v.SendCheck } }
    $countOf = { param($o) @($sendOutcomes | Where-Object { $_ -eq $o }).Count }
    $expectedSingleRows = $candidates.Count * $Runs
    $runsComplete = ($singleSet.Count -eq $expectedSingleRows) -and ($aggSet.Count -eq $Runs) -and
        (@($aggSet | Where-Object { -not $_.Complete }).Count -eq 0)
    $sendDetail = "PASS $(& $countOf 'PASS') / FAIL $(& $countOf 'FAIL') / NOT_OBSERVABLE $(& $countOf 'NOT_OBSERVABLE')"

    $checks = @(
        [PSCustomObject]@{ Item = "Aggregate 平均 >= ${MinAggregationRatio}x 最速単独 NIC 平均 (N1)"; Pass = $ratioOk; Result = $(if ($ratioOk) { 'PASS' } else { 'FAIL' }); Detail = $ratioDetail }
        [PSCustomObject]@{ Item = "反復の CoV <= $MaxCoV"; Pass = ($aggCov -le $MaxCoV); Result = $(if ($aggCov -le $MaxCoV) { 'PASS' } else { 'FAIL' }); Detail = "CoV $([math]::Round($aggCov,4)) ($($aggSet.Count) 回)" }
        [PSCustomObject]@{ Item = '全 run 完了（iperf3 失敗・タイムアウトなし、Aggregate は全 NIC 完了）'; Pass = $runsComplete; Result = $(if ($runsComplete) { 'PASS' } else { 'FAIL' }); Detail = "Single $($singleSet.Count)/$expectedSingleRows, Aggregate $($aggSet.Count)/$Runs" }
        [PSCustomObject]@{ Item = '全送出検証 + Single 対象外 NIC 静寂 (F1, 三値)'; Pass = ((& $countOf 'FAIL') -eq 0 -and (& $countOf 'NOT_OBSERVABLE') -eq 0 -and $sendOutcomes.Count -gt 0); Result = $(if ((& $countOf 'FAIL') -gt 0) { 'FAIL' } elseif ((& $countOf 'NOT_OBSERVABLE') -gt 0 -or $sendOutcomes.Count -eq 0) { 'NOT_OBSERVABLE' } else { 'PASS' }); Detail = $sendDetail }
    )
    foreach ($chk in $checks) {
        # N2: 書式修正（旧版は [$mark] と {0} が重複し Detail が出力されていなかった）
        Write-Host ("  [{0}] {1} — {2}" -f $chk.Result, $chk.Item, $chk.Detail)
    }
    $verdict = Get-M1GateVerdict -RatioOk $ratioOk -CovOk ($aggCov -le $MaxCoV) `
        -AllRunsComplete $runsComplete -SendOutcomes $sendOutcomes -CandidateCount $candidates.Count

    Write-Host ("  [情報] 合算効率 = Aggregate 平均 / Σ各 NIC 単独平均 = {0:N2} / {1:N2} = {2} (N1 併記)" -f $aggMean, $(if ($null -ne $sumSingleMean) { $sumSingleMean } else { 'n/a' }), $(if ($null -ne $efficiency) { $efficiency } else { 'n/a' }))
    Write-Host ("  [情報] NIC 別単独平均: " + (($nicAverages.GetEnumerator() | Sort-Object -Property Value -Descending | ForEach-Object { "$($_.Key)=$($_.Value)" }) -join ', ') + " Gbps")

    switch ($verdict) {
        'PASS' { Write-Host "=> 2 NIC 構成の帯域合算実証 ($direction): 成功 (M1 ゲート定量条件充足)" -ForegroundColor Green }
        'PASS_WITH_NOTE' { Write-Host "=> 候補 NIC が $($candidates.Count) 枚です。${MinAggregationRatio}x 閾値は 2 NIC 構成の基準であり、$($candidates.Count) NIC 構成では ideal ratio ~$($candidates.Count) を目安に上記チェック結果を評価してください。" -ForegroundColor Yellow }
        'PARTIAL' { Write-Host '=> 数値条件は満たしたが、送出検証に NOT_OBSERVABLE（カウンタ取得不能）がある: PARTIAL（成功扱いしない）。' -ForegroundColor Yellow }
        default { Write-Host '=> 帯域合算実証: 未達。VALIDATION_PLAN.md セクション 4 の切り分けを実施してください。' -ForegroundColor Red }
    }

    # N2: ゲート根拠の永続化
    $gateResult.Checks = $checks
    $gateResult.Verdict = $verdict
    $coreVerdictForAcceptance = $verdict
    # VELO-93 再レビュー修正（Claude-mac）: 実行時パラメータの緩和で受入判定を
    # 緩めない。判定を緩められる 5 つのしきい値（-MinAggregationRatio / -MaxCoV /
    # -MinSentRatio / -QuietThresholdMB / -QuietRelativePercent）を固定基準
    # （1.8 / 0.10 / 0.9 / 1.0 MB / 0.5%）より緩めた実行では、ゲートの数値条件
    # と行単位の QuietCheck は「緩和されたしきい値で」満たされているだけ
    # → Acceptance へ引き渡す中核 verdict を PARTIAL として記録する
    # （runbook §4.4）。Gate 自体は実行時しきい値の verdict のまま（Gate は
    # 変更しない — 静的バリデーションも RELAXED_THRESHOLD_PASS で弾く）。
    if (($verdict -eq 'PASS' -or $verdict -eq 'PASS_WITH_NOTE') -and
        ($MinAggregationRatio -lt $m1RequiredMinAggregationRatio -or
         $MaxCoV -gt $m1MaxCoV -or
         $MinSentRatio -lt $m1RequiredMinSentRatio -or
         $QuietThresholdMB -gt $m1RequiredQuietThresholdMB -or
         $QuietRelativePercent -gt $m1RequiredQuietRelativePercent)) {
        $coreVerdictForAcceptance = 'PARTIAL'
        Write-Host ('  [注] 実行時しきい値（-MinAggregationRatio {0} / -MaxCoV {1} / -MinSentRatio {2} / -QuietThresholdMB {3} / -QuietRelativePercent {4}）が固定基準（{5} / {6} / {7} / {8} / {9}）から緩和 → Acceptance 中核判定は PARTIAL として記録（実行時ノブでの受入緩和なし — runbook §4.4）' -f $MinAggregationRatio, $MaxCoV, $MinSentRatio, $QuietThresholdMB, $QuietRelativePercent, $m1RequiredMinAggregationRatio, $m1MaxCoV, $m1RequiredMinSentRatio, $m1RequiredQuietThresholdMB, $m1RequiredQuietRelativePercent) -ForegroundColor Yellow
    }
    $gateResult.BestNic = $bestNicName
    $gateResult.BestSingleMeanGbps = $bestSingleMean
    $gateResult.SumSingleMeanGbps = $sumSingleMean
    $gateResult.AllSingleMeanGbps = $allSingleMean
    $gateResult.AggregateMeanGbps = $aggMean
    $gateResult.AggregationRatioVsBest = $ratioBest
    $gateResult.AggregationRatioVsBestUnrounded = $ratioBestRaw
    $gateResult.BestSingleMeanBitsPerSecond = $(if ($baselineKnown) { $bestSingleMeanRaw } else { $null })
    $gateResult.AggregationEfficiency = $efficiency
    $gateResult.AggregateCoV = [math]::Round($aggCov, 4)
    $gateResult.PerNicSingleMeanGbps = $nicAverages
    $gateResult.AggregateMedianGbps = [math]::Round((Get-Median $aggValues) / 1e9, 3)
    $gateResult.SendCheckCounts = [PSCustomObject]@{ PASS = (& $countOf 'PASS'); FAIL = (& $countOf 'FAIL'); NOT_OBSERVABLE = (& $countOf 'NOT_OBSERVABLE') }
    $gateResult.RunsComplete = $runsComplete
}
elseif ($results.Count -gt 0) {
    Write-Host '  Single と Aggregate の両方が揃っていないため、合算比は評価できません。-Mode Both で実行してください。' -ForegroundColor Yellow
}

# ---------------------------------------------------------------------------
# VELO-93: M1 受入判定（Acceptance ブロック）— T2b / T7 / 反復充足
# 正本基準: docs/VALIDATION_PLAN.md §3.2（テストマトリクス）/ §3.3（9 条件）。
# このブロックの範囲は「単一実行（単一成果物）で判定できる範囲」。9 条件の完全
# 充足は upload / download / MultiConn / T7 の成果物一式から構成する
# （runbook §4.4 / 付録F.2・scripts/validate-artifacts.ps1 の構成チェック）。
# 不変条件: 未実施・不足を PASS にしない（三値哲学 — Get-M1AcceptanceVerdict）。
# 判定ロジックは lib/VelocixAcceptance.ps1 の純粋関数（macOS/Linux でテスト済み）。
# ---------------------------------------------------------------------------
Write-Host ''
Write-Host '=== M1 受入判定 (VELO-93: T2b / T7 / 反復充足) ===' -ForegroundColor Cyan

# --- 反復統計（平均 / 標準偏差 / CoV / 試行数 — グループごとに保存） ---------
# グループ: Single は NIC ごと（T1 マトリクス）、Aggregate / MultiConn は方向ごと。
$iterGroups = @()

function New-VelocixAcceptanceGroup {
    param(
        [string]$ModeName,
        [string]$NicName,
        [string]$DirName,
        [object[]]$Rows,
        [int]$RequiredRuns,
        [int]$RequiredDurationSec
    )
    $vals = @($Rows | ForEach-Object { (Get-RowBitsPerSecond $_) / 1e9 })
    $stats = Get-IterationStats -Values $vals -RequiredCount $RequiredRuns
    $durSec = 0
    if (@($Rows).Count -gt 0 -and $null -ne $Rows[0].DurationSec) { $durSec = [int]$Rows[0].DurationSec }
    return [PSCustomObject]@{
        Group               = "$ModeName/$NicName"
        Mode                = $ModeName
        Nic                 = $NicName
        Direction           = $DirName
        Count               = $stats.Count
        Mean                = $stats.Mean
        Median              = $stats.Median
        StdDev              = $stats.StdDev
        Min                 = $stats.Min
        Max                 = $stats.Max
        CoV                 = $stats.CoV
        CoVUnrounded        = $stats.CoVUnrounded
        RequiredCount       = $stats.RequiredCount
        RunsSufficient      = $stats.RunsSufficient
        DurationSec         = $durSec
        RequiredDurationSec = $RequiredDurationSec
        DurationSufficient  = ($durSec -ge $RequiredDurationSec)
    }
}

foreach ($nicName in (@($singleSet | ForEach-Object { $_.Nic }) | Select-Object -Unique)) {
    $iterGroups += New-VelocixAcceptanceGroup -ModeName 'Single' -NicName $nicName -DirName $direction `
        -Rows @($singleSet | Where-Object { $_.Nic -eq $nicName }) `
        -RequiredRuns $m1RequiredRuns -RequiredDurationSec $m1RequiredDurationSec
}
if ($aggSet.Count -gt 0) {
    $iterGroups += New-VelocixAcceptanceGroup -ModeName 'Aggregate' -NicName 'ALL' -DirName $direction `
        -Rows $aggSet -RequiredRuns $m1RequiredRuns -RequiredDurationSec $m1RequiredDurationSec
}
$mcSet = @($results | Where-Object { $_.Mode -eq 'MultiConn' })
if ($mcSet.Count -gt 0) {
    $iterGroups += New-VelocixAcceptanceGroup -ModeName 'MultiConn' -NicName 'ALL' -DirName 'Upload' `
        -Rows $mcSet -RequiredRuns $t2bRequiredRuns -RequiredDurationSec $m1RequiredDurationSec
}

# --- T2b（MultiConn: 同一宛先への接続単位分散）------------------------------
if ($mcSet.Count -gt 0) {
    $mcSendOutcomes = @()
    foreach ($row in $mcSet) {
        foreach ($pn in @($row.PerNic)) { $mcSendOutcomes += [string]$pn.SendCheck }
    }
    $mcAllNicsCarried = (@($mcSet | Where-Object { -not $_.AllNicsCarried }).Count -eq 0)
    $mcAllConnCarried = (@($mcSet | Where-Object { -not $_.AllConnectionsCarried }).Count -eq 0)
    # VELO-93 レビュー修正: T2b criteria（NIC 数 / 接続数/NIC / 継続時間）を
    # 固定値で判定する。継続時間は実測行の最小値を使う（設定値より緩くしない）。
    $mcDurations = @($mcSet | ForEach-Object { if ($null -ne $_.DurationSec) { [double]$_.DurationSec } })
    $mcMinDurationSec = if ($mcDurations.Count -gt 0) { ($mcDurations | Measure-Object -Minimum).Minimum } else { 0.0 }
    # VELO-93 再レビュー修正: MinSentRatio（条件 7）も固定基準 0.9 で判定する
    # （実行時 -MinSentRatio の緩和では SendCheck 自体が緩むため PASS にしない）。
    $t2bVerdictValue = Get-T2bVerdict -Executed $true -Runs $mcSet.Count -RequiredRuns $t2bRequiredRuns `
        -AllNicsCarried $mcAllNicsCarried -AllConnectionsCarried $mcAllConnCarried -SendOutcomes $mcSendOutcomes `
        -NicCount $candidates.Count -RequiredNicCount $t2bRequiredNicCount `
        -ConnectionsPerNic $ConnectionsPerNic -RequiredConnectionsPerNic $t2bRequiredConnectionsPerNic `
        -DurationSec $mcMinDurationSec -RequiredDurationSec $m1RequiredDurationSec `
        -MinSentRatio $MinSentRatio -RequiredMinSentRatio $m1RequiredMinSentRatio
    $t2bReason = switch ($t2bVerdictValue) {
        'PASS' { '同一宛先への複数接続が NIC ごとに分散し、全 NIC のカウンタで実転送を確認（条件 4 充足）' }
        'FAIL' { 'T2b 失敗: NIC 未転送 / 接続エラー / 待機接続 / 送出検証 FAIL のいずれか' }
        'PARTIAL' { "T2b 部分充足: criteria 未充足（NIC 数 / 接続数/NIC / 継続時間 / 反復 <$t2bRequiredRuns 回）または送出検証 NOT_OBSERVABLE" }
        default { $t2bVerdictValue }
    }
    $t2bBlock = [PSCustomObject]@{
        Executed              = $true
        Verdict               = $t2bVerdictValue
        Runs                  = $mcSet.Count
        RequiredRuns          = $t2bRequiredRuns
        ConnectionsPerNic     = $ConnectionsPerNic
        # VELO-93 レビュー修正: criteria の実測入力も記録する（静的バリデーション
        # が固定基準値と突合できるにする — validate-artifacts.ps1）
        DurationSec           = $mcMinDurationSec
        RequiredDurationSec   = $m1RequiredDurationSec
        NicCount              = $candidates.Count
        RequiredNicCount      = $t2bRequiredNicCount
        RequiredConnectionsPerNic = $t2bRequiredConnectionsPerNic
        # VELO-93 再レビュー修正: 実行時の送出検証しきい値も記録する（静的検査が
        # 固定基準 0.9 と突合できるにする — validate-artifacts.ps1）
        MinSentRatio          = $MinSentRatio
        ServerIp              = $ServerIp    # 同一宛先（H2b: 単一 server:port への分散）
        ServerPort            = $ServerPort
        AllNicsCarried        = $mcAllNicsCarried
        AllConnectionsCarried = $mcAllConnCarried
        PerRun                = @($mcSet | ForEach-Object {
            [PSCustomObject]@{
                Run                   = $_.Run
                ConnectionCount       = @($_.Connections).Count
                ExpectedConnections   = $_.ExpectedConnections
                ConnectionErrors      = $_.ConnectionErrors
                AllConnectionsCarried = $_.AllConnectionsCarried
                Distribution          = $_.ConnectionDistribution
            }
        })
        Reason                = $t2bReason
    }
}
else {
    $t2bBlock = [PSCustomObject]@{
        Executed              = $false
        Verdict               = 'NOT_EXECUTED'
        Runs                  = 0
        RequiredRuns          = $t2bRequiredRuns
        ConnectionsPerNic     = $ConnectionsPerNic
        DurationSec           = 0
        RequiredDurationSec   = $m1RequiredDurationSec
        NicCount              = $candidates.Count
        RequiredNicCount      = $t2bRequiredNicCount
        RequiredConnectionsPerNic = $t2bRequiredConnectionsPerNic
        ServerIp              = $null
        ServerPort            = $null
        AllNicsCarried        = $false
        AllConnectionsCarried = $false
        PerRun                = @()
        Reason                = 'この実行で MultiConn モードを実施していない（M1 ゲート条件 4 に必須 — -Mode MultiConn で実行。VALIDATION_PLAN §3.2/§3.3）'
    }
}

# --- T7（スリープ復帰後の再検出・再送出）------------------------------------
# verify-bandwidth.ps1 本体はスリープ復帰操作を実施しない（物理操作 — runbook §10）。
# 証跡 JSON が添付されない限り NOT_EXECUTED のまま記録し、PASS にしない。
$t7Block = [PSCustomObject]@{
    Executed  = $false
    Verdict   = 'NOT_EXECUTED'
    Procedure = 'docs/ACCEPTANCE_RUNBOOK.md §10（スリープ→復帰）+ docs/VALIDATION_PLAN.md T7（8 接続 / 60 秒 / 1 回）'
    Reason    = 'verify-bandwidth.ps1 はスリープ復帰操作を実施しない。runbook §10 / §4.2 の手順で証跡 JSON を作成し -T7EvidenceFile で添付すること（未実行のまま PASS にならない）。'
    Evidence  = $null
}
if ($T7EvidenceFile) {
    # VELO-93 レビュー修正: 検証（存在 + スキーマ + INVALID 拒否）は計測開始前に
    # 実施済み（『T7 証跡ファイルの検証』参照）。ここでは判定結果を再利用する。
    $t7Outcome = $t7EvidenceOutcome
    $t7Block.Executed = $true
    $t7Block.Verdict = $t7Outcome.Verdict
    $t7Block.Reason = $(if ($t7Outcome.Errors.Count -gt 0) { $t7Outcome.Errors -join ' / ' } else { 'スリープ復帰後の再検出・再送出を確認' })
    $t7Block.Evidence = $t7EvidenceJson
}

# --- 総合判定（中核 + 反復充足 + T2b + T7）----------------------------------
# VELO-93 レビュー修正: MaxCoV は固定 0.10（VALIDATION_PLAN 条件 6）を使う。
# 実行時 -MaxCoV（中核ゲート F3 のノブ）では受入判定を緩めない。
$accOutcome = Get-M1AcceptanceVerdict -CoreVerdict $coreVerdictForAcceptance -Iterations $iterGroups `
    -T2bVerdict $t2bBlock.Verdict -T7Verdict $t7Block.Verdict -MaxCoV $m1MaxCoV

foreach ($g in $iterGroups) {
    $mark = if ($g.RunsSufficient -and $g.DurationSufficient) { 'OK' } else { 'NG' }
    Write-Host ("  [{0}] 反復 {1}: {2} 回（必要 {3}）/ {4} 秒（必要 {5} 秒）/ CoV={6}" -f `
        $mark, $g.Group, $g.Count, $g.RequiredCount, $g.DurationSec, $g.RequiredDurationSec,
        $(if ($null -ne $g.CoV) { $g.CoV } else { 'n/a' }))
}
Write-Host ("  [{0}] T2b: {1} ({2}/{3} 回)" -f $t2bBlock.Verdict, $t2bBlock.Reason, $t2bBlock.Runs, $t2bBlock.RequiredRuns)
Write-Host ("  [{0}] T7: {1}" -f $t7Block.Verdict, $t7Block.Reason)
$accColor = switch ($accOutcome.Verdict) {
    'PASS' { 'Green' }
    'PARTIAL' { 'Yellow' }
    'FAIL' { 'Red' }
    default { 'Gray' }
}
Write-Host ("=> M1 受入判定（この実行の範囲）: {0}" -f $accOutcome.Verdict) -ForegroundColor $accColor
foreach ($r in $accOutcome.Reasons) {
    Write-Host ("   - {0}" -f $r) -ForegroundColor Yellow
}
if ($accOutcome.Verdict -ne 'PASS') {
    Write-Host '  注: M1 9 条件の完全充足は upload / download / MultiConn / T7 の成果物一式で構成します（runbook §4.4 / 付録F.2）— この判定は単一実行で判定できる範囲です。' -ForegroundColor DarkGray
}

$acceptance = [PSCustomObject]@{
    SchemaVersion       = 1
    RequiredRuns        = $m1RequiredRuns
    RequiredDurationSec = $m1RequiredDurationSec
    T2bRequiredRuns     = $t2bRequiredRuns
    # VELO-93 レビュー修正: 受入判定が使った固定閾値を記録する（実行時の
    # -MaxCoV は Parameters.MaxCoV に残る — 緩めていたら静的検査が WARN する）
    MaxCoV              = $m1MaxCoV
    CoreVerdict         = $coreVerdictForAcceptance
    Iterations          = $iterGroups
    T2b                 = $t2bBlock
    T7                  = $t7Block
    Verdict             = $accOutcome.Verdict
    Reasons             = $accOutcome.Reasons
    Scope               = '単一成果物（単一実行）で判定できる範囲。M1 9 条件の完全充足は upload / download / MultiConn / T7 の成果物一式で構成 — docs/ACCEPTANCE_RUNBOOK.md §4.4 / 付録F.2'
}

$jsonPath = Join-Path $OutputDir "velocix-verify_$stamp.json"
$csvPath = Join-Path $OutputDir "velocix-verify_$stamp.csv"

# N2: パラメータ・候補 NIC・ゲート根拠・全結果を 1 つのレポートとして JSON 永続化
$report = [PSCustomObject]@{
    GeneratedAt = (Get-Date).ToString('s')
    Parameters  = [PSCustomObject]@{
        Mode                 = $Mode
        Direction            = $direction
        ServerIp             = $ServerIp
        ServerPort           = $ServerPort
        AggregateServerPorts = $aggregatePorts
        Iperf3TimeoutSec     = $iperf3TimeoutSec
        ParallelStreams      = $ParallelStreams
        DurationSec          = $DurationSec
        Runs                 = $Runs
        ConnectionsPerNic    = $ConnectionsPerNic
        MinSentRatio         = $MinSentRatio
        QuietThresholdMB     = $QuietThresholdMB
        QuietRelativePercent = $QuietRelativePercent
        MinAggregationRatio  = $MinAggregationRatio
        MaxCoV               = $MaxCoV
        Reverse              = [bool]$Reverse
        IncludeWifi          = [bool]$IncludeWifi
        # VELO-93: T7 証跡の添付元（未指定なら null — Acceptance.T7 は NOT_EXECUTED）
        T7EvidenceFile       = $(if ($T7EvidenceFile) { $T7EvidenceFile } else { $null })
    }
    Candidates = @($candidates | Select-Object Name, ifIndex, IPv4, LinkSpeedMbps, Gateway)
    StatisticsSource = [PSCustomObject]@{
        Selector               = $(if ($script:StatisticsPlan) { $script:StatisticsPlan.Selector } else { $null })
        PlanAvailable          = $(if ($script:StatisticsPlan) { [bool]$script:StatisticsPlan.Available } else { $false })
        PerfInstanceCount      = $script:PerfInstanceNames.Count
        PerfInstanceQueryError = $script:PerfInstanceQueryError
        Failures               = $script:CounterDiagnostics
    }
    TailscaleBefore = $tailscaleBefore
    TailscaleAfter  = (Get-TailscaleState)
    # VELO-331: 上の 2 つの文字列では区別できない取得失敗・未検出・ルートの入れ替わりを照合する
    TailscaleEvidence = [PSCustomObject]@{
        SchemaVersion = 1
        Before        = $tailscaleEvidenceBefore
        After         = $tailscaleEvidenceAfter
    }
    Gate       = $gateResult
    # VELO-93: M1 受入判定（T2b / T7 / 反復充足）— 中核ゲート (Gate) とは別に
    # 「未実施を PASS にしない」機械判定項目を永続化する。
    Acceptance = $acceptance
    Results    = $results
}
$report | ConvertTo-Json -Depth 10 | Set-Content -Path $jsonPath -Encoding UTF8
$results |
    Select-Object Timestamp, Mode, Direction, Nic, Run, Streams, DurationSec, SentGbps, RecvGbps, TotalGbps, AppMB, SentRatio, CounterSource, SendCheck, QuietCheck, Complete, Verified, Retransmits, LostPercent |
    Export-Csv -Path $csvPath -NoTypeInformation -Encoding UTF8

# VELO-27: NIC ごとの送受信カウンタ増分・取得元・三値判定（Single は対象 NIC、Aggregate は全 NIC）
# VELO-116: 再送回数・損失率も NIC ごとに出力する（欠測は空欄。Aggregate の合計行では集計しない）
$perNicCsvPath = Join-Path $OutputDir "velocix-verify_pernic_$stamp.csv"
$perNicRowsOut = @()
foreach ($row in $results) {
    if ($row.Mode -eq 'Single') {
        $perNicRowsOut += [PSCustomObject]@{ Mode = 'Single'; Direction = $row.Direction; Run = $row.Run; Nic = $row.Nic; ifIndex = $row.ifIndex; ServerPort = $row.ServerPort; AppMB = $row.AppMB; Gbps = $(if ($row.Direction -like 'Download*') { $row.RecvGbps } else { $row.SentGbps }); CounterSource = $row.CounterSource; BytesSentDelta = $row.NicSentDeltaBytes; BytesReceivedDelta = $row.NicReceivedDeltaBytes; Ratio = $row.SentRatio; SendCheck = $row.SendCheck; Reason = $row.SendCheckReason; Retransmits = $row.Retransmits; LostPercent = $row.LostPercent }
    }
    elseif ($row.Mode -eq 'Aggregate') {
        foreach ($v in @($row.CounterCheck)) {
            $pn = @($row.PerNic | Where-Object { $_.Nic -eq $v.Nic }) | Select-Object -First 1
            $perNicRowsOut += [PSCustomObject]@{ Mode = 'Aggregate'; Direction = $row.Direction; Run = $row.Run; Nic = $v.Nic; ifIndex = $v.ifIndex; ServerPort = $(if ($pn) { $pn.ServerPort } else { $null }); AppMB = $v.AppMB; Gbps = $(if ($pn) { $pn.AppGbps } else { $null }); CounterSource = $v.CounterSource; BytesSentDelta = $v.SentDeltaBytes; BytesReceivedDelta = $v.ReceivedDeltaBytes; Ratio = $v.SentRatio; SendCheck = $v.SendCheck; Reason = $v.Reason; Retransmits = $(if ($pn) { $pn.Retransmits } else { $null }); LostPercent = $(if ($pn) { $pn.LostPercent } else { $null }) }
        }
    }
}
$perNicRowsOut | Export-Csv -Path $perNicCsvPath -NoTypeInformation -Encoding UTF8

Write-Host ''
Write-Host "JSON: $jsonPath"
Write-Host "CSV : $csvPath"
Write-Host "CSV (NIC 別): $perNicCsvPath"
Write-Host '完了。結果は NIC カウンタ検証 (Verified) と定量ゲート判定を併せて評価してください。'
