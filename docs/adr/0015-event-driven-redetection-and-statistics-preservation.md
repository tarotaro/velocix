# ADR 0015: イベント駆動の NIC 変更再検出とエンジン再構築またぎの統計保持

- 状態: 採択（実装済み・独立レビュー待ち）
- 日付: 2026-12-20
- 対応 issue: VELO-60
- 関連: ADR 0004（Service ホストと IPC・周期再検出）/ ADR 0008（NIC 健康状態と安全な再参加 —
  本 ADR がその「スコープ外（本次）」だった即時検知をユーザーモードで実装する）/
  ADR 0003（非同期接続エンジン・統計モデル）

## 背景

VELO-15 まで、NIC の追加・削除・リンク状態変化・アドレス変化は **30 秒周期の再検出**
（ADR 0004）でのみ反映されていた。ケーブルの抜き差しや NIC ホットプラグから健康状態の更新・
エンジン再構築まで最大 1 周期の遅延があり、その間の新規接続は不健全な NIC に割り当たりうる。
ADR 0008 は「Windows ネットワークイベント購読による即時検知」をスコープ外（周期再検出で反映）
としていたが、ユーザーモードの OS 通知ソース（管理者権限・ドライバー・Windows 設定変更なし）が
存在することはその時点でも判明していた。

もう 1 つの欠陥は**エンジン再構築ごとの統計リセット**である。
候補集合が変化すると `EngineSession` は旧エンジンを破棄して作り直すため、報告済み統計
（バイト数・接続数・失敗詳細）が 0 に戻り、常駐サービスの「これまでいくら転送したか」が
NIC のホットプラグのたびに消えた。ADR 0004 の設計当初は「統計はリセット」を明示していたが、
周期 30 秒・手動更新が主経路だった時代には許容できても、即時検知と常駐運用では不誠実な表示になる。

WFP ドライバー・管理者権限・Windows ネットワーク設定変更・物理 NIC 実機操作は本次もスコープ外。

## 決定

### 決定 1: 変更信号は「通知のみ・状態なし」の seam であり、再検出のトリガーにのみ使う

1. **`INicChangeSignal`（Core/Detection・新規）**: `event EventHandler? Changed` のみ。
   「どこかでネットワークが変わった — 今すぐ再検出せよ」という通知であり、**何が変わったかの
   ペイロードを持たない**。コンシューマは通知を受けて OS に対して再検出を実行し、直近の
   結果を既存の観測経路（`NicHealthMonitor.Observe` → 候補集合変化時のエンジン再構築）へ
   適用する。この間接化により通知ストリームの安全性が構造として保証される:
   - **重複・バースト**: 観測インベントリは冪等（同一事実の再適用は無変化）なので、
     複数通知は 1 回の再検出へ畳み込まれる。
   - **順序逆転・陳腐化通知**: 無害。真実の源は常に最新の検出結果であり、通知ペイロードではない。
   - **リンクフラップ**: 減衰は健康トラッカーのクールダウン＋エスカレーション（ADR 0008）が
     周期観測とまったく同じ経路で担う。イベント経路はフラップ判定をバイパスしない。

2. **実装は `SystemNicChangeSignal`（Core/Detection・新規）**: .NET の
   `NetworkChange.NetworkAddressChanged`（ユーザーモード・管理者権限不要・ドライバー不要・
   Windows 設定変更なし）を包む。OS 購読は構築時に張り、`Dispose`（冪等）で解放する。
   購読/解除の仕組みは注入可能な seam（テストは合成の add/remove ハンドラを注入し、
   実 OS イベントを待たない）。コンシューマの例外は OS イベント経路へ漏らさない
   （失敗しても周期再検出のフォールバックは無傷）。

3. **ホスト統合（`MultiLANServiceHost`）**: オプトインの構築時引数
   `INicChangeSignal? nicChangeSignal = null`（null = 周期のみ = VELO-60 前の挙動そのまま・
   後方互換）。`StartAsync` で購読し `StopCoreAsync` で **refresh ループ/プロキシ/エンジン
   破棄より前**に解除する。通知は集約ドレインタスクへ渡す:
   - `_eventRefreshPending` / `_eventPathActive` の両フラグを同一ロック
     （`_eventPathLock`）下で確認・設定するため、通知の取りこぼし（lost wakeup）が
     構造的に起こりえない。バーストはドレインが処理し得る範囲で最小回の再検出へ
     畳み込まれる。
   - **すべての refresh トリガー（起動・周期・手動 `RefreshNow`・イベント）は
     `_refreshGate` で直列化**される — 検出/観測/再構築がスレッド間で交錯しない。
     「リフレッシュゲート → プロキシゲート」の順序一方通行でデッドロックなし
     （プロキシゲートを保持する側がリフレッシュゲートを待つ経路が存在しない）。
   - ハンドラは決して例外を投げない（OS イベントソースをサービスごと落とさない）。
     停止後の通知は破棄される（停止済みホストの仕事を蘇生させない）。停止は実行中
     ドレインを既存の refresh ループ停止と同じ 5 秒上限で待つ。
   - `Program.cs` は `SystemNicChangeSignal` を DI シングルトンとして登録しホストへ注入する
     （OS 購読の解放はコンテナの dispose が担う。ホストは注入された信号を dispose しない —
     所有は生成者にある）。

4. **誠実な境界（書かなくてよいことを書かない）**: OS のイベントソースは損失なしを保証しない。
   アドレス変化を伴わない純キャリア変化や、OS が畳み込んでしまう変化はイベントを発火しない
   可能性がある。したがって**周期再検出はフォールバックとして恒存する**（削除しない）。
   取りこぼしの影響は「次周期まで検出が遅れる」のみで、状態の誤りは起こらない。
   テストは合成信号＋`ManualTimeProvider` で決定論的に検証し、実 OS イベントを待たない。

### 決定 2: 統計はエンジン再構築またぎに累積保持し、ライブゲージは current engine だけを反映する

1. **`EngineStatisticsAccumulator`（Core/Engine・新規）**: `EngineSession` が所有する
   セッション寿命の累積キャリア。`Capture(EngineStatistics)` は **破棄されたエンジン
   インスタンスあたり正確に 1 回**（`EngineSession.DisposeEngineLocked` 内・`DisposeAsync`
   の**後** — dispose が開いていた接続を Closed として記録し終えてからでなければ、
   最終計上反映されない）呼ばれる。`Merge(current)` は純粋（accumulator の状態を変えない）
   ため、`Snapshot()` の繰り返し呼び出しで二重加算が起こりえない。

2. **保持するもの（累積・加算的）**: NIC ごとの接続試行回数・closed/failed/cancelled 数・
   送受信バイト数、接続レイテンシのサンプル（個数/合計/最大 — **平均の平均ではなく
   サンプル数加重で正確に統合**）、それらから従来どおり算出される合計値。失敗詳細も保持する
   が、接続 ID はセッション全域の空間へリマップする（各エンジンは ID を 1 から採番するため、
   capture 時に取得済み総接続数オフセットを進め、merge 時も current の ID を保持済み総数越しに
   シフト — 世代をまたいで ID が衝突せず、繰り返しの merge で安定）。詳細リストは
   `MaxCarriedFailures`（512・直近保持）で上限を持つ（常駐サービスの無制限成長防止）。
   累積カウンタ自体は NIC 数＋数個の数字なので上限を設けない。

3. **明示的にリセットするもの（保持できないもの）**: ライブゲージ `Pending` / `Established` —
   破棄エンジンの接続は dispose 自体で閉じられるため、これらのゲージは常に**current engine
   だけを記述する**（破棄済みエンジンの「確立済み」を復活させない）。候補集合から外れた NIC の行は最後の
   既知バインディング ID（名前/アドレス/ifIndex）付きで current の行の後に表示され、
   NIC が復帰すれば current エンジンの値が勝つ。

4. **統計モデルは追加フィールドのみ（非破壊）**: `EngineStatistics.ConnectLatencySamples`
   （int・0 = 「サンプルなし/未報告」）を追加 — `EngineStatisticsAccumulator` が平均を
   正確に統合するために必要（VELO-15 の `HealthState` と同じ「旧読み手は未知フィールドを
   無視する」慣例）。IPC プロトコルバージョンは上げない。`statistics` 応答は既存の
   `() => _engineSession.Snapshot()` 配線経由で自動的に統合済み統計を運ぶ（IPC 層の変更なし）。

5. **受容する計上境界（捏造しない）**: エンジン破棄時点で open 中の接続は試行回数
   （歴史的事実）を保つが、その最終帰結（close/failed）は破棄エンジンに属し再取込まない。
   機密データは出さない: NIC 名・カウンタ・タイムスタンプ・失敗理由のみ — 既存の
   `ConnectionEngine` スナップショットが既に露出している内容と同一。

## スコープ外（本次）

WFP ドライバー、管理者権限、透過リダイレクト、Windows ネットワーク設定変更、物理 NIC の
実機操作（抜き差し・無効化）。**Windows 実機での OS イベント実発火検証**（ケーブル抜き差し・
NIC ホットプラグで `NetworkChange.NetworkAddressChanged` が実際に発火し即時検出に届くこと）は
未検証 — macOS 上の合成信号テストのみ。実機での確認は VELO-10 ゲート（`docs/ACCEPTANCE_RUNBOOK.md`）
の項目として残す。SCM でのサービス登録・帯域合算は引き続き未検証。

## 影響

- `MultiLAN.Core`: `Detection/INicChangeSignal.cs` / `Detection/SystemNicChangeSignal.cs` 新規、
  `Engine/EngineStatisticsAccumulator.cs` 新規、`EngineStatistics` に追加フィールド 1
  （`ConnectLatencySamples`・非破壊）、`ConnectionEngine.Snapshot()` が同フィールドを充填。
  `NicHealthTracker` / `NicHealthMonitor` / `INetworkAdapterSource` の公開契約は不変。
- `MultiLAN.Service`: `MultiLANServiceHost` の構築時にオプトイン引数 1
  （`nicChangeSignal = null` = 旧挙動）と refresh 直列化ゲージ・集約ドレイン内部実装を追加、
  `EngineSession` が accumulator を所有（破棄時 capture・merge 付き `Snapshot()`）、
  `Program.cs` に DI 登録 1 行。IPC サーバ/プロトコル/メッセージは不変。
- テスト（新規 32 件・OS 非依存）: accumulator 単体 13（保持/ゲージリセット/レイテンシ加重
  統合/失敗 ID リマップと上限/二重加算なし/純粋 merge）、`SystemNicChangeSignal` 単体 4
  （購読/解除の冪等・転送・例外封じ込み・実 registrant スモーク）、`EngineSession` 統計保持 7
  （実ループバックエンジン＋実ソケット転送: 再構築またぎ累積・削除 NIC の履歴・複数世代の
  正確 1 回計上・失敗詳細の ID 一意性・セッション破棄の取込・エンジン不在の正直表示）、
  ホスト イベント経路 8（即時反映・バースト集約・フラップ減衰・停止後破棄・検出失敗維持・
  再起動再購読・手動 refresh 共存・IPC 経由の統計保持 E2E）。
  `dotnet build MultiLAN.sln -c Release` 警告 0 / エラー 0、`dotnet test MultiLAN.sln -c Release`
  全 641 件合格（macOS・合成データ。net10.0 ランタイム不在のため `DOTNET_ROLL_FORWARD=Major`）。
- 実機（Windows 11）の OS イベント実発火・即時検知の実測・SCM・物理 NIC 帯域は引き続き未検証。