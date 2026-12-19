# ADR 0007: Adaptive 帯域分散（ユーザーモード・接続単位）

- 状態: 採択
- 日付: 2026-12-17
- 対応 issue: VELO-14

## 背景

Phase 2 の接続エンジン（ADR 0003）は RoundRobin / WeightedByLinkSpeed / LeastConnections の
決定論的な NIC 選択を提供した。ROADMAP M2 と要求仕様は、NIC ごとの実測観測値から動的に
新規接続の NIC を選ぶ Adaptive 分散方式を opt-in として要求している。WFP ドライバー・管理者権限・
Windows ネットワーク設定変更・物理 NIC 実機受入（VELO-10）は本 issue のスコープ外で、
コードレベルで Adaptive を追加し既存契約を壊さないことが目的。

## 決定

1. **Adaptive は `AdaptiveNicBalancer`（新規・ステートフル）としてエンジン内に実装する。**
   LeastConnections と同様、`ConnectionEngine` がランタイムのフィードバック（接続確立/失敗・
   接続レイテンシ・クローズ時のスループット・アクティブ接続数）をバランサに供給し、
   `SelectNicForAttempt` が `balancer.Select(active, tried)` を呼ぶ。`ConnectionPlanner` は
   ランタイム観測を持たない静的バッチプランナーなので、`Plan(count, Adaptive)` は例外を投げず
   リンク速度プライア（= WeightedByLinkSpeed、バランサのコールドスタート挙動）へ退行する。
   これにより enum が全域となり、エンジン非経由の呼び出しでも安全。

2. **スコアは NIC ごとの正規化観測値の加重和（[0,1]）。**
   - headroom（余力）: 相対負荷 = アクティブ接続数 / リンク速度重み。最小負荷が 1。
   - throughput: 直近スループット（クローズ接続の総バイト / 存続秒）の EWMA、プール最大で正規化。
   - latency: 接続レイテンシ EWMA、プール内で低いほど 1。
   - success: 接続成功率 EWMA。
   既定重み 0.35/0.25/0.15/0.25。重みは合計で正規化するため合計 1 である必要はない。

3. **振動抑制は 3 系統。** 観測値の EWMA 平滑化（サンプル数ベース、ウォールクロック非依存で決定論的）、
   ヒステリシス余白（直近選択 NIC = incumbent を、挑戦者がマージンを超えて上回るまで維持）、
   最小探索枠（一定間隔ごとに最小サンプル NIC を選び、回復中/観測不足の NIC を飢餓させない）。

4. **欠落・異常・全 NIC 不調時の安全な決定論的フォールバック。**
   未観測シグナルは中立/楽観プライア（新 NIC を探索し、不当に減点しない）。成功率が閾値を下回り
   かつ十分なサンプルがある NIC は不健全として除外するが、*全候補が不健全*なら最小アクティブの
   NIC（同点は最小インデックス）を決定論的に返し、接続を無期限に飢餓させない。全試行済みなら
   全 NIC を巡回する。

5. **確立済み接続は NIC を移動しない（ADR 0003 の固定則を継承）。** バランサは「次の新規接続の NIC」
   のみを決め、既存接続のハンドルを持たない。再配分は新規接続に限定される。

6. **分散判断に機微情報を含めない。** 資格情報・TLS 平文・ペイロードはスコアに入らず、集計メトリクス
   （件数・レイテンシ・バイト総量）のみを用いる。スループットはバイトカウンタと時刻から算出する。

7. **既定は変更しない。** `EngineOptions.Strategy` の既定は LeastConnections のまま。Adaptive は
   CLI `--strategy adaptive`（transfer / relay）または `EngineOptions.Strategy = Adaptive` で opt-in。
   既定変更は後方互換性と実機検証の観点から本 issue では行わない（将来 ROADMAP で再検討）。

## スコープ外（本次）

WFP ドライバー、管理者権限、透過リダイレクト、UDP/QUIC、TLS 復号、ルーティング/アダプター設定変更、
物理 NIC 実機受入（VELO-10 ゲート）。Adaptive の有効性（4.0–4.7Gbps 合算）は実機未検証。

## 影響

- `LoadBalancingStrategy` に `Adaptive` を追加（既存 3 方式は不変）。`ConnectionEngine` /
  `ConnectionPlanner` / `EngineConnection` / `ProxyConnector` / `TcpRelayListener` の公開契約は不変。
  CLI `transfer` / `relay` に `--strategy adaptive`（別名 `ad`）とヘルプを追加。
- 新規テスト: 正規化・EWMA 平滑化・ヒステリシス・探索・健全性ゲート・全不調フォールバック・
  欠落値プライア・決定性（単体）、および Adaptive のエンジン結合（ループバック転送と故障注入）。
- 実機（Windows 11）の送出 NIC 実測・帯域合算・WFP・サービス登録は引き続き未検証。
