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

    送出検証 (F1): 各測定の前後で Get-NetAdapterStatistics のカウンタ増分を採取し、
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
      - LAN 内で許可された iperf3 サーバー (デフォルトポート 5201)。例: iperf3 -s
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
    # LAN 内サーバー側 (事前準備・別マシン):
    .\verify-bandwidth.ps1 -Sink -ListenPort 5201

.NOTES
    作成: opencode-win (Research & QA) / 2026-12-16
    Rev 2: Claude 独立レビュー (2026-12-16) の F1–F6 を反映。
    Rev 3: PR #1 コードレビュー (Claude, 2026-12-16) の B1（MultiConn に
      Connect 前の IPv4 IP_UNICAST_IF を適用）と N1–N5 を反映。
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
    [double]$MinSentRatio = 0.9,

    # F1: Single モードで対象外 NIC の増分がこれ以下 (MB) であることを要求。
    #     N3: 有効閾値は max(QuietThresholdMB, 対象転送量 x QuietRelativePercent%)
    [double]$QuietThresholdMB = 1.0,

    # N3: 対象外 NIC 静寂閾値の対象転送量比 (%)。QuietThresholdMB と大きい方を採用
    [double]$QuietRelativePercent = 0.5,

    # F2: MultiConn モードで NIC ごとの接続数
    [int]$ConnectionsPerNic = 4,

    # F3: 合算判定ゲート。Aggregate 平均 >= MinAggregationRatio x Single 平均
    [double]$MinAggregationRatio = 1.8,

    # F3: 合算判定ゲート。反復の CoV (標準偏差/平均) 的上限
    [double]$MaxCoV = 0.10,

    # F2: TCP シンクモード (LAN 内サーバー側で多重接続を受け流す)
    [switch]$Sink,

    [int]$ListenPort = 5201
)

$ErrorActionPreference = 'Stop'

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

function Get-AdapterCounters {
    param([int]$IfIndex)
    $s = Get-NetAdapterStatistics -InterfaceIndex $IfIndex -ErrorAction SilentlyContinue
    if (-not $s) { return $null }
    return [PSCustomObject]@{
        ReceivedBytes = [long]$s.ReceivedBytes
        SentBytes     = [long]$s.SentBytes
    }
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
    return Start-Process -FilePath $Exe -PassThru -WindowStyle Hidden `
        -ArgumentList $argList `
        -RedirectStandardOutput $OutFile -RedirectStandardError "$OutFile.err"
}

function Read-Iperf3Json {
    param([string]$OutFile)
    try {
        $json = Get-Content $OutFile -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
    }
    catch {
        Write-Warning "iperf3 JSON の読み取りに失敗: $OutFile ($_)"
        return $null
    }
    return [PSCustomObject]@{
        SentBytes   = [long]$json.sum_sent.bytes
        RecvBytes   = [long]$json.sum_received.bytes
        SentGbps    = [math]::Round($json.sum_sent.bits_per_second / 1e9, 3)
        RecvGbps    = [math]::Round($json.sum_received.bits_per_second / 1e9, 3)
        Retransmits = [long]$json.sum_sent.retransmits
        LostPercent = $json.sum_received.lost_percent
    }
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
Write-Host "Tailscale 状態: $(Get-TailscaleState)"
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

$results = @()
$direction = if ($Reverse) { 'Download (-R)' } else { 'Upload' }

# ---------------------------------------------------------------------------
# Single モード: NIC ごとに逐次で単独テスト（他 NIC は使われない）
# F1: 対象 NIC の送出検証 (ratio >= MinSentRatio) + 対象外 NIC の静寂確認
# ---------------------------------------------------------------------------
if ($runModes -contains 'Single') {
    foreach ($c in $candidates) {
        for ($r = 1; $r -le $Runs; $r++) {
            Write-Host ""
            Write-Host "=== [Single/$direction] NIC=$($c.Name) Run $r/$Runs ===" -ForegroundColor Cyan

            $beforeAll = @{}
            foreach ($x in $candidates) { $beforeAll[$x.ifIndex] = Get-AdapterCounters -IfIndex $x.ifIndex }

            $outFile = Join-Path $OutputDir "iperf3_single_if$($c.ifIndex)_run$r.json"
            $proc = Start-Iperf3Process -Exe $Iperf3Path -ServerIp $ServerIp -ServerPort $ServerPort `
                -BindIp $c.IPv4 -Streams $ParallelStreams -Duration $DurationSec -OutFile $outFile -Reverse:$Reverse
            $proc.WaitForExit()
            if ($proc.ExitCode -ne 0) {
                $err = if (Test-Path "$outFile.err") { Get-Content "$outFile.err" -Raw } else { '' }
                Write-Warning "iperf3 失敗 (NIC=$($c.Name), exit=$($proc.ExitCode)): $err"
                continue
            }
            $m = Read-Iperf3Json -OutFile $outFile
            if (-not $m) { continue }

            $afterAll = @{}
            foreach ($x in $candidates) { $afterAll[$x.ifIndex] = Get-AdapterCounters -IfIndex $x.ifIndex }

            # F1: 対象 NIC の検証。upload は SentDelta/SentBytes、download は RecvDelta/RecvBytes
            if ($Reverse) {
                $appBytes = $m.RecvBytes
                $nicDelta = ($afterAll[$c.ifIndex].ReceivedBytes - $beforeAll[$c.ifIndex].ReceivedBytes)
            }
            else {
                $appBytes = $m.SentBytes
                $nicDelta = ($afterAll[$c.ifIndex].SentBytes - $beforeAll[$c.ifIndex].SentBytes)
            }
            $ratio = if ($appBytes -gt 0) { [math]::Round(($nicDelta / 1MB) / ($appBytes / 1MB), 3) } else { 0 }
            $ratioOk = ($ratio -ge $MinSentRatio)

            # F1: 対象外 NIC の静寂確認（ノイズ閾値以下であること）
            # N3: 固定 MB 閾値はマルチ Gbps 下の Tailscale keepalive / テレメトリ /
            #     ARP ノイズで誤 NG を招き得るため、対象転送量の相対値
            #     （既定 0.5%）と QuietThresholdMB の大きい方を有効閾値とする。
            #     （漏洩は対象転送量に比例して規模が大きくなるため検出感は保たれる）
            $effectiveQuietMB = [math]::Max($QuietThresholdMB, ($appBytes / 1MB) * ($QuietRelativePercent / 100))
            $otherMaxMB = 0.0
            $othersQuiet = $true
            foreach ($x in $candidates) {
                if ($x.ifIndex -eq $c.ifIndex) { continue }
                $d = Get-StatsDelta -Before $beforeAll[$x.ifIndex] -After $afterAll[$x.ifIndex]
                if (-not $d) { continue }
                $maxMB = [math]::Max([math]::Abs($d.SentDelta), [math]::Abs($d.ReceivedDelta)) / 1MB
                if ($maxMB -gt $otherMaxMB) { $otherMaxMB = $maxMB }
                if ($maxMB -gt $effectiveQuietMB) { $othersQuiet = $false }
            }

            $verified = ($ratioOk -and $othersQuiet)

            if ($Reverse) {
                Write-Host ("  受信 {0} Gbps / 送信 {1} Gbps, 再送 {2}, ロス {3}%" -f $m.RecvGbps, $m.SentGbps, $m.Retransmits, $m.LostPercent)
            }
            else {
                Write-Host ("  送信 {0} Gbps / 受信 {1} Gbps, 再送 {2}, ロス {3}%" -f $m.SentGbps, $m.RecvGbps, $m.Retransmits, $m.LostPercent)
            }
            $mark = if ($verified) { 'OK' } else { 'NG' }
            Write-Host ("  送出検証 [$mark] NIC カウンタ増分 {0:N1} MB / アプリ転送 {1:N1} MB (比 {2}, 閾値 {3}) / 対象外 NIC 最大増分 {4:N2} MB (有効閾値 {5:N1} MB)" -f ($nicDelta / 1MB), ($appBytes / 1MB), $ratio, $MinSentRatio, $otherMaxMB, $effectiveQuietMB)

            $results += [PSCustomObject]@{
                Timestamp   = (Get-Date).ToString('s')
                Mode        = 'Single'
                Direction   = $direction
                Nic         = $c.Name
                ifIndex     = $c.ifIndex
                IPv4        = $c.IPv4
                Run         = $r
                ServerIp    = $ServerIp
                Streams     = $ParallelStreams
                DurationSec = $DurationSec
                SentGbps    = $m.SentGbps
                RecvGbps    = $m.RecvGbps
                AppMB       = [math]::Round($appBytes / 1MB, 2)
                NicDeltaMB  = [math]::Round($nicDelta / 1MB, 2)
                SentRatio   = $ratio
                Retransmits = $m.Retransmits
                LostPercent = $m.LostPercent
                OthersQuietMB = [math]::Round($otherMaxMB, 2)
                QuietThresholdEffectiveMB = [math]::Round($effectiveQuietMB, 2)
                Verified    = $verified
            }
        }
    }
}

# ---------------------------------------------------------------------------
# Aggregate モード: 全 NIC に iperf3 を同時起動し、合計を測定
# F1: 全 NIC の送出検証 (各 NIC のカウンタ増分 >= MinSentRatio x 当該アプリ転送量)
# ---------------------------------------------------------------------------
if ($runModes -contains 'Aggregate') {
    for ($r = 1; $r -le $Runs; $r++) {
        Write-Host ""
        Write-Host "=== [Aggregate/$direction] Run $r/$Runs （全 $($candidates.Count) NIC 同時） ===" -ForegroundColor Cyan

        $beforeAll = @{}
        foreach ($x in $candidates) { $beforeAll[$x.ifIndex] = Get-AdapterCounters -IfIndex $x.ifIndex }

        # 全 NIC の iperf3 を先に起動し、その後でまとめて待機する（同時実行）。
        $procs = @()
        foreach ($c in $candidates) {
            $outFile = Join-Path $OutputDir "iperf3_aggregate_if$($c.ifIndex)_run$r.json"
            $proc = Start-Iperf3Process -Exe $Iperf3Path -ServerIp $ServerIp -ServerPort $ServerPort `
                -BindIp $c.IPv4 -Streams $ParallelStreams -Duration $DurationSec -OutFile $outFile -Reverse:$Reverse
            $procs += [PSCustomObject]@{
                Nic     = $c
                OutFile = $outFile
                Process = $proc
            }
        }
        foreach ($p in $procs) { $p.Process.WaitForExit() }

        $afterAll = @{}
        foreach ($x in $candidates) { $afterAll[$x.ifIndex] = Get-AdapterCounters -IfIndex $x.ifIndex }

        $perNic = @()
        $totalAppBytes = [long]0
        $totalGbps = 0.0
        foreach ($p in $procs) {
            if ($p.Process.ExitCode -ne 0) {
                $err = if (Test-Path "$($p.OutFile).err") { Get-Content "$($p.OutFile).err" -Raw } else { '' }
                Write-Warning "iperf3 失敗 (NIC=$($p.Nic.Name), exit=$($p.Process.ExitCode)): $err"
                continue
            }
            $m = Read-Iperf3Json -OutFile $p.OutFile
            if (-not $m) { continue }
            if ($Reverse) { $appBytes = $m.RecvBytes; $appGbps = $m.RecvGbps }
            else { $appBytes = $m.SentBytes; $appGbps = $m.SentGbps }
            $totalAppBytes += $appBytes
            $totalGbps += $appGbps
            $perNic += [PSCustomObject]@{
                Nic         = $p.Nic.Name
                ifIndex     = $p.Nic.ifIndex
                IPv4        = $p.Nic.IPv4
                SentGbps    = $m.SentGbps
                RecvGbps    = $m.RecvGbps
                AppMB       = [math]::Round($appBytes / 1MB, 2)
                Retransmits = $m.Retransmits
                LostPercent = $m.LostPercent
            }
        }

        # F1: 送出 NIC の検証（各 NIC のカウンタ増分と当該アプリ転送量の整合）
        $verification = @()
        foreach ($pn in $perNic) {
            $d = Get-StatsDelta -Before $beforeAll[$pn.ifIndex] -After $afterAll[$pn.ifIndex]
            if (-not $d) { continue }
            if ($Reverse) { $nicDelta = $d.ReceivedDelta } else { $nicDelta = $d.SentDelta }
            $appMB = $pn.AppMB
            $ratio = if ($appMB -gt 0) { [math]::Round(($nicDelta / 1MB) / $appMB, 3) } else { 0 }
            $verification += [PSCustomObject]@{
                Nic           = $pn.Nic
                Ok            = ($ratio -ge $MinSentRatio)
                SentRatio     = $ratio
                CounterDeltaMB = [math]::Round($nicDelta / 1MB, 2)
                AppMB         = $appMB
            }
        }
        $allVerified = ($verification.Count -gt 0) -and (@($verification | Where-Object { -not $_.Ok }).Count -eq 0)

        Write-Host ("  合計 {0:N2} Gbps (アプリ転送 {1:N1} MB)" -f $totalGbps, ($totalAppBytes / 1MB))
        foreach ($pn in $perNic) {
            Write-Host ("  - {0} ({1}): 送信 {2} Gbps, 受信 {3} Gbps, 再送 {4}, ロス {5}%" -f $pn.Nic, $pn.IPv4, $pn.SentGbps, $pn.RecvGbps, $pn.Retransmits, $pn.LostPercent)
        }
        foreach ($v in $verification) {
            $mark = if ($v.Ok) { 'OK' } else { 'NG' }
            Write-Host ("  送出検証 [$mark] {0}: NIC カウンタ {1} MB / アプリ転送 {2} MB (比 {3}, 閾値 {4})" -f $v.Nic, $v.CounterDeltaMB, $v.AppMB, $v.SentRatio, $MinSentRatio)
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
            Streams     = $ParallelStreams
            DurationSec = $DurationSec
            SentGbps    = $null
            RecvGbps    = $null
            TotalGbps   = [math]::Round($totalGbps, 3)
            AppMB       = [math]::Round($totalAppBytes / 1MB, 2)
            Retransmits = $null
            LostPercent = $null
            PerNic      = $perNic
            CounterCheck = $verification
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

        $beforeAll = @{}
        foreach ($x in $candidates) { $beforeAll[$x.ifIndex] = Get-AdapterCounters -IfIndex $x.ifIndex }

          # B1: 各ソケットは Connect 送出前に IP_UNICAST_IF（htonl(ifIndex)）を適用する
        $mcResults = [Velocix.Verify.MultiConn]::Run($ServerIp, $ServerPort, $bindIps, $bindIfIndexes, $ConnectionsPerNic, $DurationSec, 10000)

        $afterAll = @{}
        foreach ($x in $candidates) { $afterAll[$x.ifIndex] = Get-AdapterCounters -IfIndex $x.ifIndex }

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
            $d = Get-StatsDelta -Before $beforeAll[$c.ifIndex] -After $afterAll[$c.ifIndex]
            $nicDelta = if ($d) { $d.SentDelta } else { 0 }
            $ratio = if ($bytes -gt 0) { [math]::Round(($nicDelta / 1MB) / ($bytes / 1MB), 3) } else { 0 }
            $ok = ($ratio -ge $MinSentRatio)
            $perNic += [PSCustomObject]@{
                Nic          = $c.Name
                ifIndex      = $c.ifIndex
                IPv4         = $c.IPv4
                Connections  = $set.Count
                AppMB        = [math]::Round($bytes / 1MB, 2)
                CounterSentMB = [math]::Round($nicDelta / 1MB, 2)
                SentRatio    = $ratio
                Ok           = $ok
            }
            $mark = if ($ok) { 'OK' } else { 'NG' }
            Write-Host ("  送出検証 [$mark] {0}: NIC カウンタ {1:N1} MB / アプリ送信 {2:N1} MB (比 {3}, 閾値 {4}, 接続 {5})" -f $c.Name, ($nicDelta / 1MB), ($bytes / 1MB), $ratio, $MinSentRatio, $set.Count)
        }

        # 分散の成立: 全 NIC で転送量が 0 より大きいこと
        $allNicsCarried = (@($perNic | Where-Object { $_.AppMB -le 0 }).Count -eq 0)
        $allVerified = (@($perNic | Where-Object { -not $_.Ok }).Count -eq 0) -and $allNicsCarried

        $elapsed = [math]::Max($DurationSec, 1)
        $aggGbps = [math]::Round(($totalBytes * 8) / ($elapsed * 1e9), 3)
        Write-Host ("  合計 {0:N2} Gbps (アプリ転送 {1:N1} MB) ※ 機構実証。スループット値は補助" -f $aggGbps, ($totalBytes / 1MB))

        $results += [PSCustomObject]@{
            Timestamp   = (Get-Date).ToString('s')
            Mode        = 'MultiConn'
            Direction   = 'Upload'
            Nic         = 'ALL'
            ifIndex     = $null
            IPv4        = $null
            Run         = $r
            ServerIp    = $ServerIp
            Streams     = ($candidates.Count * $ConnectionsPerNic)
            DurationSec = $DurationSec
            TotalGbps   = $aggGbps
            AppMB       = [math]::Round($totalBytes / 1MB, 2)
            PerNic      = $perNic
            AllNicsCarried = $allNicsCarried
            Verified    = $allVerified
        }
    }
}

# ---------------------------------------------------------------------------
# 統計と出力
# ---------------------------------------------------------------------------
$summary = foreach ($m in ($runModes | Select-Object -Unique)) {
    $set = @($results | Where-Object { $_.Mode -eq $m })
    $gbps = @($set | ForEach-Object {
        if ($_.Mode -eq 'Single') {
            if ($_.Direction -like 'Download*') { [double]$_.RecvGbps } else { [double]$_.SentGbps }
        }
        else { [double]$_.TotalGbps }
    })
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

function Get-SingleThroughputGbps {
    param($Row)
    if ($Row.Direction -like 'Download*') { return [double]$Row.RecvGbps }
    return [double]$Row.SentGbps
}

$singleSet = @($results | Where-Object { $_.Mode -eq 'Single' })
$aggSet = @($results | Where-Object { $_.Mode -eq 'Aggregate' })

$gateResult = [PSCustomObject]@{
    Evaluated           = $false
    MinAggregationRatio = $MinAggregationRatio
    MaxCoV              = $MaxCoV
    CandidateNicCount   = $candidates.Count
    Checks              = @()
    Verdict             = 'NOT_EVALUATED'
    Prerequisites       = @('LAN 内 10GbE サーバー構成', 'リンク合算の実証 ≠ インターネット速度倍増の実証')
}

if ($singleSet.Count -gt 0 -and $aggSet.Count -gt 0) {
    $gateResult.Evaluated = $true

    # NIC ごとの単独平均（N1 の基準算出）
    $perNicRows = @{}
    foreach ($row in $singleSet) {
        if (-not $perNicRows.ContainsKey($row.Nic)) { $perNicRows[$row.Nic] = @() }
        $perNicRows[$row.Nic] += (Get-SingleThroughputGbps $row)
    }
    $nicAverages = @{}
    foreach ($k in $perNicRows.Keys) {
        $nicAverages[$k] = [math]::Round(($perNicRows[$k] | Measure-Object -Average).Average, 3)
    }
    $bestNic = ($nicAverages.GetEnumerator() | Sort-Object -Property Value -Descending | Select-Object -First 1)
    $bestSingleMean = [math]::Round([double]$bestNic.Value, 3)
    $sumSingleMean = [math]::Round(($nicAverages.Values | ForEach-Object { [double]$_ } | Measure-Object -Sum).Sum, 3)
    $allSingleMean = [math]::Round((($singleSet | ForEach-Object { Get-SingleThroughputGbps $_ }) | Measure-Object -Average).Average, 3)

    $aggMean = [math]::Round(($aggSet | ForEach-Object { [double]$_.TotalGbps } | Measure-Object -Average).Average, 3)
    $aggCov = Get-Cov (@($aggSet | ForEach-Object { [double]$_.TotalGbps }))

    # N1: 最速単独 NIC 比（ゲート）＋合算効率（併記報告）
    $ratioBest = [math]::Round($aggMean / [math]::Max($bestSingleMean, 0.001), 3)
    $efficiency = [math]::Round($aggMean / [math]::Max($sumSingleMean, 0.001), 3)

    $checks = @(
        [PSCustomObject]@{ Item = "Aggregate 平均 >= ${MinAggregationRatio}x 最速単独 NIC 平均 (N1)"; Pass = ($ratioBest -ge $MinAggregationRatio); Detail = "$ratioBest x (最速 NIC '$($bestNic.Key)' $bestSingleMean Gbps / Aggregate $aggMean Gbps)" }
        [PSCustomObject]@{ Item = "反復の CoV <= $MaxCoV"; Pass = ($aggCov -le $MaxCoV); Detail = "CoV $([math]::Round($aggCov,4)) ($($aggSet.Count) 回)" }
        [PSCustomObject]@{ Item = '全 Aggregate 送出検証合格 (F1)'; Pass = (@($aggSet | Where-Object { $_.Verified }).Count -eq $aggSet.Count); Detail = '' }
        [PSCustomObject]@{ Item = '全 Single 送出検証合格 + 対象外 NIC 静寂 (F1)'; Pass = (@($singleSet | Where-Object { $_.Verified }).Count -eq $singleSet.Count); Detail = '' }
    )
    foreach ($chk in $checks) {
        $mark = if ($chk.Pass) { 'PASS' } else { 'FAIL' }
        # N2: 書式修正（旧版は [$mark] と {0} が重複し Detail が出力されていなかった）
        Write-Host ("  [{0}] {1} — {2}" -f $mark, $chk.Item, $chk.Detail)
    }
    $allPass = (@($checks | Where-Object { -not $_.Pass }).Count -eq 0)

    Write-Host ("  [情報] 合算効率 = Aggregate 平均 / Σ各 NIC 単独平均 = {0:N2} / {1:N2} = {2} (N1 併記)" -f $aggMean, $sumSingleMean, $efficiency)
    Write-Host ("  [情報] NIC 別単独平均: " + (($nicAverages.GetEnumerator() | Sort-Object -Property Value -Descending | ForEach-Object { "$($_.Key)=$($_.Value)" }) -join ', ') + " Gbps")

    if ($candidates.Count -eq 2 -and $allPass) {
        $verdict = 'PASS'
        Write-Host '=> 2 NIC 構成の帯域合算実証: 成功 (M1 ゲート定量条件充足)' -ForegroundColor Green
    }
    elseif ($candidates.Count -ne 2) {
        $verdict = if ($allPass) { 'PASS_WITH_NOTE' } else { 'FAIL' }
        Write-Host "=> 候補 NIC が $($candidates.Count) 枚です。${MinAggregationRatio}x 閾値は 2 NIC 構成の基準であり、$($candidates.Count) NIC 構成では ideal ratio ~$($candidates.Count) を目安に上記チェック結果を評価してください。" -ForegroundColor Yellow
    }
    else {
        $verdict = 'FAIL'
        Write-Host '=> 帯域合算実証: 未達。VALIDATION_PLAN.md セクション 4 の切り分けを実施してください。' -ForegroundColor Red
    }

    # N2: ゲート根拠の永続化
    $gateResult.Checks = $checks
    $gateResult.Verdict = $verdict
    $gateResult.BestNic = $bestNic.Key
    $gateResult.BestSingleMeanGbps = $bestSingleMean
    $gateResult.SumSingleMeanGbps = $sumSingleMean
    $gateResult.AllSingleMeanGbps = $allSingleMean
    $gateResult.AggregateMeanGbps = $aggMean
    $gateResult.AggregationRatioVsBest = $ratioBest
    $gateResult.AggregationEfficiency = $efficiency
    $gateResult.AggregateCoV = [math]::Round($aggCov, 4)
    $gateResult.PerNicSingleMeanGbps = $nicAverages
}
elseif ($results.Count -gt 0) {
    Write-Host '  Single と Aggregate の両方が揃っていないため、合算比は評価できません。-Mode Both で実行してください。' -ForegroundColor Yellow
}

$stamp = Get-Date -Format 'yyyyMMdd_HHmmss'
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
    }
    Candidates = @($candidates | Select-Object Name, ifIndex, IPv4, LinkSpeedMbps, Gateway)
    Gate       = $gateResult
    Results    = $results
}
$report | ConvertTo-Json -Depth 10 | Set-Content -Path $jsonPath -Encoding UTF8
$results |
    Select-Object Timestamp, Mode, Direction, Nic, Run, Streams, DurationSec, SentGbps, TotalGbps, AppMB, SentRatio, Verified |
    Export-Csv -Path $csvPath -NoTypeInformation -Encoding UTF8

Write-Host ''
Write-Host "JSON: $jsonPath"
Write-Host "CSV : $csvPath"
Write-Host '完了。結果は NIC カウンタ検証 (Verified) と定量ゲート判定を併せて評価してください。'
