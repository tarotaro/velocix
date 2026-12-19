# ADR 0003: Phase 2 ユーザーモード非同期接続エンジン

- 状態: 採択
- 日付: 2026-12-16
- 対応 issue: VELO-5

## 背景

Phase 1 は CLI ベンチマークとして NIC 指定 TCP（`bind` + `IP_UNICAST_IF`、`NicBoundConnector`）と
接続分散プランナー（`ConnectionPlanner`）を提供した。Phase 2 では、後続のプロキシ
（HTTP CONNECT/SOCKS5/TCP 中継）と GUI/Service から再利用可能な、キャンセル可能な非同期接続
エンジンと構造化された接続統計が必要になる。ROADMAP M2 は IOCP ベースの接続管理と
決定論的な負荷分散（既定は WRR または Least Connections、Adaptive は opt-in）を要求する。

## 決定

1. **IOCP は .NET の非同期ソケット API 経由で利用する。**
   `Socket.ConnectAsync/SendAsync/ReceiveAsync` は Windows 上で IOCP（SocketAsyncEventArgs）
   ベースで動作する。現段階で C++/Winsock の直書き IOCP エンジン（ARCHITECTURE §2 の
   `MultiLAN.NetworkEngine`）は導入せず、マネージド境界（`MultiLAN.Core.Engine`）に留まる。
   ネイティブエンジンへの置き換えは Phase 4 のホスティング方式決定（flat C ABI、クラッシュ分離）
   とあわせて再検討する。
2. **Phase 1 の部品を再利用し、通信プリミティブを複製しない。**
   NIC 固定接続は `NicBoundConnector` を新設の `INicBoundConnector` Seam 経由で利用し、
   RoundRobin/Weighted の NIC 割当は `ConnectionPlanner` の決定論的スロット（接頭辞安定）を
   そのまま使う。Least Connections だけエンジン内での動的選択（アクティブ接続数）とし、
   プランナーの静的バッチ計画と役割を分ける。Seam によりリトライ/タイムアウト/キャンセルを
   スクリプト化コネクタで決定論的にテストできる。
3. **再接続は接続単位・別 NIC 優先・回数上限あり。**
   接続失敗時は未試行の NIC を優先して再試行する（`MaxConnectAttempts`、既定 3）。全 NIC を
   試行済みなら以後はサイクル（単一 NIC 環境と一時的障害をカバー）。**確立済み TCP は途中で
   他 NIC へ移さない**（ARCHITECTURE §3.2 の固定則。既存接続の途中移動は行わない）。
   キャンセルはリトライせず即終了する。
4. **統計は接続単位で構造化し、エンジンで集計する。**
   `ConnectionStatistics`: 計画/確立 NIC、開始・終了時刻、送受信バイト（interlocked 加算）、
   失敗理由（試行ごとの直近エラー + 終了理由）、試行回数、接続レイテンシ（connect 開始〜確立）、
   `IP_UNICAST_IF` 適用可否。`ConnectionEngine.Snapshot()` が NIC 単位・合計集計と失敗一覧を返す。
   集計は「接続が実際に載った NIC（確立 NIC、未確立なら計画 NIC）」に紐づける。
   RTT サンプリング（TCP_INFO）は Windows 依存のため後フェーズに延期し、現状は接続レイテンシのみ。
5. **操作のキャンセル/タイムアウトは接続を終了する。**
   キャンセルされた overlapped 操作後のソケット状態は信頼できないため、送受信中の
   キャンセル/タイムアウト（`EngineOptions.OperationTimeout`）は接続を終端
   （Failed/Cancelled）として扱う。呼び出し側キャンセルは `OperationCanceledException`、
   操作タイムアウトは `TimeoutException` を送出する。
6. **スコープ外（本次）:** WFP ドライバー、管理者権限、透過リダイレクト、UDP/QUIC、TLS 復号、
   Adaptive 分散方式、ルーティング/アダプター設定の変更（いずれも行わない）。

## 影響

- 仮想/VPN/Tailscale/Loopback の除外は Phase 1 の `AdapterFilter` 方針をそのまま維持する。
  エンジンはフィルタ済みバインディングのみを受け取り、検出/フィルタの責務は変えない。
- CLI に `transfer` コマンドを追加（エンジン経由の NIC 分散送信 + 統計の表/JSON/CSV 出力）。
  既存の `benchmark` は Phase 1 のまま据え置き（エンジンへの統合は後続フェーズで検討）。
- 実物理 NIC での送出 NIC 実測（`Get-NetAdapterStatistics`/pktmon）と帯域合算は引き続き
  実機受入ゲート（ADR 0002）が未達。CI の成功条件には含めない。
- 付随修正: `MultiNicBenchmark` の統計で、所要時間期限が送受信中に cancelled した場合に
  累積バイト数が破棄されていたバグを修正（finally で記録）。これによりベンチマークの
  スループット報告が過小報告から実値に近づく。
