# DEVELOPMENT_STATUS

最終更新: 2026-12-17 / Claude（VELO-6: Phase 3 WPF ダッシュボード基盤）

## フェーズ進捗

| Phase | 内容 | 状態 |
|---|---|---|
| 0 | API/制約調査 | 調査済み（別ブランチ PR #1 の `docs/PHASE0_FINDINGS.md` に集約。要点は本リポジトリの ADR にも反映） |
| 1 | CLI: NIC 検出 / NIC 指定 TCP / 複数 NIC 分散 / JSON・CSV 出力 / テスト | **実装・ビルド・テスト済み（コードレベル）。実機帯域合算は未検証** |
| 2 | IOCP 通信エンジン, HTTP CONNECT/SOCKS5, 4 分散方式, 障害検知 | **部分実装（コードレベル）**: ユーザーモード非同期接続エンジン（`ConnectionEngine`）+ 接続統計 + CLI `transfer`（VELO-5）。プロキシ（HTTP CONNECT/SOCKS5/TCP 中継）と Adaptive 分散方式は未着手 |
| 3 | WPF GUI | **部分実装（コードレベル）**: WPF ダッシュボード最小基盤（MVVM）+ クロスプラットフォーム Presentation 層 + 単体テスト（VELO-6）。Service 接続は unavailable 状態のみ（Phase 4 未実装）、実測帯域表示なし。Windows 実機での GUI 実行は未検証 |
| 4 | Windows Service | 未着手 |
| 5 | WFP TCP 透過制御 | 未着手（ユーザーモードでの帯域合算実証が前提条件） |
| 6 | UDP/QUIC | 未着手 |
| 7 | プロファイリング/長時間/復旧/Tailscale/Speedtest | 未着手 |
| 8 | Release/MSI/マニュアル | 未着手 |

## Phase 1 実装済み（検証済み＝コードレベル）

- 動的アダプター検出（`System.Net.NetworkInformation`）: 名前/IP/ifIndex をハードコードせず、
  状態・種別・リンク速度・MTU・MAC・ユニキャスト/ゲートウェイ/DNS を取得。
- 仮想/VPN/トンネル/無線の除外ポリシー（`AdapterFilter`、純粋関数・ユニットテスト可能）。
  Tailscale/wintun/TAP-Windows/WireGuard/Hyper-V/WSL/VMware/VirtualBox/Docker/Bluetooth/Loopback
  等を名前・種別で既定除外。無線は既定除外（オプトイン可）。USB NIC を誤除外しない。
- NIC 指定 TCP（`NicBoundConnector`）: ソース IP への `bind` に加え `IP_UNICAST_IF`
  （IPv4 はネットワークバイトオーダ）/`IPV6_UNICAST_IF`（IPv6 はホストバイトオーダ）を
  Connect 前に適用。非対応環境では例外を投げずフォールバック。
- 接続分散（`ConnectionPlanner`）: RoundRobin / WeightedByLinkSpeed / LeastConnections。
- ベンチマークエンジン（`MultiNicBenchmark`）+ 自己完結 TCP シンク。
- JSON/CSV 出力（`OutputFormatter`、RFC4180 クォート）。
- CLI `list` / `benchmark` / `sink`。

### 検証ログ（この環境 = macOS / .NET 7 SDK）

- `dotnet build MultiLAN.sln -c Release` → 成功（警告 0 / エラー 0）。
- `dotnet test MultiLAN.sln -c Release` → **34 件すべて合格**。
  - フィルタ分類、`IP_UNICAST_IF` バイトオーダ、分散プランナー、JSON/CSV、
    ループバック実データ転送＋集計を網羅。
- CLI 実行: `list`（実環境のアダプターを検出）、`sink` + `benchmark`（ループバック相当で
  実データ転送・per-NIC 集計を確認、JSON/CSV 出力）。

> macOS 上では `IP_UNICAST_IF` が拒否されフォールバック（`unicastIF=no`）する。これは想定動作。
> Windows 実機での送出 NIC 確定確認が受入条件（下記）。

## Phase 2 実装済み（VELO-5・検証済み＝コードレベル）

設計の根拠は `docs/adr/0003-async-connection-engine.md`。

- ユーザーモード非同期接続エンジン（`MultiLAN.Core.Engine`、.NET 非同期ソケット API = Windows 上で IOCP）:
  - `ConnectionEngine`: Phase 1 の `ConnectionPlanner`（RR/Weighted の決定論的スロット）と
    `NicBoundConnector`（bind + `IP_UNICAST_IF`、新設 `INicBoundConnector` Seam 経由）を再利用。
    Least Connections はアクティブ接続数に基づく動的選択。
  - キャンセル可能な open と接続失敗時のリトライ（`MaxConnectAttempts`、別 NIC 優先・全 NIC 試行後は
    サイクル・呼び出し側キャンセルは即終了）。確立済み接続の途中 NIC 移動は行わない。
  - `EngineConnection`: `SendAsync`/`ReceiveAsync`（キャンセル対応、任意の操作タイムアウト）。
    送受信中のキャンセル/タイムアウトで接続を終端（overlapped 操作後のソケット状態は信頼しない）。
  - 構造化統計 `ConnectionStatistics`（計画/確立 NIC、開始・終了、送受信バイト、失敗理由、試行回数、
    接続レイテンシ、`IP_UNICAST_IF` 適用可否）と `ConnectionEngine.Snapshot()` の NIC 単位・合計集計。
  - CLI `multilan transfer`（エンジン経由の NIC 分散送信 + 統計の表/JSON/CSV 出力）。
- 付随修正: `MultiNicBenchmark` で所要時間期限が送受信中に cancelled された場合、累積バイト数が
  破棄されていたバグを修正（finally で記録）。Phase 1 のループバックテストが負荷下で
  フレークしていた原因（全接続が期限際に中断され `TotalBytesSent=0` になる）。
- テスト（新規 28 件）: スクリプト化コネクタによる選択（RR/Weighted/LeastConn）・接続失敗時の別 NIC
  リトライ・タイムアウト・キャンセル（open 前/open 中/送受信中）・統計集計の単体テスト +
  ループバック実ソケットの転送・エコー往復・受信キャンセル/操作タイムアウトの結合テスト。
- 独立レビュー（Codex）指摘の修正:
  - `transfer --bytes N` が指定バイト数を超えて送信していたバグを修正（最終チャンクを残りサイズに
    制限する `EngineConnection.SendUpToAsync` を追加。1/65535/65536/65537 の境界テスト付き）。
  - `MultiNicBenchmark` が呼び出し側キャンセルと内部 duration 到達を区別するようにした:
    外部キャンセルは `OperationCanceledException` を伝播、duration 到達だけを正常な部分結果として扱う。
  - duration の期限が接続確立にも適用されるようにした（`ConnectAsync` に deadline token をリンク）。
    接続待ちにより実行時間が duration を超過しない。
  - `OpenManyAsync` はバッチがキャンセル/失敗した場合に確立済み接続を後始末してから例外を伝播する。
  - 回帰テスト: Close と送受信中のキャンセル/タイムアウトの競合（close との競合）、OpenManyAsync
    キャンセル後の後始末、ベンチマークの外部キャンセル伝播・duration 正常終了・ハング接続の期限打ち切り。

### 検証ログ（この環境 = macOS / .NET 10 SDK 10.0.405）

- `dotnet build MultiLAN.sln -c Release` → 成功（警告 0 / エラー 0）。
- `dotnet test MultiLAN.sln -c Release` → **62 件すべて合格**（Phase 1 の 34 件を含む。
  レビュー修正後の再検証でも 5 回連続実行で不安定性なし。修正前の
  `Benchmark_RunsAndReportsPerConnectionTransfer_OverLoopback` は origin/main でも
  5 回中 1 回失敗する既存のフレークだった）。
- CLI 実行: `list`（実環境のアダプターを検出）、`sink` + `transfer`（実 NIC バインディングで
  ループバック宛てに実データ転送 + per-NIC 統計・JSON 出力を確認。レビュー修正後は
  `transfer --bytes 65537` がちょうど 65537 バイト送信されることを JSON で再確認）。
- Windows CI（windows-latest）での restore/build/test は PR の CI run で確認すること。

> RTT サンプリング（TCP_INFO）は Windows 依存のため未実装。統計のレイテンシは接続レイテンシ
> （connect 開始〜確立）のみ。エンジンでの送出 NIC 実測・帯域合算は実機受入ゲート（ADR 0002）が未達。

## Phase 3 実装済み（VELO-6・検証済み＝コードレベル）

Windows 11 向け WPF ダッシュボードの最小基盤。後続の Service 接続（Phase 4）と実測表示へ
拡張できる構造を用意する。WFP・透過リダイレクト・管理者権限・ネットワーク設定変更は対象外。

- プロジェクト構成（いずれも .NET 10）:
  - `src/MultiLAN.Presentation`（`net10.0`・**WPF 非依存のクロスプラットフォーム ライブラリ**）:
    MVVM のビューモデル・サービス接続抽象・NIC インベントリ・ローカライズ・表示整形を集約。
    `INotifyPropertyChanged`/`ICommand` は基本フレームワーク（System.ObjectModel）由来で WPF に
    依存しないため、ビューモデルと変換ロジックを **どの OS でもユニットテスト可能**。
  - `src/MultiLAN.Desktop`（`net10.0-windows`・`UseWPF`）: XAML ビュー・テーマ・コンバーター・
    起動時配線のみの薄い WPF シェル。`EnableWindowsTargeting=true` により非 Windows CI でも
    **ビルド（参照アセンブリのみ）は可能**だが、**実行は Windows のみ**。
  - `tests/MultiLAN.Presentation.Tests`（`net10.0`）: ビューモデル/変換の単体テスト（30 件）。
- ダッシュボード表示項目: サービス状態、高速化の有効状態、物理候補 NIC 数、NIC ごとの
  **OS 報告リンク速度（実測スループットとは別フィールドで明確に区別）**、接続数、分散方式、
  NIC 別・合計の転送統計。
- Core 再利用: NIC 検出/フィルタは `AdapterDiscovery`/`AdapterFilter` を、統計は
  `ConnectionEngine` の `EngineStatistics`/`NicStatistics` モデルをそのまま利用。GUI 側で
  NIC 判定や通信実装・統計モデルを複製しない。
- Service 未実装時の扱い: 既定の `UnavailableServiceConnection` が常に `Unavailable` を返し、
  GUI は明示的な unavailable 状態（「Windows サービスは未実装（Phase 4）」）を表示する。
  ライブ統計は「—（サービス未接続）」と表示し、**帯域実測成功とは表示しない**。
  `MockServiceConnection`/`MockNicInventory`/`DesignDashboardViewModel` によりデザイン時・
  手動デモ・テストで populated 表示を確認できる（合成サンプルデータであり実測ではない）。
- 日本語/英語リソース切替（`LocalizationManager`・ランタイム切替で全ラベル即時更新）、
  ダーク/ライトテーマ切替（`ThemeManager`・DynamicResource で再配色）、高 DPI（app.manifest
  PerMonitorV2）を用意。

### 検証ログ（この環境 = macOS / .NET 10 SDK 10.0.405）

- `dotnet build MultiLAN.sln -c Release` → 成功（警告 0 / エラー 0）。WPF（XAML マークアップ
  コンパイル含む）は `EnableWindowsTargeting` により macOS でもビルド成功（実行は不可）。
- `dotnet test MultiLAN.sln -c Release` → **92 件すべて合格**（Core 62 + Presentation 30）。
  Presentation テストは NIC インベントリの Core 再利用・候補数・リンク速度と実測の分離・
  Service unavailable 状態・モック接続のライブ統計反映・スナップショット更新・言語切替・
  表示整形を網羅。
- **未実施（この環境では成功扱いにしない）**: Windows 実機での WPF アプリ実行・描画確認、
  テーマ/言語/高 DPI の実表示確認、デザイナープレビュー。これらは Windows でのみ検証可能。

## 未検証（成功扱いにしない）— 実機受入ゲート

Windows 11 x64 + 複数物理 NIC（Killer E3100G / USB 2.5GbE）での以下が必須:

1. NIC 検出・候補フィルタの正しさ（物理 2 本が候補、仮想/Tailscale が除外）。
2. `bind` + `IP_UNICAST_IF` による送出 NIC 実測（`Get-NetAdapterStatistics` 増分 / pktmon）。
3. 単独 NIC を再現可能に上回る合計スループット（同条件を複数回、平均・中央値・CoV を比較）。
   目標: 十分な上流帯域下で 2.5Gbps×2 の実効 4.0Gbps 以上（理想 4.5–4.7、保証値ではない）。
4. 外部 TCP 受信側（LAN 内 iperf3 等）での両 NIC 実送受信。
5. Tailscale 併存時の非干渉、停止後のネットワーク設定復元。
6. Phase 2 エンジン（`ConnectionEngine`/`transfer`）での送出 NIC 実測（`IP_UNICAST_IF` の
   実効性は Windows 実機・複数物理 NIC でのみ確認可能。ループバックテストはデータパスのみ検証）。
7. Phase 3 WPF ダッシュボード（`MultiLAN.Desktop`）の Windows 実機での実行・描画、テーマ/言語/
   高 DPI の実表示。GUI と Service（Phase 4）の実接続・実測統計のライブ表示。現状は
   unavailable 状態とモック/デザイン時データのみで、実測帯域は表示しない。

## 既知の制約 / TODO

- ターゲットフレームワークは .NET 10 LTS（`net10.0`、ADR 0001）。
- 送受信（ダウンロード方向）測定はアップロードのみ実装。Reverse 方向は後続フェーズで追加。
- IPv6 経路は実装はあるが Phase 1 では IPv4 を主検証。IPv6 の送出確定は実機個別検証。
- アプリ転送量ベースの測定であり NIC カウンタ/パケットキャプチャ検証は実機ゲートに委ねる。
- 統計のレイテンシは接続レイテンシのみ。RTT（TCP_INFO）サンプリングは未実装（Windows 依存、後続フェーズ）。
- エンジンは TCP クライアント側のみ。プロキシ（サーバー/中継役割）は未着手。
- 障害検知（NIC リンク状態監視・異常 NIC の自動除外）は未実装。現状は接続失敗時のリトライのみ。
