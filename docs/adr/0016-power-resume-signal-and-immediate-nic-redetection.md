# ADR 0016: 電源復帰信号と即時 NIC 再検出

- 状態: 採択（実装済み・独立レビュー待ち）
- 日付: 2026-12-21
- 対応 issue: VELO-69
- 関連: ADR 0015（イベント駆動の NIC 変更再検出と統計保持 — 本 ADR はその「通知のみ」seam
  哲学とホストのイベントドレイン経路を**再利用**する）/ ADR 0004（Service ホストと IPC・周期再検出）/
  ADR 0008（NIC 健康状態と安全な再参加）

## 背景

VELO-60 まで、NIC の追加・削除・リンク/アドレス変化は `NetworkChange.NetworkAddressChanged`
（`INicChangeSignal`）によるイベント駆動再検出 + 30 秒周期のフォールバックで反映されていたが、
**スリープ復帰などの電源状態変化は未対応**だった。復帰直後は NIC の状態が OS 上で再登録・再ネゴシエート
されうる（リンクの再確立、アドレスの再割当、ドッキング/アンドッキングによる NIC の増減）が、
VELOCIX は次回周期（既定 30 秒）までそれを検出できない。ROADMAP の M4 ゲート
（「異常復旧・スリープ復帰・USB 挿抜テスト通過」）と runbook の B8（スリープ復帰）は、
現状この周期経路に依存している。

Windows にはユーザーモードの電源通知メカニズムが存在する（管理者権限・ドライバー・Windows 設定
変更なし）: `WM_POWERBROADCAST`（0x218）を非表示（hidden）ウィンドウで受け、
`RegisterSuspendResumeNotification`（suspend/resume 系: `PBT_APMSUSPEND` 0x4 /
`PBT_APMRESUMECRITICAL` 0x6 / `PBT_APMRESUMESUSPEND` 0x7 / `PBT_APMRESUMEAUTOMATIC` 0x12）と
`RegisterPowerSettingNotification`（登録済み電源設定の変更: `PBT_POWERSETTINGCHANGE` 0x8013）
で購読する。Microsoft の文書では **`PBT_APMRESUMEAUTOMATIC` は「システムが復帰するたびに必ず
送られる」**と明記されており、復帰信号の本命である。ただし .NET にクロスプラットフォームの
電源イベント API はなく、Windows 依存 API をホスト（`MultiLANServiceHost`）へ直接埋め込む
ことはrepository の境界規則（Core はクロスプラットフォーム・Windows 依存は seam の裏に）に反する。

WFP ドライバー・管理者権限・Windows の電源設定変更・物理 NIC の実機操作は本次もスコープ外。

## 決定

### 決定 1: 電源復帰信号は「通知のみ・状態なし」の seam（ADR 0015 決定 1 と同一哲学）

1. **`IPowerResumeSignal`（Core/Detection・新規）**: `event EventHandler? Resumed` のみ。
   「マシン電源の状態が変わった（典型はスリープからの復帰）— 今すぐ再検出せよ」という通知であり、
   **何が変わったかのペイロードを持たない**。コンシューマは通知を受けて OS に対して再検出を実行し、
   直近の結果を既存の観測経路（`NicHealthMonitor.Observe` → 候補集合変化時のエンジン再構築）へ
   適用する。この間接化により通知ストリームの安全性が構造として保証される:
   - **重複・バースト**: 1 回の復帰は通常複数通知を伴う（automatic + user-input +
     ディスプレイ電源設定の変化）が、観測インベントリは冪等なので複数通知は 1 回の再検出へ畳み込まれる。
   - **陳腐化通知**: 無害。真実の源は常に最新の検出結果であり、通知ペイロードではない。
   - **復帰前後のリンクフラップ**: 減衰は健康トラッカーのクールダウン＋エスカレーション（ADR 0008）が
     周期観測とまったく同じ経路で担う。

2. **取りこぼしは「次周期まで検出が遅れる」のみ**: OS の電源イベントソースは損失なしを保証しない
   （畳み込み・取りこぼし的可能性）。したがって**周期再検出はフォールバックとして恒存する**
   （削除しない — ADR 0015 決定 1 と同じ誠実な境界）。

3. **suspend 通知は観測のみ・発火しない**: `PBT_APMSUSPEND`（`PowerBroadcastKind.Suspending`）は
   診断カウンタに数えるが `Resumed` を発火しない — マシンが落ちる前に再検出することはできないため。
   発火セットは復帰系すべて: `ResumeAutomatic`（文書上保証される本命）/ `ResumeSuspend` /
   `ResumeCritical` / `PowerSettingChanged`。

### 決定 2: 実装ソースは Windows の WM_POWERBROADCAST（非表示ウィンドウ + 専用パンプスレッド）

1. **`SystemPowerResumeSignal`（Core/Detection・新規）**: 公開 seam は attach/detach の注入
   （`SystemNicChangeSignal` の add/remove seam と同じ思想 — テストは合成ソースを注入し、
   実 OS の電源イベントを待たない）。**非 Windows ではソースを張らない**: クラスは全 OS で
   コンパイル・実行され、`Resumed` は発火する機会がなく、コンシューマの周期再検出がフォールバック
   となる（`SystemNicChangeSignal` が文書化するのと同じ誠実な境界）。

2. **`WindowsPowerNotificationSource`（Core/Detection・internal）**: メッセージ専用ウィンドウ
   （`HWND_MESSAGE` 親・常時非表示）を専用バックグラウンドスレッド（`Velocix.PowerResume`）上で
   作成し、2 つの登録を行う:
   - `RegisterSuspendResumeNotification(hwnd, DEVICE_NOTIFY_WINDOW_HANDLE)` — suspend/resume 系
     （復帰の主要メカニズム）。
   - `RegisterPowerSettingNotification(hwnd, GUID_CONSOLE_DISPLAY_STATE,
     DEVICE_NOTIFY_WINDOW_HANDLE)` — `PBT_POWERSETTINGCHANGE`（issue が指定するメカニズム）。
     コンソールディスプレイ状態は復帰時に再初期化されるため、復帰に付随して届く
     （デスクトップシステムでは実質すべての復帰に重複して届く）。
   SDK 定数（`WM_POWERBROADCAST` 0x218 / PBT コード 0x4・0x6・0x7・0x12・0x8013 /
   `DEVICE_NOTIFY_WINDOW_HANDLE` 0 / `HWND_MESSAGE` -3 / `GUID_CONSOLE_DISPLAY_STATE`
   6FE69556-704A-47A0-8F24-C28D936FDA47）は winuser.h / WinNT.h からの転写であり、
   `SystemPowerResumeSignalTests` がクロスプラットフォームで固定（contract test — WFP の
   定数テストと同じパターン）。`WM_QUIT`（0x12）と `PBT_APMRESUMEAUTOMATIC`（0x12）の
   数値的衝突は message と wParam の別名前空間であり、競合しない（コード内注記済み）。

3. **受理するトレードオフ（捏造しない）**: `GUID_CONSOLE_DISPLAY_STATE` はモニターのアイドル
   電源サイクル（表示オフ/オン）でも発火する — つまりデスクトップ機では「復帰ではない
   ディスプレイ状態変化」も `Resumed` を発火し、**1 回分の余分な冪等・集約済み再検出**を招く。
   adapter 列挙はミリ秒級・ドレインは集約・観測は冪等なので実コストは無視できるが、
   「`Resumed` = 必ずスリープからの復帰」とは主張しない（通知のみ seam の契約内）。
   表示 GUID 以外の「復帰」専用電源設定 GUID は存在しない（WinNT.h の一覧にない）ため、
   本命は決定 2 の suspend/resume 系であり、電源設定（power setting）登録は issue の指定メカニズムとしての
   二重の保険である。

4. **フェイルセーフ構成**: ネイティブ側の全失敗（ウィンドウ作成・いずれかの登録・パンプ自体の
   クラッシュ）は診断（`Failure`）へ記録され**どこにも例外を伝播しない** — 電源通知を張れない
   マシンでもサービスは動き続け、コンシューマの周期再検出がギャップをカバーする。
  WndProc 経由の例外もメッセージパンプへ漏らさない（サービスごと落とさない）。
   VELO-90 以降は API ごとの結果（API 名・状態・Win32 エラーコード・例外の型名のみ）も保持し、
   ホストが起動ログへ出す。例外メッセージは記録しない。

5. **スレッド所有と解放**: ウィンドウ・登録・その解放はすべてパンプスレッド上
   （ウィンドウのアフィニティ）。`Attach` は準備完了を上限 5 秒で待ち
   （「構築時点で購読済み」が成立）、`Detach` は `WM_QUIT` を post してスレッドを上限 5 秒で
   join する（冪等・任意スレッドから安全）。1 プロセスに 1 ソースのみ
   （DI シングルトン 1 個 — 2 個目の同時 attach は黙ってメッセージを間違って流さず例外）。
   `PeekMessage(PM_NOREMOVE)` で先にメッセージキューを生成し、`PostThreadMessage(WM_QUIT)` が
   常にキューを見つけられることを保証する。

6. **DI 所有権（VELO-60 と同じ）**: `Program.cs` が `SystemPowerResumeSignal` をシングルトン登録
   （コンテナの dispose が OS 購読の解放を担う）。ホストは注入された信号を dispose しない —
   所有は生成者にある。

### 決定 3: ホスト統合は VELO-60 のイベントドレインを再利用（同一の安全ルール）

1. **構築時オプトイン引数** `IPowerResumeSignal? powerResumeSignal = null`
   （null = VELO-69 前の挙動そのまま・後方互換）。

2. `StartAsync` で**同一ロック（`_eventPathLock`）下で両信号を購読**、`StopCoreAsync` で
   refresh ループ/プロキシ/エンジン破棄より前に**両方とも解除**し、実行中ドレインを既存の
   5 秒上限で待つ（VELO-60 と同一の順序・同一の上限）。

3. 両ハンドラ（`OnNicChangeSignal` / `OnPowerResumeSignal`）は**同一の
   `EnqueueEventRefresh`**（同一の pending フラグ・単一ドレインタスク・`_refreshGate` 直列化）へ
   合流する。したがって:
   - NIC 変更通知と復帰通知が**混在するバースト**も同一ドレインへ集約される（lost wakeup
     構造的に不可能 — VELO-60 と同一のフラグ/チェック/セット順序）。
   - **停止後の通知は破棄**される（停止済みホストの仕事を蘇生させない）。
   - ハンドラは決して例外を投げない（OS イベントソースをサービスごと落とさない）。
   - 再検出のラベルは従来どおり `"event"`（バーストは複数ソースを混在し得るため、
     リフレッシュ単位のソース帰属は設計上曖昧 — 失敗ログのソース名は別）。

4. **統計・ゲージ・IPC は不変**: 復帰駆動の再構築は VELO-60 と同一の
   `EngineSession.Rebuild` → `EngineStatisticsAccumulator` 経路を通るため、
   ADR 0015 決定 2 の統計保持（累積保持・ライブゲージは current engine のみ・失敗 ID リマップ）が
   自動的に引き継がれる。IPC プロトコル/メッセージ/バージョンは変更なし。

## スコープ外（本次）

**Windows 実機での OS 電源通知の実発火検証**（スリープ → 復帰で
`PBT_APMRESUMEAUTOMATIC` / `PBT_POWERSETTINGCHANGE` が実際に発火し即時検知に届くこと・
復帰からのレイテンシ実測・SCM 登録サービスでの挙動）は**未検証** — macOS 上の合成信号テストのみ。
実機での確認は `docs/ACCEPTANCE_RUNBOOK.md` §10 の項目として記録し、Qwen4-win へ引き継ぐ。
WM_POWERBROADCAST は低電力状態を区別しない（スリープかハイバネートか Modern Standby かは
OS 側のイベントログにしか残らない — 本実装も区別を主張しない）。Modern Standby (S0) での
挙動差異・sleepstudy 分析も未検証。管理者権限・ドライバー・Windows 電源設定変更・物理 NIC の
実機操作は引き続きスコープ外。

## 影響

- `MultiLAN.Core`: `Detection/IPowerResumeSignal.cs` / `Detection/PowerBroadcastKind.cs` /
  `Detection/SystemPowerResumeSignal.cs` / `Detection/WindowsPowerNotificationSource.cs`（internal）
  新規。`InternalsVisibleTo MultiLAN.Core.Tests` 追加（SDK 定数の contract test 用 — WFP と同じ
  パターン）。`INicChangeSignal` / `NicHealthTracker` / `EngineSession` の公開契約は不変。
- `MultiLAN.Service`: `MultiLANServiceHost` の構築時にオプトイン引数 1
  （`powerResumeSignal = null` = 旧挙動）とイベント経路の両信号統合
  （`EnqueueEventRefresh` への集約 — VELO-60 の安全ルールを構造として共有）、`Program.cs` に
  DI 登録 1 行、`MultiLANServiceOptions` の周期再検出コメント同期。IPC サーバ/プロトコル/
  メッセージは不変。
- テスト（新規 16 件・OS 非依存・合成データ）: `SystemPowerResumeSignal` 単体 8
  （復帰系転送・suspend 非発火・購読/解除の冪等・例外封じ込み・seam 契約・実ソース
  construct/dispose スモーク・SDK 定数固定・メッセージ分類）、ホスト イベント経路 8
  （即時反映・バースト集約・**NIC 変更との混在バーストの集約**・停止後破棄・再起動再購読・
  無変化時 re-detect のみ（エンジン churn なし）・手動 refresh 共存・IPC 経由の統計保持 E2E）。
  `dotnet build MultiLAN.sln -c Release` 警告 0 / エラー 0、`dotnet test MultiLAN.sln -c Release`
  全 657 件合格（macOS・合成データ。net10.0 ランタイム不在のため `DOTNET_ROLL_FORWARD=Major`）。
- 実機（Windows 11）の OS 電源通知実発火・スリープ復帰からの即時検知・SCM でのサービス挙動は
  引き続き未検証（runbook §10・B8 ゲート）。
