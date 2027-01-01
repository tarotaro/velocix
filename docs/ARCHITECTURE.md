# VELOCIX Network Accelerator — 初期アーキテクチャ案（Rev 2）

作成: opencode-win (Research & QA) / 2026-12-16
Rev 2: Claude 独立レビュー (2026-12-16) の承認・修正点を反映（割当アルゴリズム既定値、flat C ABI、設定の正本とアトミック永続化）。
位置づけ: Phase 0 の成果物案。確定設計ではなく、Codex / Claude のレビューを受けるための提案。要件は VELO-2 指示書に準拠。

## 1. 設計原則（指示書からの要約）

1. **ユーザーモード先行**: WFP ドライバなしで帯域合算を実証する。実証前にドライバーへ進まない。
2. **接続単位の分散**: 単一 TCP 接続の分割はしない。複数接続を NIC 間で分散する。
3. **非破壊**: グローバルなルーティング/メトリクス/DNS 変更は行わない。異常時は Windows 標準動作へ戻す。
4. **VPN 共存**: Tailscale 等を既定除外し、非干渉を検証する。
5. **動的検出**: NIC 名・IP・ifIndex 等をハードコードしない。
6. **計測の誠実性**: リンク速度の加算でなく、NIC カウンタとアプリ転送量で実効値を報告する。

## 2. コンポーネント構成

指示書の構成を踏襲し、依存方向のみ明文化する（下位は上位を知らない）。

```mermaid
flowchart TD
    Desktop["MultiLAN.Desktop (C#/WPF, .NET 10, MVVM)"]
    Service["MultiLAN.Service (C#, .NET 10, Windows Service)"]
    Core["MultiLAN.Core (共有モデル/設定/ログ)"]
    Engine["MultiLAN.NetworkEngine (C++20, Winsock2/IOCP)"]
    Proxy["MultiLAN.Proxy (HTTP CONNECT/SOCKS5/TCP中継)"]
    Bench["MultiLAN.Benchmark (CLI)"]
    Diag["MultiLAN.Diagnostics (CLI)"]
    Wfp["MultiLAN.WfpDriver (Phase 5 以降・未着手)"]

    Desktop -- "Named Pipe (ACL 付き)" --> Service
    Service --> Core
    Service --> Engine
    Service --> Proxy
    Proxy --> Engine
    Bench --> Engine
    Bench --> Core
    Diag --> Core
    Wfp -. "Phase 5: Loopback プロキシへリダイレクト" .-> Proxy
```

- **NetworkEngine**: C++20 静的/共有ライブラリ。Service に埋め込み（in-process）で動作。IOCP ベースの接続管理、NIC バインド、統計。CLI ツール（Benchmark/Diagnostics）も同じライブラリをリンクし、GUI なしで単体検証できるようにする（Phase 1 の CLI ファースト方針）。
  - **公開 API は flat C ABI（`extern "C"`）で定義する**（レビュー回答 1）。ホスティング方式（in-process / 別プロセス）は Phase 4 でクラッシュ分離を判断基準に ADR 化するため、方式変更がエンジンに波及しない設計にする。ネイティブエンジンのアクセス違反は managed プロセスごと巻き込むため、Phase 4 では分離判断が必須。
- **Proxy**: Service 内で動作するユーザーモード中継（127.0.0.1 リスナー）。TLS は透過中継のみ（復号・中間者証明書は行わない）。ループ防止（自身的接続を中継しない）。
- **Service ↔ Desktop**: Named Pipe（JSON メッセージ、ACL で LOCALSERVICE/ Administrators / ログインユーザーに限定）。Service は自動起動・監視・フェイルオーバー・スリープ復帰・USB NIC 挿抜対応。
- **WfpDriver**: Phase 5 以降。署名要件（テスト署名は開発 VM のみ）を満たすまでユーザーモード版を独立動作させる。

## 3. 主要データフロー

### 3.1 NIC 検出と候補選定（Core: AdapterInventory）

1. `GetAdaptersAddresses`（GAA フラグ: ゲートウェイ/プレフィックス/アナスタス）＋ `Get-NetAdapter` 相当情報（リンク速度、PhysicalMediaType）を列挙。
2. `NotifyIpInterfaceChange` / `NotifyUnicastIpAddressChange` で変更を監視し、差分更新。
3. 候補フィルタ（既定）:
   - 除外: 仮想/VPN アダプター（description・GUID・InterfaceType で Tailscale/wintun、TAP-Windows、WireGuard、Hyper-V、WSL、VMware、VirtualBox、Docker、Bluetooth PAN、Loopback を判定）、リンク Down、物理 NIC 以外。
   - 含む: 物理 Ethernet（既定）。Wi-Fi は設定で任意選択（既定は有線優先）。
   - 各候補に: ifIndex/LUID/GUID、MAC、IPv4/IPv6、サブネット、ゲートウェイ、DNS、リンク速度、メトリクス、送受信カウンタ、MTU、USB/PCIe 種別を保持。
4. 同一サブネット/同一ゲートウェイの重複検出を行い、ユーザーに警告（経路のあいまいさの警告）。

### 3.2 接続の NIC 割当（Engine: ConnectionPlanner）

- 方式（設定可能）: Round Robin / Weighted Round Robin / Least Connections / Adaptive Bandwidth Balancing。
- **M1–M2 の既定は決定論的な方式（リンク速度による WRR または Least Connections）とする**（レビュー回答 3）。Adaptive は opt-in。理由: Adaptive の EWMA＋ヒステリシスは M1 で要求される「再現可能な」合算実証にばらつきを持ち込むため。Adaptive を有効化するには、[0,1] 正規化込みのスコア関数（各項の符号・単調性の定義）を M1 実測データでフィッティングし ADR 化することが前提。
- Adaptive 入力（opt-in 時）: 直近速度（EWMA）、リンク速度、RTT、失敗率、接続数、利用可能帯域。ヒステリシス付きで NIC の入れ替りを防止。
- 固定則: **確立済み TCP は原則同一 NIC に固定**（再接続時のみ再割当）。異常 NIC は新規接続を他 NIC へ、復旧後はヘルスチェック通過で再参加。
- バインド手順（接続ごと）:
  1. 割当 NIC のローカル IPv4/IPv6 を `bind()` で確定。
  2. IPv4 は `IP_UNICAST_IF`、IPv6 は `IPV6_UNICAST_IF` で送出 IF を明示（デフォルトルート依存を回避）。
  3. 接続は `ConnectEx`（overlapped）＋IOCP。
  4. 接続直後にNICカウンタ増分をサンプリングし、想定 NIC での送出を確認（計測モードでは必須、通常モードはサンプリング間引き）。

### 3.3 統計と報告

- 接続単位: バイト数、RTT、再送、失敗、割当 NIC。
- NIC 単位: `GetIfEntry2`/`Get-NetAdapterStatistics` 相当のカウンタ差分。仮想 NIC の二重計上をしない。
- 集計: 合計/最大/平均、リンク速度比（実効/リンク）。構造化ログ（JSON）＋ローテーション。CSV/JSON 出力（Benchmark）。

### 3.4 フェイルオーバーと復旧

- ヘルスチェック: 接続失敗率・タイムアウト・NIC リンク状態。
- NIC 異常検出 → 新規接続を他 NIC へ再割当（既存接続は切断しない。切断が必要な場合はユーザー通知）。
- スリープ復帰・USB NIC 挿抜 → 通知イベントで再検出→再参加（ヒステリシス）。
- プロキシ/エンジン異常終了 → Service が再起動し、設定を復元。緊急停止機能（GUI/トレイ）で即座に Windows 標準動作へ戻す。

## 4. セキュリティと権限

- Service: 既定アカウント（LocalService 候補）＋最小権限。NIC 情報の読み取りは管理者権限不要な API が中心（WFP 導入時のみ管理者/SYSTEM が必要）。
- Named Pipe: ACL 限定、メッセージのスキーマ検証。
- TLS 非復号、資格情報非保存、Defender/Firewall/Secure Boot/メモリ整合性の無効化は行わない。
- ドライバー（Phase 5+）: 正式署名要件に従う。署名なしなら開発 VM まで。

## 5. 設定モデル（概要）

- **正本は Service**（レビュー回答 2）。Desktop は表示・編集のみで、ProgramData を直接書かない（権限・SSOT の両面）。
- 変更フロー: Desktop → Named Pipe → Service → **アトミック永続化（temp ファイルへ書いてから rename）** → 全クライアントへ通知、の一方向に統一。
- スキーマ version＋楽観的ロック（同時編集・手編集での破損防止）。
- グローバル: 有効/無効、分散方式、対象 NIC（自動/手動）、Wi-Fi 使用、例外アプリ。
- アプリ別: 自動 / 特定 NIC 固定 / 除外 / Windows 標準（Phase 3 で GUI、Phase 5 以降で WFP 透過）。アプリ別設定のキー（実行ファイルパス）の同定安定性は Phase 3 で検討。
- 保存: JSON（`ProgramData` 配下、マシングローバル＋ユーザー設定分離）。変更は監査ログ。
- **現状（VELO-103）**: アプリ別設定（自動 / 特定 NIC / 除外）をサービスが保存し、GUI が `apps.rules` /
  `apps.rules.set` で編集する。「Windows 標準」は「除外」と同じ経路のため、1 つにまとめた。キーは正規化した
  実行ファイルのフルパス。変更は `status.appRulesRevision` でほかの画面に伝わる。**通信への適用は未実装**。
  更新間隔とミニモニターは表示だけの設定なので、GUI がユーザーごとに保存する。
- **現状（VELO-294）**: グローバル設定のうち分散方式をサービスが `engine-strategy.json` に保存する
  （`engine.strategy` / `engine.strategy.set`。同意必須・スキーマ version・楽観的ロック・temp + rename）。
  ファイルはサービス起動時に一度だけ読み、変更は次回の起動から使う。優先順位は 保存した選択 →
  `appsettings.json` の `Engine:Strategy` → LeastConnections。GUI は使用中の方式と次回起動時の方式を分けて表示し、
  確認のうえ保存する（VELO-295）。IPC の `revision` は「サービス起動ごとの識別子 + ファイルの `revision`」で、
  再起動前に読んだ値での保存は `Conflict` になる（VELO-296）。ほかのグローバル設定の永続化は未実装。

## 6. 未確定事項の状況（Rev 2: レビュー回答を反映）

**解決済み（Claude 独立レビュー 2026-12-16）:**

1. NetworkEngine のホスティング: Phase 1–2 は CLI 直リンク（静的 lib/DLL）として承認。in-process / 別プロセスの本当の論点は Service が登場する Phase 4 であり、**クラッシュ分離を判断基準に Phase 4 の ADR で決定**する。それまで公開 API は flat C ABI で定義し、ホスティング方式変更の波及を防止（§2 反映済み）。
2. 設定の正本: Service 正本・Desktop は表示編集のみで妥当。アトミック永続化（temp＋rename）とスキーマ version＋楽観的ロックを補強として採用（§5 反映済み）。
3. Adaptive の重み初期値: 数値ではなく機構の問題（[0,1] 正規化なしの加重和は無意味、スコア関数の符号未定義）。**M1–M2 の既定を決定論的方式（WRR/Least Connections）に変更し、Adaptive は opt-in**（§3.2 反映済み）。重みは M1 実測データでフィッティングし ADR 化。

**残る未確定事項:**

- Benchmark の測定対象サーバー: LAN 内 iperf3 サーバーを第一候補（指示書準拠・M1 では 10GbE サーバー必須）。ユーザーが許可したサーバーのみ。
- エンジン公開 API の flat C ABI 詳細（関数群の定義は Phase 1 実装時に Claude と協議）。
