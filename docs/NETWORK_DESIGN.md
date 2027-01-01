# VELOCIX ネットワーク設計（参照整理）

作成: Qwen4-mac (Multica) / 2026-12-22 (VELO-76)

位置づけ: 本書は VELOCIX のユーザーモード通信設計の**参照整理文書**である。設計・境界の
**正本は `docs/ARCHITECTURE.md`（Rev 2）+ `docs/adr/`（0001〜0017）に分散**しており、本書は
それらと `docs/VALIDATION_PLAN.md` / `docs/ACCEPTANCE_RUNBOOK.md` への参照と「現時点の境界」を
一か所に整理したものにすぎない。**本書は設計・受入状態を独自に再判定しない**（状態の正本は
`docs/ACCEPTANCE_RUNBOOK.md` §0.1 + `DEVELOPMENT_STATUS.md`）。正本文書と食い違う場合は
正本文書を優先する。

## 1. 設計原則（`docs/ARCHITECTURE.md` §1 の要約）

1. **ユーザーモード先行**: WFP ドライバなしで帯域合算を実証する。実証前にドライバーへ進まない。
2. **接続単位の分散**: 単一 TCP 接続の分割はしない。複数接続を NIC 間で分散する。
3. **非破壊**: グローバルなルーティング/メトリクス/DNS 変更は行わない。異常時は Windows 標準動作へ戻す。
4. **VPN 共存**: Tailscale 等を既定除外し、非干渉を検証する。
5. **動的検出**: NIC 名・IP・ifIndex 等をハードコードしない。
6. **計測の誠実性**: リンク速度の加算でなく、NIC カウンタとアプリ転送量で実効値を報告する。

## 2. 正本への参照一覧

| 内容 | 正本 |
|---|---|
| コンポーネント構成・依存方向・データフロー | `docs/ARCHITECTURE.md` §2〜§3 |
| NIC 指定送出の方式と実機受入ゲート | `docs/adr/0002-usermode-connection-distribution.md` |
| 非同期接続エンジン（IOCP・キャンセル契約） | `docs/adr/0003-async-connection-engine.md` |
| サービスホストと IPC | `docs/adr/0004-service-host-and-ipc.md` |
| フォワードプロキシ中継 / TCP 中継リッスン | `docs/adr/0005-usermode-proxy-relay.md` / `docs/adr/0006-usermode-tcp-relay-listener.md` |
| Adaptive 分散（opt-in の根拠） | `docs/adr/0007-adaptive-bandwidth-balancing.md` |
| NIC 健康状態と安全な再参加 | `docs/adr/0008-nic-health-state-and-rejoin.md` |
| 主機能: ローカルブラウザプロキシ | `docs/adr/0010-local-browser-proxy.md` + `docs/BROWSER_PROXY.md` |
| サービス常駐プロキシの制御 | `docs/adr/0011-service-hosted-proxy-control.md` |
| イベント駆動再検出 + 統計保持 | `docs/adr/0015-event-driven-redetection-and-statistics-preservation.md` |
| 電源復帰信号 | `docs/adr/0016-power-resume-signal-and-immediate-nic-redetection.md` |
| UDP seam / UDP relay / QUIC 非採用 | `docs/adr/0013` / `docs/adr/0014` / `docs/adr/0009` |
| API・制約の調査結果（バイトオーダー等） | `docs/PHASE0_FINDINGS.md` |
| M1 定量ゲート・テストマトリクス | `docs/VALIDATION_PLAN.md` §3.2/§3.3 |
| 実機受入ゲートの手順と状態 | `docs/ACCEPTANCE_RUNBOOK.md` |

## 3. 実装上の構成（`MultiLAN.sln`・11 プロジェクト）

設計（`docs/ARCHITECTURE.md` §2 の初期案）からの進化は `README.md`「現在の到達点」と
`DEVELOPMENT_STATUS.md`「フェーズ進捗」が正本。実体は:

| プロジェクト | 役割（ネットワーク関連） |
|---|---|
| `src/MultiLAN.Core` | 動的 NIC 検出 + フィルタ（`Detection`）、NIC 指定 TCP（`Net`・bind + `IP_UNICAST_IF`）、分散プランナー/Adaptive（`Balancing`）、接続エンジン（`Engine`）、NIC 健康状態（`Health`）、IPC 契約（`Ipc`）、WFP ポリシー seam（`Wfp`・`docs/DRIVER_DESIGN.md`）、UDP seam（`Net/Datagram`）、出力（`Output`） |
| `src/MultiLAN.Cli` | 診断 CLI（`list` / `benchmark` / `transfer` / `relay` / `relay-udp` / `proxy` / `sink` / `source`） |
| `src/MultiLAN.Service` | サービスホスト + IPC サーバー + 常駐ローカルプロキシ（`--console` でも同一ロジック） |
| `src/MultiLAN.Presentation` / `src/MultiLAN.Desktop` | MVVM 層 + WPF シェル（IPC クライアント経由でサービスに接続） |
| `src/MultiLAN.Wfp.Windows` | FWPM ユーザーモード arm/teardown の Windows ゲート（現状 WFP オジェクトを一切登録しない） |

## 4. NIC 検出と候補選定（`docs/ARCHITECTURE.md` §3.1）

- `GetAdaptersAddresses` 系 API + .NET `System.Net.NetworkInformation` で動的検出。
  NIC 名・IP・ifIndex のハードコードはしない（REQUIREMENTS §2）。
- 既定除外: 仮想/VPN アダプター（Tailscale/wintun、TAP-Windows、WireGuard、Hyper-V、WSL、
  VMware、VirtualBox、Docker、Bluetooth PAN、Loopback 等）・リンク Down・非物理 NIC。
  Wi-Fi は既定除外（オプトイン可）。物理判定は MSFT_NetAdapter の
  `Virtual`/`ConnectorPresent`/`HardwareInterface` を主、文字列一致は補助
  （`docs/PHASE0_FINDINGS.md` §7.2 — USB NIC が 802.3 を返さない個体があるため
  `PhysicalMediaType` の有線フィルタは使わない）。
- 変更監視: `NotifyIpInterfaceChange` / `NotifyUnicastIpAddressChange` のイベント駆動即時再検出
  （`docs/adr/0015`）+ 電源復帰信号（`docs/adr/0016`）+ 周期再検出（既定 30 秒・フォールバックとして常設）。
- 実機での検出・フィルタの正しさは PASS（2026-12-18・物理候補 2 本 — `DEVELOPMENT_STATUS.md`
  「実機受入ゲート」1 項）。OS イベントの**実発火・即時検知の実測は未検証**
  （`docs/ACCEPTANCE_RUNBOOK.md` §9.2/§10）。

- **エラー・破棄カウンター（VELO-117）**: `multilan list` の JSON / CSV に、OS が公開する NIC 別の累積値
  `ReceiveErrors` / `ReceiveDiscards` / `TransmitErrors` / `TransmitDiscards` を出す。
  取得元は `NetworkInterface.GetIPStatistics()`（Windows では `GetIfEntry2`・昇格不要）。
  - 起動やドライバーのリセットからの累積であり、速度や差分ではない。
  - 取得できない値は JSON で `null`、CSV で空欄。`0` は実測ゼロだけを表す。
  - 値ごとに独立して読む。失敗しても、列挙・候補判定・NIC 選択と他の NIC の値には影響しない。
  - macOS は送信破棄を公開しないため、常に `null` になる。
  - 既存のフィールドと列順は変えず、CSV の 4 列は末尾に追加した。表形式の出力は変更なし。

- **送受信パケット数（VELO-127）**: `multilan list` の JSON / CSV に、NIC 別の累積値
  `ReceivePackets` / `TransmitPackets`（unicast + non-unicast の合計）を出す。取得元はエラー・破棄カウンター
  と同じ `NetworkInterface.GetIPStatistics()`（Windows では `GetIfEntry2`・昇格不要）。
  - 起動やドライバーのリセットからの累積であり、速度や差分ではない。範囲は方向ごとの
    unicast と non-unicast の合計（受信 / 送信それぞれ）。
  - unicast / non-unicast のどちらかでも取得不能・負値・Int64 を超える合計の場合は、その**方向だけ**
    JSON で `null`、CSV で空欄。`0` は実測ゼロだけを表す。
  - 方向・NIC ごとに独立して読む。失敗しても、列挙・候補判定・NIC 選択と他の NIC・方向の値には影響しない。
  - 既存のフィールドと列順は変えず、CSV の 2 列は末尾に追加した。表形式の出力は変更なし。

- **送受信バイト数（VELO-312）**: `multilan list` の JSON / CSV に、NIC 別の累積値
  `ReceiveBytes` / `TransmitBytes` を出す。取得元はエラー・破棄カウンター・パケット数と同じ
  `NetworkInterface.GetIPStatistics()`（Windows では `GetIfEntry2`・昇格不要）。
  - 起動やドライバーのリセットからの累積であり、速度や差分ではない。範囲は方向ごとの
    受信バイト数と送信バイト数（それぞれ）。
  - 取得できない・負値の場合は、その**方向だけ** JSON で `null`、CSV で空欄。`0` は実測ゼロだけを表す。
  - 方向・NIC ごとに独立して読む。失敗しても、列挙・候補判定・NIC 選択と他の NIC・方向の値には影響しない。
  - 既存のフィールドと列順は変えず、CSV の 2 列は末尾に追加した。表形式の出力は変更なし。

- **ハードウェアインターフェースフラグ（VELO-314）**: `multilan list` の JSON / CSV に、NIC 別の
  物理ハードウェア裏付けフラグ `HardwareInterface` を出す。取得元は `GetIfEntry2` の
  `MIB_IF_ROW2.HardwareInterface`（Windows・昇格不要）で、エラーカウンターと同じインターフェース
  インデックスを使う。**診断と表示専用** — ダッシュボードの「検出した物理有線 LAN 数」は `false` の
  NIC を除く（VELO-315）。候補判定・仮想判定・NIC 選択には使わない（仮想判定の正本は
  MSFT_NetAdapter の `Virtual` / `ConnectorPresent` / `HardwareInterface` のまま）。
  - OS の報告する `true`（物理ハードウェア）・`false`（非ハードウェア）・取得不能を区別する。
    取得できない場合（非 Windows・読み取り失敗・インターフェース番号なし）は JSON で `null`、
    CSV で空欄。
  - NIC ごとに独立して読む。失敗しても、その値だけが欠測になり、列挙・候補判定・NIC 選択には
    影響しない。
  - 既存のフィールドと列順は変えず、CSV の 1 列は末尾に追加した。表形式の出力は変更なし。

- **検出した物理有線 LAN 数（VELO-316）**: ダッシュボードの表示専用。上の番号による読み取りでは、フィルター項目や
  `NotPresent` の NIC の値を取得できない。Presentation の `WindowsAdapterHardware` が、NIC の GUID で別に読む（昇格不要）。
  CLI の `HardwareInterface`、候補判定、NIC 選択には使わない。
  - **フィルター**: `MIB_IF_ROW2.FilterInterface` が立つ項目を除く。表示名は見ない。
  - **非ハードウェア**: `HardwareInterface` が立たない項目を除く（カーネルデバッガーなど）。
  - **取り外した NIC**: `NotPresent` かつハードウェアの NIC だけ、PC に現存する PnP ネットワークデバイス（構成マネージャー API）と
    `NetCfgInstanceId`（`CM_Open_DevNode_Key` で開くソフトウェアキーの値）で照合し、該当がなければ除く。無効化したデバイスやドライバーに異常があるデバイスは「現存」として扱う。
  - **ケーブル未接続・IP 未割当**: `NotPresent` でなければ、現存の照合をせずに数える。
  - **不明**: 読み取りに失敗した場合や、現存デバイスを 1 つでも特定できず照合が不完全な場合は数える。実在する NIC を
    隠すより、多く数えるほうを選ぶ。現存の照合だけが失敗したときは、取得済みの 2 つのフラグをそのまま使う。

## 5. NIC 固定送出（`docs/adr/0002`・`docs/PHASE0_FINDINGS.md` §7.1）

- **`bind`（送信元 IP）+ `IP_UNICAST_IF`/`IPV6_UNICAST_IF`（送出 IF）の併用**が基本。
  bind 単独は送出 NIC を保証しない（同一サブネット複数 NIC・VPN 併存時に期待と異なる IF から
  送出され得る — R1）。グローバルルーティング/メトリクスは変更しない。
- バイトオーダー: IPv4 `IP_UNICAST_IF` は ifIndex を**ネットワークバイトオーダ**、
  IPv6 `IPV6_UNICAST_IF` は**ホストバイトオーダ**で渡す（MS 公式ドキュメント + 参照実装で確認 —
  `docs/PHASE0_FINDINGS.md` §7.1・F4）。
- 送出 NIC の確定は bind だけで判断せず、**NIC カウンタ増分（>= 0.9 x アプリ転送量）+
  必要に応じ pktmon** で検証する（`docs/VALIDATION_PLAN.md` §0.3）。upload 方向は実機で
  二系統カウンタ + pktmon により確認済み（PASS — 範囲は upload・CLI 受入経路のみ）。
- macOS 上では `IP_UNICAST_IF` が拒否されフォールバックする（想定動作・実機ゲートで確定確認）。

## 6. 負荷分散方式（`docs/ARCHITECTURE.md` §3.2・`docs/adr/0007`）

| 方式 | 内容 | 既定か |
|---|---|---|
| `rr` | ラウンドロビン | **CLI 各サブコマンドの既定**（`ParseStrategy` のフォールバック・`README.md`） |
| `weighted` | リンク速度加重 | — |
| `leastconn` | 最少接続数 | エンジンオプション未指定時の既定（`EngineOptions.Strategy` = LeastConnections・Service 経路）。M1〜M2 では決定論的方式を既定とする方針（`docs/ROADMAP.md` M2・Rev 2 レビュー反映） |
| `adaptive` | ランタイム観測（EWMA 速度・接続レイテンシ・失敗率）による分散・ヒステリシス付き | **opt-in**（`transfer`/`relay` 限定。静的プランナーの `benchmark` は拒否） |

サービスでは、利用者が 4 方式から明示的に選んで保存できる（VELO-294・`docs/USER_MANUAL.md` §5.9）。次回の
サービス起動から使われ、起動中のエンジンは作り直さない。保存がなければ `EngineOptions.Strategy` の値を使う。

固定則: **確立済み TCP は同一 NIC に固定**（再接続時のみ再割当）。異常 NIC は新規接続を他 NIC へ、
復旧後はヘルスチェック通過で再参加（`docs/adr/0008`）。Adaptive の重みは M1 実測データでの
フィッティング + ADR 化が前提（`docs/ARCHITECTURE.md` §6 — 未確定事項のまま）。

## 7. プロキシと中継（`docs/adr/0005`/`0006`/`0010`/`0011`）

- **ローカルブラウザプロキシ（主機能）**: `127.0.0.1:18080`（loopback 専用・構築時に外部 bind を拒否）で
  SOCKS5（no-auth・CONNECT のみ）/ HTTP CONNECT / 平文 HTTP を自動判別。宛先ごとに
  `DestinationPolicy` で Accelerate / Direct / Reject を決める（fail-safe）。
  LAN / loopback / Tailscale（100.64/10・fd7a:115c:a1e0::/48・`*.ts.net`）/ VPN 経路 /
  IPv6（現状 NIC 固定は IPv4 のみ）/ リンクローカル / マルチキャストは**直接接続**。
  TLS は不透明中継（復号しない）。ループ防止（自身のリッスンポートへの接続は Reject）。
- **フォワードプロキシ中継**（発信側・`--proxy http|socks5`）と **TCP 中継リッスン**（`relay`・
  既定 loopback 限定）は診断・開発用の経路。
- **UDP relay**（`relay-udp`・`docs/adr/0014`）は loopback 既定の診断用。QUIC は非採用
  （`docs/adr/0009` — egress 保証が弱く合算に寄与しない）。
- サービス常駐プロキシの制御は IPC の `proxy.start` / `proxy.stop`（同意必須・`docs/adr/0011`）。

## 8. 統計と報告（`docs/ARCHITECTURE.md` §3.3）

- 接続単位: バイト数・接続レイテンシ・TCP RTT・失敗・割当 NIC。NIC 単位: OS カウンタ差分。
- 仮想 NIC の二重計上はしない。リンク速度の単純加算は行わない。
- エンジン再構築またぎの統計は累積保持（`EngineStatisticsAccumulator`・`docs/adr/0015`・
  ライブゲージは current engine のみ）。
- **TCP RTT（VELO-102）**: OS の TCP スタックが測った値を `SIO_TCP_INFO`（`TCP_INFO_v0.RttUs`・
  Windows 10 1703 以降・昇格不要）で読む。接続レイテンシ（connect 開始〜確立の経過時間）とは別の値で、
  フィールドも分ける（`AverageTcpRtt` / `TcpRttSamples`）。
  - 読み取りは確立直後・統計スナップショット時・切断直前。1 接続は最新値 1 つだけを平均に入れるため、
    `TcpRttSamples` は RTT を測れた接続の数になる。エンジン再構築をまたぐ平均は接続数で重み付けする。
  - 未対応 OS・未接続・取得失敗・未計測（0 または全ビット 1）は null。0 や接続レイテンシで代用しない。
    一度測れた接続で後の取得に失敗した場合は、最後の実測値を残す。
  - 取得失敗は通信にも NIC 選択にも影響しない。Adaptive の入力は従来どおり接続レイテンシ。
  - フォワードプロキシ経由の接続では、プロキシまでの RTT になる。
  - **Windows 実機・物理 NIC ごとの値は未検証**（`docs/ACCEPTANCE_RUNBOOK.md` §0.1）。

## 9. フェイルオーバーと復旧（`docs/ARCHITECTURE.md` §3.4）

- 接続失敗時の NIC 横断リトライ（`MaxConnectAttempts >= NIC 数`）、全 NIC 失敗時の
  `fallback-direct`（`--no-fallback` で無効化）。
- NIC 抜去・IP 変更時は健全 NIC へ自動フェイルオーバー（確立済みソケットは独立に扱う）。
- スリープ復帰 / USB NIC 挿抜はイベント駆動の即時再検出 + 周期再検出フォールバックで拾う。
- プロキシ停止時はリスナーを解放し、クライアントは通常通信へ戻る（Windows 設定は元から不変のため
  「復元」対象がない — `docs/RELEASE_AND_INSTALL.md` §5）。

## 10. 現時点の境界（honest boundaries — 再判定しない）

以下は**現在の設計境界**であり、受入状態の正本は `docs/ACCEPTANCE_RUNBOOK.md` §0.1:

1. NIC 固定は **IPv4 のみ**。IPv6 宛先は安全側の Direct（`DestinationPolicyOptions.AccelerateIPv6`
   既定 false — `docs/BROWSER_PROXY.md` §5.1）。`IP_UNICAST_IF` の IPv6 実効性は実機未検証。
2. プロキシのバインドは**起動時スナップショット**。NIC の新しい IP の動的取込には再起動が必要
   （`docs/BROWSER_PROXY.md` §5.2）。
3. 確立済み接続の NIC 移動はしない（再接続時のみ再割当）。
4. WFP 透過リダイレクトは**設計境界 + managed コードのみ**（`docs/DRIVER_DESIGN.md`）。
   実トラフィックは誘導されない。
5. UDP/QUIC: UDP seam + relay はコードレベル（実機未検証・診断用）。QUIC 非採用。
6. 帯域合算の**正本定量ゲート（iperf3 経路）は 2026-12-22 に実施済み** —
   定量中核 4 項目（合算比・CoV・run 完了・送出検証）は upload/download 両方向 PASS・
   upload 4.746 Gbps・2.000x / download 4.744 Gbps・1.999x（当日は 15秒×3回）。
   マトリクス定義の 30秒×5回反復は **2026-12-31 に両方向で実施済み（定量中核 PASS —
   upload 4.731 Gbps・1.993x・CoV 0.0070 / download 4.742 Gbps・1.998x・CoV 0.0002 —
   `docs/ACCEPTANCE_RUNBOOK.md` 付録H.6）** だが、9 条件は **PARTIAL のまま**
   （T2b/T7 は未実施 — 付録F.2）。
   download 方向は検証済み（定量中核）。**ブラウザ・一般通信の 2.5Gbps 超の合計帯域
   向上実証は依然 BLOCKED**（測定先未確保）。upload・CLI 受入経路の PASS と
   混同しないこと（`docs/ACCEPTANCE_RUNBOOK.md` §0.3）。

## 11. 検証への参照

- M1 定量ゲート 9 条件・テストマトリクス T1〜T7: `docs/VALIDATION_PLAN.md` §3.2/§3.3。
- 実行手順・権限・エビデンス・判定: `docs/ACCEPTANCE_RUNBOOK.md`。
- 性能目標と測定結果の整理: `docs/PERFORMANCE.md`。
- テストの全体像: `docs/TEST_PLAN.md`。