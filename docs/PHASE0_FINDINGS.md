# VELOCIX Network Accelerator — Phase 0 調査結果（API・制約・前提条件）

作成: opencode-win (Research & QA) / 2026-12-16
対象: VELO-3 (Project Kickoff)、要件は VELO-2「MultiLAN Accelerator for Windows 開発指示書」に準拠
注記: 本調査は macOS 上のエージェントから公式ドキュメント・公開情報で行った。実機（Windows 11 x64）での計測は未実施（「実機検証」セクション参照）。

## 1. NIC 指定通信に使える Windows API

| API | 役割 | 補足 |
|---|---|---|
| `bind()` (Winsock2) | ソケットを特定ローカル IPv4/IPv6 アドレスに紐付け | 送信元 IP を確定させる基本手法。全 Windows で利用可 |
| `setsockopt(IPPROTO_IP, IP_UNICAST_IF, ...)` | IPv4 の送信インターフェースを明示指定 | Windows Vista 以降でサポート。**ifIndex をネットワークバイトオーダで渡す**（詳細はセクション 8 実装メモ） |
| `setsockopt(IPPROTO_IPV6, IPV6_UNICAST_IF, ...)` | IPv6 の送信 IF を interface index で指定 | `DWORD` の ifIndex を**ホストバイトオーダ**で渡す（セクション 8 参照） |
| `ConnectEx` (`WSAIoctl(SIO_CONNECT_EX)`) | overlapped 接続＋ローカルエンドポイント指定 | IOCP エンジンと相性が良い。`WSAIoctl` で取得し `WSAIoctl` 経由で呼ぶ |
| `GetAdaptersAddresses(GAA_FLAG_INCLUDE_GATEWAYS \| GAA_FLAG_INCLUDE_PREFIXES ...)` | アダプター/アドレス/ゲートウェイ/DNS の列挙 | NIC 検出の主力 |
| `GetIfEntry2` / `GetIpForwardTable2` / `GetBestRoute2` | IF 状態・フォワードテーブル・最良ルールの取得 | 経路検証用 |
| `NotifyIpInterfaceChange` / `NotifyUnicastIpAddressChange` | IP/IF 変更の非同期通知 | USB NIC の挿抜・スリープ復帰検出に使用 |

### 重要な注意点（bind だけでは経路は保証されない）

- `bind()` は送信元 IP を決めるだけで、**送出 IF はルート検索（送信元アドレス含む）で決まる**。同一サブネットに複数 NIC が並ぶ構成や VPN 併存時、期待と異なる IF から出たり `WSAEADDRNOTAVAIL` になったりする。
- 実例: Tailscale の GitHub issue #22772 — split-tunnel の別 VPN と併存すると、Tailscale 側が「最小メトリクスの 0.0.0.0/0 ルート」から物理 NIC を誤推定し、明示ルートがある宛先で接続に失敗。回避策として `TS_BIND_TO_INTERFACE_BY_ROUTE`（ルートではなく IF バインドで送信元を選ぶ）が提案されている。→ **当エンジンはデフォルトルートに依存せず、NIC→ソース IP の明示バインド＋`IP_UNICAST_IF` の併用を基本とする。**
- 検証は必ず「両 NIC の NIC カウンタ（`Get-NetAdapterStatistics` の `ReceivedBytes`/`SentBytes` 増分）＋必要に応じてパケットキャプチャ（pktmon/Wireshark）」で行う（指示書の要件どおり）。グローバルルーティング/メトリクス変更は極力行わず、変更が必要になる場合は承認を得る。

## 2. Windows 標準の NIC 合算では目標を達成できない

- **Windows 11 クライアントにはサポート対象の NIC チーミング機能がない**（NIC Teaming/SET は Windows Server の機能。クライアントでの teaming はベンダードライバ独自実装が多く、原則同一モデルの NIC が必要）。Killer E3100G（オンボード）＋USB 2.5GbE という異メーカー構成には適用できない。
- SMB Multichannel は SMB トラフィック限定で、RSS 対応の類似 NIC が前提。汎用帯域合算の解にならない。
- → 指示書どおり「**アプリレベルで接続単位を複数 NIC に分散する**」ユーザーモード方式が妥当。単一 TCP 接続の分割は要求しない（TCP の並び順・再送の複雑さを回避できる）。
- 実効スループットは回線/ルーター/通信先の性能の範囲内にあり、リンク速度の単純加算は保証値ではない（指示書と同じ理解）。

## 3. 技術スタックの現状（2026-12 時点）

- **.NET 10 が現行 LTS**（2025-11-11 リリース、サポート 2028-11-14 まで）。**.NET 8 は 2026-11-10 にサポート終了済み** → WPF アプリは **.NET 10 (LTS)** を推奨。指示書の「サポート期間内の .NET LTS」に合致。
- C++ は MSVC の C++20 以降（指示書準拠）。Winsock2/IOCP はネイティブ API のみで追加依存なし。
- テスト: xUnit（C#）/ GoogleTest（C++）。ビルド: MSBuild + CMake。インストーラ: WiX Toolset v5 系（安定版）。
- 測定ツール: iperf3（`-B` でローカルアドレスバインド、`-P` で並列ストリーム、`-J` で JSON 出力）。第三者 Speedtest への自動大量通信は行わず、Ookla は公式アプリ/ブラウザで実機テスト（指示書準拠）。

## 4. Tailscale / VPN 共存

- Tailscale は **wintun ドライバの L3 仮想アダプター**（100.64.0.0/10 等のルート）を使う。ユーザーモードの物理 NIC バインドとは直交しており、**物理 NIC へ明示バインドすればトンネルを迂回して正常に送出できる**。
- 共存方針:
  1. 仮想アダプター（Tailscale/wintun、TAP-Windows、WireGuard、Hyper-V、WSL、VMware、VirtualBox、Docker、Bluetooth PAN、Loopback）は候補から**既定除外**（アダプター description/GUID/InterfaceType で判定）。
  2. 当エンジンはグローバルルート/メトリクスを変更しない（Tailscale の設定を壊さない）。
  3. 経路判断不能な宛先は Windows 標準動作にフォールバック（適用しない）。
  4. VPN キルスイッチ/セキュリティポリシーを迂回しない。
- 検証項目: Tailscale Up 状態で (a) 当エンジンの分散が正常、(b) Tailscale 経由通信（例: `ping <tailscale-ip>`、`tailscale status`）が非干渉であること。

## 5. WFP（将来フェーズ・現時点では着手しない）

- 指示書・スクワッドルールとも「**ユーザーモードで帯域合算を実証する前に WFP ドライバへ進まない**」。
- 将来の調査対象: `FwpsQueryConnectionRedirectState`、ALE Connect/Bind レイヤーでのリダイレクトレコード、Callout ドライバ、ドライバー署名要件（テスト署名/ attestation / EV 認証）。未検証のため本次調査では詳細を確定しない。
- ユーザーモード版（プロキシ＋アプリ別設定）はドライバーなしで独立動作でき、署名不要。これにより Phase 1–4 はドライバーなしで完結する。

## 6. リスク一覧（Phase 0 時点）

| # | リスク | 影響 | 緩和策 |
|---|---|---|---|
| R1 | bind しても送出 NIC が期待と異なる（ルート優先度） | 計測誤認、分散失敗 | `IP_UNICAST_IF` 併用、NIC カウンタで毎テスト検証（スクリプト実装済み） |
| R2 | USB NIC のスリープ/挿抜、ドライバーの省電力 | 接続断復旧の難しさ | `NotifyIpInterfaceChange`＋ヘルスチェック、Phase 4 でフェイルオーバー実装 |
| R3 | ルーターのクライアント別制限・上流帯域不足 | 目標値未達 | 上流帯域を事前確認、ローカル iperf3 サーバーで LAN 内検証を優先 |
| R4 | 同一宛先への複数接続が単一 NIC に偏る（フローアフィニティ） | 分散効果低下 | 複数ポート/複数宛先での検証、負荷分散アルゴリズムの接続先ハッシュ |
| R5 | IPv6 のソース選択が IPv4 と挙動が異なる | IPv6 経路の誤り | IPv4 を主検証、IPv6 は Phase 1 後半で個別検証 |
| R6 | LRO/RSS 等のオフロードが計測を歪める | 実測とカード値の乖離 | カウンタは NIC 値を正とし、アプリケーション転送量との差を記録 |

## 7. 実装メモ（Rev 2: レビュー F4/F5 反映）

### 7.1 IP_UNICAST_IF のバイトオーダ（F4）

- **IPv4 `IP_UNICAST_IF`: interface index はネットワークバイトオーダ（`htonl`）で渡す。** Microsoft 公式ドキュメント（IPPROTO_IP socket options）: 「The input value for setting this option is a 4-byte IPv4 address in network byte order. This DWORD parameter must be an interface index in network byte order. Any IP address in the 0.x.x.x block ... is treated as an interface index.」
- **IPv6 `IPV6_UNICAST_IF`: interface index はホストバイトオーダ。** 公式ドキュメント（IPPROTO_IPV6 socket options）: 「The input value for setting this option is a 4-byte interface index of the desired outgoing interface in **host byte order**.」
- 参照実装: Microsoft ctsTraffic（`ctsConfig.cpp`）、shadowsocks-rust（`// Interface index is in network byte order for IPPROTO_IP.`）。どちらも `htonl(if_index)` で IPv4、そのままの値で IPv6 に渡している。
- 注意: `iperf3 -B` は送信元 IP を決めるだけで `IP_UNICAST_IF` 相当のオプションを持たない。iperf3 ベースの検証（Single/Aggregate）は bind のみ使用的であり、保証は NIC カウンタ検証（Rev 2 で閾値 0.9 に強化）＋pktmon に委ねる。
- **検証スクリプト Rev 3（B1 反映）**: MultiConn モードは自前 C# 実装のため `IP_UNICAST_IF` を適用可能としており、各ソケットで Connect 送出前に `IP_UNICAST_IF`（`IPAddress.HostToNetworkOrder(ifIndex)`）を設定するよう実装した（`SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)31, nbo)`）。これにより T2b/H2b は bind のみの分散ではなく、製品機構（bind＋IP_UNICAST_IF）の検証となる。**ただし実機での送出 NIC 確認（pktmon）は未検証。**
- **製品エンジン実装では bind と併せて `IP_UNICAST_IF` を適用し、pktmon で送出 NIC を実機確認すること（未検証）。**

### 7.2 物理 NIC 判定（F5）

- `Get-NetAdapter` が返す MSFT_NetAdapter クラスには物理性判定プロパティがある（MS 公式クラス仕様）:
  - `Virtual` (boolean): 「Network adapter emulates a physical network card」→ True なら仮想。
  - `ConnectorPresent` (boolean): 物理アダプターなら TRUE。
  - `HardwareInterface` (boolean): 「The interface for the network adapter is provided by a hardware device.」
  - `InterfaceType` (IANA ifType: ethernetCsmacd=6)、`NdisPhysicalMedium`（802.3=14）。
- `PhysicalMediaType -notmatch '802\.3'` による有線判定は、**USB NIC が 802.3 を返さない個体があり、検証対象の USB 2.5GbE を誤除外し得る**ため使わない。検証スクリプト Rev 2 では「`Virtual=True` と名前パターン一致を除外、無線（802.11）のみ既定除外する」方式に変更した。
- 運用ルール: 初回は必ず `-ListOnly` を実行し、Killer E3100G と USB 2.5GbE が候補に入ることを実機で確認してから計測へ進む。

## 8. 実機検証（未実施事項の明示）

本次調査は macOS 環境で実施したため、以下は**未検証**であり、Windows 11 x64 実機での確認が必要（Phase 1 ゲート）:

1. 実機での NIC 検出・候補フィルタの正しさ（Killer E3100G / USB 2.5GbE が正しく選択されるか）
2. `bind` + `IP_UNICAST_IF` による送出 NIC の実測確認（NIC カウンタ増分）
3. 2.5Gbps×2 での帯域合算実測（目標: 実効 4.0–4.7 Gbps、保証値ではない）
4. Tailscale 併存時の非干渉
5. 検証スクリプト `verify-bandwidth.ps1` の実行（本環境に PowerShell 実行環境がないため未実行。Windows 11 で要実行）
