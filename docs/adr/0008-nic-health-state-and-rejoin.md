# ADR 0008: NIC 健康状態と安全な再参加（ユーザーモード・Service 基盤）

- 状態: 採択
- 日付: 2026-12-17
- 対応 issue: VELO-15

## 背景

Phase 2 の接続エンジン（ADR 0003）と VELO-14 の Adaptive バランサ（ADR 0007）は、接続の
成否というランタイム観測からのみ NIC の良否を推定した。OS が報告するリンク状態や NIC の
ホットプラグ（削除／再追加）、アドレス変化は、周期再検出（ADR 0004）で候補集合の変化として
拾われてはいても、**NIC ごとの明示的な健康状態**としては扱われていなかった。その結果、
（a）リンクダウンの NIC が候補から外れるまでの間や、候補集合が変わらない変化で不健全な
NIC へ新規接続が割り当たる、（b）一時的なリンクフラップのたびに即時復帰しうる、
（c）「回復した NIC を検証済みとしてだけ再参加させる」という挙動が存在しない。

WFP ドライバー・管理者権限・Windows ネットワーク設定変更・物理 NIC 実機受入（VELO-10）は
本 issue のスコープ外。実機イベント購読（WM_DEVICECHANGE 等）も必須としない。既存の
周期再検出をテスト可能な状態機械へ整理し、macOS/Linux の合成テストで検証する。

## 決定

1. **NIC ごとの健康状態を Core の `NicHealthTracker`（新規・ステートフル）に実装する。**
   状態は `Available` / `Degraded` / `Stopped` / `Revalidating` の 4 値。
   - `Available`: 新規接続の候補。初回観測はここ（楽観コールドスタート＝VELO-15 前の
     既定動作を維持）。未観測の NIC 名も選択可能（トラッカーが不健康と観測した NIC のみ除外）。
   - `Degraded`: 連続接続失敗が degrade 閾値（既定 3）に到達。新規接続の通常選択から除外。
  **終端状態ではない**: `Stopped` と同じく `RejoinCooldown` のプローブゲートを持ち、経過すると
  `Revalidating` へ時限復帰する（新規接続の試行が再検証: 成功 → `Available`、失敗 →
  `Stopped` + クールダウン エスカレーション）。一時的な接続失敗だけの NIC が恒久除外される
  ことを防ぐ（PR #13 レビュー対応で追加）。Degraded 中の追加失敗はゲートを更新
  （ヒステリシス: 失敗し続ける NIC は早く探知しない）。
   - `Stopped`: リンクダウン／インベントリから削除／stop 閾値（既定 5）到達。除外。
   - `Revalidating`: クールダウン経過後、またはアドレス／識別子変化による再検証対象。
     新規接続の試行そのものが再参加のヘルスチェックになる。

2. **状態変化は新規接続の選択にのみ反映し、確立済み接続は移動しない（ADR 0003 の固定則）。**
   トラッカーは確立済み接続のハンドルを持たない。`ConnectionEngine` はオプトインの
   `NicHealthTracker` 引数（既定 null＝変更なし）を受け取り、選択時に
   「選択可能かつ未試行 → 選択可能（試行済み）→ 全 NIC（フォールバック）」の順で候補を
   絞る。Adaptive は除外 NIC を tried 集合としてバランサに渡す（バランサの全試行サイクルが
   フォールバックになる）。全 NIC が除外なら filter なしの決定論的経路そのまま — **接続を
   無期限に飢餓させない**。

3. **再参加は「成功した接続試行」を検証条件とし、フラップにはクールダウン＋エスカレーションで
   対抗する。**
   - `Stopped` / `Degraded` 遷移時 `EarliestProbe = now + cooldown`（既定 30s）。経過まで
     Revalidating に遷移しない（周期再検出時の遅延評価のみ。タイマー／イベント購読なし、
     注入済み `TimeProvider` で決定論）。
   - クールダウン経過後の接続試行が成功 → `Available`（再参加）。失敗 → `Stopped` へ戻り
     クールダウンを `FlapBackoffFactor`（既定 2）倍、上限 `MaxRejoinCooldown`（既定 10 分）まで
     エスカレーション。成功でエスカレーションは 0 にリセット。短いリンクフラップは即時再参加できない。
   - アドレス／ifIndex の変化は旧バインディング無効として即 `Revalidating`（クールダウン待たず
     試行 1 回で再検証）。削除→再追加は通常どおりクールダウン経由。
   - 検出失敗（列挙例外）では観測を適用せず前回状態を維持する — 失敗から「全部ダウン」を捏造しない。

4. **Service はライフサイクル全体で 1 つのトラッカーを全エンジンセッションへ共有する。**
   `NicHealthMonitor`（Service/Nics）が毎回の `RefreshResult` を観測値（NIC 名・候補可否・
   リンク状態・最初の利用可能 IPv4・ifIndex・除外理由）へ写像してトラッカーに適用し、
   `EngineSession` は同一インスタンスをデフォルトファクトリ経由で全再構築エンジンへ渡す
   （エンジン再構築またぎで状態が持続）。検出／フィルタは Core の
   `AdapterDiscovery`/`AdapterFilter` を再利用（再実装なし）。Windows 固有情報は
   `INetworkAdapterSource` の背後にあり、合成ソースで macOS/Linux テスト可能。

5. **IPC は既存 `nics` 応答への追加フィールドのみ。** `IpcNicInfo.HealthState`
   （`NicHealthState?`・文字列 enum・未追跡アダプタは null）と `HealthReason`（診断用短文）。
   プロトコルバージョンは上げない（非破壊追加：旧クライアントは未知フィールドを無視、
   旧サーバー応答は null ＝「健康情報なし」）。**資格情報・TLS 平文・ペイロード・任意
   ペイロードはステータスにもログにも出さない**（状態・理由・カウンタ・タイムスタンプのみ）。

6. **CLI は変更しない。** `multilan` の各コマンドは単発プロセスでランタイム横断の健康状態
   を持たない（一時的な故障はエンジンのリトライと Adaptive の成功率ゲートが既に扱う）。
   健康管理は Service の常駐挙動であり、CLI の既定動作を変える必要がない。

## スコープ外（本次）

WFP ドライバー、管理者権限、透過リダイレクト、UDP/QUIC、TLS 復号、ルーティング/アダプター設定変更、
Windows ネットワークイベント購読（WM_DEVICECHANGE 等）による即時検知（周期再検出で反映）、
物理 NIC 実機受入（VELO-10 ゲート）。リンク状態の**実機検証**（ケーブルの抜き差しでの
OS 報告変化）は Windows 実機でのみ可能で未検証。

> **後続（VELO-60 / ADR 0015）**: 上記の「イベント購読による即時検知」は、ユーザーモードの
> `NetworkChange.NetworkAddressChanged` を通知トリガーとして使う形で VELO-60 で実装済み
> （周期再検出はフォールバックとして維持。実機での OS イベント実発火検証は未検証のまま）。
> 本 ADR の健康状態機械（クールダウン・フラップ減衰・再参加検証）はイベント経路でも
> 変更されておらず、同じ経路で適用される。

## 影響

- `MultiLAN.Core.Health` 新規（`NicHealthState` / `NicHealthOptions` / `NicHealthObservation` /
  `NicHealthRecord` / `NicHealthTracker`）。`ConnectionEngine` の公開コンストラクタに
  オプトイン引数 `NicHealthTracker? health = null` を追加（既存呼び出し・既定動作は不変）。
  `ConnectionPlanner` / `AdaptiveNicBalancer` / `EngineConnection` / `ProxyConnector` /
  `TcpRelayListener` の公開契約は不変。
- `MultiLAN.Service`: `NicHealthMonitor` 新規、`EngineSession` にオプトイン
  `NicHealthTracker? health = null`、`MultiLANServiceOptions.NicHealth`（既定＝トラッカー
  既定値）追加、`MultiLANServiceHost.BuildNicList` が public 化（health 投影含む）。
  `IpcNicInfo` に追加フィールド 2 つ（非破壊）。GUI（Presentation）は新フィールドを
  表示しない限り無変更で互換。
- 新規テスト: 状態遷移・クールダウン・フラップエスカレーション・削除/再追加・アドレス変化・
  全不調・検証・並行使用（Core 単体＋エンジン結合 9 種）、Degraded の非終端性回帰 5 件
  （PR #13 レビュー対応: クールダウン復帰・プローブ失敗のエスカレーション・ゲート更新・
  ゲート消去・エンジン経由の再参加）、観測写像（Service 単体）、ホストの health 投影／
  再構築またぎ持続／検出失敗維持（ホスト結合）、IPC 直列化の後方互換（Core）。
  `dotnet test` 全 263 件合格（macOS・合成データ）。
- 実機（Windows 11）のリンクイベント実検知・SCM・WFP・物理 NIC 帯域は引き続き未検証。
