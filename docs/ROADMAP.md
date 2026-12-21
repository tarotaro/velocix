# VELOCIX Network Accelerator — 実装ロードマップ案（Rev 2）

作成: opencode-win (Research & QA) / 2026-12-16
Rev 2: Claude 独立レビュー (2026-12-16) と Codex 指示を反映（M1 ゲートの定量条件・T2b・LAN 内 10GbE サーバー前提・割当アルゴリズム既定値変更）。
Rev 3: PR #1 コードレビュー反映（M1 ゲート基準を最速単独 NIC 比に変更・MultiConn の IP_UNICAST_IF 適用）。
根拠: VELO-2 指示書の Phase 0–8 構成。ゲート条件は「ユーザーモードで帯域合算を実証する前に WFP へ進まない」（指示書・スクワッドルール）。
要求仕様: `docs/REQUIREMENTS.md`（VELO-73 で VELO-2 指示書から復元 — 食い違う場合は指示書原文（issue VELO-2）が優先）。
工数は目安（推定値）であり、実測ではない。

## マイルストーン概要

| Milestone | 内容 | 対応 Phase | ゲート（次へ進む条件） |
|---|---|---|---|
| M0 | 調査・設計確定（本成果物＋ADR） | Phase 0 | レビュー承認 |
| M1 | CLI で NIC 検出＋NIC 指定通信＋速度測定 | Phase 1 | **実機（LAN 内 10GbE サーバー必須）で: 単一宛先への接続単位分散（T2b・bind＋IP_UNICAST_IF）成立＋Aggregate >= 1.8x 最速単独 NIC 平均・CoV <= 0.10（5 回反復）＋全テスト送出検証合格** |
| M2 | IOCP エンジン＋負荷分散 4 方式＋プロキシ | Phase 2 | 単体/結合テスト緑、複数アプリの同時分散確認 |
| M3 | GUI（ダッシュボード/アダプター/グラフ/アプリ別設定） | Phase 3 | 実機 UI 動作、日本語/英語、高 DPI |
| M4 | Windows Service（監視/フェイルオーバー/復旧） | Phase 4 | 異常復旧・スリープ復帰・USB 挿抜テスト通過 |
| M5 | WFP TCP 透過制御（ドライバー） | Phase 5 | M1–M4 完了＋署名方針確定が前提 |
| M6 | UDP/QUIC 対応 | Phase 6 | M5 とは独立に検討（指示書どおり別フェーズ） |
| M7 | 性能・長時間・再現性 hardened | Phase 7 | 全テストスイート、Tailscale 実機検証 |
| M8 | リリース（MSI/ポータブル/マニュアル/ライセンス） | Phase 8 | 全ゲート通過 |

## Phase 0 — 調査・設計（進行中）

- 成果物: 本 3 ドキュメント（調査結果／アーキテクチャ案／ロードマップ案）＋検証スクリプト案＋検証方針。
- 残作業: ADR 起票（.NET 10、C++20/MSVC、iperf3、WFP 延期、in-process エンジン）、リポジトリ作成（未接続のため本次は添付ファイルで提出）。
- 担当: Codex（設計確定・ADR 承認）、opencode-win（調査補完）、Claude（C++/WPF 実装可否の技術レビュー）。

## Phase 1 — CLI ファースト（最優先）

指示書の「最初の成果物」に準拠: **NIC 指定による単独通信と複数 NIC 同時通信を比較できる CLI ツール**。

タスク:
1. プロジェクト雛形（`MultiLAN.sln`、`src/`、`tests/`、`docs/`、`scripts/`、`artifacts/`、CI 案）。
2. NIC 検出 CLI（`velocix diag adapters` 相当）: 物理 NIC 一覧、候補/除外理由、IPv4/IPv6、ゲートウェイ、リンク速度、JSON 出力。
3. NIC 指定 TCP 送出（`bind` + `IP_UNICAST_IF`/`IPV6_UNICAST_IF`、ConnectEx）。
4. 速度測定 CLI: NIC 単独／全 NIC 同時、接続数 1/2/4/8/16/32/64、時間 10/30/60/300 秒、iperf3 または組み込み TCP スループット、NIC カウンタ増分による送出 NIC 検証、CSV/JSON 出力。
5. 単体テスト（GoogleTest/xUnit）＋実機検証手順（`verify-bandwidth.ps1` を基に改善）。

受け入れ基準（M1 ゲート・Rev 2 で定量化）:
- 実機（Windows 11 x64、2.5GbE×2 等、**LAN 内 10GbE サーバー測定先必須**）で「単独 NIC」と「複数 NIC 同時」の比較結果を再現可能に出力できる。結果は「リンク合算の実証」であり「インターネット速度が倍になる」実証ではないと明示する。
- **T2b（単一宛先 server:port への複数接続を接続単位で NIC 分散する最小実証）が成立する**（F2。Aggregate の並走だけでは製品機構は実証されない）。
- 5 回反復で **Aggregate 平均 >= 1.8x 最速単独 NIC の平均、CoV <= 0.10**（2 NIC 構成。N1: 基準は NIC 混在の総平均ではなく最速単独 NIC。合算効率も併記報告）。
- 各テストで NIC カウンタ増分を確認し、対象 NIC の増分 >= 0.9x アプリ転送量、Single モードでは対象外 NIC がノイズ閾値以下の証拠を記録する（F1）。download 方向（`-R`）も検証する（F6）。
- 帯域合算が実証できない場合は原因と実現可能性を再評価し、**実証前に Phase 5（WFP）へ進まない**。
- エンジン叩き台の公開 API は flat C ABI（`extern "C"`）で定義する（Phase 4 のホスティング方式決定への布石）。

担当案: Claude（C++ エンジン叩き台＋CLI）、opencode-win（テスト、検証スクリプト、ドキュメント）、Codex（レビュー・統合判断）。

## Phase 2 — 通信エンジン（IOCP）とプロキシ

- IOCP ベース接続管理、IPv4/IPv6、タイムアウト、バッファ、統計。
- 負荷分散 4 方式（RR / WRR / Least Connections / Adaptive）。**M1–M2 の既定は決定論的方式（リンク速度 WRR または Least Connections）**、Adaptive は opt-in（正規化込みスコア関数の ADR 化が前提・レビュー回答 3 反映）。
- HTTP CONNECT / SOCKS5 / TCP 中継プロキシ、接続ごとの NIC 指定、TLS 透過中継、ループ防止。
- 障害検知（接続失敗・NIC 異常）と新規接続の再割当。
- テスト: xUnit/GoogleTest、擬似サーバーとの結合テスト。

## Phase 3 — GUI（C#/WPF, .NET 10, MVVM）

- ダッシュボード（有効状態、物理 LAN 数、リンク帯域と実測の区別、速度、接続数、分散モード、Service 状態、CPU/メモリ）。
- アダプター管理、リアルタイムグラフ（30 秒〜24 時間、更新周期 1 秒既定）、アプリ別設定、ミニモニター、トレイ、ダーク/ライト、高 DPI、多画面、日英。
- テスト: UI スモーク、高 DPI/多画面実機確認。

## Phase 4 — Windows Service

- 自動起動、監視、フェイルオーバー、Named Pipe、設定管理、スリープ復帰、USB NIC 挿抜、異常復旧、緊急停止時の設定復元。
- テスト: サービス異常終了→復旧、スリープ→復帰、NIC 拔→再挿入のシナリオテスト。

## Phase 5 — WFP TCP 透過制御（条件付き）

- 前提: M1–M4 完了、ユーザーモード実証済み、ドライバー署名方針確定。
- ALE Connect/Bind リダイレクト、`FwpsQueryConnectionRedirectState`、リダイレクトレコード、Loopback プロキシへのリダイレクト、ループ防止、VPN 除外、障害時バイパス。
- TCP 優先。UDP/QUIC は Phase 6。未対応プロトコルは遮断せず通常通信へ戻す。
- 開発は署名なしの開発 VM までに限定し、ユーザーモード版を独立動作させる。

## Phase 6 — UDP/QUIC

Phase 5 とは独立に設計検討（QUIC は接続マイグレーションと NIC 固定の相性が要調査）。

## Phase 7 — 性能・長時間・再現性

プロファイリング、リーク、高帯域、長時間（5 時間〜24 時間）、再起動、多数接続、NIC 切断復旧、Tailscale 実機、Speedtest（公式アプリ/ブラウザのみ）。同一条件で複数回測定し平均・中央値・ばらつきを報告。

## Phase 8 — リリース

Release ビルド、MSI（WiX）/ポータブル/アンインストーラー、手順書、利用・障害対応マニュアル、ライセンス、リリースノート、`DEVELOPMENT_STATUS.md` 更新。

## 横断ルール

- 各 Phase でビルド→テスト→コミット（英語メッセージ）→`DEVELOPMENT_STATUS.md` 更新。
- モックと実測を区別し、未検証は未検証と明示する。
- 管理者権限・ドライバー導入・既存ネットワーク設定変更は承認を得る。
- Git: main 直接編集禁止、作業単位ブランチ/worktree、エージェント間の同時編集を避ける。
