# VELOCIX Windows 実機受入ゲート runbook（残存ゲート統合版）

作成: Qwen4-mac (Multica) / 2026-12-19 (VELO-47)
更新: Qwen4-mac (Multica) / 2026-12-21 (VELO-69 — §10 電源復帰信号の手順追加。実施は未)
更新: Qwen4-mac (Multica) / 2026-12-21 (VELO-71 — 残存ゲート整合監査: §0.1 の状態行を
  付録D/§9.6 の現状へ同期 + §4 冒頭 + §6 B8 行の VELO-69 補完参照。文書整合のみ・
  ゲート状態の変更なし — 未実施/PARTIAL/BLOCKED はそのまま)
更新: Qwen4-mac (Multica) / 2026-12-22 (VELO-82 — 受入状態の最新証跡との整合:
  VELO-10 の 2026-12-22 M1 正本ゲート実機証跡（upload/download + iperf3 両方向
  `Verdict=PASS`）を §0.1/§0.2/§0.3/§3.5/§4 冒頭/§9.6/付録E.1 に反映 + **付録F 新設**
  （実施記録）。文書整合のみ — ゲート基準・スクリプト成功条件の変更なし。
  **他のゲート（G2 残項目 / G3 / B1〜B8 / G1 / §10 実スリープ発火）は不変 —
  未実施/BLOCKED のまま**)
更新: Qwen4-mac (Multica) / 2026-12-23 (VELO-82 レビュー修正 — PR #70 独立レビュー
  （Claude-mac）の blocking 指摘を受け、**M1 正本ゲートを PASS → PARTIAL に是正**:
  証跡は `verify-bandwidth.ps1 -Mode Both`（15秒×3回）の定量中核 4 項目
  （合算比・CoV・run 完了・送出検証 — `Get-M1GateVerdict` の判定範囲）のみであり、
  **T2b（MultiConn・条件4）・T7（スリープ復帰後）・30秒×5回反復 CoV（条件4/6・
  マトリクスパラメータ）は未実施**。§0.1/§0.2/§0.3/§3.5/§4/§4.5/§9.6/付録E.1/付録F を
  揃え、付録F.2/F.6 に差異と解除条件を記録。文書のみ — ゲート基準・スクリプトは不変)
更新: Claude-mac (Multica) / 2026-12-23 (VELO-86 — §2.6 追加: G2-b/c 相当のモックテストの範囲と、
  実機でなお必要な手順・解除条件。**ゲート状態の変更なし**)
更新: Claude-mac (Multica) / 2026-12-23 (VELO-88 — **付録G 新設**: 残存ゲートの実施試行と証跡レビュー。
  preflight は `NOT_READY`、サービス観測は IPC 成功 0 件。**新たに PASS したゲートはない**)
更新: Claude-mac (Multica) / 2026-12-24 (VELO-91 — **付録H 新設**: 非管理者観測の再試行と証跡レビュー。
  preflight は `NOT_READY`、サービス観測は IPC 成功 0 件。**新たに PASS したゲートはない**)
更新: Claude-mac (Multica) / 2026-12-24 (VELO-101 — §6.1 追加: B3 の再起動中サンプルの扱いと可用性下限を
  実施前に固定。**B3 は未実施のまま・ゲート状態の変更なし**)
更新: Claude-win (Multica) / 2026-12-31 (VELO-91 追試 — **付録H.6 追加**: M1 正本 iperf3 経路の 30秒×5回を
  両方向で実施し定量中核 PASS。§0.1〜§0.3/§3.5/§4/§4.5/付録F.2/H.4 の「30秒×5回 未実施」を更新。
  **T2b / T7 は未実施で M1 は PARTIAL のまま。他のゲートの状態は変更なし**)
更新: Claude-win (Multica) / 2027-01-01 (VELO-301 — **§6.2 追加**: B6 の負荷を製品ホストのプロキシ経由に修正し、
  判定と保留条件を固定。**B6 は未実施のまま・ゲート状態の変更なし**)
位置づけ: Windows 11 実機で**残っている**受入ゲート（G2、M1 download、M1 正本 iperf3 経路、
ブラウザプロキシ残項目、B1〜B8、VELO-60/56 統合後差分 §9 — VELO-64 で追加、
VELO-69 電源復帰信号 §10 — VELO-69 で追加）を、担当者が迷わず実行できる**単一の実行手順**として統合する。
各ゲートの定量基準・設計の正本は既存文書（下表）にあり、本文書は「実行順序・前提・コマンド・
権限・物理操作・エビデンス保存先・判定」を一貫させる。**本文書と正本文書が食い違った場合は
正本文書を優先し、その食い違いを issue に記録すること。**

**2026-12-23 更新（VELO-82 レビュー修正）**: 上記の残存ゲートのうち **M1 download /
M1 正本 iperf3 経路は 2026-12-22 に実施済み**（VELO-10 — 付録F）— ただし正本ゲート
（9 条件）の判定は **PARTIAL**: 定量中核 4 項目（合算比・CoV・run 完了・送出検証）は
両方向 PASS（`-Mode Both`・15秒×3回）だが、**T2b（MultiConn）・T7（スリープ復帰後）は
未実施**（詳細と解除条件は付録F.2/F.6）。当時未実施だった 30秒×5回反復 CoV は
**2026-12-31 に両方向で実施済み**（VELO-91 — 付録H.6）。残る未実施ゲートは
G2 残項目・ブラウザプロキシ残項目・B1〜B8・§9/§10 の残サブケース（実スリープ発火含む）—
現状の一覧は §0.1 が正本。

| 内容 | 正本 |
|---|---|
| M1 ゲートの定量基準（9 条件）・テストマトリクス T1〜T7 | `docs/VALIDATION_PLAN.md` §3.2/§3.3 |
| 物理 NIC 受入（CLI 受入経路・upload PASS の範囲） | `docs/BUILD_GUIDE.md` §9、`DEVELOPMENT_STATUS.md` VELO-10 節 |
| Service/インストーラー設計・ゲート G1〜G4 定義 | `docs/RELEASE_AND_INSTALL.md` §3/§8/§10、`installer/release-manifest.json` |
| サービス登録の手動手順（`sc.exe`） | `docs/BUILD_GUIDE.md` §7.2 |
| 長時間運転ゲート B1〜B8・観測仕様 | `docs/BUILD_GUIDE.md` §11.3/§11.4/§11.5 |
| ブラウザプロキシの残受入項目（NIC 抜去・合算実証） | `docs/BROWSER_PROXY.md` §5.4/§6.3 |
| 実機受入ゲート 1〜8 の状態一覧 | `DEVELOPMENT_STATUS.md`「実機受入ゲート — 未検証項目の状態」 |
| 電源復帰信号の設計・イベント経路の安全ルール | `docs/adr/0016-power-resume-signal-and-immediate-nic-redetection.md`（§10 の正本） |

## 0. スコープと現状（誠実な報告 — 未検証を成功と書かない）

### 0.1 統合対象（本 runbook がカバーする残存ゲート — 現状は 2026-12-22 時点・実施記録は付録B/C/D/E/F。2026-12-23 の VELO-88 試行（付録G）と 2026-12-24 の VELO-91 試行（付録H）で状態が変わったゲートはない。M1 の 2 行は 2026-12-31 の追試（付録H.6）を反映）

| ゲート | 内容 | 現状 | 手順 |
|---|---|---|---|
| G2 | 実機インストール / サービス登録（MSI、SCM 登録・開始/停止/復旧、イベントログ、パイプ ACL、GUI⇄サービス実接続） | **PARTIAL**（2026-12-19 VELO-49: インストール/サービス開始/GUI接続を確認。G2-b/c 等は未実施 — 付録B） | §2 |
| M1 download | download 方向の実機検証（CLI 経路 + 正本 iperf3 `-Reverse` 経路） | **PARTIAL**（2026-12-22 に実施・定量中核 PASS — VELO-10: 正本 `verify-bandwidth.ps1` download（`-Reverse`）判定 PASS（合算 4.744 Gbps・1.999x・CoV 0.0001）+ CLI `benchmark --direction down` 9-run マトリクス合算 4736.5 Mbps = 2.000x（CoV 0.0002）— **付録F**。この日の実施は 15秒×3回だったが、**T1d/T2d の定義どおりの 30秒×5回を 2026-12-31 に実施し定量中核 PASS**（合算 4.742 Gbps・1.998x・CoV 0.0002 — **付録H.6**）。T2b/T7 は正本経路で未実施（M1 iperf3 行参照）。2026-12-21 VELO-72 時点では受信側リスナ不在で TCP 全 closed だった（付録E — 当該日の記録として保持）が、本実施時点で受信側リスナが起動していた（PID 記録あり — 付録F.1）） | §3 |
| M1 iperf3 | 正本定量ゲート `verify-bandwidth.ps1`（T1/T2/T2b 等・9 条件） | **PARTIAL**（2026-12-22 に実施・**定量中核 4 項目は両方向 PASS・9 条件は未充足** — VELO-10: `-Mode Both`（upload 合算 4.746 Gbps・2.000x・CoV 0.0001）+ `-Reverse`（download 合算 4.744 Gbps・1.999x）とも `Evaluated=true, Verdict=PASS`・NIC カウンタ二系統 24 checks PASS（if26=`NetAdapterStatistics` / if18=`PerfCounterRaw`）— **付録F**。**30秒×5回反復 CoV（条件6）は 2026-12-31 に両方向で実施**（upload 合算 4.731 Gbps・1.993x・CoV 0.0070 / download 合算 4.742 Gbps・1.998x・CoV 0.0002 — **付録H.6**）。**未実施: T2b（MultiConn・条件4）・T7（スリープ復帰後）** — スクリプトの `Verdict=PASS` は合算比・CoV・run 完了・送出検証の 4 項目のみを判定し、T2b/T7/反復回数は判定しない（PR #70 独立レビュー・Claude-mac 2026-12-23 — 付録F.2/F.6・解除条件あり）。**pktmon は NOT_OBSERVABLE（非管理者・恒常）** — ゲートオーナー（Codex-mac）が NIC カウンタフォールバックを裏付けとして受入（2026-12-18 upload PASS の pktmon 独立確認は別記録）。歴史的 BLOCKED（受信側 iperf3 サーバー不在 → 2026-12-21 VELO-72 確認: 受信 Mac は ping 到達も LAN 側 TCP 22/5201/5202/8080 全 closed・`verify-bandwidth.ps1 -ListOnly` は exit 0 で候補 NIC 2 本検出 — 付録E）は 2026-12-22 の受信側リスナ起動で解消） | §4 |
| ブラウザプロキシ残項目 | 物理 NIC 抜去中の通信継続、2.5Gbps 超の合算実証、SCM サービス経由のプロキシ経路 | **PARTIAL / BLOCKED**（2026-12-19 VELO-49: §5.3 の基本転送+統計表示を確認。§5.1 未実施・§5.2 は受信側2経路不足で BLOCKED — 付録B） | §5 |
| ブラウザ高速化（WinINET ワンクリック） | §5.4 ゲート A〜E（VELO-54/56: 同意導線・トレイ・復元・NIC 表示/選択） | **PARTIAL**（2026-12-20 VELO-58・PR #50 コードが対象: WPAD 競合拒否 PASS / トレイ常駐・終了時フック PARTIAL / Apply・Restore ラウンドトリップ・ストレス・サービス停止/アンインストール・ブラウザ実通信 BLOCKED — 付録C。**NIC 選択（PR #52 コード）の実機検証: §9.4 を 2026-12-21 に実施（サービス側サブケース PASS・GUI/ケーブルサブケース BLOCKED — 付録D）**） | §5.4 |
| VELO-60/56 統合後差分 | イベント駆動の即時再検出（OS 通知実発火・レイテンシ）・エンジン再構築またぎの統計保持境界・`nics.select` 実サービス経路（GUI 明示/自動選択） | **PARTIAL / BLOCKED**（2026-12-21 Qwen4-win 実機実施・main `373c6d3`・コンソールモード: V1 BLOCKED（ケーブル作業要）・V2/V3 PARTIAL（サービス側サブケース PASS・ケーブル/GUI サブケース BLOCKED）・V4 部分 PASS — **付録D**。独立レビュー VELO-65: 準備 PR #55 APPROVED（Codex-mac）+ 実機証跡 APPROVED WITH LIMITATIONS（Codex-win・FAIL 証拠なし）。SCM 固有用語はコンソールモードでも免除されず G2-b/c は BLOCKED のまま。**2026-12-21 VELO-72: §9 サービス側サブケースを現 main `ef12350`（VELO-69 マージ後）で回帰実施 — 全 PASS・退行なし（付録E）**） | §9・付録D/E |
| VELO-69 電源復帰信号 | スリープ復帰時の即時 NIC 再検出（OS 電源通知の実発火 — `PBT_APMRESUMEAUTOMATIC` / `PBT_POWERSETTINGCHANGE`・復帰からのレイテンシ・B8 のイベント駆動補完） | **PARTIAL**（2026-12-21 VELO-72 実機実施・付録E: 製品 P/Invoke と同一のネイティブ登録 2 種は製品インスタンスと並存してもの両方成功 = 登録パス PASS・**実スリープ発火は BLOCKED（ユーザーの物理操作必要）**・SC_MONITORPOWER ディスプレイサイクルは本機で no-op（DisplayLink USB + 仮想含む 5 ディスプレイ）・**F1: `Failure` が製品コードで log されず §10.3 step 2 が空転** — 起動ログへの登録結果記録を提案） | §10・付録E |
| VELO-102 TCP RTT | `SIO_TCP_INFO` による RTT の実取得（物理 NIC ごとの値の妥当性・`statistics` / CLI / GUI への表示・未取得時の「未実測」表示） | **未実施**（コードレベルのみ。物理 NIC での確認は G2 / B ゲートの実施時に、同じ宛先への `ping` などと比較して記録する） | §2・§6 |
| VELO-103 GUI の残機能 | 24 時間グラフ・設定画面の描画、ミニモニターの最前面 / 透過 / クリック透過 / 移動 / 再起動後の復元、高 DPI・複数モニター（モニターを外した後の復元を含む）、トレイの追加項目、CPU / メモリの値の妥当性、SCM 起動（`LocalService`）での `app-rules.json` の保存と `config` の ACL | **PARTIAL**（2026-12-25 VELO-112・`641ebca`: 描画・テーマ・トレイ・ミニモニターの基本動作・アプリ別設定の編集は PASS。DPI の異なるモニターでミニモニターが欠ける不具合は FAIL → `ed287ec` で修正し、同日の再確認で PASS（記録は issue VELO-103）。 速度グラフの更新間隔は VELO-257 で WPF と G2 モックを用いて計測（§2.7）。負荷時の CPU/メモリは VELO-263（2026-12-30・隔離した製品サービスホスト＋合成負荷 — 製品の `MultiLANServiceHost` をテストハーネスから起動し WPF を名前付きパイプで照合・非昇格・CPU 表示は IPC 値と 19/19 件一致（32 論理プロセッサ = 100% 基準）・メモリ表示は IPC 値と 20/20 件一致（単位 `MB`）だが IPC のワーキングセットは外部 Win32 計測（同一 PID）と 19/20 件で 1,560–1,592 KiB 大きく照合幅 1 MiB を外れ、残り 1 件は −176 KiB で照合幅内（原因は VELO-281 で再現・修正した機序によると推定（当時のバッファーサイズは未記録） — 修正後の隔離ホストの再計測では IPC と外部 Win32 計測が 60/60 件で照合幅内。WPF 表示と `LocalService` では再計測していない）— 物理 NIC 帯域負荷ではない）で観測済み。24 時間範囲は VELO-265（合成スナップショット 86,402 件の描画性能 — PR #195）と VELO-266（`tests/MultiLAN.Throughput.WpfSoak` による短時間の壁時計スモーク — PR #196）を記録済み。合成 IPC での実時間 24 時間の連続表示は VELO-284 で完了（§2.8）。`LocalService` での保存と ACL、モニターの物理的な取り外し、物理 NIC 帯域負荷下での CPU/メモリは未実施。アプリ別設定は通信に未適用のため、経路の実機検証は G3 以降） | `docs/USER_MANUAL.md` §5.5〜§6 の操作を行い、G2 と併せて記録 |
| VELO-114 本体画面の DPI 変更 | DPI の異なるモニターへ移したときの本体画面の大きさ（論理サイズの維持・最小 820×520 の確保）、手動リサイズ・最大化・スナップ・トレイ復元との両立 | **未完了**（2026-12-26 VELO-115・`a0c7d85`: 手順 1〜9 PASS、手順 10・11 未実施（所有者の操作が必要）。`41b21cc` で FAIL だった手順 6 は修正後に PASS） | §12 |
| B1〜B8 | 長時間運転・NIC フラップ・再起動/復旧・Tailscale 併存・復元・多数接続・Speedtest 形式・スリープ復帰 | **すべて未実施（総合ゲート未完了）** — B1〜B8 本体はいずれも未実施。個別サブ項目の BLOCKED 理由/解除条件は §9.6/付録E.1、補足観測（B8 のイベント駆動登録パスのプローブ PASS・B4 の排除観測 — **いずれも B ゲートの PASS ではない**）は付録C/D/E 参照。B2/B4/B6/B8 の観測部分はコンソールモードで実施可能 — §9.1/§9.6。B8 のイベント駆動補完は §10 | §6 |

### 0.2 実施済み・本 runbook の対象外（混同しない）

- **upload 方向の CLI 受入ゲート PASS**（2026-12-18・VELO-10/26・`accept-physical-nics.ps1` +
  `multilan sink` + NIC カウンタ + pktmon）: 合算比 1.967x（5 run）/ 2.00x（1 GB/接続）、
  CoV 0.0372 / 0.0004。**この PASS の範囲は upload 方向・CLI 受入経路のみ**（経緯と限界は
  `DEVELOPMENT_STATUS.md` VELO-10 節が正本）。
- ツール側の修正（VELO-18 カウンタ互換、VELO-20 `PerfCounterRaw` フォールバック + 三値判定、
  VELO-27 判定修正）は実施済み。**M1 正本ゲート（iperf3 経路）は 2026-12-22 に実施済み**
  （upload + download 両方向 — 付録F。それまでの「未実行」は置き換え）— ただし正本ゲート
  （9 条件）の判定は **PARTIAL**: 定量中核 4 項目（合算比・CoV・run 完了・送出検証）は
  両方向 PASS だが、**T2b（MultiConn）・T7（スリープ復帰後）は未実施**
  （付録F.2/F.6 — PR #70 独立レビュー・Claude-mac 2026-12-23）。30秒×5回反復 CoV は
  2026-12-31 に実施済み（付録H.6）。
- CI の MSI ビルド + 静的検査（VELO-22/41）は実施済み。**インストールの成功ではない**。

### 0.3 混同禁止の 3 つの分離

1. **upload PASS（2026-12-18）と download/正本 iperf3 実施（2026-12-22）は別の出来事。**
   download 方向（T1d/T2d）の実効帯域・カウンタ整合・Tailscale 共存は 2026-12-22 に実測
   （両方向 `Verdict=PASS` — 定量中核。9 条件は PARTIAL・§0.1/付録F.2 参照）— ただしこれは
   2026-12-18 の CLI 受入経路 upload PASS の範囲を遡及的に広げるものではない。アプリレベルの受信バイトは NIC カウンタ/pktmon の裏付けなしに
   成功扱いしない（`docs/VALIDATION_PLAN.md` §5）— 2026-12-22 の run は pktmon が
   NOT_OBSERVABLE（非管理者）で、NIC カウンタ二系統のフォールバックをゲートオーナーが
   受入（付録F.2 — 受入の経緯を記録し、基準は変更していない）。
2. **CLI 受入経路 ≠ 正本 iperf3 経路。** upload PASS は `accept-physical-nics.ps1`（製品 CLI +
   生 TCP シンク）経路による。M1 帯域合算の**正本**は `verify-bandwidth.ps1`（iperf3 ベース・
   `docs/VALIDATION_PLAN.md` §3.3）であり **2026-12-22 に実施**（§4・付録F —
   upload 4.746 Gbps・2.000x / download 4.744 Gbps・1.999x・定量中核は両方向 PASS・
   9 条件は PARTIAL: T2b/T7 未実施 — 付録F.2/F.6。30秒×5回は 2026-12-31 に実施 — 付録H.6）。両経路の実測記録は互いを
   補強する別記録であり、代替関係ではない。iperf3 は `multilan transfer` /
   `multilan benchmark` の生 TCP フレーミングと制御プロトコルが互換ではなく、受信側に
   iperf3 を使えない（`docs/BUILD_GUIDE.md` §9.1 の注記）。受信側に使うのは**生 TCP シンク**
   （`multilan sink` / `multilan source` / `verify-bandwidth.ps1 -Sink`）。
3. **Service/GUI 経路（G2・B1〜B8）≠ WFP live 検証（G3）。** G2/B ゲートはユーザーモードの
   サービスのライフサイクルと GUI 接続の検証であり、WFP の live 登録・実トラフィック誘導は
   **何も検証しない**。WFP（G3）はドライバー導入・署名（G1）を前提にした別ゲート（§8）であり、
   本 runbook のいずれかの手順を実施しても G3 は progress しない。

### 0.4 名前衝突に注意（B1〜B3）

`DEVELOPMENT_STATUS.md` の VELO-10/19 節にある「blocking 項目 B1/B2/B3」は**帯域合算受入の
測定手法の欠陥項目**（オーバーヘッド支配・USB NIC カウンタ不能・三値判定欠如）で、
VELO-20 で解消済みの歴史的項目。本 runbook の **B1〜B8 は `docs/BUILD_GUIDE.md` §11.3 の
長時間運転 Windows 実機ゲート**であり、別のもの。混同しないこと。

### 0.5 本文書自体の検証状況（2026-12-19・macOS 上での静的検証のみ）

- 本文書は macOS 上で作成。**Windows 実機で実行していない** — §1〜§6 の手順そのものは
  実機で未検証であり、初回実行時はスクリプトの調整点（アダプター除外パターン、iperf3 パス、
  `-Sink` のファイアウォール例外など）が出得る（`docs/VALIDATION_PLAN.md` §5）。
- 実施した検証: 参照スクリプト・文書ファイルの存在、Markdown リンクの整合、
  記載コマンドの引数が各スクリプトの `param` ブロックと一致することの照合、
  変更が `docs/` 配下に限定されることの確認。**「手順が実機で動くこと」は検証していない。**

## 1. 共通前提（全ゲート）

### 1.1 環境

| 項目 | 要件 |
|---|---|
| 測定側マシン | Windows 11 x64 実機、物理 NIC 2 本以上（Up・IPv4 あり）。参考構成（MURAKUMO）: Killer E3100G 2.5GbE + USB 2.5GbE + Tailscale |
| PowerShell | **7（pwsh）推奨**。スクリプトは UTF-8（BOM なし）規約で、Windows PowerShell 5.1 は非日本語ロケールホストで日本語を誤デコードし構文解析に失敗する既知の制限あり（`docs/BUILD_GUIDE.md` §6.3）。日本語環境（CP932）の 5.1 でも同様に失敗する。`accept-physical-nics.ps1` とその lib は BOM 付きにした（VELO-119・5.1 での再検証待ち）。`nic-inventory.ps1` も BOM 付きにした（VELO-166・5.1 実機での実行は未検証） |
| .NET | .NET 10 SDK（`multilan` / サービスのビルドに使用）。既ビルド成果物を使う場合は `-CliPath` / `-SkipBuild` 等で指定 |
| 受信側（§3/§4/§5 で使用） | LAN 内で到達可能なマシン。**M1 は LAN 内 10GbE サーバー必須**（`docs/VALIDATION_PLAN.md` §0）。upload 測定では生 TCP シンク（`multilan sink`）、download 測定では生 TCP ソース（`multilan source`） |
| Tailscale | Up 状態で実行（H3 併存検証・`-CheckTailscale` 使用時）。TAP-Windows / Wi-Fi は既定除外のままでよい |
| 測定先ルール | トラフィックは明示指定した受信側/URL のみへ送信。第三者 Speedtest 等への自動大量通信はしない（Speedtest 公式アプリ/ブラウザはユーザー向け参照のみ — §6 B7） |
| セーフティ | どのゲートも Windows ネットワーク設定（ルート/DNS/プロキシ/アダプター/ファイアウォール）を**変更しない**。スクリプトは読み取り + 明示宛先のトラフィック生成のみ |

### 1.2 ビルド（測定側・初回のみ）

```powershell
cd <リポジトリ ルート>
.\scripts\build.ps1                      # restore/build/test（Release）。終了コード 0 = 成功
# CLI の実体: src\MultiLAN.Cli\bin\Release\net10.0\multilan.exe
# サービス exe（G2 の手動登録用・§2 参照）:
dotnet publish src/MultiLAN.Service -c Release -o C:\tools\multilan-service
```

### 1.3 権限・物理操作一覧（ゲート別）

| ゲート | 管理者権限 | 物理操作 | 備考 |
|---|---|---|---|
| G2（§2） | **必須**（MSI インストール・SCM・イベントログ） | 不要 | テストマシンでのみ実施。CI の MSI は**未署名**（G1 未実施） |
| M1 download（§3） | 不要 | 不要 | 受信側の起動は受信側マシンで |
| M1 iperf3（§4） | 不要 | 不要 | iperf3 サーバー側でのみサーバー準備 |
| ブラウザプロキシ（§5） | 不要 | **項目 1 のみ NIC ケーブル抜去・再接続** | アダプター無効化（設定変更）はしない |
| B1（§6） | 観測は不要 | 不要 | サービスは G2 または BUILD_GUIDE §7.2 手順で登録済みであること |
| B2（§6） | 不要 | **NIC ケーブル抜き差し**（各 NIC 3〜5 回） | |
| B3（§6） | **必須**（`sc stop/start`・強制終了） | 不要 | |
| B4（§6） | 不要 | 不要 | トラフィックは `multilan transfer`（§4 の環境と組み合わせ） |
| B5（§6） | **必須**（サービス停止・削除） | 不要 | |
| B6（§6.2） | 不要 | 不要 | 所有者が承認した公開 IPv4 の宛先が必須 |
| B7（§6） | 不要 | 不要 | 定量判定は §3/§4 の M1 が正本 |
| B8（§6） | 不要 | **スリープ → 復帰操作** | VELO-69 以降はイベント駆動の即時再検出も対象（§10 — B8 の周期フォールバック観測はそのまま） |
| pktmon（任意の独立確認） | **必須** | 不要 | VELO-10 と同じ任意確認手段 |

### 1.4 推奨実行順序

> **各ゲート実施前に preflight（§11.1）を 1 コマンドで実行する**（読み取り専用・
> トラフィックなし）。FAIL / BLOCKED の項目を解消（または解除条件を記録）してから
> 実施する。ゲート完了後の成果物は §11.2 の静的バリデーションにかけてから報告する。

1. **G2（§2）** — サービスを SCM に登録する。B3/B5 は登録済みサービスが前提、B1/B2 等は
   G2 で登録したサービスに attach して実行する方が自然。
2. **B1〜B8（§6）** — サービス登録済み状態で実施。B1 は 5〜24 時間と長時間なので
   夜間スケジュールを推奨。観測中に**同じマシンでの大容量転送を行わない**（カウンタ/IPC 観測の
   汚染を避ける）。B4/B6 だけは明示的にトラフィックを流すゲート。
3. **M1 download（§3）→ M1 iperf3（§4）** — LAN 内受信側（10GbE サーバー）が必要。
   定量測定は直列で実行する（他トラフィックが CoV と送出検証を壊す）。
4. **ブラウザプロキシ残項目（§5）** — 項目 2 は 2.5Gbps 超を配信できる許可済み測定先の確保が
   前提（未確保なら BLOCKED のまま）。
5. **VELO-60/56 統合後差分（§9）** — 上記の順序に依存せず単独で実施できる（コンソールモード・
   管理者不要・ケーブル物理操作のみ）。§9 は SCM 固有用語を免除しない（§9.1 参照）。
6. **VELO-69 電源復帰信号（§10）** — 上記の順序に依存せず単独で実施できる（コンソールモード・
   管理者不要・**スリープ → 復帰のユーザー操作**が必要）。§10 も SCM 固有用語を免除しない
   （SCM 登録サービスでのスリープ復帰は G2 前提のまま BLOCKED — §10.4）。

各ゲート完了時は §7 の報告ルール（`DEVELOPMENT_STATUS.md` 更新 + エビデンス添付）に従う。

## 2. G2 — 実機インストール / サービス登録ゲート

設計の正本: `docs/RELEASE_AND_INSTALL.md` §3/§8（G2 行）。手動登録手順: `docs/BUILD_GUIDE.md` §7.2。
**CI は MSI をビルドして静的検査するのみで、インストールもサービス登録もしない** — 本ゲートが
実機での初回検証。

### 2.1 前提条件

- Windows 11 x64 実機 + **管理者権限**（UAC 昇格セッション）。
- **未署名 MSI**（`VELOCIX-<version>-x64.msi`）の入手:
  - CI `package-msi` ジョブの成果物 `velocix-msi-unsigned`（`docs/BUILD_GUIDE.md` §10.2）、または
  - Windows 開発マシンで `pwsh -File scripts/build-release.ps1 -BuildMsi`（.NET 10 SDK + WiX 5 必要）。
  - 未署名のため SmartScreen / 警告ダイアログが出ることは想定内。**「署名済みインストーラー
    の検証」ではない**（G1 未実施 — §8）。インストールは承認の得られたテストマシンでのみ実施。
- .NET 10 **ランタイム**（framework-dependent のためターゲットマシンに必要 — G2 で実物確認する
  対象そのもの。静的な前提検査 `verify-release-prerequisites.ps1` はインストール済み証明ではない）。
- GUI 確認用に `MultiLAN.Desktop.exe`（MSI ペイロード同梱 or ビルド成果物）。
- パイプ ACL 確認用に**非昇格・非管理者の通常ユーザーセッション**（G2-c）。

### 2.2 手順

```powershell
# --- G2-a: MSI インストール / レイアウト / サービス自動登録 -------------------
New-Item -ItemType Directory -Force artifacts\g2 | Out-Null
msiexec /i VELOCIX-0.1.0-x64.msi /L*v artifacts\g2\install.log
# 確認:
Get-Service MultiLAN                      # Status=Running, StartType=Automatic
sc.exe qfailure MultiLAN                  # 復旧: 1/2 回目 failure で restart・60 秒遅延・1 日リセット
Get-ChildItem "C:\Program Files\VELOCIX"  # manifest requiredFiles のレイアウト（Desktop/Service/CLI）
# Start Menu ショートカット（VELOCIX）が存在する
# アップグレード: 新バージョン MSI を同じ手順でインストール → サービス停止→ファイル置換→開始
#   （GUI は Unavailable → 自動再接続を観察）。アンインストール:
msiexec /x VELOCIX-0.1.0-x64.msi /L*v artifacts\g2\uninstall.log
# 確認: サービス登録消滅 / %ProgramFiles%\VELOCIX 削除 / ショートカット削除。
#   %ProgramData%\VELOCIX\logs のログと config の設定は保持される（RELEASE_AND_INSTALL §5）

# --- G2-b: SCM ライフサイクル（再インストール後） ------------------------------
sc.exe start MultiLAN ; sc.exe stop MultiLAN     # Graceful 停止/開始（終了コード 0）
Stop-Process -Name MultiLAN.Service -Force       # クラッシュ想定 → SCM 復旧（~60 秒）で自動再起動
Start-Sleep 90 ; Get-Service MultiLAN            # Running に復帰
sc.exe config MultiLAN start= delayed-auto       # 遅延起動のハードニング（MSI v1 は standard auto。
                                                 #   RELEASE_AND_INSTALL §3.2 の手順どおり調整し記録）
# イベントログ: サービス出力が Application ログが出るか + ソースのレジストリ登録有無を確認
Get-WinEvent -LogName Application -MaxEvents 50 | Where-Object ProviderName -match 'MultiLAN|VELOCIX'
Test-Path 'HKLM:\SYSTEM\CurrentControlSet\Services\EventLog\Application\MultiLAN'
#   ※ ソース自動登録の有無は G2 の実機確認項目（RELEASE_AND_INSTALL §3.3）。未登録なら
#     手動登録手順を記録する
# ファイルログ（VELO-98・RELEASE_AND_INSTALL §3.3）: 作成・ACL・証跡の行を確認し、すぐに保存する
icacls "$env:ProgramData\VELOCIX\logs"           # SYSTEM / Administrators = F、LOCAL SERVICE = M のみ・継承なし
Get-Content "$env:ProgramData\VELOCIX\logs\service-*.jsonl" -Encoding UTF8 |
  Select-String 'service host started|Power notification|NIC inventory changed|proxy.start -> ok'
Copy-Item "$env:ProgramData\VELOCIX\logs" artifacts\g2\service-logs -Recurse
# （推奨）マシン再起動 → サービスの自動開始と GUI の自動再接続を確認

# --- G2-c: 名前パイプ ACL の強制（ADR 0004 §8 / ADR 0011 §6） ------------------
# 非昇格・非管理者の通常ユーザーセッションで GUI/クライアントを起動 → 接続拒否
#   （GUI は「権限不足」= Error を明示表示。Access denied）
# INTERACTIVE の管理者ユーザーの非昇格プロセス → 接続成功（ReadWrite|Synchronize）
#   （VELO-31 で修正済みの ACL。回帰テスト PipeAclTests は CI 済み — 実 ACL 強制の
#     実機確認が本項）

# --- G2-d: GUI ⇄ サービス実接続 ----------------------------------------------
# MultiLAN.Desktop.exe を起動 → 1 秒ポーリングで接続 → ライブ統計（NIC 一覧/状態）表示
# サービス停止中 → GUI が Unavailable 表示（クラッシュしない）→ サービス開始 → 自動再接続
# （任意）新旧バージョン混在 → ProtocolMismatch を明示（嘘データを出ない — RELEASE_AND_INSTALL §3.4）

# --- G2-e: 設定ディレクトリの ACL と保持（VELO-110・RELEASE_AND_INSTALL §4.1） ----
# 管理者 PowerShell。インストール済みの状態で始める
$config = "$env:ProgramData\VELOCIX\config"
function Show-ConfigState {
  icacls "$env:ProgramData\VELOCIX" ; icacls $config ; icacls "$config\*"
  Get-FileHash "$config\*" | Format-Table Hash, Path -AutoSize
}
Set-Content "$config\g2-keep.txt" 'keep'         # 保持の確認用（製品の設定ではない）
Show-ConfigState | Tee-Object artifacts\g2\config-installed.txt
#   config: SYSTEM / Administrators = F、LOCAL SERVICE = M、OWNER RIGHTS = Rc のみ・(I) なし
#   VELOCIX: 同上。ただし LOCAL SERVICE = RX で (OI)(CI) なし
icacls $config /grant "*S-1-5-32-545:(OI)(CI)M"  # 修復の確認用に ACL を崩す
msiexec /fa VELOCIX-0.1.0-x64.msi /L*v artifacts\g2\repair.log        # 完了を待つ
Show-ConfigState | Tee-Object artifacts\g2\config-repaired.txt         # ACL が元どおり・ハッシュ不変
msiexec /x VELOCIX-0.1.0-x64.msi /L*v artifacts\g2\uninstall-config.log
Show-ConfigState | Tee-Object artifacts\g2\config-uninstalled.txt      # ファイルが残る
msiexec /i VELOCIX-0.1.0-x64.msi /L*v artifacts\g2\reinstall.log
Show-ConfigState | Tee-Object artifacts\g2\config-reinstalled.txt      # ACL・ハッシュが同じ
Remove-Item "$config\g2-keep.txt"
# 非昇格の通常ユーザー: 一覧・作成・名前変更がすべて「アクセス拒否」になる
#   Get-ChildItem $env:ProgramData\VELOCIX\config
#   Set-Content $env:ProgramData\VELOCIX\config\x.txt x
#   Rename-Item $env:ProgramData\VELOCIX\config config2
# LocalService の書き込み: GUI でアプリ別ルールを保存し、app-rules.json の更新を確認する
```

### 2.3 エビデンス保存先

`artifacts/g2/`（リポジトリルート配下・gitignore 済み）:

- `install.log` / `uninstall.log`（`msiexec /L*v`）
- `Get-Service` / `sc qfailure` 等のコマンドトランスクリプト（`Start-Transcript` /
  `Tee-Object` で保存）
- イベントログのエクスポート（`wevtutil epl Application artifacts\g2\application.evtx` 等）
- サービスのファイルログ（`artifacts\g2\service-logs\` — G2-b でコピー）
- GUI のスクリーンショット（接続時 / Unavailable 時 / 権限不足時）
- インストールレイアウトの一覧（`Get-ChildItem` 出力）

完了後、成果物一式を zip 化して issue に添付し、`DEVELOPMENT_STATUS.md` の検証ログを更新する（§7）。

### 2.4 判定（PASS / PARTIAL / FAIL）

| 判定 | 基準 |
|---|---|
| PASS | G2-a〜e すべてが期待どおり（インストール/アップグレード/アンインストール、登録・開始/停止/復旧、イベントログ、ACL 強制、GUI 再接続）。遅延起動の調整結果も記録済み |
| PARTIAL | 主要項目は確認できたが、一部サブ項目を環境で実施不能（例: 第二ユーザーセッションが用意できない → ACL 拒否側未確認）。**理由を明記し、PASS にしない** |
| FAIL | 期待に反する挙動（サービス未登録/未開始、復旧しない、ACL が反転、GUI クラッシュ、ネットワーク設定の変更の観測） |

### 2.5 現状

**PARTIAL（2026-12-19・VELO-49・付録B）。** G2-a（MSI インストール・終了コード 0）、
サービス登録・開始（`Running` / `Automatic`）、G2-d（GUI「接続済み」・転送統計表示）を
実機確認。G2-b（SCM ライフサイクル: 停止/開始/復旧/再起動）、G2-c（パイプ ACL の実強制）、
イベントログ、アップグレード/アンインストール、遅延起動調整は**未実施**。
スリープ復帰時の NIC 再検出は manifest の G2 記述にあるが、実測は **B8（§6）**
で実施する（二重計上しない — G2 の報告からは B8 を参照する）。

### 2.6 モックテストの範囲と、実機でなお必要な手順（VELO-86）

G2-b/c のうち実機を必要としない状態遷移を自動テスト化した。**合格しても G2 の証跡にはならず、
G2 は PARTIAL、G2-b/c は BLOCKED のまま**（§2.5 / §9.6）。

```powershell
dotnet test MultiLAN.sln -c Release --filter "Gate=G2-mock"    # 全ケース
dotnet test MultiLAN.sln -c Release --filter "Case=G2M-08"     # 1 ケースのみ
```

macOS で「domain sockets の path length」エラーが出る場合は、`TMPDIR` を短いパスにする。

| ケース | 自動テストで確認する内容 | 対応する実機項目 |
|---|---|---|
| G2M-01 | GUI 先行起動 → サービス開始 → 停止 → 再開始にポーリングだけで追従（利用不可 ⇄ 接続済み） | G2-b 停止/開始、G2-d 再接続 |
| G2M-02 | 同意後の proxy start/stop と、表示・ポート開放/解放の一致 | §5.3 手順 1/3 |
| G2M-03 | GUI で同意を拒否 → サービスへ `proxy.start` が送られない | §5.3 手順 1 |
| G2M-04 | 同意フラグなしの IPC 要求 → `ConsentRequired` で拒否・監査ログ・ポート未開放 | 実機項目なし（IPC 契約） |
| G2M-05 | 接続拒否 → GUI は「エラー」+ `Access denied`、サービスは無影響、許可後に復帰 | G2-c（表示側のみ） |
| G2M-06 | 高速化中のサービス停止 → ポート解放・GUI 警告 → 停止操作で元の設定へ復元。再開始後はプロキシ無効のまま | §5.3 手順 4、§5.4 手順 9 |
| G2M-07 | IPC サーバーの再試行上限超過 → ホスト `Error`・GUI「利用不可」・停止は可能（ホスト単体。プロセスの終了は G2M-14） | G2-b 復旧（下の注意を参照） |
| G2M-08 | サービスプロセス強制終了 → 非 0 終了・GUI「利用不可」→ 再起動後に再接続、プロキシは無効 | G2-b 強制終了（SCM 再起動を除く） |
| G2M-09 | 起動失敗 → 終了コード 1 と理由のログ | G2-b 復旧の契機 |
| G2M-10 | SIGTERM → 終了コード 0・ポート解放（**Windows ではスキップ**と表示） | G2-b 正常停止 |
| G2M-11 | 未起動 / 切断 / 拒否 / 版不一致 / 不正応答ごとの日英表示・理由・古い値の消去・復帰 | G2-c/d の表示内容 |
| G2M-12 | 操作直前にサービスを失った場合、失敗理由を表示し成功と表示しない | G2-d |
| G2M-13 | GUI 異常終了後、次回起動の GUI がサービスなしでも退避ファイルから復元 | §5.4 C/D |
| G2M-14 | 再試行上限超過 → 診断ログ・ポート解放・終了コード 1 → 再起動後に再接続、プロキシは無効（VELO-87） | G2-b 復旧の契機（SCM 再起動を除く） |
| G2M-15 | ファイルログに起動・電源通知の登録結果・`proxy.start -> ok` が残り、強制終了後も読める。ポーリングの行は残らない（VELO-98） | G2-b の証跡（SCM と ACL を除く） |
| G2M-16 | ログを書けない・設定値が不正でも、サービスは動き続けて警告を出す（VELO-98） | 実機項目なし |
| G2M-17 | 起動失敗の理由がファイルログに残る（VELO-98） | G2-b 復旧の契機 |

**モックである部分**: NIC 一覧、パイプ ACL の拒否（クライアント側で例外を注入）、Windows プロキシ設定
（メモリ上）、同意ダイアログ、クラッシュ後の再起動（テストが起動する）。G2M-08〜10 と G2M-14〜17 は実際の
`MultiLAN.Service` をコンソールモードの子プロセスとして起動するが、SCM には登録しない。

**実機でなお必要な項目と解除条件**:

| 項目 | 手順 | 解除条件 |
|---|---|---|
| SCM 開始/停止、強制終了後の約 60 秒での自動復旧、再起動後の自動開始、遅延起動 | §2.2 G2-b | 管理者セッションと操作の承認 |
| イベントログの出力とソース登録 | §2.2 G2-b | 同上 |
| ファイルログの LocalService による書き込みと ACL（VELO-98） | §2.2 G2-b | 同上 |
| パイプ ACL の実拒否（非対話・非管理者）と許可側 | §2.2 G2-c | 管理者が登録した SCM サービス + 第二ユーザーセッション |
| WPF の描画・テーマ・高 DPI・実ダイアログ | §2.2 G2-d、§8 | Windows の対話セッション |
| 実 WinINET 設定の適用/復元 | §5.4 | 競合のないプロキシ設定の Windows ユーザー |
| 物理 NIC の抜去、スリープ復帰、Tailscale 停止/起動 | §5.1、§6、§10 | ケーブル・電源操作、Tailscale 操作の承認 |

**注意（VELO-87・SCM の復旧は実機未確認）**: 再試行上限を超えると、サービスはログに
`IPC accept loop gave up` と `exiting with code 1` を残して終了する（以前は `Running` のまま応答しなかった）。
SCM は約 60 秒後に再起動する想定だが、1 日以内の 3 回目の失敗では再起動しない設定のため、その場合は
原因を確認して手動で開始する。再起動後のプロキシは無効なので、GUI で有効にし直す。

### 2.7 速度グラフの更新間隔（VELO-257）

2026-12-30、Windows 11 26H2（ビルド `26300.10251`）の非昇格対話セッションで、
main `947ebaf4317f85459fed4acb91842e7f41b19927` に一時観測を加え、.NET SDK `10.0.405` で
Release ビルドした `MultiLAN.Desktop.exe` を起動した。GUI 設定は未作成の測定用 JSON から開始した。
G2M-11 の正常系と同様に `IpcServiceConnection` へスクリプト化した `IIpcTransport` を注入し、
`MockServiceConnection.SampleStatistics()` の合成カウンターと `MockNicInventory` を使用した。
WinINET ストアと退避先にはメモリ実装を使った。

受信側の `ThroughputChartControl.Chart` 依存関係プロパティが WPF バインディングで更新され、
`ThroughputViewModel.History` に新しいサンプルがあるとき、UI スレッド上で `Stopwatch` の経過時間を記録した。
欠測確認用にモックの統計応答の連番も記録した。同じ GUI プロセスで設定欄に `0.5` を入力し、
WPF のオートメーションピアで「適用」を実行した。測定用 JSON への保存も確認した。

| 設定 | 有効サンプル | 定常状態の間隔数 | 中央値 (ms) | 最小–最大 (ms) | 定常区間の欠測 |
| --- | ---: | ---: | ---: | ---: | ---: |
| 既定 1 秒 | 26 | 25 | 1010.866 | 1003.610–1019.571 | 0 |
| 変更後 0.5 秒 | 26 | 25 | 513.262 | 510.607–517.706 | 0 |

起動時の統計応答 #1 は差分計算の基準となり、グラフ上は未測定だった。設定変更直後は即時ポーリングが
走り、統計応答 #28 が直前の応答から約 36 ms で到着したため、サンプラーの 250 ms 最小間隔により
グラフへの追加がなかった。定常区間には #2–27 と #29–54 を採用した。両区間で連番の欠落と
グラフの未測定サンプルは 0 件だった。生ログは VELO-257 の添付 CSV を参照。

この計測で確認したのは、モック応答を受けた WPF グラフへのサンプル到着と設定間隔の反映。
実サービスの名前付きパイプ、画面フレームの提示時刻、物理 NIC の帯域、長時間連続表示は計測範囲外。

後続の記録（2026-12-30〜31）: 負荷時の CPU/メモリは隔離した製品サービスホスト＋合成負荷で VELO-263 が
観測済み（§0.1 の VELO-103 行参照 — 物理 NIC の帯域負荷ではない）。24 時間範囲は VELO-265 が合成
スナップショット 86,402 件で描画性能を、VELO-266 が `tests/MultiLAN.Throughput.WpfSoak` で短時間の
壁時計スモークを記録した。合成 IPC での実時間 24 時間の連続表示は §2.8 を参照。

### 2.8 速度グラフの実時間 24 時間連続表示（VELO-284）

Claude-win が Windows 11（ビルド `26300`、.NET `10.0.16`）の非昇格対話セッションで、
main `290a0d3a882031cbcc7d6f1e017d0ba01eca3c7b` の Release 版
[`MultiLAN.Throughput.WpfSoak`](../tests/MultiLAN.Throughput.WpfSoak/README.md) を
`--duration-seconds 86400` で実行した。期間は 2026-12-31 09:19:13 ～ 2027-01-01 09:19:18 JST。

| 項目 | 結果 |
| --- | --- |
| 判定 | `completed`（終了コード 0）、例外 0 件、終了処理成功 |
| 24 時間範囲での表示時間 / 実経過時間 | 86,400.02 秒 / 86,401.11 秒 |
| 送受信両グラフの有効更新 | 85,468 回 |
| 最大更新空白 | 3.57 秒（停止判定 5 秒） |
| Private Bytes（表示開始 1 時間以降） | 278.9～290.0 MiB、線形回帰の傾き +0.07 MiB/時 |

実行記録ではスリープ・再起動・ロック・スクリーンセーバーは検出されなかった。
他のウィンドウによる遮蔽は未計測。結果の適用範囲は合成 IPC（G2 モック）での WPF 描画に限る。
実サービスでの B1、物理 NIC 負荷、G2 全体の受入にはそれぞれの実機証跡が必要。

証跡は Multica の VELO-284 にある Claude-win の Run `01a2c975-ee1a-74c8-afe5-d5fa06c7e41c` と、
Codex-win の独立照合コメント `01a2cea9-c8b9-76d6-8fbe-e0b9a562e02b` に添付された
`summary.json`、`memory.jsonl`（1,441 件）。

## 3. M1 download — download 方向の実機ゲート

正本: `docs/VALIDATION_PLAN.md`（T1d/T2d・§3.3 の定量ゲートを download 方向に適用）。
**upload PASS（§0.2）は本ゲートを充足しない。** 検証対象: download 方向の実効帯域・合算速度・
**受信 NIC カウンタ整合**・Tailscale 共存・停止後復元。

### 3.1 前提条件

- §1.1 の共通前提 + **LAN 内受信側**（10GbE サーバー推奨・許可済み）。
- 受信側で download peer を起動（**受信側マシンで**・常駐）:

```powershell
# 受信側（CLI 経路用）:
multilan source --port 5201
# 受信側（正本 iperf3 経路用）: iperf3 サーバーは -R 逆方向で受ける（§4.1 参照）
```

- 管理者権限不要・物理操作不要。

### 3.2 手順（CLI 製品経路 — VELO-35 `benchmark --direction down`）

```powershell
New-Item -ItemType Directory -Force artifacts\m1-download | Out-Null

# 0. 事前診断（読み取り専用・初回必須 — BUILD_GUIDE §9.2 と同じ）
.\scripts\nic-inventory.ps1 -SampleIntervalSec 10
#    → 候補 NIC が 2 本未満なら中断してアダプター状態を確認

# 1. 単独 NIC ベースライン（T1d・各 NIC・5 回・30 秒）
multilan benchmark --host <受信側IP> --port 5201 --direction down `
  --nic-exact <NIC名|ifIndex> --connections 4 --duration 30 --json |
  Tee-Object artifacts\m1-download\down_single_<NIC>_run1.json
#    （run2..run5 を繰り返す。--duration は接続確立 + ランプアップを含む — 短すぎると
#     起動オーバーヘッドが実効レートを押し下げる: VALIDATION_PLAN §3.1）

# 2. 全 NIC 同時（T2d・5 回・30 秒）
multilan benchmark --host <受信側IP> --port 5201 --direction down `
  --connections 8 --duration 30 --json |
  Tee-Object artifacts\m1-download\down_agg_run1.json

# 3. 各 run 前後の NIC カウンタのスナップショット（送出ではなく**受信**を検証する）
Get-NetAdapterStatistics | Select-Object Name, ReceivedBytes, SentBytes |
  Tee-Object artifacts\m1-download\counters_run1_before.csv
#    USB NIC 等に統計インスタンスが無い場合は PerfCounterRaw フォールバック
#    （Win32_PerfRawData_Tcpip_NetworkInterface の BytesReceived）。
#    オブザーバビリティ診断: .\scripts\diagnose-nic-statistics.ps1 -OutputDir artifacts\m1-download

# 4. Tailscale 併存（T5・H3）: Tailscale Up のまま 1–2 を再実行 + tailscale status/ping 確認
# 5. 停止後復元（H4）: 既定ルート (0.0.0.0/0) の前後比較 + 受信側 TCP 再接続
```

### 3.3 手順（正本 iperf3 経路 — `-Reverse`）

```powershell
# T1d/T2d（定量ゲート判定込み・詳細は §4）:
.\scripts\verify-bandwidth.ps1 -ServerIp <10GbEサーバー> -Mode Both -Reverse -Runs 5
# → -Reverse は iperf3 -R で実行し**受信カウンタ**を検証する（F6）。MultiConn は upload
#   のみのため -Reverse と併用しない（スクリプトが警告して無視する）。
```

### 3.4 判定（PASS / PARTIAL / FAIL）

`docs/VALIDATION_PLAN.md` §3.3 の 9 条件を download 方向に適用する:

1. 物理 NIC の検出・分類が正しい（`-ListOnly` / `nic-inventory.ps1` で確認）。
2. NIC 指定の独立 TCP 接続が確立する。
3. 複数 NIC 同時通信が成立する（T2d）。
4. **対象 NIC の受信カウンタ増分 >= 0.9 x アプリ受信バイト数**（download では
   `ReceivedBytes` 側）。Single モードでは対象外 NIC が静寂
   （<= max(1 MB, 対象転送量 x 0.5%)）。カウンタ取得成功なしは **NOT_OBSERVABLE**
   （PASS にも FAIL にもしない・三値判定 — VELO-20）。
5. Aggregate 平均 >= 1.8 x **最速単独 NIC** 平均（合算効率も併記）。
6. 5 回反復の CoV <= 0.10。
7. Tailscale 非干渉（T5）。
8. 停止後の正常復元（H4）。
9. **アプリレベルの受信バイトのみで成功扱いしない**（カウンタ/pktmon 裏付け必須）。

| 判定 | 基準 |
|---|---|
| PASS | 1–9 すべて充足（NOT_OBSERVABLE 0 件） |
| PARTIAL | 測定は完了したが実失敗信号がなく NOT_OBSERVABLE あり / 比較が不完全。**PASS にしない** |
| FAIL | 定量条件未達 / 受信検証失敗 / Tailscale・復元失敗 |

### 3.5 現状

**PARTIAL（2026-12-22 に実施・定量中核 PASS — VELO-10・付録F）。** 正本
`verify-bandwidth.ps1` の download（`-Reverse`）判定 PASS（合算 4.744 Gbps・1.999x・
CoV 0.0001）+ CLI `benchmark --direction down` 9-run マトリクス合算
4736.5 Mbps = 2.000x（CoV 0.0002）。ただし T1d/T2d のマトリクス定義は 30秒×5回であり
この日の実施は 15秒×3回だった（付録F.6）。**30秒×5回は 2026-12-31 に実施し定量中核 PASS**（合算
4.742 Gbps・1.998x・CoV 0.0002 — 付録H.6）。T2b/T7 は正本経路で未実施（§0.1 の M1 iperf3 行・
付録F.2/F.6）。その前の状態: VELO-35/36 は測定コード（CLI `--direction down` + `source`）と
macOS 上のユニット/ループバックテストのみだった。2026-12-21 VELO-72 は受信側リスナ不在で
BLOCKED（付録E）→ 2026-12-22 に受信側リスナ起動により実施（定量中核 PASS）。pktmon は
NOT_OBSERVABLE（非管理者）— NIC カウンタ二系統フォールバックをゲートオーナーが受入
（付録F.2）。

## 4. M1 iperf3 — 正本定量ゲート（`verify-bandwidth.ps1`）

正本: `docs/VALIDATION_PLAN.md` §3.3（M1 ゲート 9 条件）+ §3.2（テストマトリクス）。
**2026-12-22 に実施・定量中核 4 項目は両方向 PASS・9 条件は未充足（PARTIAL —
VELO-10・付録F）**: `-Mode Both`（upload 合算 4.746 Gbps・2.000x・CoV 0.0001）と
`-Reverse`（download 合算 4.744 Gbps・1.999x）とも `Evaluated=true, Verdict=PASS`・
NIC カウンタ二系統 24 checks PASS。ただしスクリプトの `Verdict=PASS` が判定するのは
**合算比・CoV・run 完了・送出検証の 4 項目のみ**（`Get-M1GateVerdict`）であり、
**T2b（MultiConn・条件4）・T7（スリープ復帰後）は未実施**（PR #70 独立レビュー・
Claude-mac 2026-12-23 — 差異と解除条件は付録F.2/F.6）。**30秒×5回反復 CoV（条件6）は
2026-12-31 に両方向で実施済み**（VELO-91 — 付録H.6）。歴史的 BLOCKED（VELO-27 時点で LAN 内 iperf3 サーバー不在 → 2026-12-21
VELO-72 でも受信側 TCP 全 closed — 付録E）は 2026-12-22 の受信側リスナ起動
（192.168.0.53・iperf3 5301/5302 + multilan sink/source）で解消。スクリプト欠陥は
VELO-27 で修正・独立レビュー済み。CLI 受入経路（§0.2 の upload PASS 2026-12-18）とは
**別記録 — 互いの代替ではない**。

### 4.1 前提条件

- **LAN 内 10GbE サーバー必須**（同一サブネット/同一ルーターでの合算測定は上流が単一 WAN
  になるため不可 — VALIDATION_PLAN §0）。結果は「リンク合算の実証」であり「インターネット速度が
  倍になる」実証ではないと報告に明記する。
- 受信側（サーバー側）準備 — **NIC 数ぶん**の iperf3 サーバーを別ポートで起動
  （標準 iperf3 サーバーは同時に 1 テストしか受け付けない — VELO-27 で実機確認済み）:

```powershell
# サーバー側:
iperf3 -s -p 5201
iperf3 -s -p 5202          # NIC 数ぶん（Aggregate は NIC i が ServerPort + i に接続）
# MultiConn 用シンク（iperf3 とは別ポート・生 TCP）:
.\verify-bandwidth.ps1 -Sink -ListenPort 5301
#   ※ ファイアウォール例外が必要。MultiConn は iperf3 サーバーと別ポートのシンクを向く
#     （同一ポート共有は 2 本目が失敗する — VELO-27 で実機確認）。
```

- 測定側: iperf3 クライアント（PATH 上または `-Iperf3Path` でフルパス指定）。本スクリプトは
  iperf3 を直接使用するため製品 CLI のビルドは不要。初回調整点: iperf3 パス・
  アダプター除外パターン（`docs/VALIDATION_PLAN.md` §5）。
- 管理者権限不要・物理操作不要。

### 4.2 手順

```powershell
# 0. 初回必須: NIC 検出・候補判定のみ（トラフィックなし・安全）
.\scripts\verify-bandwidth.ps1 -ServerIp <10GbEサーバー> -ListOnly
#    → Killer E3100G と USB 2.5GbE が候補に入ることを確認してから次へ進む（F5）

# 1. T1: 単独 NIC ベースライン（upload・5 回）
.\scripts\verify-bandwidth.ps1 -ServerIp <10GbEサーバー> -Mode Single -ParallelStreams 4 -DurationSec 30 -Runs 5

# 2. T2: 全 NIC 同時 + 定量ゲート判定（Single + Aggregate を一括実行）
.\scripts\verify-bandwidth.ps1 -ServerIp <10GbEサーバー> -Mode Both -ParallelStreams 4 -DurationSec 30 -Runs 5

# 3. T2b: 単一宛先への接続単位分散（M1 ゲート必須 — F2。Sink のポートを指定する）
.\scripts\verify-bandwidth.ps1 -ServerIp <10GbEサーバー> -Mode MultiConn -ServerPort 5301 -ConnectionsPerNic 4 -Runs 3
#    → 成果物 JSON の Acceptance.T2b に接続単位の分散証跡（Connections / 分散統計 /
#      NIC ごとの送出検証）が記録され、3 回以上・全 NIC 転送・送出 FAIL 0 でない限り
#      Verdict=PASS にならない（VELO-93・§4.4）

# 4. T1d/T2d: download 方向（§3.3 の判定基準）
.\scripts\verify-bandwidth.ps1 -ServerIp <10GbEサーバー> -Mode Both -Reverse -Runs 5

# 5. T5: Tailscale Up 状態で 1–3 を再実行（H3）
# 6. 任意: T3 接続数スキャン / T4 長時間 5 分 / T6 NIC 抜・再挿入 / T7 スリープ復帰（B8 とも関連）
```

**T7（スリープ復帰後）の証跡作成手順（VELO-93）** — `verify-bandwidth.ps1` 本体は物理的な
スリープ復帰操作を実施しないため、T7 は実施後に証跡 JSON を作成し `-T7EvidenceFile` で
添付する（未添付なら `Acceptance.T7` は `NOT_EXECUTED` のまま記録され、PASS にならない）:

1. **スリープ前**に NIC 一覧を保存する（`-SampleIntervalSec` は付けない）:
   `.\scripts\nic-inventory.ps1 -OutputDir artifacts\t7\before`
2. マシンをスリープ → 復帰させ、スリープ開始と復帰の時刻をこの PC のローカル時刻で記録する。
   両 NIC がリンクアップして IPv4 アドレスを得たら、**計測の前に**同じ方法で一覧を保存する:
   `.\scripts\nic-inventory.ps1 -OutputDir artifacts\t7\after`
   （待っても戻らない NIC があれば、そのまま保存して手順 3 に進む。欠落として記録される）
3. T7 マトリクスパラメータ（**8 接続 / 60 秒 / 1 回** — VALIDATION_PLAN §3.2）で再送出を実施する
   （2 NIC × 4 接続 = 8 接続。`-MinSentRatio` は変えない）:
   `.\scripts\verify-bandwidth.ps1 -ServerIp <10GbEサーバー> -Mode MultiConn -ServerPort 5301 -ConnectionsPerNic 4 -Runs 1 -DurationSec 60 -OutputDir artifacts\t7`
4. 保存した 3 つのファイルから証跡を作る（VELO-333。ファイルの読み書きだけを行う。結果の JSON の名前は変えない）:

```powershell
.\scripts\new-t7-evidence.ps1 `
    -BeforePath      .\artifacts\t7\before\nic-inventory_<stamp>.json `
    -AfterPath       .\artifacts\t7\after\nic-inventory_<stamp>.json `
    -MeasurementPath .\artifacts\t7\velocix-verify_<stamp>.json `
    -SleepStartedAt 2026-12-24T09:55:00 -ResumedAt 2026-12-24T10:00:00 `
    -Notes '実施環境・権限・物理操作の記録' -OutputPath .\artifacts\t7-evidence.json
```

| 結果（終了コード） | 意味 |
|---|---|
| `CREATED` / `PASS`（0）、`FAIL`（3）、`PARTIAL`（4） | 証跡を作成した。`EvidenceVerdict` は既存の `Get-T7EvidenceOutcome` の判定 |
| `INSUFFICIENT`（2） | 記録の欠損や矛盾のため作成していない。**T7 の FAIL ではない**。`Reasons` を確認する |
| エラー（1） | 引数が不正、入力がない、または出力先がすでにある |

- 対象は、スリープ前の一覧で `Candidate=true` の全 NIC。前後は MAC アドレスで対応付ける。復帰後にない NIC と
  リンクアップしていない NIC が `Missing` になる。Up でも IPv4 アドレスがない NIC は `INSUFFICIENT`。
- 接続数、時間、転送量は接続ごとの記録から求め、集計値と一致しなければ `INSUFFICIENT`。失敗した接続があれば `FAIL`。
- 実際にスリープしたことと、入力した時刻の正しさは確認できない。操作の記録と照合する。サービスの再検出ログ（§10）は別の証跡で、
  この証跡の `Redetect` は Windows の NIC 一覧の比較を示す。
- 入力の前提、`Reasons` の一覧、限界は `Get-Help .\scripts\new-t7-evidence.ps1 -Full`。

作成される証跡の形式（従来と同じ。構造不正は `verify-bandwidth.ps1` が例外で拒否する。`NicsBefore` が空なら `INVALID`、
1 本だけなら `PARTIAL`）:

```json
{
  "SchemaVersion": 1,
  "Executed": true,
  "ResumedAt": "2026-12-24T10:00:00",
  "SleepStartedAt": "2026-12-24T09:55:00",
  "Redetect": { "Ok": true, "NicsBefore": ["Killer ..."], "NicsAfter": ["Killer ..."], "Missing": [] },
  "Resend": {
    "Ok": true, "ServerIp": "192.168.0.53", "Mode": "MultiConn",
    "Connections": 8, "DurationSec": 60, "BytesWritten": 30000000000, "Gbps": 4.0,
    "SendCheck": "PASS"
  },
  "Notes": "実施環境・権限・物理操作の記録"
}
```

5. 添付して再実行（または既存の Both 実行に同梱する）:
   `.\scripts\verify-bandwidth.ps1 ... -T7EvidenceFile artifacts\t7-evidence.json`

判定: `Redetect.Ok=false` / NIC 欠落 / `Resend.Ok=false` / `SendCheck=FAIL` / 転送量ゼロ →
**FAIL**。`SendCheck=NOT_OBSERVABLE` またはマトリクスパラメータ未達（8 接続 / 60 秒）→
**PARTIAL**（成功扱いしない）。すべて充足して初めて **PASS**。スリープ復帰の instant 再検出
（サービス側）との統合観測は §10（VELO-69）を参照。

### 4.3 エビデンス保存先

測定開始時に出力先（既定は `artifacts\`）と実行 ID `<stamp>`（開始時刻と GUID）を表示する。
再実行や並列実行の結果が同じディレクトリにある場合は、同じ ID のファイルを一組として解析する。

- `velocix-verify_<stamp>.json` / `.csv` — 定量ゲート判定 (F3)・チェック一覧・数値・
  実行パラメータ・候補 NIC（N2）。JSON には VELO-93 以降 `Acceptance` ブロック
  （`Gate` とは別の M1 受入判定 — T2b / T7 / 反復充足・§4.4）が含まれる
- `velocix-verify_pernic_<stamp>.csv` — NIC ごとのカウンタ増分・比・Verified（三値）
- 上記 JSON / CSV の `Retransmits`・`LostPercent`（VELO-116）は iperf3 の報告値。`0` は実測 0、
  JSON の `null` / CSV の空欄は欠測（TCP の損失率など、iperf3 が報告しない値）。Aggregate の合計行は
  集計せず常に欠測とする。VELO-116 より前の成果物の `Retransmits=0` は欠測の可能性がある。判定には使わない
- `*BitsPerSecond`（`Results`）と `Gate.AggregationRatioVsBestUnrounded`（VELO-140）は丸めていない値で、合否は
  これで判定する。`*Gbps` と `AggregationRatioVsBest` は小数第3位の表示値。単独 NIC の平均がすべて 0、または
  単独測定が 1 回でも欠けていれば比は `null` で FAIL。VELO-140 より前の成果物で比が `1.8` のものは、iperf3 生 JSON から再計算して確認する
- `iperf3_single_if<N>_run<R>_<stamp>.json` / `iperf3_aggregate_if<N>_run<R>_<stamp>.json` — iperf3 生 JSON。対応する標準エラーは各ファイル名の末尾に `.err` が付く。
- `t7-evidence*.json` — T7（スリープ復帰後）証跡（§4.2 の手順で作成・`-T7EvidenceFile` で添付）

**Tailscale の証跡（VELO-331・T5 / H3 / B4 の資料）** — `velocix-verify_<stamp>.json` の `TailscaleEvidence.Before` / `After` に、
測定の直前と直後のアダプターとルートが残る。合否の判定には使わない。

| 記録 | 意味 |
|---|---|
| `Status=Ok`、`Adapters=[]` | 取得に成功し、該当するアダプターがなかった |
| `Status=Failed`、`Adapters=null` | アダプターの取得に失敗した。未検出とは扱わない |
| `Status=Partial` | 一部の値かルートを取得できなかった。理由は `Detail` |
| `RouteStatus=Ok`、`Routes=[]` | 取得に成功し、ルートがなかった |
| `RouteStatus=Failed`、`Routes=null` | ルートの取得に失敗した |
| `Identity=Tailscale` | 固定 GUID、またはアダプターの説明が Tailscale を示す |
| `Identity=Unconfirmed` | 接続名、または Wintun という説明だけが一致した。別の VPN の可能性がある |

`IsElevated` は採取時の管理者権限の有無（不明なら `null`）。前後の比較には `compare-tailscale-evidence.ps1` を使う（VELO-332）。
保存済みのファイルを読むだけで、昇格は不要。

```powershell
.\scripts\compare-tailscale-evidence.ps1 -Path <velocix-verify_*.json> | ConvertTo-Json -Depth 4
```

| `Status`（終了コード） | 意味 |
|---|---|
| `NO_DIFFERENCE`（0） | 前後とも完全に採取され、差分がない。前後とも 0 件の場合を含む |
| `DIFFERENCE_FOUND`（3） | 前後とも完全に採取され、差分がある。内容は `Differences`、種類ごとの件数は `DifferenceCounts` |
| `INSUFFICIENT`（2） | 判定不能。採取失敗、部分取得、旧形式（VELO-331 より前）、不正なデータなど。理由は `Reasons`。`Differences` は `null` で、差分なしを意味しない |

比べるのは、アダプターの GUID、名前、説明、ifIndex、状態、`Identity` と、ルートの宛先、ネクストホップ、メトリック。並び順の違いは差分にしない。

- `NO_DIFFERENCE` でも、`Before` / `After` の `TailscaleAdapterCount` が 0 なら、Tailscale との共存を示す資料にはならない。
- H3 / T5 / B4 の合否は判定しない（`AcceptanceVerdict` は常に `NOT_EVALUATED`）。
- 確認できるのは、測定の直前と直後の 2 時点だけ。測定中に変化して元に戻った場合は分からない。
- Tailscale の通信が正常か、変化の原因が VELOCIX かは分からない。H3 / T5 には `tailscale status` と ping の確認が別に必要。
- ピアの追加や削除でもルートは変わるため、差分があるだけでは干渉とは言えない。
- インターフェースメトリックは記録しない。
- 結果 JSON と `Differences` には Tailscale のアドレスと広告ルートが含まれる。公開の場には `Status`、`Reasons`、`DifferenceCounts` だけを貼る。

### 4.4 判定（PASS / PARTIAL / FAIL）

**M1 ゲート 9 条件（VALIDATION_PLAN §3.3）をすべて満たすこと**:

1. 物理 NIC の検出・分類が正しい（仮想/VPN 除外・対象 2 本が候補）。
2. NIC 指定の独立 TCP 接続が確立。
3. 複数 NIC 同時通信が成立（T2）。
4. **T2b: 同一宛先への複数接続が NIC ごとに分散**され、全 NIC のカウンタで実送受信が確認できる（H2b）。
5. Aggregate 平均 >= 1.8 x 最速単独 NIC 平均（合算効率併記・3 NIC 以上は ideal ratio ~NIC 数）。
6. 5 回反復の CoV <= 0.10。
7. 全テストで送出（download は受信）検証合格（>= 0.9 x アプリ転送量・対象外 NIC 静寂・三値判定）。
8. Tailscale 非干渉（T5）。
9. 停止後の正常復元（H4）。

スクリプト末尾の「定量ゲート判定 (F3)」出力と Verified 列を併せて評価する:

| 判定 | 基準 |
|---|---|
| PASS | 9 条件充足 + 送出検証 FAIL 0 件 + NOT_OBSERVABLE 0 件 |
| PARTIAL | 測定は完了したが実失敗信号がなく NOT_OBSERVABLE あり / 候補 1 本のみ等の比較不完全。**PASS にしない** |
| FAIL | 定量条件未達 / 送出（受信）検証失敗 / H3・H4 失敗 |

**Acceptance ブロックによる機械判定（VELO-93）** — 上表の 9 条件のうち、単一実行の成果物
から機械判定できる項目を `velocix-verify_<stamp>.json` の `Acceptance` ブロック
（`Gate` とは独立・`Gate` の 4 項目判定は不変）に永続化する:

- `Acceptance.Iterations` — グループごとの**平均 / 標準偏差 / CoV / 試行数**（+ 中央値 /
  Min / Max / 必要反復数 / 充足フラグ）。Single は NIC ごと、Aggregate / MultiConn は
  方向ごと。Single / Aggregate は **5 回 / 30 秒**（条件 6: CoV ≤ 0.10）、MultiConn は
  **3 回 / 30 秒**が必要（VALIDATION_PLAN §3.2）。**5 回未満・30 秒未満を PASS にしない。**
- `Acceptance.T2b` — 条件 4（同一宛先への接続単位分散）の証跡: 接続ごとの転送量
  （`Results` の MultiConn 行 `Connections`）・分散統計・NIC ごとの送出検証。
  未実施 → `NOT_EXECUTED`、反復不足 / NOT_OBSERVABLE / criteria 未充足
  （NIC 数 < 2・接続数/NIC < 4・継続時間 < 30 秒・送出検証比 < 0.9〔条件 7〕—
  §3.2 マトリクス）→ `PARTIAL`、NIC 未転送 / 接続エラー / 待機接続 / 送出 FAIL → `FAIL`。
  **実行時 `-MinSentRatio` の緩和では PASS にならない**（判定は固定基準 0.9 —
  緩和したしきい値では SendCheck 自体が緩むため）。
- `Acceptance.T7` — スリープ復帰後の再検出・再送出（§4.2 の証跡手順・`-T7EvidenceFile`）。
  証跡なし → `NOT_EXECUTED`（**未実施を PASS にしない**ことが不変条件）。
  `Redetect.NicsBefore` が空（復帰前の NIC 記録なし）→ 証跡として使えない（`INVALID` —
  生成元は例外で拒否）、**1 本のみ → `PARTIAL`**（T7 手順は 2 NIC × 4 接続 — §4.2。
  1 本でも PASS にしない）。
- `Acceptance.Verdict` / `Reasons` — 中核ゲート + 反復充足 + T2b + T7 の組み合わせ
  （実測失敗 > 未実施・不足 > 充足の順序。判定は `lib/VelocixAcceptance.ps1` の純粋関数 —
  macOS/Linux のロジックテスト済み・CI 組み込み）。

**判定範囲（Scope）**: `Acceptance.Verdict` は「単一実行で判定できる範囲」。MultiConn は
upload のみ・T7 は物理スリープ操作を要するため、**単一実行では 9 条件は成立し得ない**
（Both 実行でも T2b は `NOT_EXECUTED` のまま）。完全な M1 受入は **upload（`-Mode Both`・
5 回 / 30 秒）/ download（`-Mode Both -Reverse`・5 回 / 30 秒）/ MultiConn（T2b・3 回以上）/
T7 証跡**の成果物一式で構成され、`scripts/validate-artifacts.ps1` の**構成チェック**
（`Get-M1AcceptanceComposition`・§11.2）が項目別（core-upload / core-download / t2b / t7）
に証跡の有無を報告する（情報的 — いかなる verdict も変更しない）。付録F.2 の解除条件
(a)(b)(c) はこの 4 項目と対応する。

成果物の静的検査（`validate-artifacts.ps1`）は PASS 主張と証跡の一致も検査する（§11.2）:
反復不足 / CoV 閾値超過 / T2b・T7 欠落（`INSUFFICIENT_RUNS` / `COV_THRESHOLD` /
`ACCEPTANCE_SCHEMA`）、未実施フラグの PASS 化・Checks の内部矛盾（`INCONSISTENT_PASS` /
`INCONSISTENT_CHECK`）。判定は**固定基準値**（5 / 3 回・30 秒・CoV 0.10・2 NIC・
4 接続/NIC・合算比 1.8x・送出比 0.9・静寂閾値 max(1 MB, 転送量 x 0.5%) —
VALIDATION_PLAN §3.2/§3.3）で行い、成果物の自己申告値（`RequiredRuns` / `MaxCoV` 等）は
信用しない。**実行時パラメータの緩和で受入判定は緩めない**: 判定を緩められるしきい値は
`MinSentRatio`・`MinAggregationRatio`・`MaxCoV`・`QuietThresholdMB`・`QuietRelativePercent`
の 5 つで、緩和されたしきい値（`Parameters.MinAggregationRatio` < 1.8 /
`MinSentRatio` < 0.9 / `QuietThresholdMB` > 1.0 / `QuietRelativePercent` > 0.5 等）との
差異は `THRESHOLD_RELAXED`（WARN）だが、その緩和されたしきい値に支えられた
Gate / T2b / Acceptance の PASS 主張は `RELAXED_THRESHOLD_PASS`
（ERROR — 証跡として信頼できない・構成チェックの OK からも除外。T2b は静寂確認を
使わないため静寂閾値の対象外）。`Acceptance.Verdict=PASS` に
T2b と T7 の PASS も必須。T7 の `Evidence` は生成元と同一の純粋関数
（`Get-T7EvidenceOutcome`）で再検証し記録 verdict と突合する。
VELO-93 以前の成果物（`Acceptance` なし）は WARN のみ
（`ACCEPTANCE_MISSING` — 中核ゲートの証跡としては引き続き有効）。

帯域合算が実証できない場合は VALIDATION_PLAN §4 の切り分け順序に従い、**WFP ドライバに進まない**。

### 4.5 現状

**PARTIAL（2026-12-22 に実施・定量中核 PASS — VELO-10・付録F）**: `-Mode Both`
（15秒×3回）の upload/download 両方向 `Verdict=PASS`（合算 4.746/4.744 Gbps・
2.000x/1.999x・CoV 0.0001・送出検証 24 checks PASS）。**30秒×5回は 2026-12-31 に実施し、
両方向 `Verdict=PASS`**（合算 4.731/4.742 Gbps・1.993x/1.998x・CoV 0.0070/0.0002・送出検証
40 checks PASS — VELO-91・付録H.6）。ただし **T2b（MultiConn・条件4）・T7（スリープ復帰後）は
未実施**（9 条件は未充足・解除条件は付録F.2/F.6）。上流帯域に依存しない相対条件（5–7）がゲート判定の正本。
最終目標（4.0〜4.7 Gbps）は保証値ではない。

## 5. ブラウザプロキシ 残受入ゲート

正本: `docs/BROWSER_PROXY.md` §5.4（BLOCKED 項目の手順・成果物形式）+ §6.3（未検証項）。
分散動作・HTTPS 非復号・LAN/Tailscale/IPv6 direct・停止後復帰・Windows 設定不変は
**実機確認済み**（BROWSER_PROXY §3/§6.3 の記録）。残は以下 — 現状:
項目1 **未実施**、項目2 **BLOCKED**（受信側2経路不足）、項目3 **PARTIAL**（VELO-49・
付録B: SCM サービス経路での有効化→待受→転送→統計表示を確認。停止/再有効化等は未実施）、
項目4（§5.4 ブラウザ高速化） **PARTIAL**（2026-12-20 VELO-58・付録C: WPAD 競合拒否 PASS /
トレイ常駐・終了時フック PARTIAL / ラウンドトリップ・ストレス・サービス lifecycle・
ブラウザ実通信 BLOCKED。NIC 選択 PR #52 コードの実機検証は未実施）。

### 5.0 共通前提

- 2 NIC（Up・同一 LAN）+ Tailscale 稼働 + `multilan proxy`（CLI 経路）または
  GUI 有効化（Service 経路 — §5.3）。
- 測定先: 項目 2 は **2.5Gbps を超えて配信できる・利用許可のある測定先**
  （LAN 内 10GbE サーバーまたは上限の高い自前サーバー）が必須。未確保なら項目 2 は BLOCKED のまま。
- NIC カウンタは `Win32_PerfRawData_Tcpip_NetworkInterface` を使用
  （`Get-NetAdapterStatistics` は USB NIC で値を返さず Killer でも遅延するため不使用 —
  `verify-browser-proxy.ps1` の実装と BROWSER_PROXY §3 の記述が一致）。
- 管理者権限不要・物理操作は項目 1 のみ。

### 5.1 項目 1: 物理 NIC 抜去・再接続中の通信継続（物理操作あり）

```powershell
# 1. プロキシ起動（2 NIC・ログ有効）:
New-Item -ItemType Directory -Force artifacts/velo30 | Out-Null
multilan proxy --port 18080 --log artifacts/velo30/proxy.jsonl --stats-interval 2
# 2. ダウンロードを継続させつつ（BROWSER_PROXY §5.4 の手順）:
.\scripts\verify-browser-proxy.ps1 -Url "<許可された大容量ファイルURL>" -Connections 8 -Repeat 3 -OutDir artifacts/velo30
#    実行中に片方の NIC の LAN ケーブルを**物理的に抜く**（アダプター無効化=設定変更はしない）
#    → ~10 秒後に再接続
```

期待: 既存接続は壊れても、新規接続が健全 NIC（または `fallback-direct`）に追従し、
ダウンロードは継続。抜去中の判定が `accelerated(健全NIC)` / `fallback-direct` に寄り、
再接続後に 2 NIC 分散へ戻る。

**エビデンス**: `artifacts/velo30/nic-detach.json`（再計算可能な JSON — 手動作成。
BROWSER_PROXY §5.4 項目 1 の形式）: 各フェーズ（抜去前 / 抜去中 / 再接続後）の開始・終了時刻、
`proxy.jsonl` 由来の route 別件数・NIC 別接続数、`Win32_PerfRawData_Tcpip_NetworkInterface`
の NIC 別受信バイト増分、ダウンロード成否・所要時間。あわせて `proxy.jsonl` を保存。

**判定**: PASS = 上の期待どおり（継続 + 健全 NIC 追従 + 分散復帰）。FAIL = ダウンロードが
継続/復旧しない、または Windows 設定の変更が観測される。PARTIAL = フェーズの観測が不完全
（理由明記）。

### 5.2 項目 2: 2.5Gbps 超の合算スループット（高速化の実証）

```powershell
# プロキシを 2 本起動（2 NIC + 単一 NIC 固定ベースライン。direct はプロキシなしで計測）:
multilan proxy --port 18080 --log artifacts/velo30/proxy2.jsonl
multilan proxy --port 18081 --nic-exact <単一NICのifIndex> --log artifacts/velo30/proxy1.jsonl
# BROWSER_PROXY §4 の再現手順。-OutDir は Velo-30 の成果物パスに統一する
#   （スクリプト既定は artifacts/velo29 だが、BROWSER_PROXY §5.4 の計画パスに合わせるため明示）:
.\scripts\verify-browser-proxy.ps1 -Url "<許可された大容量ファイルURL>" -Connections 8 -Repeat 3 `
  -SingleNicProxyPort 18081 -OutDir artifacts/velo30
```

**エビデンス**: `artifacts/velo30/verify-browser-proxy.json`（スクリプト出力 — 各回の
NIC 別カウンター増分・合算比・Windows 設定の前後比較 `SettingsUnchanged`）+ 2 本の
`proxy*.jsonl`。

**判定**: 合算 ≳ 単一 NIC 上限（2.5GbE 実効）を超えれば **PASS**（NIC カウンタ裏付け必須）。
律速が相手/経路側なら **FAIL(環境要因)** として根拠を明記 — **成功扱いしない**。
現状判定は **BLOCKED**（適切な測定先未確保）。参考: Vultr 東京宛てでは分散は確認済みだが
合計速度の向上は未確認（BROWSER_PROXY §3）。

### 5.3 項目 3: SCM 登録サービス（G2 登録済み）経由のプロキシ経路

BROWSER_PROXY §6.3 の未検証項。§2（G2）で登録した SCM サービス上で実施:

```powershell
# 1. GUI（非昇格ユーザー）で「ローカルプロキシ」カード → 有効化 → 確認ダイアログ「はい」
#    → 127.0.0.1:18080 のみ LISTEN（netstat -ano で確認）
# 2. curl（socks5h:// / HTTP CONNECT）で HTTPS 200 + 8 並列 x 20 MB で 2 NIC 分散と
#    エンジン統計（IPC statistics / GUI NIC 表）への反映を確認
# 3. 「プロキシを停止」→ ポート即解放・プロキシ経由 curl 失敗（exit 7）→ 再有効化成功
# 4. サービス停止 → プロキシも解放される
# 5. WinINET ProxyEnable=0 / WinHTTP「直接アクセス」で不変を確認（前回の実機記録と同じ）
```

**エビデンス**: `artifacts/g2/proxy-scm/`（netstat 出力・curl 結果・GUI スクリーンショット・
サービス側監査ログの `proxy.start -> ok` / `proxy.stop -> ok` 該当行）。
**判定**: §2.4 と同じ PASS/PARTIAL/FAIL。物理 NIC 抜去中の自動再待受は §5.1 の手順を
Service 経路で繰り返して確認する（ロジックは合成 NIC 結合テスト済み・実機未検証）。

### 5.4 項目 4: ブラウザ高速化（WinINET システムプロキシ・VELO-54/56）

VELO-56 で GUI カード「ブラウザ高速化を有効化」・タスクトレイ常駐・終了時復元フックを実装した。本項は
`MultiLAN.Desktop/SystemProxy/WinInetSystemProxyStore.cs` の P/Invoke 実動作と復元の実機証跡を取る
（ユニットテストは OS 非依存ロジックのみ、実機は未検証）。**非昇格ユーザーセッション**で実施する。

```text
# --- A: 有効化と通常起動ブラウザ -------------------------------------------------
# 1. ローカルプロキシを有効化（§5.3 の 127.0.0.1:18080 LISTEN）。
# 2. GUI「ブラウザ高速化」カード → 「有効化」→ 同意ダイアログ（既定「いいえ」）で「はい」。
#    確認: Windows 設定 > プロキシ が 127.0.0.1:18080 に変更され「適用中」「退避日時」が表示される。
# 3. 通常起動（オプションなし）の Chrome と Edge で新規タブ → HTTPS 閲覧が成立し、NIC 別カウンターに
#    分散が出ること（反映されない場合はブラウザ再起動で確認）。
# --- B: 競合・ポリシー（上書きしない） ------------------------------------------
# 4. 既存の手動プロキシ / PAC(AutoConfigURL) / WPAD 自動検出 / 組織ポリシーをそれぞれ設定した状態で
#    「有効化」→ 競合として停止し現在値を表示、Windows 設定が変更されないこと。
#    実測マトリクス: 強制プロキシ / 強制 direct / 変更禁止 / WPAD × HKCU/HKLM（レビュー M3）。
# --- C: 復元・ラウンドトリップ（H1-1） -------------------------------------------
# 5. direct→VELOCIX→「停止して元に戻す」で、元設定へ完全一致復元（VerifyFailed にならない）。
# 6. 既存プロキシ/PAC 設定 → 有効化は競合停止、手動で解除後に有効化→停止で元へ完全一致復元。
# --- D: 常駐・ライフサイクル復元 -------------------------------------------------
# 7. 有効化中にウィンドウを閉じる → トレイに常駐し高速化継続。トレイ「ウィンドウを開く」で復帰。
# 8. 有効化中にアプリを「終了」→ 終了時フックで Windows プロキシが元へ戻ること。
# 9. 再起動・サービス停止・アンインストール後の状態と復元を記録。
# --- E: プロセス健全性（H1-2） ---------------------------------------------------
# 10. 連続 Apply/Restore を 50 回程度繰り返し、クラッシュ/ハンドルリークがないこと（必要なら PageHeap）。
```

**エビデンス**: `artifacts/browser-accel/`（Windows プロキシ設定の before/after スクリーンショット、
Chrome/Edge 閲覧の NIC 別カウンター、競合時の非変更証跡、復元後の設定一致、トレイ/終了時復元の記録）。
**判定**: §2.4 と同じ PASS/PARTIAL/FAIL。実測していない項目は成功と書かない。
**実施記録**: 付録C（VELO-58・2026-12-20・Qwen4-win 実機実施）参照。

## 6. B1〜B8 — 長時間運転 Windows 実機ゲート

正本: `docs/BUILD_GUIDE.md` §11.3（シナリオ表）/ §11.4（ハーネス）/ §11.5（観測仕様・判定）。
**すべて未実施**。前提: SCM 登録済みサービス（§2 の G2 または BUILD_GUIDE §7.2 の手動登録）、
.NET 10 ランタイム、pwsh 7 推奨。

共通事項:

- 観測ハーネス: `scripts/observe-longrun.ps1`（attach モード・読み取り専用 IPC 3 メソッドのみ）。
- 共通エビデンス: `artifacts/longrun/` — `longrun_samples_<stamp>.jsonl` /
  `longrun_events_<stamp>.csv` / `longrun_intervals_<stamp>.csv` / `longrun_summary_<stamp>.json`
  （attach モードではサービスログは成果物に含まれない — **サービス側ログは別に保存**:
  イベントログのエクスポート）。同じ秒に複数の観測を始めると、2 件目以降は一式すべてが `<stamp>_2` のような
  名前になる。画面に表示されたパス、または summary JSON の `Artifacts` で同じ回の一式を確認する。
- 共通判定: ハーネスの終了コード（0 = PASS / 1 = FAIL）+ summary JSON の Checks/Notes +
  各シナリオの期待証拠（下表）。**短時間 PASS は長時間安定性の証明ではない**（BUILD_GUIDE §11.1）。
- 各 B ゲート完了後: `artifacts/longrun/` の一式 + サービスログを issue に添付し、
  `DEVELOPMENT_STATUS.md` を更新。

```powershell
# 基本形（B1〜B8 共通・attach モード）:
# ※ サービス pid は Get-CimInstance で取得する（VELO-97）。
#    Get-Service の ServiceController には PID プロパティがなく
#    (Get-Service MultiLAN).PID は $null。-ServicePid は ValidateRange(1, …)
#    のため $null / 0 を渡すと引数エラーでスクリプトが開始できない
#    （fail-fast — 黙って無効にはならない。VELO-97 レビュー修正で文言訂正）。
#    サービス停止中は ProcessId も 0 のため同様に引数エラーになる —
#    観測前にサービスが起動していることを確認すること。
.\scripts\observe-longrun.ps1 -Attach `
    -ServicePid (Get-CimInstance -ClassName Win32_Service -Filter "Name='MultiLAN'").ProcessId `
    -DurationSec <秒>
```

| # | シナリオ | 実行コマンド / 操作 | 期待証拠・判定 | 物理操作 |
|---|---|---|---|---|
| B1 | 長時間運転 5〜24 時間 | `-DurationSec 28800`（8h = 28800 秒）または `86400`（24h）。別ターミナルで観測 + サービスログ保存 | summary: 可用性 >= 99%、Error 状態なし、予期しない再起動なし。メモリ傾向は報告のみ（リーク absence の証明ではない） | なし |
| B2 | NIC フラップ / 再参加 | 観測中にケーブル抜き差し（各 NIC 3〜5 回・間隔 30 秒以上）。`Get-NetAdapter` でリンク状態確認 | events CSV: `health-change`（Available→Stopped→Revalidating→Available 相当の遷移列）、`uptime-reset` なし。**VELO-60 以降: エンジン再構築またぎに統計は累積保持（ADR 0015）ため `stats-reset` は再構築を原因として発生しない** — 発生時は回帰の疑いとしてサービスログと突き合わせ（§9.2/§9.3）。イベント駆動即時再検出の証跡は §9.2 が正本 | **あり**（ケーブル） |
| B3 | サービス再起動 / 復旧 | **B3-a**（`sc.exe stop` → `start`・可用性下限 **93**）と **B3-b**（強制終了 → SCM 復旧・可用性下限 **83**）を**別々の観測**で実施する。手順・判定式は **§6.1 が正本** | `uptime-reset` 1 件 / `ipc-gap` / `process-gone`、再起動後の `Running` 復帰、B3-a は Graceful 停止の exit 0。`process-back` は**出ない**（§6.1） | なし（管理者操作） |
| B4 | Tailscale 併存 | Tailscale 起動状態で観測 + `multilan transfer` トラフィック（§4 の環境と組み合わせ・H3） | `utun*`/Tailscale が候補から除外される（`nics` の isCandidate/healthReason）、健康状態の荒れなし、帯域への非干渉 | なし |
| B5 | 停止後の復元 | サービス停止・削除後（管理者）にネットワーク状態チェック。手順・判定は **§6.3 が正本** | 既定ルート/DNS（順序を含む）・アダプタ設定の復元 — 製品起動前の基準と停止後の `nic-inventory.ps1` JSON を `scripts/compare-nic-inventory.ps1`（VELO-318）で比較し、全経路も基準と照合して残留ルートなし | なし（管理者操作） |
| B6 | 多数接続 | 観測中に、**製品ホストのプロキシ経由・Accelerate 経路**で 100 接続以上を同時に保持する（先に少数接続で経路を確認）。宛先は所有者が承認した公開 IPv4。手順・判定は **§6.2 が正本** | `statistics` の totalConnections/established と `proxy.status` の accepted/active/accelerated が接続数どおりに増減、IPC 可用性低下なし、予期しない stats-reset なし | なし |
| B7 | Speedtest 形式 | **定量ゲートは M1（§3/§4）が正本**。Speedtest 公式アプリ/ブラウザはユーザー向け参照のみ | M1 の定量判定（Aggregate >= 1.8x・CoV <= 0.10 等）。公式アプリの値は「参照値（公式アプリ・測定点不明）」として記録 | なし |
| B8 | スリープ復帰 | 観測中にスリープ → 復帰（VALIDATION_PLAN T7） | 周期再検出（既定 30 秒）による NIC 再検出、健康状態の復帰、統計の破綻なし、IPC gap の発現と復旧。VELO-69 以降は復帰時のイベント駆動即時再検出も対象（§10 — 周期フォールバック観測はそのまま・両方 PASS で B8 完結） | **あり**（スリープ操作） |

判定: 各ゲート = ハーネス PASS + シナリオ期待証拠の充足で **PASS**。シナリオを途中までしか
実施できない（時間制約等）場合は **PARTIAL**（実施範囲と未実施範囲を明記・PASS にしない）。
ハーネス FAIL または期待に反する証拠は **FAIL**。

※ VELO-64 注（2026-12-20）: B2/B4/B6/B8 の**観測部分**はコンソールモード（§9.1・SCM と同一の
ホストロジック）で実施でき、管理者権限を不要とする。ただし B1/B3/B5/B7 は SCM 登録サービス・
管理者操作・定量ゲート（M1）を前提とするためコンソールモードで免除されない（§9.6 の BLOCKED
記録参照）。B3/B5 の SCM 固有の挙動（復旧アクション・サービス削除後の復元）の検証は引き続き
管理者の時間帯を要する。

### 6.1 B3 の手順と可用性の判定（VELO-101 — 実施前に固定・**B3 は未実施のまま**）

**再起動中のサンプルの扱い**: 再起動中に採取したサンプルも**分母に含め、失敗は失敗として数える**
（除外も補正もしない）。ハーネスの計算と同じで、停止時間が可用性にそのまま表れる。
代わりに、許容する停止時間から下限を決め、`-MinAvailabilityPercent` で明示する。

```text
可用性(%) = 100 × IPC 成功サンプル数 / 全サンプル数     判定: 丸めずに 可用性 >= 下限（表示は小数 2 桁）
全サンプル数 N = 600 秒 / 10 秒 = 60（終了時刻の丸めで 61 になることがある）
停止時間 T 秒に入る失敗サンプルの上限 K = floor(T / 10) + 1
```

| 観測 | 復帰期限 T（操作 → 最初の `Running` 復帰） | K | 可用性（N=60） | `-MinAvailabilityPercent` | 1 件超過した場合 |
|---|---|---|---|---|---|
| B3-a: `sc.exe stop` → `start` | 30 秒 | 4 | 56/60 = 93.33% | **93** | 55/60 = 91.67% → FAIL |
| B3-b: 強制終了 → SCM 復旧 | 90 秒（復旧遅延 60 秒 + 起動 30 秒） | 10 | 50/60 = 83.33% | **83** | 49/60 = 81.67% → FAIL |

- N=61 でも結論は同じ（B3-a: 57/61 = 93.44% は PASS・56/61 = 91.8% は FAIL。
  B3-b: 51/61 = 83.61% は PASS・50/61 = 81.97% は FAIL）。
- 既定の 99% は B3 に使わない。再起動中の失敗が 1 件あるだけで 59/60 = 98.33% となり FAIL になる。
  B3-b は復旧遅延だけで 60 秒あるため、正常に復旧しても必ず FAIL になる。
- **復帰期限 T の起点と終点**: 起点は停止操作（`sc.exe stop` / `Stop-Process`）を実行する直前の時刻。
  終点は、再起動後のサービスが SCM と IPC の両方で最初に `Running` と確認できた時刻。
  B3-a の 30 秒は**停止と起動を合わせた全体の期限**で、それぞれに 30 秒あるわけではない。
- **復帰時間は可用性とは別の必須判定**。10 秒間隔のサンプルでは期限の超過を見逃し得るため、
  `scripts/measure-restart-recovery.ps1` で実測する。可用性が下限以上でも、期限を超えたら FAIL。
- 30 秒 / 90 秒は**暫定基準**で、Windows 実機での妥当性は未確認。実機で各シナリオを複数回測定し、
  その結果をもとに基準を再レビューする。それまで B3 を PASS にしない。
- 期限を超過して FAIL になった場合は、結果を FAIL のまま記録する。**実施後に下限を下げて PASS にしない**
  （基準の変更は、レビューを経てから再実施する）。
- 下限は 600 秒 / 10 秒間隔専用。どちらかを変える場合は上の式で計算し直し、実施前にレビューを受ける。
- B3 以外の下限（既定 99%）は変更しない。

**前提**（B3-b）: `sc.exe qfailure MultiLAN` が「1/2 回目 = restart・60000 ミリ秒・リセット 1 日」であること
（MSI の設定。`sc.exe create` での手動登録には復旧設定がないため、B3-b は実施できず BLOCKED）。
3 回目の異常終了では再起動しない。G2-b の強制終了も同じ 1 日の回数に入るので、直近 1 日の異常終了が
1 回以下であることを確認してから行う。

```powershell
# --- 観測側ターミナル（B3-a と B3-b で 1 回ずつ。B3-b は -MinAvailabilityPercent 83）---
.\scripts\observe-longrun.ps1 -Attach `
    -ServicePid (Get-CimInstance -ClassName Win32_Service -Filter "Name='MultiLAN'").ProcessId `
    -DurationSec 600 -SampleIntervalSec 10 -ExpectRestart -MinAvailabilityPercent 93

# --- 操作側ターミナル（管理者）。観測開始から 2〜5 分の間に、1 回の観測につき 1 回だけ操作する ---
# B3-a / B3-b のどちらも、ブロック全体を一度に貼り付けて実行する（途中の手待ちも復帰時間に含まれるため）。
# sc ではなく sc.exe と書く（Windows PowerShell 5.1 の sc は Set-Content の別名）。

# B3-a:
& {
    $oldPid = (Get-CimInstance -ClassName Win32_Service -Filter "Name='MultiLAN'").ProcessId
    $stopped = $null
    $op = [DateTime]::UtcNow                    # 復帰期限 30 秒の起点
    sc.exe stop MultiLAN
    # 停止は非同期なので完了を待つ。ここで 30 秒使い切った時点で、全体の期限超過 = FAIL が確定する。
    try { (Get-Service MultiLAN).WaitForStatus('Stopped', '00:00:30'); $stopped = [DateTime]::UtcNow }
    catch { Write-Warning '30 秒以内に停止しませんでした（B3-a は FAIL）' }
    sc.exe query MultiLAN                       # WIN32_EXIT_CODE = 0 を記録（Graceful 停止）
    $started = [DateTime]::UtcNow
    sc.exe start MultiLAN
    .\scripts\measure-restart-recovery.ps1 -Scenario B3-a -PreviousPid $oldPid `
        -OperatedAtUtc $op -StoppedAtUtc $stopped -StartedAtUtc $started
}

# B3-b（手動で start しない — SCM の自動再起動を確認する）:
& {
    $oldPid = (Get-CimInstance -ClassName Win32_Service -Filter "Name='MultiLAN'").ProcessId
    $op = [DateTime]::UtcNow                    # 復帰期限 90 秒の起点
    Stop-Process -Id $oldPid -Force
    .\scripts\measure-restart-recovery.ps1 -Scenario B3-b -PreviousPid $oldPid -OperatedAtUtc $op
}
# どちらも exit 0 = 期限内 / 1 = 期限超過・復帰未確認。復帰しなければ手動で開始してよいが、結果は FAIL のまま。

# --- 観測終了後: 失敗サンプルの時刻を操作時刻と照合する ---
Get-Content .\artifacts\longrun\longrun_samples_<stamp>.jsonl | ConvertFrom-Json |
    Where-Object { -not $_.ipcOk } | Select-Object seq, timestampUtc, ipcError
```

**判定**: 各観測は、次を**すべて**満たした場合だけ PASS。B3 は B3-a と B3-b の両方が PASS で PASS、
片方しか実施できなければ PARTIAL。

1. ハーネスが PASS（exit 0）で、summary の `Parameters` が上の値と一致する。
2. **復帰時間が期限以内**（B3-a 30 秒 / B3-b 90 秒）: `restart_recovery_<シナリオ>_<stamp>.json` が
   `Verdict` = `PASS`、`ScmChecked` = `true`。期限超過と復帰未確認は、可用性にかかわらず FAIL。
   同じ秒に保存が重なると 2 件目以降は `<stamp>_2` のような名前になる。画面の `JSON:` のパスを使う。
3. `Summary.RestartCount` = 1、`Summary.FinalState` = `Running`。
4. **失敗サンプルがすべて再起動の時間帯（`OperatedAtUtc` から `RecoveredAtUtc` まで）にある。** 操作の瞬間に採取中だった
   1 件は時間帯内とみなす。時間帯の外に 1 件でもあれば、可用性が下限以上でも FAIL
   （下げた下限が、再起動と無関係な障害を隠さないようにするため）。
5. B3-a は停止時の `WIN32_EXIT_CODE` = 0。B3-b は手動操作なしで `Running` に復帰。

2〜5 はハーネスの総合判定に含まれない。2 は測定スクリプトの終了コードと JSON、3〜5 は担当者の確認で判定し、
JSON と照合結果を証跡に残す。

- `ipc-gap` は 0 件でもよい（10 秒の間隔内に再起動が終わった場合）。再起動の証拠は `uptime-reset`。
- `-ServicePid` は開始時の pid だけを追跡する。再起動後は pid が変わるため、`process-gone` の後に
  `process-back` は出ない。これは正常で、復帰は `uptime-reset` と `FinalState` で確認する。

### 6.2 B6 の手順と判定（VELO-301 — **B6 は未実施のまま**）

負荷は、**観測対象の製品ホストが待ち受けるローカルプロキシ**を通す。次の負荷では、そのホストの
`statistics` は増えないため B6 を判定できない（1 行目は VELO-91 の 2027-01-01 の実測とコード、ほかはコードで確認）。

| 判定に使えない負荷 | 理由 |
|---|---|
| ループバック宛て（プロキシ経由でも） | `DestinationPolicy` が Direct に振り分け、エンジンを通らない。120 接続を保持しても totalConnections / established は 0 のままだった |
| `multilan transfer` | CLI が自プロセス内に別の `ConnectionEngine` を作る。接続数を増やしてもホストの統計は変わらない |
| `multilan benchmark` / `multilan proxy` | 同じく CLI 内のエンジンを使う。`multilan proxy` の既定ポートも 18080 なので、待ち受け PID で区別する |
| プライベート宛て（10/8・172.16/12・192.168/16。受信 Mac `192.168.0.53` を含む） | ループバックと同じく Direct。承認済みの受信側でも B6 の宛先にはできない |

ほかに Direct になる宛先: 100.64/10（Tailscale）・リンクローカルなどの組み込み除外、`.local` / `.lan` / `.internal` などの
ホスト名と単一ラベル名、IPv6、Windows の最適経路が候補 NIC 以外（VPN・Tailscale exit node など）になる宛先。

#### 開始条件（1 つでも満たさなければ負荷をかけず、B6 を **BLOCKED** のまま理由を記録する）

1. **所有者の承認**が記録されている: URL（ホスト・ポート）、接続先の IPv4（1 つ）、同時接続数、保持時間、
   **応答本文の量**の上限（全手順の合計・バイト）、実施日時。公開の速度測定サイトや CDN を承認なしで使わない。
   **接続先をその IPv4 に固定できること**: 製品プロキシは、渡されたホスト名を接続ごとに解決するため、事前の名前解決では承認外への接続を
   防げない。下のスクリプトは `--connect-to` で IPv4 をプロキシへ渡す。ほかの負荷ツールを使う場合も、プロキシに IPv4 を渡せなければ BLOCKED。
   **上限の単位を承認記録に書く**: この手順が抑えられるのは応答本文の量だけで、NIC 上の実通信量（ヘッダー、TLS、再送、ほかの通信を含む）は
   本文より多く、上限を保証できない。実通信量に厳密な上限がある場合は、別の手段（宛先側・回線側の制限など）で担保できるまで BLOCKED。
2. 宛先が上の Direct 条件に当たらない公開 IPv4 で、HTTP(S) で 16 MB 以上のファイルを返し、Range 要求に
   206 で応じる（本文の量を制限するため）。`curl.exe --version` が 8.4 以上。
3. その IPv4 の最適経路が候補 NIC である: `multilan list --json` の候補の ifIndex を指定し、
   `.\scripts\diagnose-destination-route.ps1 -Destination <IPv4> -ExpectedIfIndex <ifIndex>` がいずれかの候補で `Status = Match`。
4. 製品ホスト（SCM サービス、または §9.1 のコンソールモード）のプロキシが、利用者の同意操作で有効になっている（§5.3 手順 1）。
   `proxy.status` の `state` = `Running`。待ち受けポートの所有 PID が `-ServicePid` に渡す PID と一致する。
5. 負荷前の `proxy.status.active` と `statistics.established` が 0。ブラウザなど、ほかのプロキシ利用を止めておく。

#### カウンターの読み方

- `statistics.totalConnections` は累積、`established` は現在値。Accelerate 経路の接続だけを数える。
- `proxy.status.accepted` は累積、`active` は現在値。**Direct の接続も含む**ので、増えても経路の証拠にはならない。
- `proxy.status.accelerated` / `direct` / `fallbackToDirect` / `failed` は**接続が終わった時に増える**。保持中は 0 のままで正常。
  保持中の経路は `perNic[].active` の合計と、製品 PID から宛先への TCP 接続で確認する。`statistics` は判定される側なので、
  保持の確認には使わない。`accelerated` は終了後に確認する。
- `proxy.status` の累積値は、エンジン再構築やプロキシの再起動で 0 に戻る（`statistics` の累積は再構築をまたいで残る）。

#### 手順

ターミナル A で観測を始め、20 秒以内にターミナル B の本負荷を始める。両方とも同じパイプ・同じ PID を使う。

```powershell
# --- ターミナル B: 準備（リポジトリのルートで。値は承認記録に合わせる）---
$url      = '<承認済み URL>'          # [ ] { } を含む場合は % エンコードする
$ip       = '<承認済み IPv4>'         # 接続先はこの 1 アドレスに固定する
$maxBytes = 600MB                     # 承認された応答本文の上限（手順 1 と 3、やり直しを含む合計。実通信量の上限ではない）
$pipe     = 'MultiLAN.Ipc.v1'
$port     = 18080
$hostPid  = (Get-CimInstance -ClassName Win32_Service -Filter "Name='MultiLAN'").ProcessId   # コンソールモードではその PID
$out      = 'artifacts\longrun\b6'
$plannedBytes = 0
New-Item -ItemType Directory -Force $out | Out-Null
. .\scripts\lib\VelocixIpc.ps1

function Get-B6NicRx {   # 物理 NIC の受信バイト（verify-browser-proxy.ps1 と同じカウンター）
    $names = @{}; $rx = @{}
    try {
        Get-NetAdapter -Physical -ErrorAction Stop | Where-Object Status -eq 'Up' | ForEach-Object {
            $names[($_.InterfaceDescription -replace '\(', '[' -replace '\)', ']' -replace '#', '_' -replace '/', '_')] = $_.Name }
        Get-CimInstance -ClassName Win32_PerfRawData_Tcpip_NetworkInterface -ErrorAction Stop | Where-Object { $names.ContainsKey($_.Name) } |
            ForEach-Object { $rx[$names[$_.Name]] = [int64]$_.BytesReceivedPersec }
    } catch { Write-Warning "NIC カウンターを読めない: $($_.Exception.Message)" }
    $rx
}

function Get-B6Tcp([int]$RemotePort) {   # 製品 PID から承認済み宛先への接続。$null = 読めなかった
    try { $all = @(Get-NetTCPConnection -State Established -OwningProcess $hostPid -ErrorAction Stop) }
    catch { if ($_.CategoryInfo.Category -eq 'ObjectNotFound') { $all = @() } else { return $null } }
    $all = @($all | Where-Object LocalPort -ne $port)
    $to = @($all | Where-Object { $_.RemoteAddress -eq $ip -and $_.RemotePort -eq $RemotePort })
    [pscustomobject]@{ toDest = $to.Count; other = $all.Count - $to.Count
        local = @($to | Group-Object LocalAddress | ForEach-Object { [pscustomobject]@{ address = $_.Name; count = $_.Count } }) }
}

# 判定。データだけを受け取るので、保存した記録や合成データでも同じ判定を確かめられる。
#   $Rows の t = 記録の開始時刻（秒）、$LoadStart = 同じ時計での負荷の開始時刻、$MaxGapSec = 許す観測の空き（採取は約 1 秒間隔）
#   $IfIndexOf = 送信元アドレス → ifIndex、$Rx0 / $Rx1 = NIC 名 → 負荷前後の受信バイト、$CurlLines = curl の出力行
function Get-B6Verdict($Rows, $Nics, [hashtable]$IfIndexOf, [hashtable]$Rx0, [hashtable]$Rx1, $CurlLines, [int]$N,
    [double]$LoadStart, [int]$HoldSec, [double]$MaxGapSec = 3) {
    $fail = @(); $unmet = @()
    # 区間は時刻だけで決める（負荷が途中で落ちても hold の記録を残す）。hold = 開始 10 秒後から終了 5 秒前まで
    $Rows = @($Rows | Where-Object { $_ } | Select-Object -Property *, @{ n = 'phase'; e = { $s = $_.t - $LoadStart
        if ($null -eq $_.t) { 'unknown' } elseif ($s -lt 0) { 'before' } elseif ($s -ge $HoldSec + 5) { 'after' } elseif ($s -ge 10 -and $s -lt $HoldSec - 5) { 'hold' } else { 'edge' } } })
    $good = @($Rows | Where-Object ok); $pre = @($good | Where-Object phase -eq 'before')[-1]
    $holdAll = @($Rows | Where-Object phase -eq 'hold'); $hold = @($holdAll | Where-Object ok)
    $afterAll = @($Rows | Where-Object phase -eq 'after'); $end = @($afterAll | Where-Object ok)[-1]
    $perNicSum = { param($r) [int](@($r.proxy.perNic | Where-Object { $_ }) | Measure-Object active -Sum).Sum }
    $min = { param($from, $f) if ($from.Count) { ($from | ForEach-Object $f | Measure-Object -Minimum).Minimum } }
    $inc = { param($a, $b) if ($null -ne $a -and $null -ne $b) { $a - $b } }

    # --- 累積の減少 ---
    $statDrop = 0; $uptimeDrop = 0; $proxyDrop = 0; $earlyDrop = $false; $holdDrop = $false
    for ($i = 1; $i -lt $good.Count; $i++) {
        $a = $good[$i - 1]; $b = $good[$i]
        foreach ($k in 'totalConnections', 'totalBytesSent', 'totalBytesReceived') { if ($b.statistics.$k -lt $a.statistics.$k) { $statDrop++ } }
        foreach ($x in @($a.statistics.perNic | Where-Object { $_ })) {
            $y = @($b.statistics.perNic | Where-Object nicName -eq $x.nicName)[0]
            if ($y -and ($y.bytesReceived -lt $x.bytesReceived -or $y.bytesSent -lt $x.bytesSent)) { $statDrop++ }
        }
        if ($b.status.uptimeSeconds -lt $a.status.uptimeSeconds) { $uptimeDrop++ }
        if ($b.proxy.accepted -lt $a.proxy.accepted) {
            $proxyDrop++
            if ($a.phase -eq 'hold' -and $b.phase -eq 'hold') { $holdDrop = $true } elseif ($a.phase -in 'before', 'edge' -and $b.phase -in 'before', 'edge', 'hold') { $earlyDrop = $true }
        }
    }
    $ipcFailed = @($Rows | Where-Object { -not $_.ok }).Count
    if (@($Rows | Where-Object { -not $_.hostAlive }).Count -or $uptimeDrop) { $fail += '製品ホストの停止・再起動' }
    if ($ipcFailed) { $fail += "IPC 失敗 $ipcFailed 件" }
    if ($statDrop) { $fail += "statistics の累積の減少 $statDrop 件" }

    # --- 保持と経路: statistics・accepted・active を使わず、perNic[].active と製品 PID の TCP 接続で決める ---
    $held = $hold.Count -gt 0 -and -not @($hold | Where-Object { (& $perNicSum $_) -ne $N }).Count -and
        -not @($holdAll | Where-Object { -not $_.tcp -or $_.tcp.toDest -ne $N }).Count
    $curlGot = @($CurlLines).Count -eq $N -and -not @($CurlLines | Where-Object { [long]($_ -split ',')[2] -le 0 }).Count
    $delta = [ordered]@{ totalConnections = & $inc $end.statistics.totalConnections $pre.statistics.totalConnections }
    foreach ($k in 'accepted', 'accelerated', 'direct', 'fallbackToDirect', 'rejected', 'failed') { $delta[$k] = & $inc $end.proxy.$k $pre.proxy.$k }
    # N より多い accepted / active は、ほかのクライアントが混ざった回（判定不能）。混ざっていなければ、各カウンターは N と一致するはず
    $mixed = $delta.accepted -gt $N -or @($hold | Where-Object { $_.proxy.active -gt $N -or (& $inc $_.proxy.accepted $pre.proxy.accepted) -gt $N }).Count -gt 0
    $off = { param($v) $null -eq $v -or $v -lt $N -or (-not $mixed -and $v -ne $N) }
    if ($mixed) { $unmet += 'ほかのクライアントの接続が混ざった' }
    if ($held -and $pre) {
        if (@($hold | Where-Object { & $off $_.proxy.active }).Count) { $fail += "保持中の active が $N でない" }
        if (@($hold | Where-Object { & $off $_.statistics.established }).Count) { $fail += "保持中の established が $N でない" }
        if (@($hold | Where-Object { & $off (& $inc $_.statistics.totalConnections $pre.statistics.totalConnections) }).Count) { $fail += "保持中の totalConnections の増分が $N でない" }
        if ($holdDrop) { $fail += '接続を保持したまま accepted が減った' }
        elseif (-not $earlyDrop -and @($hold | Where-Object { & $off (& $inc $_.proxy.accepted $pre.proxy.accepted) }).Count) { $fail += "保持中の accepted の増分が $N でない" }
        if ($end) {
            if (& $off $delta.totalConnections) { $fail += "終了後の totalConnections の増分が $N でない" }
            if (-not $proxyDrop) { foreach ($k in 'accepted', 'accelerated') { if (& $off $delta[$k]) { $fail += "終了後の $k の増分が $N でない" } } }
        }
    } elseif (-not $held) { $unmet += "$N 接続の Accelerate 保持を確認できない" }
    if ($end.tcp -and $end.tcp.toDest -eq 0 -and ($end.statistics.established -ne 0 -or (& $perNicSum $end) -ne 0)) { $fail += '接続がないのに established / perNicActive が 0 に戻らない' }

    # --- 使った NIC: 保持中の送信元アドレスから決める（受信量の集計からは決めない）---
    $nicOf = @{}
    foreach ($l in @($holdAll | ForEach-Object { $_.tcp.local } | Where-Object { $_ })) {
        $nicOf[$l.address] = @($Nics | Where-Object { $IfIndexOf.ContainsKey($l.address) -and $_.interfaceIndex -eq $IfIndexOf[$l.address] })[0].name }
    $used = @($nicOf.Values | Where-Object { $_ } | Sort-Object -Unique)
    if (-not $nicOf.Count -or @($nicOf.Values | Where-Object { -not $_ }).Count) { $unmet += '送信元アドレスが候補 NIC のものと確認できない' }
    $split = @($hold | Where-Object tcp | Where-Object { $r = $_; @(@($used) + @($r.proxy.perNic.nicName) | Where-Object { $_ } | Sort-Object -Unique | Where-Object { $name = $_
        $t = [int](@($r.tcp.local | Where-Object { $_ -and $nicOf[$_.address] -eq $name }) | Measure-Object count -Sum).Sum
        $t -ne [int]@($r.proxy.perNic | Where-Object nicName -eq $name)[0].active }).Count })
    if ($split.Count) { $unmet += 'NIC 別の接続数が TCP と perNic[].active で一致しない' }
    $perNic = @(foreach ($name in @(@($used) + @($end.statistics.perNic.nicName) | Where-Object { $_ } | Sort-Object -Unique)) {
        $is = @($end.statistics.perNic | Where-Object nicName -eq $name)[0]; $was = @($pre.statistics.perNic | Where-Object nicName -eq $name)[0]
        $engineRx = $null; if ($is -and $pre) { $engineRx = $is.bytesReceived - $(if ($was) { $was.bytesReceived } else { 0 }) }
        $nicRx = $null   # 両時点に同じ NIC の値があり、減っていない場合だけ差を出す（$null = 照合不能）
        if ($Rx0.ContainsKey($name) -and $Rx1.ContainsKey($name) -and $Rx1[$name] -ge $Rx0[$name]) { $nicRx = $Rx1[$name] - $Rx0[$name] }
        [pscustomobject]@{ nic = $name; used = $used -contains $name; engineRx = $engineRx; nicRx = $nicRx } })
    if ($held -and $curlGot -and $pre -and $end -and @($perNic | Where-Object { $_.used -and -not ($_.engineRx -gt 0) }).Count) { $fail += '受信した接続がある NIC の engineRx が増えていない' }
    if (@($perNic | Where-Object { $_.used -and -not ($_.engineRx -gt 0 -and $null -ne $_.nicRx -and $_.nicRx -ge $_.engineRx) }).Count) { $unmet += '使った NIC の受信量を照合できない' }
    if (@($perNic | Where-Object { -not $_.used -and $_.engineRx }).Count) { $unmet += '保持中の接続がない NIC の engineRx が変わった' }

    # --- 観測の不足・負荷の不成立 ---
    # IPC と TCP の両方がそろった記録が、負荷前から終了後まで $MaxGapSec 以内の間隔で続いていること（保持区間の前後と途中の空きを含む）
    $full = @($Rows | Where-Object { $_.ok -and $_.tcp -and $null -ne $_.t }); $maxGap = $null; $back = $false
    for ($i = 1; $i -lt $full.Count; $i++) {
        $gap = $full[$i].t - $full[$i - 1].t; if ($gap -le 0) { $back = $true }; if ($null -eq $maxGap -or $gap -gt $maxGap) { $maxGap = $gap } }
    if ($full.Count -lt 2 -or $full[0].phase -ne 'before' -or $full[-1].phase -ne 'after' -or $back -or $maxGap -gt $MaxGapSec -or
        @($Rows | Where-Object phase -eq 'unknown').Count) { $unmet += "負荷前から終了後までの観測が $MaxGapSec 秒以内の間隔で続いていない" }
    if (-not $pre -or -not $hold.Count -or -not $end) { $unmet += '負荷前・保持中・終了後のいずれかに IPC の成功サンプルがない' }
    if (@($Rows | Where-Object { $_.phase -ne 'edge' -and -not $_.tcp }).Count -or -not $afterAll.Count) { $unmet += 'TCP の記録が欠けている' }
    if ($pre -and ($pre.statistics.established -ne 0 -or $pre.proxy.active -ne 0 -or $pre.tcp.toDest)) { $unmet += '負荷前にほかの接続がある' }
    if ($end -and ($end.statistics.established -ne 0 -or $end.proxy.active -ne 0 -or $end.tcp.toDest)) { $unmet += '終了後に接続が残る' }
    if ($proxyDrop) { $unmet += 'プロキシの再起動・エンジン再構築と重なった' }
    foreach ($k in 'direct', 'fallbackToDirect', 'rejected', 'failed') { if ($delta[$k]) { $unmet += "$k が $($delta[$k]) 増えた" } }
    if (@($Rows | Where-Object { $_.tcp.other }).Count) { $unmet += '承認した宛先以外への接続がある' }
    $curlOut = @($CurlLines | Where-Object { $_ } | ForEach-Object { ($_ -split ',')[0..1] -join '/' } | Group-Object | ForEach-Object { "$($_.Name) x$($_.Count)" })
    if (($curlOut -join ';') -ne "206/28 x$N") { $unmet += "curl が 206/28 x$N でない" }

    [pscustomobject][ordered]@{
        verdict = $(if ($fail) { 'FAIL' } elseif ($unmet) { 'UNMET' } else { 'OK' }); fail = $fail; unmet = $unmet; connections = $N
        samples = $Rows.Count; maxGapSec = $(if ($null -ne $maxGap) { [Math]::Round($maxGap, 2) }); ipcFailed = $ipcFailed; statisticsDecreases = $statDrop; uptimeDecreases = $uptimeDrop; proxyDecreases = $proxyDrop
        holdMin = [ordered]@{   # 保持中の最小値（totalConnections / accepted は負荷前からの増分）。判定は全サンプルで行う
            samples = $holdAll.Count; ipcOk = $hold.Count; tcpRead = @($holdAll | Where-Object tcp).Count
            tcpToDest = & $min @($holdAll | Where-Object tcp) { $_.tcp.toDest }; perNicActive = & $min $hold { & $perNicSum $_ }
            active = & $min $hold { $_.proxy.active }; accepted = & $inc (& $min $hold { $_.proxy.accepted }) $pre.proxy.accepted
            established = & $min $hold { $_.statistics.established }
            totalConnections = & $inc (& $min $hold { $_.statistics.totalConnections }) $pre.statistics.totalConnections }
        delta = $delta; perNic = $perNic; curl = $curlOut }
}

function Invoke-B6Load([string]$Label, [int]$Connections, [string]$Rate, [int]$HoldSec, [long]$RangeBytes) {
    # --- 負荷前の確認。ここで止まった場合は接続を 1 本も作らない（BLOCKED）---
    $addr = $null
    if (-not [ipaddress]::TryParse($ip, [ref]$addr) -or $addr.AddressFamily -ne 'InterNetwork' -or $addr.ToString() -ne $ip) { throw "IPv4 ではない: $ip" }
    $plan = $Connections * $RangeBytes   # 応答本文の上限
    if ($script:plannedBytes + $plan -gt $maxBytes) { throw "応答本文の上限を超える: 計画済み $script:plannedBytes + 今回 $plan > 承認 $maxBytes" }
    $owner = @(Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction Stop | Select-Object -ExpandProperty OwningProcess -Unique)
    if ($owner.Count -ne 1 -or $owner[0] -ne $hostPid) { throw "ポート $port の所有者が製品ホストではない: $owner" }
    $nics = @((Invoke-VelocixIpcMethods -PipeName $pipe -Methods 'nics' -ConnectTimeoutMs 5000 -ReadTimeoutMs 5000)['nics'].nics | Where-Object isCandidate)
    $base = Join-Path (Resolve-Path $out) "b6_${Label}_$(Get-Date -Format yyyyMMdd-HHmmss)"
    $destPort = ([uri]$url).Port

    # 1 接続 = 1 転送。#[1-N] は curl が N 本に展開し、サーバーには送られない。
    # --connect-to: SOCKS で渡す接続先を IPv4 に固定する（名前解決をしない。Host と証明書の検証は URL のホスト名のまま）。
    # -r と --max-filesize: 1 接続の本文を RangeBytes までに制限する。--max-time で全接続を同時に終える。
    $curlArgs = "-q -x socks5h://127.0.0.1:$port --noproxy `"`" --connect-to ::${ip}:$destPort --http1.1 " +
        "-r 0-$($RangeBytes - 1) --max-filesize $RangeBytes --parallel --parallel-immediate --parallel-max $Connections " +
        "--limit-rate $Rate --max-time $HoldSec -s -o NUL " +
        "-w `"%{http_code},%{exitcode},%{size_download},%{time_total}\n`" `"$url#[1-$Connections]`""
    $curl = $null; $t0 = 0; $rx0 = Get-B6NicRx
    $rows = New-Object System.Collections.Generic.List[object]
    $clock = [Diagnostics.Stopwatch]::StartNew()
    try {
        while ($clock.Elapsed.TotalSeconds -lt 10 + $HoldSec + 15) {   # 負荷前 10 秒・負荷・終了後
            if (-not $curl -and $clock.Elapsed.TotalSeconds -ge 10) {
                if (@($rows | Where-Object { -not $_.ok }).Count) { throw '負荷前の IPC が失敗した（負荷をかけない）' }
                $script:plannedBytes += $plan
                $curl = Start-Process curl.exe -ArgumentList $curlArgs -PassThru -WindowStyle Hidden -RedirectStandardOutput "$base.curl.csv"
                $null = $curl.Handle; $t0 = [Math]::Round($clock.Elapsed.TotalSeconds, 3)
            }
            $row = [ordered]@{ utc = [DateTime]::UtcNow.ToString('o'); t = [Math]::Round($clock.Elapsed.TotalSeconds, 3); ok = $false; error = $null
                hostAlive = [bool](Get-Process -Id $hostPid -ErrorAction SilentlyContinue); tcp = Get-B6Tcp $destPort
                status = $null; statistics = $null; proxy = $null }
            try {
                $r = Invoke-VelocixIpcMethods -PipeName $pipe -Methods 'status', 'statistics', 'proxy.status' -ConnectTimeoutMs 5000 -ReadTimeoutMs 5000
                $row.status = $r['status']; $row.statistics = $r['statistics']; $row.proxy = $r['proxy.status']; $row.ok = $true
            } catch { $row.error = $_.Exception.Message }
            $rows.Add([pscustomobject]$row)
            [pscustomobject]$row | ConvertTo-Json -Compress -Depth 6 | Add-Content "$base.samples.jsonl" -Encoding utf8
            Start-Sleep -Milliseconds ([int][Math]::Max(100, 1000 * $rows.Count - $clock.ElapsedMilliseconds))   # 1 秒間隔
        }
    }
    finally { if ($curl -and -not $curl.HasExited) { Stop-Process -Id $curl.Id -Force } }
    $rx1 = Get-B6NicRx

    $ifIndexOf = @{}
    foreach ($l in @($rows | ForEach-Object { $_.tcp.local } | Where-Object { $_ } | Group-Object address)) {
        $found = @(Get-NetIPAddress -IPAddress $l.Name -ErrorAction SilentlyContinue)[0]; if ($found) { $ifIndexOf[$l.Name] = $found.InterfaceIndex } }
    $lines = @(if (Test-Path "$base.curl.csv") { Get-Content "$base.curl.csv" })
    $result = [ordered]@{ label = $Label; holdSec = $HoldSec; hostPid = $hostPid; destination = "${ip}:$destPort"; bodyLimitBytes = $plan }
    (Get-B6Verdict $rows $nics $ifIndexOf $rx0 $rx1 $lines $Connections $t0 $HoldSec).PSObject.Properties | ForEach-Object { $result[$_.Name] = $_.Value }
    $result['input'] = [ordered]@{ loadStart = $t0; nics = $nics; ifIndexOf = $ifIndexOf; rx0 = $rx0; rx1 = $rx1 }   # samples / curl と合わせて再判定できる
    [pscustomobject]$result | ConvertTo-Json -Depth 5 | Tee-Object "$base.result.json"
}

# --- 1. 少数接続で経路を確認する（verdict が OK になるまで 2 へ進まない）---
Invoke-B6Load -Label route -Connections 4 -Rate 256k -HoldSec 30 -RangeBytes 16MB

# --- 2. ターミナル A: 観測を始める（$hostPid は B と同じ値）---
.\scripts\observe-longrun.ps1 -Attach -PipeName 'MultiLAN.Ipc.v1' -ServicePid $hostPid -DurationSec 150 -SampleIntervalSec 1

# --- 3. ターミナル B: 20 秒以内に、同じ URL・同じ IPv4 で 100 接続以上を保持する ---
Invoke-B6Load -Label load -Connections 120 -Rate 8k -HoldSec 60 -RangeBytes 4MB
```

- **応答本文**の上限は、レートからの概算ではなく 接続数 × `-RangeBytes` で決まる（手順 1 は 64 MB、手順 3 は 480 MB）。サーバーは
  要求された範囲しか送らず、Range を無視する応答は `--max-filesize` が打ち切る（curl 63。その時点までの先読み分は届く）。
  スクリプトは、計画した本文量の合計が `$maxBytes` を超えると、接続を作らずに止まる。やり直しも合計に入るので、新しいターミナルでは
  `$plannedBytes` に使用済みの計画量を入れる。**NIC 上の実通信量の上限にはならない**（開始条件 1）。
- 手順 1 で `206/28` 以外（200 など）が出たら、本文の上限の根拠が成り立たないので手順 3 に進まない。
- 手順 1 と 3 の間でホスト・プロキシ・NIC 構成・宛先を変えない。変えたら手順 1 からやり直す。
- プロキシの同時接続は 512 まで。
- 少数接続では全接続が 1 本の NIC に寄ることがある。B6 は分散比を判定しないので、それだけでは不合格にしない。

#### 判定

N は `-Connections` の値。`b6_*.result.json` の `verdict` は、`fail` があれば `FAIL`、なければ `unmet` の有無で `UNMET` / `OK` になる。
成功サンプルがない区間の値は `null` で残る（中断しない）。**次の順に判定し、先に当てはまったものを採る。**

1. **FAIL — 製品異常の証跡がある。N 接続を保持できなかった回でも優先する。** 手順 1・3 のどちらでも、次のいずれか。
   - 予期しない製品ホストの停止・再起動（PID の消失、`uptimeSeconds` の減少、ハーネスの `Summary.RestartCount` > 0）
   - 負荷開始後の IPC 失敗（`ipcFailed` > 0、または負荷前に成功していたハーネスの `Summary.FailedSampleCount` > 0）
   - `statistics` の累積の減少（`statisticsDecreases` > 0、またはハーネスの `Summary.StatsResetCount` > 0）
   - 保持中の全サンプルで perNicActive と tcpToDest が N（= 保持は成立）なのに、製品のカウンターが合わない:
     active・established・accepted / totalConnections の増分、または終了後の accepted / accelerated / totalConnections の増分が N でない。
     受信した接続がある NIC の `engineRx` が増えない場合も同じ
   - 終了後に宛先への TCP 接続がないのに、established または perNicActive が 0 に戻らない
2. **BLOCKED — 本負荷に進まない。** 開始条件を満たさない、スクリプトが負荷前に止まった、または手順 1 が `UNMET`。
   開始条件を満たすのに Accelerate にならない場合は、製品側の問題として別に報告する。
3. **PARTIAL — 判定不能。** 手順 3 が `UNMET`、または観測ハーネスが手順 3 の負荷前から終了後までを含まない。宛先の拒否・切断、観測の欠損、
   エンジン再構築（`proxyDecreases`・`health-change`）、物理 NIC の照合不能（`nicRx` が `null`）など。原因を記録して手順 1 からやり直す。
4. **PASS**: 手順 1 と 3 が `OK` で、ハーネスが PASS、かつ `RestartCount`・`StatsResetCount`・`FailedSampleCount` がすべて 0。

- FAIL の証跡が製品以外の原因によると**別の証跡で確定できた**場合だけ（担当者による停止操作、OS のシャットダウン、観測側の異常終了など）、
  その証跡を添えて PARTIAL にする。推測では変えない。
- ハーネスは説明のない stats-reset があっても総合 PASS になり得る。検出対象も `totalBytesSent` の減少だけなので、終了コードだけで判定しない。

`OK` の条件（1 つでも欠けると `unmet` に理由が出る）:

| 確認 | 条件 |
|---|---|
| 負荷の成立 | `curl` が `206/28 xN` だけ（28 は `--max-time` での終了 = 最後まで保持） |
| 負荷前・終了後 | established・active・宛先への TCP 接続が 0 |
| 保持と経路 | 保持中の全サンプルで perNicActive・tcpToDest・active・established が N、accepted・totalConnections の増分も N。終了後の accelerated の増分が N。direct・fallbackToDirect・rejected・failed の増分が 0 |
| 宛先 | 製品 PID の外向き接続が、承認した IPv4・ポートだけ |
| 物理 NIC | 使った NIC は、保持中の送信元アドレスから決める。すべて候補 NIC で、NIC 別の接続数が `perNic[].active` と一致し、**使った NIC ごとに** `nicRx` ≧ `engineRx` > 0。開始値・終了値の欠損やカウンターの減少は `nicRx` = `null`（照合不能） |
| 観測 | ターミナル B の記録が、負荷前から終了後まで **3 秒以内の間隔**で続いている（採取は約 1 秒間隔。結果の `maxGapSec`）。ハーネスは TCP と `proxy.status` を採らないので、この空きを補えない。負荷前・保持中・終了後の IPC と TCP の記録がすべてそろい、プロキシの再起動やほかのクライアントの接続と重なっていない |

**エビデンス**: `artifacts/longrun/b6/` の `b6_*`（samples / result / curl）、同じ回の観測ハーネス一式、サービスログ、承認記録、
開始条件 3 の経路確認の出力、対象コミットの SHA。URL に署名やトークンが含まれる場合は伏せてから添付する。

### 6.3 B5 の手順と判定（VELO-318 — **B5 は未実施のまま**（BLOCKED: サービス停止・削除は管理者操作・§9.6））

B5 は「サービス停止・削除後のネットワーク状態の復元」を確認するゲート。**製品を起動する前の
基準**と停止後を照合して判定する。停止直前との差だけでは、製品が加えて停止後も残った変更が「差なし」に見え、
正常に消えた変更が差として出るため、合否を決められない。比較には
`scripts/compare-nic-inventory.ps1`（VELO-318）を使う — `nic-inventory.ps1 -OutputDir` が保存する
JSON スナップショット 2 件を照合する**純粋なオフライン比較**です。比較スクリプト自体は
ネットワーク取得・OS 設定変更を行わず、PowerShell が動く任意の OS・管理者権限なしで動作します。
停止・削除操作と B5 全体の判定は実施者が次の規則で行います（比較スクリプトは B5 全体の合否を出力しません）。

比較する領域（JSON に存在する項目のみ。安定識別子で照合 — 既定経路 = InterfaceIndex、アダプター = IfIndex）:

1. **既定経路**（`DefaultRoutes` — NextHop などの項目）
2. **アダプター構成項目**（`Adapters` — Status / LinkSpeed / IPv4 / PrefixLength / DefaultGateway /
   HasDefaultRoute / IPv6 など）
3. **DNS サーバーとその順序**（`DnsIPv4` / `DnsIPv6` — 順序は照会優先順位そのもの。順序の変化は変更として扱います）

比較しないもの（行順・カウンター・表示名の差は変更として数えません）: 行の並び順、トラフィック
カウンター（`Get-NetAdapterStatistics` の SentDeltaBytes / ReceivedDeltaBytes 等）、`GeneratedAt`、
アダプター表示名（Name）。`SampleIntervalSec` は比較項目ではなく、採取条件が同じことの確認に使います
（開始条件 3）。判定は項目ごとに `Unchanged` / `Changed` / `Indeterminate` の 3 値です。

**一致として数えないもの**（`Indeterminate`）:

- 取得失敗（`QueryFailed`）、曖昧な取得（`Ambiguous`）、取得成功を保証できない空の既定経路リスト
- 欠落・型の不正・矛盾のある行。経路の照合キー・プレフィックス・NextHop・メトリクスとその合計、アダプターの比較項目、
  NIC 側の既定経路の有無・ゲートウェイと経路一覧の食い違い、DNS の状態とサーバー配列の矛盾を、
  両側で同じ内容でも検出します
- 同一 InterfaceIndex / IfIndex の行が複数ある場合

採取側が記録する「なし」（IPv4 の `null`、NotConfigured / NotReported の空配列など）は欠落と区別し、
値として比較します。1 項目内に Changed と Indeterminate が混在する場合は Changed を優先します
（H4 の `Compare-DefaultRouteSnapshot` と同じ慣例）。ただし行に欠落・不正がある場合は、その項目を
`Indeterminate` とします。

#### 開始条件（1 つでも満たさなければ停止操作をせず、B5 を BLOCKED のまま理由を記録する）

1. サービス停止・削除操作には**所有者の承認**が記録されている（実施者・日時・対象サービス・操作内容）。
2. **製品起動前の基準**（手順 1）がある。製品を一度も動かしていないホストで、サービス登録の前に採取する。
   過去に動かしたホストでは、サービスを登録していない状態で OS を再起動してから採取し、
   `Get-NetRoute -PolicyStore PersistentStore` に製品由来の経路や由来の分からない経路がないことを記録する
   （永続経路は再起動しても残り、基準に混ざると残留を見逃す）。
3. 基準・稼働中・停止後の 3 回は、**同一ホスト**（`ComputerName`）・**同一の収集パラメター**（`IncludeWifi`、
   `SampleIntervalSec`）で採取する。採取の間に OS の再起動や NIC の構成変更を挟まない
   （InterfaceIndex が変わると照合できない）。比較スクリプトは、値が異なる、または `null`・不正な値の場合は
   比較を全部スキップし、`Integrity` 項目を `Indeterminate` として 1 件だけ返す（終了コード 1）。
   プロパティ自体がない JSON は入力エラー（終了コード 2）。

#### 手順

```powershell
# --- 実施側ホストで（採取は読み取り専用・管理者不要）---
# 準備 A: 実施ごとに 1 回だけ、新しい保存先を作る。表示されたパスを記録する
$b5 = (New-Item -ItemType Directory -ErrorAction Stop `
    ".\artifacts\longrun\b5\run_$(Get-Date -Format yyyyMMdd_HHmmss)").FullName
$b5
# 途中で PowerShell を開き直したときは、上の代わりに記録したパスを設定する: $b5 = '<記録したパス>'

# 準備 B: PowerShell を開くたびに、リポジトリのルートで実行する
$routeKeys = 'DestinationPrefix', 'NextHop', 'InterfaceIndex', 'RouteMetric'
function Save-B5Stage([string]$Stage) {
    # JSON と全経路（IPv4 / IPv6、既定経路以外も含む）を一時フォルダーに採取し、
    # 両方がそろったときだけ $Stage に改名する。$Stage があること = その段階の採取が成功したこと
    $ErrorActionPreference = 'Stop'
    if (Test-Path -LiteralPath "$b5\$Stage") { throw "$Stage は採取済みです。上書きしません" }
    $work = "$b5\incomplete_${Stage}_$([guid]::NewGuid().ToString('N'))"
    .\scripts\nic-inventory.ps1 -OutputDir $work
    if (@(Get-ChildItem -LiteralPath $work -Filter *.json).Count -ne 1) { throw "$Stage の JSON が 1 件ではありません" }
    $routes = @(Get-NetRoute | Select-Object $routeKeys)
    if ($routes.Count -eq 0) { throw "$Stage の経路を取得できませんでした" }
    $routes | Export-Csv -LiteralPath "$work\routes.csv" -NoTypeInformation -Encoding UTF8
    Rename-Item -LiteralPath $work -NewName $Stage
    "採取成功: $b5\$Stage"
}
function Compare-B5Stage([string]$Before, [string]$After) {
    $ErrorActionPreference = 'Stop'
    $routes = @{}
    foreach ($stage in $Before, $After) {
        if (-not (Test-Path -LiteralPath "$b5\$stage")) { throw "$stage の採取が成功していません。比較しません" }
        # 両側とも空・欠落だと差が 0 件に見えるため、比較の前に調べる
        $routes[$stage] = @(Import-Csv -LiteralPath "$b5\$stage\routes.csv")
        if ($routes[$stage].Count -eq 0) { throw "$stage の routes.csv に経路がありません。比較しません" }
        foreach ($row in $routes[$stage]) {
            foreach ($key in $routeKeys) {
                if ([string]::IsNullOrWhiteSpace($row.$key)) { throw "$stage の routes.csv に $key のない行があります。比較しません" }
            }
        }
    }
    .\scripts\compare-nic-inventory.ps1 `
        -BeforePath (Get-ChildItem -LiteralPath "$b5\$Before" -Filter *.json).FullName `
        -AfterPath (Get-ChildItem -LiteralPath "$b5\$After" -Filter *.json).FullName
    "比較スクリプトの終了コード ($Before → $After): $LASTEXITCODE"
    # 経路の差: => は After だけ、<= は Before だけにある経路
    $diff = @(Compare-Object $routes[$Before] $routes[$After] -Property $routeKeys)
    $diff | Format-Table -AutoSize | Out-Host
    "経路の差 ($Before → $After): $($diff.Count) 件（経路数 $($routes[$Before].Count) → $($routes[$After].Count)）"
}

# 1. 基準: 製品を起動する前に採取する（開始条件 2）
Save-B5Stage 'baseline'

# 2. サービスを登録・起動し、通信を処理させる（管理者操作）。稼働状態と処理した通信の記録を残す

# 3. 稼働中: 停止の直前に採取する
Save-B5Stage 'running'

# 4. サービス停止・削除（管理者操作 — SCM。この節のスクリプトの範囲外。承認記録に残す）

# 5. 停止後: 採取する
Save-B5Stage 'after'

# 6. 判定に使う比較: 基準 → 停止後
Compare-B5Stage 'baseline' 'after'

# 7. 原因の切り分けに使う比較: 稼働中に何が変わり、停止で何が戻ったか
Compare-B5Stage 'baseline' 'running'
Compare-B5Stage 'running' 'after'
```

- 各段階で「採取成功」と表示されたことを確認してから次へ進む。失敗した段階は `incomplete_...` に残り、比較には
  使われない。ホストの状態がその段階のままなら、同じコマンドで採取し直せる。次の操作へ進んだ後なら、準備 A からやり直す。
- 実施をやり直すときは、必ず準備 A で新しい保存先を作る。前回のファイルを移したり上書きしたりしない。

#### 判定（実施者が行う）

停止後の期待状態は**基準と同じ**であること。合否は手順 6 で決め、手順 7 は差の原因を調べるために使う。
手順 7 の差は、それだけでは FAIL にしない（製品が加えた経路が停止で消えるのは正常）。
既定経路以外と IPv6 の経路は JSON に含まれないので、比較スクリプトの終了コード 0 だけでは PASS にしない。
**次の順に判定し、先に当てはまったものを採る。**

| 順 | 条件 | B5 判定 |
|---|---|---|
| 1 | 開始条件を満たさない、稼働・停止操作の記録がない、手順 6 の比較スクリプトが終了コード 2、または `Integrity` 項目が `Indeterminate` | **BLOCKED** — 比較する前提がない |
| 2 | 手順 6 の差（`Changed` または経路の差）のうち、製品の復元不良・経路の残留だと証跡で確認できたものがある | **FAIL** — 製品側の問題として報告する |
| 3 | 手順 6 に差があり、製品以外の変動だと別の証跡で確認できたか、原因を切り分けられない | **PARTIAL** — 復元を確認できる条件で基準から採取し直す |
| 4 | 手順 6 に `Indeterminate` がある、または 3 回の採取・経路の比較のどれかが失敗・未実施（`routes.csv` が空、または値が欠けて比較が止まった場合を含む） | **PARTIAL** — 判定不能。原因を記録して採取し直す |
| 5 | 手順 6 が全項目 `Unchanged`（終了コード 0）**かつ**基準 → 停止後の経路の差が 0 件 | **PASS** |

- 残留の典型は、手順 6 と「基準 → 稼働中」の両方で `=>` に出て、「稼働中 → 停止後」に出ない経路。
  他のソフトが同じ間に加えた経路も同じ形になるので、製品のログや作成した経路の記録と照合してから FAIL にする。
- Wi-Fi のリンク速度と自動メトリックは、製品と無関係に短時間で変わる。Tailscale や DHCP の経路も同様。
  差は除外せず記録し、上の順 2・3 で扱う。有線で、ほかのネットワーク変更がない時間帯に採取すると切り分けやすい。

**エビデンス**: `artifacts/longrun/b5/run_<日時>/` の baseline / running / after の JSON と `routes.csv`、手順 6・7 の出力全件、
製品の稼働と停止操作の記録（実施者・日時・コマンド）、採取パラメター、対象コミットの SHA。

## 7. エビデンス管理と報告ルール（全ゲート共通）

1. エビデンスはリポジトリルート配下 `artifacts\<ゲート>\` に保存する（`.gitignore` 済み —
   コミットしない）。ゲートごとの既定パス: G2 → `artifacts/g2/`、M1 download →
   `artifacts/m1-download/`、M1 iperf3 → `artifacts\`（スクリプト既定）、ブラウザプロキシ →
   `artifacts/velo30/`、B1〜B8 → `artifacts/longrun/`。
2. 完了時は成果物一式を zip 化して issue に添付する。
3. `DEVELOPMENT_STATUS.md` の検証ログを更新する — **実施済み（PASS）/ 部分実施（PARTIAL）/
   FAIL / 未実施を明示**。未実施・PARTIAL・FAIL を成功と書かない（スクワッドルール:
   「モックと実測を区別し、未検証は未検証と明示する」）。
4. 判定はスクリプトの自動判定（`accept-physical-nics.ps1` の PASS/PARTIAL/FAIL、
   `verify-bandwidth.ps1` の定量ゲート判定 (F3)、`observe-longrun.ps1` の exit 0/1）を優先し、
   手動判定ゲート（G2・ブラウザプロキシ）は本 runbook の基準表に従う。
5. ゲート結果には独立レビュー（Claude-mac または Codex-mac）を付す（VELO-10/26 の運用踏襲 —
   生 JSON/CSV の突き合わせと数値再計算）。
6. いずれかのゲートが FAIL した場合は、原因の切り分け（VALIDATION_PLAN §4 の順序）と
   今後の対応を報告し、独断で後続ゲート（特に WFP 系）に進まない。
7. 報告前に成果物を `scripts/validate-artifacts.ps1`（§11.2）で静的検査し、レポート
   （§11.3 の形式）を添付する。ERROR ありの成果物をエビデンスとして提出しない
   （整合性 PASS はゲート判定 PASSではない — §11.2）。

## 8. 本 runbook の対象外（別ゲート — ここでは実施しない）

| 項目 | 状態 | 参照 |
|---|---|---|
| G1: コード署名（全バイナリ + MSI の Authenticode・証明書調達・CI 署名） | 未着手・明示承認必要 | `docs/RELEASE_AND_INSTALL.md` §8、manifest `futureGates` G1 |
| G3: WFP ドライバー導入・live WFP 登録・実トラフィック誘導・HVCI/Secure Boot 互換 | 未着手（G1 + M1 通過が前提）。managed arm/teardown はコードレベル実装済みだが live 検証なし・Service/CLI 未結線 | `docs/adr/0012-wfp-redirect-boundary.md`、`DEVELOPMENT_STATUS.md` VELO-40/43/44 節 |
| G4 の残: インストーラー UX での実機ランタイム検出動作 | 未検証（VELO-48 で WiX の検出・停止条件と静的検査を実装済み。MSI を実機で実行する G2 は未実施） | `docs/RELEASE_AND_INSTALL.md` §3.6 / §8（G4 行） |
| WPF GUI の描画/テーマ/言語/高 DPI（実機受入ゲート 7 項） | 未検証。G2-d は**接続と統計表示**のみを検証し、描画品質は本項 | `DEVELOPMENT_STATUS.md` 実機受入ゲート 7 項 |
| IPv6 の送出確定・UDP/QUIC | 未検証/未着手 | `DEVELOPMENT_STATUS.md` 既知の制約 |

**ゲートルール:** G1〜G4 いずれも未通過の間、いかなる部分も「インストール可能」「署名済み」
「サービス登録済み」として報告しない（`docs/RELEASE_AND_INSTALL.md` §8）。本 runbook の
ゲート実施は、実施したゲートの範囲のみを進捗とする。

## 9. VELO-60/56 統合後 実機受入差分（VELO-64・2026-12-20 追加）

VELO-60（イベント駆動の NIC 変更再検出 + エンジン再構築またぎの統計保持・PR #54・`71c1546`）と
VELO-56（GUI NIC 選択 `nics.select` + ブラウザ高速化 GUI・PR #50 `bdc9a81` / PR #52 `3ed9e3a`）が
main に統合済み。いずれの検証も macOS 上の合成信号/手動クロック/クロスプラットフォームテスト
（全 641 件合格・Windows CI 成功）であり、**OS イベントの実発火・実サービス経路・実トラフィック
での挙動はいずれも未検証**（ADR 0015「スコープ外」、各 PR の誠実な境界記述）。本節はその差分の
実機受入手順。issue VELO-64（担当: Qwen4-win 実機 QA）が正本の受け渡し先。実施記録は**付録 D**
（2026-12-21 追記 — Qwen4-win 実機実施・判定は VELO-65 独立レビューの解釈に従う）と issue
VELO-64 添付の証跡 zip（`artifacts/velo64/` 一式 + QA ハーネス）に残す。判定は §7 の報告ルールに
従い、**未実施・PARTIAL・BLOCKED を成功と書かない**。

### 9.0 対象コミットと検証済み/未検証の対応

| 差分 | main コミット | 検証済み（macOS/CI） | 未検証（本節の実機対象） |
|---|---|---|---|
| イベント駆動即時再検出（`INicChangeSignal`/`SystemNicChangeSignal`・ホスト統合） | `71c1546`（VELO-60・PR #54） | 合成信号テスト（バースト集約・停止後破棄・再起動再購読・手動 refresh 共存）全 641/641 | `NetworkChange.NetworkAddressChanged` の**実発火**・ケーブル抜去からの**即時検知レイテンシ**・実機でのフラップ減衰 |
| エンジン再構築またぎの統計保持（`EngineStatisticsAccumulator`） | `71c1546`（同上） | 実ループバックエンジン + 実ソケットの決定論テスト（累積・ゲージリセット・ID リマップ・二重加算なし） | **実サービス + 実トラフィック**での再構築またぎの境界（累積保持・ライブゲージ・NIC 行のアイデンティティ） |
| `nics.select` IPC + GUI NIC 明示/自動選択（`NicSelectionPolicy`） | `3ed9e3a`（VELO-56 継続・PR #52）+ `bdc9a81`（PR #50・GUI カード/トレイ） | クロスプラットフォームテスト + Windows CI + 独立レビュー（VELO-57/59） | 実サービス稼働下での選択の反映・切断/復旧時の選択再参加・サービス再起動後の自動モード復帰・実無線アダプタでの Wi-Fi 表示・MSI インストール済みサービスとの実パイプ経由の疎通 |

### 9.1 実施環境とコンソールモード（SCM 固有用語は免除されない）

- 実機（Qwen4-win マシン・付録C.1 と同一）: Windows 11 x64 Home、**非管理者ユーザー**、
  物理 NIC 2 本（Killer E3100G 2.5GbE + USB Ethernet 2.5GbE・両 Up）・Tailscale Up。
- **コンソールモード**: `MultiLAN.Service.exe --console`（または `dotnet run --project
  src/MultiLAN.Service -c Release -- --console`）で SCM と**同一のホストロジック**
  （`MultiLANServiceHost`・ADR 0004）が管理者権限なしで動く（`Program.cs`・NIC 検出は読み取り専用）。
  本節の VELO-60/56 差分検証はコンソールモードで実施する。
- **コンソールモードが免除しないもの**: SCM ライフサイクル（`sc stop/start`・強制終了 + SCM 復旧・
  イベントログソース登録・遅延起動）、MSI インストール/アップグレード/アンインストール、パイプ ACL の
  SCM（SYSTEM 所有）セマンティクス — いずれも G2-b/G2-c のままであり **BLOCKED（管理者必要）** のまま
  （§9.6）。コンソールモードの実験は「ホストロジックの実機検証」であり「SCM サービスの実機検証」ではない。
- パイプ ACL（`IpcServer.cs`）: SYSTEM/Administrators = FullControl、INTERACTIVE =
  ReadWrite|Synchronize。コンソールモードではパイプの所有者は実行者ユーザーになるが ACL 規則は同一 —
  同一ユーザーの GUI（`MultiLAN.Desktop.exe`）は接続できる（VELO-49 の GUI⇄サービス接続と同一経路）。
- GUI: `MultiLAN.Desktop.exe` を本機ビルド成果物から通常起動（VELO-58 の UIA 駆動手順が参考になる。
  Win11 トレイは UIA 非公開 — 付録C.4）。

### 9.2 V1: イベント駆動の即時再検出（OS 通知の実発火）

**目的**: NIC のリンク状態変化/追加/削除の OS 通知が、次回周期（既定 30 秒）を待たずに再検出へ
反映されることを実機で実測する（ADR 0015 決定 1。「周期再検出はフォールバック」という誠実な境界も
含めて記録する）。

```powershell
New-Item -ItemType Directory -Force artifacts\velo64 | Out-Null
# 1. main の対象コミットを本機ビルド + テスト（コミット SHA と件数を記録 — CI/macOS との照合）:
git rev-parse HEAD
dotnet build MultiLAN.sln -c Release
dotnet test MultiLAN.sln -c Release   # 641 件（71c1546 時点）
# 2. コンソールモードでサービスホスト起動（ログ保存必須）:
dotnet run --project src/MultiLAN.Service -c Release --no-build -- --console 2>&1 |
  Tee-Object artifacts\velo64\service-console-v1.log
# 3. ベースライン:
Get-NetAdapter | Select-Object Name, Status, LinkSpeed |
  Tee-Object artifacts\velo64\adapters-before.csv
#    timeline.txt に物理操作 ↔ サービスログ時刻の対応表を作る（Get-Date を記録）
# 4. ケーブル抜去（片方の NIC・物理操作・管理者不要）:
#    抜去の前後の時刻を記録 → サービスログの再検出/健康遷移を確認 → 約 10 秒後に再接続 → 同様に記録
# 5. 短時間フラップ: 同一 NIC で素早い抜き差し 3〜5 回（ADR 0008 のクールダウン/エスカレーションが
#    イベント経路でも効くことをログで確認 — フラップ判定のバイパスなし）
# 6. 重複/バースト: 1 回の物理操作に対して OS が複数通知を発火しても（IPv4/IPv6/DNS 等）、
#    ログ上の再検出が最小回次数に畳み込まれること（集約ドレイン）を記録
# 7. 停止後通知の破棄: ホスト停止（Ctrl+C）→ ケーブル抜去 → 停止済みホストが蘇生しないこと
#    （再検出活動なし・例外なし・ログがクリーンに終わること）を記録
```

**注意（誠実な境界 — ADR 0015）**: `NetworkChange.NetworkAddressChanged` はアドレス変化起点の
ユーザーモード通知であり、**アドレス変化を伴わない純キャリア変化や OS が畳み込む変化では発火しない
可能性がある**。発火しなかった場合は次回周期（≤30 秒）での検出にフォールバックする — これは
**フォールバック挙動の記録**であり、即時検知の PASS にはしない（周期経路の証跡は別途記録）。

**判定**:
- PASS = 少なくとも 1 回の物理操作で**周期より明確に早い**即時再検出を観測（ログタイムスタンプ
  と物理操作時刻の差を記録）+ フラップ減衰が機能 + 停止後通知が破棄される。
- PARTIAL = 一部シナリオ未実施（理由明記）/ 即時発火せずフォールバックのみ観測（理由とあわせて）。
- FAIL = 再検出後の状態破損・クラッシュ・停止後の蘇生・イベント経路によるフラップ判定バイパス。

### 9.3 V2: エンジン再構築またぎの統計保持境界

**目的**: 実サービス + 実トラフィックで、エンジン再構築後の統計境界が ADR 0015 決定 2 と
どおりであることを実測する（累積保持 / ライブゲージは current engine のみ / 候補外 NIC 行は
最終既知 ID 付き / 二重加算なし）。

**測定先（トラフィック生成）**: 本節は**統計境界の観測**が目的であり帯域判定はしない
（帯域合算の正本は §3/§4 の M1）。VELO-49 承認済みの受信側 Mac（`192.168.0.53`・en29 10Gbase-T
ネゴシエーション・`iperf3` 3.22.1 導入済み・ファイアウォール無効・2026-12-20 本机で loopback
自己テスト成功）が LAN 内で利用可能。受信側サービスは**実施時に起動が必要**（常駐リスナーは
置かない — 実施担当者が受信側マシンで起動し、終了後に停止する）:

```powershell
# 受信側 Mac で（ユーザー操作または別 run で起動・終了後に停止）:
python3 -m http.server 8080   # 大容量テストファイルを配信（VELO-49 と同じ手順）
# ※ VELO-49 の「受信側実効 NIC 1 本構成では >2.5Gbps 合算は検証不能（ユーザー確認済み・対象外）」は
#   §5.2 の合算判定に対する確認であり、本節の統計境界観測（トラフィック量不問）には影響しない。
#   合算帯域の定量判定には引き続き 10GbE 受信側の確保とユーザー確認の解消が必要（§9.6）。
```

**手順**:

```powershell
# 1. コンソールモードでサービス起動 + GUI 接続（Dashboard「接続済み」）+ ローカルプロキシ有効化
#    （GUI カード or IPC proxy.start・同意ダイアログ）→ 127.0.0.1:18080 LISTEN 確認
# 2. statistics ベースライン取得（IPC statistics 読み取りメソッドの JSON ダンプ + GUI
#    スクリーンショット。QA スクラッチクライアント or observe-longrun.ps1 の IPC 経路で取得可 —
#    読み取り専用・安全）
# 3. 複数回の短転送でトラフィック生成（例: 10〜50MB × 10 回。転送の**合間**に次 step の抜去を
#    行う — クリーンな境界観測）:
curl.exe --proxy http://127.0.0.1:18080 -o NUL http://192.168.0.53:8080/<large-file>
# 4. 転送の合間（可能なら転送中にも 1 回）に**別の NIC** のケーブルを抜去 → 候補集合変化 →
#    エンジン再構築（サービスログに記録）→ 直ちに statistics 再取得
# 5. 確認（ADR 0015 決定 2）:
#    - 累積は保持: NIC ごとの試行/closed/failed/cancelled・送受信バイト・失敗詳細が単調増加
#      （再構築前の値より減少しない — totalBytesSent/totalConnections の減少 = 回帰）
#    - ライブゲージ: Pending/Established は current engine だけ（破棄エンジンの接続が
#      「確立済み」として復活しない）
#    - 抜去 NIC の行: 最終既知バインディング ID（名前/アドレス/ifIndex）付きで current の後に表示、
#      再接続後は current エンジンの値が勝つ
#    - 二重加算なし: 再構築直後の統計が再構築前の値の倍や急増になっていない
# 6. 転送中の抜去（別サブケース）: 確立済み接続は切断されるが、新規接続は健全 NIC へ追従し
#    転送が継続/復旧すること（既存接続は再構築をまたがない — 新規接続のみ）
# 7. （任意）コンソールホストの再起動 → 統計はゼロから（セッション寿命の accumulator — 設計どおり）。
```

**判定**:
- PASS = 4〜6 の境界がすべて ADR 0015 どおり（累積保持・ゲージリセット・NIC 行 ID・二重加算なし・
  切断後の新規接続の健全 NIC 追従）。
- PARTIAL = トラフィック未生成で再構築のみ（統計ゼロでは境界未観測 — 理由明記）/ 一部サブケース欠落。
- FAIL = 累積のリセット（stats-reset 回帰）/ established の復活 / 二重加算 / 失敗 ID の衝突。

### 9.4 V3: `nics.select` 実サービス経路（GUI NIC 明示/自動選択）

**目的**: VELO-56 の NIC 選択が実サービス経路（IPC + `NicSelectionPolicy` + エンジン再構築）で
仕様どおり動くことを実機で確認する（PR #52 の誠実な境界: 「Windows 実機の挙動はここでは主張しない」）。

```text
1. コンソールモードサービス + GUI 接続。Dashboard の NIC 一覧を確認:
   - 候補 2 本 + 明示選択チェックボックス + 自動モード（PR #52 の UI）
   - 行ごとの健康状態（リンクダウン/クールダウン/再参加）が refresh 後の nics view と整合
   - Wi-Fi ラベル（IsWireless）: 本機に無線アダプタがある場合のみ確認（既定ポリシーでは除外のまま）
2. 明示選択: 候補 1 本にチェック → 適用 → 同意 → サービス側監査ログ（nics.select 受理・
   canonical spelling・case-insensitive）+ GUI に選択状態表示 → 新規接続が選択 NIC のみを
   使うことをトラフィック + NIC カウンタ（or statistics の NIC 別試行）で確認
3. 非候補拒否: 除外 NIC 名を直接 IPC で nics.select → リクエスト全体が拒否される
   （GUI は候補のみ提示のため、このサブケースは QA IPC クライアントで実施 — 任意）
4. 切断/復旧: 選択中 NIC のケーブルを抜去 → エンジン再構築 → 選択は維持（インメモリ）→
   再接続 → 新規接続が選択 NIC へ再参加（NicSelectionPolicy は候補インベントリへ選択を射影 —
   キャッシュした NIC 状態なし）をログ + 統計で確認
5. 自動へ戻す: 「自動選択へ戻す」→ 両 NIC が再び候補
6. サービス再起動 → 自動モード復帰: コンソールホスト再起動 → 選択は自動モードに戻る
   （インメモリのみ — プロキシ有効化と同じ設計。再起動後の nics 応答の Selection で確認）
7. 旧サービス互換（UnknownMethod → GUI が選択 UI 無効化）: 本機は同一ビルドのため該当なし
   （コードレベル検証済み — 実機スキップと記録）
```

**判定**:
- PASS = 2/4/5/6 がすべて仕様どおり（選択反映・再参加・自動復帰・再起動後自動）。
- PARTIAL = 一部サブケース未実施（理由明記 — 例: 無線アダプタ不在での Wi-Fi 表示）。
- FAIL = 選択が反映されない / 復旧時に失われる / 再起動後に自動へ戻らない / 非候補が受理される /
  GUI が偽のモード表示をする。

### 9.5 V4: コンソールモードのライフサイクル（補足証跡）

- Ctrl+C による Graceful 停止（終了コード 0・ログがクリーンに終わる・18080 が解放される）。
- 直後の再起動 → イベント経路の**再購読**（VELO-60 テストの実機確認: 再起動後もケーブル抜去で
  即時再検出されること）。
- プロキシ停止/再有効化（§5.3 項目 3 の**コンソールモード補足**）: IPC proxy.stop → ポート即解放 →
  proxy 経由 curl 失敗（exit 7）→ 再有効化成功。サービス停止（Ctrl+C）→ プロキシも解放される。
  ※ §5.3 の正本は SCM サービス経路 — ここでの確認はホストロジックの補足証跡であり、§5.3 の SCM 側
  判定を代替しない（SCM 側は管理者必要のまま BLOCKED）。
- トレイ（§5.4 D-7/D-8）: 付録C の状態のまま（常駐 PASS・トレイメニュー/Exit は UIA 非公開で手動
  確認推奨・終了時復元フックは Apply 不可のため未検証 — 付録C.5 の解除条件が有効）。

### 9.6 BLOCKED 記録（VELO-64 範囲・理由明記 — 未実施を成功と書かない）

| 項目 | 判定 | 理由 / 解除条件 |
|---|---|---|
| G2-b: SCM ライフサイクル（停止/開始/復旧/再起動・イベントログ・遅延起動） | **BLOCKED** | 実機が非管理者ユーザー（付録C.1）。管理者の時間帯 + 操作の承認が必要。コンソールモード（§9.1）は SCM セマンティクスを免除しない |
| G2-c: パイプ ACL の実強制（SCM/SYSTEM パイプ・非対話拒否） | **BLOCKED** | 同上 + 非昇格・非対話の第二セッションが必要。コンソールモードではパイプ所有者が変わりセマンティクスが異なる |
| M1 download（§3）/ M1 iperf3（§4）定量ゲート | **BLOCKED**（歴史的記録 — **2026-12-22 に解消（PARTIAL — 定量中核 PASS・T2b/T7/30秒×5回未実施）**） | 歴史的 BLOCKED 理由（2026-12-21 時点）: 受信側は部分的に揃った（VELO-49 承認済み受信 Mac 192.168.0.53・en29 10Gbase-T・iperf3 3.22.1）が (1) VELO-49 の「受信側実効 NIC 1 本では >2.5Gbps 合算は検証不能」とのユーザー確認が解消されていなかった、(2) Windows 側 iperf3 クライアント未確認、(3) 受信側サービスの起動にユーザー/別 run が必要。**解消（2026-12-22・VELO-10・付録F）**: 受信側リスナ（iperf3 5301/5302 + multilan sink/source）を起動し両方向の測定を完了 — upload 4.746 Gbps・2.000x / download 4.744 Gbps・1.999x・いずれも `Verdict=PASS`（スクリプト判定は定量中核 4 項目 — **9 条件は PARTIAL・T2b/T7/30秒×5回未実施**・付録F.2/F.6）。ゲートオーナー（Codex-mac）が証跡を受入（pktmon NOT_OBSERVABLE → NIC カウンタ二系統フォールバック受入 — 付録F.2）。結果は「リンク合算の実証」であり「インターネット速度が倍になる」実証ではない（§4.1 — 不変） |
| B1（長時間 5〜24h） | **BLOCKED** | 長時間の時間帯 + SCM 登録サービス前提。コンソールモードの長時間運転は補足証跡として可だが SCM セマンティクスを免除しない |
| B3（サービス再起動/復旧）/ B5（停止後復元） | **BLOCKED** | `sc stop/start`・強制終了 + SCM 復旧・サービス削除 = 管理者必要 |
| B7（Speedtest 形式） | **BLOCKED** | 定量判定は M1（§3/§4）正本 — M1 の BLOCKED に従属していたが **M1 は 2026-12-22 に実施済み（定量中核 PASS・9 条件 PARTIAL — 付録F.2）でこの従属は部分的に解消**。B7 本体は依然として未実施（SCM 登録サービスを前提 — §6 の VELO-64 注） |
| G1（署名）/ G3（WFP live） | **BLOCKED** | 従来どおり（署名証明書・ドライバー承認・安全性レビュー — §8・VELO-64 スコープ外） |
| B2 / B4 / B6 / B8 の観測部分 | **未実施 → §9 とあわせて実施可能** | 管理者不要（ケーブル/スリープ操作・Tailscale 観測）。時間帯と（B4/B6 の帯域非干渉は）測定先を要する。B2 の VELO-60 関連証跡は §9.2/§9.3 が正本。**追補（VELO-301）: B6 の測定先は所有者が承認した公開 IPv4 に限る（§6.2）** |
| §9.2〜§9.5 のケーブル/GUI サブケース | **BLOCKED（部分）** | 2026-12-21 実施済み（付録D）— ケーブル依存サブケース（V1 一式・V2 step 6 転送中抜去・V3 step 4 選択 NIC 抜去/再接続・V4 再購読）は**人手のケーブル挿抜**を要し、GUI サブケースは既定パイプの解放（SCM 停止 = 管理者境界）またはパイプ上書きフック + UI 操作環境を要する。再派遣で即完了可能（付録D.5 の手順） |

### 9.7 エビデンスと報告

- 保存先: `artifacts/velo64/`（gitignore 済み）— `service-console-*.log`（タイムスタンプ付き）、
  `adapters-*.csv`、物理操作 ↔ ログ時刻の対応表、`statistics-*.json`（IPC ダンプ）、GUI
  スクリーンショット、受信側ログ（Mac）。完了後は zip 化して issue VELO-64 に添付（§7）。
- 実施結果は `DEVELOPMENT_STATUS.md`（実機受入ゲート節 + VELO-64 節）と本 runbook 付録 D に記録する。
- **独立レビュー**: 実施担当者（Qwen4-win）とは別エージェント（Claude-mac または Codex-mac — §7.5・
  VELO-58 の運用踏襲）が証跡と判定を突き合わせる。レビュー issue は **VELO-65**（VELO-64 から作成・
  証跡揃え後にレビュー担当へ昇格 — VELO-64 の完了条件「独立レビュー issue の作成または引き継ぎ」）。

## 10. VELO-69 電源復帰信号 — スリープ復帰時の即時 NIC 再検出（未実施・手順のみ）

> **状態: 未実施（BLOCKED — 実機での電源操作が必要）。** 本 runbook 作成環境（macOS）では
> Windows 実機の suspend/resume を実施できないため、**手順の記述のみ**であり実施記録は付録なし。
> 実装（`IPowerResumeSignal` / `SystemPowerResumeSignal` / ホスト統合）はクロスプラットフォーム
> テスト 16 件で検証済み（`DEVELOPMENT_STATUS.md` VELO-69 節）だが、**OS が実際に
> `WM_POWERBROADCAST` を配信するかの検証は本节の実機実施が唯一の証跡**。
> 設計の正本: `docs/adr/0016`。実施担当: Qwen4-win（VELO-64/58 の実機実施と同じ運用）。

### 10.1 目的と位置づけ

- **検証対象**: スリープ → 復帰時に、サービス（コンソールモード可）が
  **周期再検出（既定 30 秒）を待たずに** NIC 再検出を実行するか — OS 電源通知
  （`RegisterSuspendResumeNotification` の suspend/resume 系 +
  `RegisterPowerSettingNotification` の `PBT_POWERSETTINGCHANGE`/コンソールディスプレイ状態）
  の実発火と、復帰からの検知レイテンシ。
- **B8（§6）との関係**: B8 の周期フォールバック観測（NIC 再検出・健康状態の復帰・統計の破綻なし）は
  そのまま。本節はそれに**イベント駆動の即時性**（通知実発火・レイテンシ・バースト集約）を
  追加する補完であり、B8 の置き換えではない。両方 PASS で B8 完結と判定してよい。
- **ROADMAP M4 ゲート**（「異常復旧・スリープ復帰・USB 挿抜テスト通過」）のスリープ復帰部分に直結。

### 10.2 前提・権限

| 項目 | 内容 |
|---|---|
| 実施環境 | Windows 11 実機（§0.2 と同じ）。コンソールモード（`MultiLAN.Service --console`）で可 — SCM 固有用語は免除されない（§9.1 と同じ方針） |
| 権限 | **管理者不要**（電源通知はユーザーモード API・ドライバー/電源設定変更なし — ADR 0016） |
| 物理操作 | **スリープ → 復帰（ユーザー操作）が必須**。マシンをスリープさせ、キー/マウス/電源ボタンで復帰。可能なら 3 回以上反復 |
| 設定 | スリープが実際に遷移することを確認（`powercfg /a` で使用可能な待機状態を確認。Modern Standby (S0) のみの機体はその旨を証跡に記録 — 挙動差異は ADR 0016 の未検証境界） |
| 非干渉 | 他の QA インスタンス・Tailscale 等の併存は §0.3 と同じ。実施前後で NIC 設定は不変 |

### 10.3 手順

1. **開始前スナップショット**（保存先 `artifacts/velo69/` — §9 と同じ gitignore 済み）:
   ```powershell
   New-Item -ItemType Directory -Force artifacts\velo69 | Out-Null
   # アダプタ一覧・使用可能な待機状態の記録
   Get-NetAdapter | Select-Object Name, Status, LinkSpeed |
     Tee-Object artifacts\velo69\adapters-before.csv
   powercfg /a | Tee-Object artifacts\velo69\powercfg-a.txt
   ```
2. **サービス開始（コンソールモード・既定の周期 30 秒のまま）**:
   ```powershell
   dotnet run --project src/MultiLAN.Service -c Release --no-build -- --console 2>&1 |
     Tee-Object artifacts\velo69\service-console.log
   ```
   起動ログの**電源通知登録結果行を確認**する（VELO-74 以降 — 起動のたびに
   **必ず 1 行**出力される。VELO-72 までは失敗が診断プロパティに記録されるだけで
   log されず、このチェックは空転していた — 付録E.2-F1 / VELO-74 で解消）:
   ```powershell
   Select-String -Path artifacts\velo69\service-console.log -Pattern 'Power notification'
   ```
   - `Power notification registration succeeded (...)`（Information）→ ネイティブ登録
     2 種（サスペンド/復帰 + コンソールディスプレイ状態）が成功。**OS が実際に
     メッセージを届けるかの検証は本節のスリープ実施が正本**（登録成功 ≠ 実発火 —
     ADR 0016 の誠実な境界）。
   - `Power notification registration FAILED: <理由>`（Warning）→ ネイティブ登録失敗。
     サービスは動き続ける（ADR 0016 決定 2 のフェイルセーフ — 周期再検出がフォール
     バックとして機能）。理由を証跡に記録し、§10 の実発火検証は**不可**として
     PARTIAL/BLOCKED にする。
   - `Power notification source not wired ...`（Information）→ このプロセスに OS 電源
     ソースが存在しない（非 Windows 等）。本節は Windows 実機ゲートのため出現は
     異常 — 実施環境を再確認すること。

   続けて、ネイティブ API ごとに 1 行の結果が出る（VELO-90 以降）。失敗は Warning、それ以外は Information:
   ```
   Power notification API result: Api=RegisterSuspendResumeNotification Status=Failed Win32Error=5 ExceptionType=none PeriodicFallbackActive=True
   ```
   - 証跡には `Status=Failed` の行の `Api`・`Win32Error`（または `ExceptionType`）・
     `PeriodicFallbackActive` を転記する。`Status=NotAttempted` は、前段の失敗などで未実行の API。
   - `FAILED` 行に `only partially available` とある場合は、2 種の登録の片方だけが失敗している。
   - **イベントログには既定で Warning 以上しか記録されない**（.NET の既定フィルター）。登録成功の行は
     コンソール出力で確認し、イベントログに行がないことを成功の証拠にしない。
3. **周期とイベントの切り分けを可能にする観測**: `multilan statistics` / `multilan nics` を
   30 秒ごとに poll するか、§9 の QA ハーネス（`observe-longrun.ps1` の events CSV）をattachし、
   **タイムスタンプ付き**で記録する。証跡には各 poll の時刻を残す（レイテンシ判定に必要）。
4. **1 回目のスリープ → 復帰**: マシンをスリープさせ（スタートメニューの「スリープ」や
   `powercfg /h off` とは別の通常スリープ）、数秒〜数十秒後にキー操作で復帰。
   復帰直後から `multilan nics` / `multilan statistics` を poll し、
   **NIC 再検出が復帰からどのくらいの遅延で発火したか**を記録する:
   - 即時性 PASS の目安: 復帰 → 最初の refresh ログ/統計更新が**周期（30 秒）より十分短い**
     （例: 数秒以内）。正確なしきい値は本節初実施の観測結果として記録し、以後の基準にする。
   - 周期フォールバックのみだった場合（30 秒 tick まで検出が遅い）: OS 通知の取りこぼし
     （ADR 0016 が明示する既知の境界）— FAIL ではなく**境界の記録**として証跡に残す。
5. **反復（3 回以上）**: スリープ → 復帰を繰り返す。毎回レイテンシと
   統計の破綻（`uptime-reset` なし・累積統計の継続 — ADR 0015 決定 2）を記録。
6. **ドッキング/アンドッキング（可能な機体のみ・任意）**: スリープ中の NIC 増減
   （USB NIC の挿抜をスリープ復帰直後に組み合わせる等）で、復帰後の再検出が
   新しい adapter 構成を反映することを確認。物理操作が難しい場合は §10.4 の制限として記録。
7. **終了後スナップショットと後片付け**: `multilan nics` / `multilan statistics` の記録、
   サービス停止（Graceful・exit 0）、`adapters-after.csv` との NIC 設定不変確認（§9.3 と同じ）。
8. **判定記録**: 実施結果を `DEVELOPMENT_STATUS.md`（実機受入ゲート節 + VELO-69 節）と
   本 runbook の新付録（E 以降）に記録する。**PASS できるのは「実発火の証跡がある」場合のみ** —
   レイテンシ観測不能・マシンがスリープしなかった場合は PARTIAL/BLOCKED と正直に記録する。

### 10.4 既知の制限（実施前に受理すること — 捏造しない）

- **SCM 登録サービスでのスリープ復帰は G2 前提のまま BLOCKED**: コンソールモードでの実施は
   §9 と同じ位置づけ（G2-b/c は別途 BLOCKED — §0.1）。
- **`PBT_POWERSETTINGCHANGE`（コンソールディスプレイ状態）はディスプレイのアイドル
   電源サイクルでも発火する**（ADR 0016 決定 2 が受理するトレードオフ）: 実施中に
   「ディスプレイ OFF → ON」が起きても即時再検出が走る — これは**正常**。
   「Resumed = 必ずスリープからの復帰」とは読まないこと（判定時はログと物理操作の
   対応表で切り分ける）。
- **Modern Standby (S0) 機体では挙動が異なる可能性**がある（OS 側の電源状態遷移が
   通常スリープと違う）。`powercfg /a` の結果を証跡に残し、差異は「未検証」のまま記録する。
- **レイテンシの定量基準は未確定**: 本節初実施が最初の観測であり、「即時」のしきい値は
   実施結果として定義する（事前の数字を捏造しない）。

## 11. 実施前 preflight と成果物静的バリデーション（VELO-78）

> **位置づけ**: 残存ゲート（M1 download / M1 iperf3 / G2 / B1〜B8）を**実施する前**に
> 1 コマンドで実施可能性を確認する読み取り専用ツール群。いかなるゲート status も
> 書き換えず、実測（トラフィック生成）も Windows 設定変更も**行わない**。
> 判定ロジックは macOS / Linux の pwsh でもクロスプラットフォームにテスト済み
> （`scripts/tests/Test-VelocixPreflight.ps1` / `Test-VelocixArtifactCheck.ps1`・CI 組み込み済み）。
> Windows 実機での preflight 初実行は 2026-12-23（VELO-88 — 付録G）: `NOT_READY`（exit 1）。

### 11.1 preflight — 実施前 1 コマンド診断（`scripts/preflight-acceptance.ps1`）

```powershell
# 全ゲート分（既定スコープ All）。測定先は明示指定（§1.1 の測定先ルール）:
pwsh -File scripts/preflight-acceptance.ps1 -ServerIp <受信側 IPv4>

# ゲート単位の診断（§1.4 の順序で実施する前にそれぞれ実行）:
pwsh -File scripts/preflight-acceptance.ps1 -Scope G2
pwsh -File scripts/preflight-acceptance.ps1 -Scope M1 -ServerIp <受信側 IPv4>
pwsh -File scripts/preflight-acceptance.ps1 -Scope B

# 到達性 probe をスキップする（TCP 接続確認なし — スキップした probe は
# BLOCKED として報告され、PASS にはならない）:
pwsh -File scripts/preflight-acceptance.ps1 -Scope M1 -ServerIp <受信側 IPv4> -SkipReachability

# JSON レポート保存（issue 添付用・§7.2）:
pwsh -File scripts/preflight-acceptance.ps1 -Scope All -ServerIp <受信側 IPv4> `
    -ReportPath artifacts\preflight\preflight.json
```

検査項目と判定（3 値）:

| 項目 | PASS | FAIL | BLOCKED |
|---|---|---|---|
| 実行モード整合 | Mode と方向の併用が可（MultiConn + -Reverse は不可） | 併用不可の組み合わせ指定 | — |
| 測定先アドレス | 明示指定 + IPv4 構造妥当 | 未指定 / 不正形式 | — |
| NIC 候補 | 2 本以上（Up・IPv4・候補判定） | 1 本以下と確定 | 未収集 / クエリ失敗 |
| 到達性 probe | 到達（TCP 接続成功・明示指定あてのみ） | 到達不能（remediation 付き） | スキップ / 未実行 / 結果不明 / ポート範囲超過 |
| iperf3 / multilan CLI | 検出 | 不在と確定 | 未探索 |
| ポート計画（iperf3 は Single / MultiConn で `-ServerPort` の 1 ポート、Aggregate / Both で NIC 数ぶん） | iperf3 ポートが 65535 以下、かつシンクポートと非衝突 | Aggregate / Both の範囲が 65535 を超過（iperf3 / シンクへは接続しない） / 衝突（VELO-27: 同一ポート共有は 2 本目が失敗） | 入力揃わず |
| G2 / B の Windows 固有条件 | 管理者・MSI・.NET 10・サービス登録・Tailscale が要件充足 | 要件未充足と確定（MSI 不在・サービス未登録・Tailscale Down） | 権限不足 / 非 Windows / 未確認 |
| 成果物ディレクトリ | 存在 + 書き込み可 | 存在しない / 書き込み不能（作成コマンドを remediation 提示） | 書き込み検査スキップ |

終了コード（`$LASTEXITCODE`）:

| コード | 意味 | 次の action |
|---|---|---|
| 0 | 全項目 PASS（READY） | ゲートを実施してよい |
| 1 | FAIL あり（BLOCKED より優先） | 各「修正/解除」行を解消してから実施 |
| 2 | FAIL なし・BLOCKED のみ（PARTIALLY_EVALUATED） | BLOCKED の解除条件（各項目の「修正/解除」行・§11.1 表）が揃うまで完全評価不可。やむなく部分実施する場合も BLOCKED 項目は**未検証のまま**記録する（§7.3） |

**未実施を PASS と書かない**: preflight の PASS は「実施環境が揃っている」であり、
ゲート自体の PASS ではない。ゲート判定の正本は §2〜§6 の各スクリプト出力（§7.4）。

### 11.2 成果物静的バリデーション（`scripts/validate-artifacts.ps1`）

事前診断 JSON は任意のファイル名で検査できる（例 `pwsh -File scripts/validate-artifacts.ps1 -Path preflight-h4-retest.json`）。
種別 `preflight` は各チェックから件数・準備判定・終了コードを再計算する。整合した `NOT_READY` や `PARTIALLY_EVALUATED` も検査終了コードは 0、矛盾は 1。準備判定は M1 帯域実測の集計対象外。

ゲート実施後に `artifacts\` へ保存した JSON / CSV / JSONL の**整合性**を
読み取り専用で検査する（数値の再計算は独立レビュー §7.5 の役割 — ここでは行わない）:

```powershell
# artifacts\ 全体（既定）:
pwsh -File scripts/validate-artifacts.ps1

# 特定のファイル / ディレクトリ:
pwsh -File scripts/validate-artifacts.ps1 -Path artifacts\velocix-verify_*.json, artifacts\longrun

# JSON レポート保存（issue 添付用）:
pwsh -File scripts/validate-artifacts.ps1 -ReportPath artifacts\preflight\artifact-validation.json
```

検出する問題（ERROR = 証跡として信頼できない → exit 1）:

- **欠落フィールド / カラム**（`MISSING_FIELD` / `MISSING_COLUMN`）— ゲート判定の根拠
  になる項目が記録されていない。
- **不正な verdict / enum**（`INVALID_VERDICT` / `INVALID_ENUM`）— 許容値外の判定や
  三値検査結果（PASS / FAIL / NOT_OBSERVABLE）。
- **単独測定と合算測定の混同**（`MODE_CONFLICT`）— Single のみの results にゲート PASS、
  `down_single_*` 命名に複数 NIC の PerNic 等。測定**方向**（Upload / Download）と
  **NIC** 構成、判定**根拠**（Checks / SendCheckCounts / RunsComplete）は成果物ごとに
  区別して表示・報告する。
- **不完全な証跡の PASS 扱い禁止**（`INCONSISTENT_PASS`）— 記録された verdict が PASS
  系でも、根拠（チェック失敗・送出検証 FAIL・run 未完了・評価未実施・送出検証カウント
  （`SendCheckCounts`）の必須フィールド欠落・null・不正値）が伴う場合は ERROR。
  PASS 証跡として必要なフィールドの一覧は `scripts/lib/VelocixArtifactCheck.ps1`
  冒頭コメント。WARN は「要確認」であり exit を変更しない。未知のファイル形式も WARN のみ。
- **Acceptance ブロックの偽 PASS 禁止**（VELO-93・§4.4）— `Acceptance.Verdict=PASS`
  なのに反復不足（`INSUFFICIENT_RUNS`）/ CoV 閾値超過（`COV_THRESHOLD`）/ T2b・T7・
  Iterations 欠落（`ACCEPTANCE_SCHEMA`）/ 中核ゲート未 PASS・Reasons 非空・T2b/T7 の
  未実施フラグ（`Executed=false` **または厳密 bool ではない値**〔`"false"` 文字列等〕）での
  PASS 化・T2b/T7 が PASS 以外（`NOT_EXECUTED` / `PARTIAL` / 欠落）での PASS 化・
  MultiConn 行との矛盾（`INCONSISTENT_PASS` — T2b.Runs ≠ 行数・PerNic の NIC 数 < 2・
  必須フィールド欠落・MultiConn 行の `DurationSec` < 30 秒・T2b の `MinSentRatio`
  欠落 / < 0.9〔条件 7〕・`Parameters.Mode` に対する Iterations グループ網羅漏れ・
  Iterations の `Count` ≠ Results 行数・Single 群の `Nic` 欠落・候補 NIC に対する
  Single 群のカバー漏れ・T7 `Evidence` の再検証不一致〔`Get-T7EvidenceOutcome`〕）/
  `Gate.Checks` の `Result=PASS` なのに `Pass=false`（`INCONSISTENT_CHECK`）— いずれも ERROR。
  判定は固定基準値で行う（§4.4）。**緩和された実行時しきい値**（`Parameters.MinAggregationRatio`
  < 1.8 / `MinSentRatio` < 0.9 / `QuietThresholdMB` > 1.0 / `QuietRelativePercent` > 0.5）
  との差異は `THRESHOLD_RELAXED`（WARN）だが、その緩和に
  支えられた PASS 主張は `RELAXED_THRESHOLD_PASS`（ERROR — 構成チェックの OK からも除外。
  静寂閾値の緩和は T2b の PASS 単独では ERROR にならない — T2b は静寂確認を使わないため、
  Gate / Acceptance の PASS 主張のみを対象とする）。
  VELO-93 以前の成果物（`Acceptance` なし）は `ACCEPTANCE_MISSING`（WARN のみ —
  中核ゲートの証跡としては引き続き有効）。
- **ブラウザプロキシの有効反復数**（VELO-148）— `verify-browser-proxy.json` の `Results.Valid` を
  モード別に数え、`Summary` の `Runs` / `FailedRuns` と照合する。有効反復がゼロのモードは比較不能
  （`NO_VALID_RUNS`）、件数の不一致は `RUN_COUNT_MISMATCH`、真偽値でない `Valid` は
  `INVALID_VALID_FLAG`（いずれも ERROR）。一部だけ失敗したモードは失敗した反復を `FAILED_RUNS`
  （WARN）で示し、有効反復は利用できる。`Valid` も `FailedRuns` もない旧形式は照合しない。
- **M1 受入の構成チェック**（`Get-M1AcceptanceComposition`・VELO-93）— velocix-verify
  成果物から「中核 upload / 中核 download / T2b / T7」の項目別証跡有無を報告する
  （OK / GAP / UNKNOWN・runbook §4.4 / 付録F.2 の解除条件対応）。中核 OK は
  Gate PASS + 反復充足 + CoV 充足（固定 0.10）+ 成果物自身の Acceptance が FAIL でない
  ことを要求し、**ERROR finding を持つ成果物はどの項目の OK にも使わない**。
  **情報的**でありファイル単位の verdict・終了コードを変更しない。

終了コード: 0 = ERROR なし（整合） / 1 = ERROR あり。**ここでの PASS は「成果物の
整合性」であり、ゲート判定の PASS ではない**（判定の正本は §7.4）。

### 11.3 成果物の保存形式（preflight / バリデーション結果）

- 保存先: `artifacts\preflight\`（gitignore 済み・§7.1）。命名:
  `preflight_<scope>_<yyyyMMdd_HHmmss>.json`（-ReportPath 使用時）、
  `artifact-validation_<yyyyMMdd_HHmmss>.json`。
- ゲート実施の PR / issue には preflight レポートとバリデーションレポートを**添付**する
  （§7.2 の zip 一式に含む。コンソール出力はコピペ可だが JSON が正本）。
- レポートには実施環境（OS・権限・実行コマンド）と exit code を記録する。
  非 Windows（macOS / Linux）で実行した場合は「ロジックテスト」であり実機
  preflight でないことを明記する（§7.3 — 未実施を成功と書かない）。

## 12. VELO-114 本体画面の DPI 変更（未完了・手順 10・11 が未実施）

単体テストは、メッセージと矩形を模したもので判定ロジックだけを確認する。本節は Windows 実機での確認手順である。

**実施記録（2026-12-26・Claude-win・Windows 11 build 26300。証跡は VELO-115）:**

| コミット | 手順 1〜5・7〜9 | 手順 6 | 手順 10・11 |
|---|---|---|---|
| `41b21cc` | PASS | FAIL | 未実施 |
| `a0c7d85`（手順 6 の修正後） | PASS | PASS（両方向） | 未実施 |

**手順 10・11 は一度も実施していない。** 主モニターと拡大率の変更に所有者の操作が必要。

**前提:** Windows 11 の対話セッション（管理者権限は不要）、拡大率 100% と 200% のモニター各 1 台以上。
可能なら 125% / 150% と、200% の Full HD モニターも使う。大きさは `GetWindowRect`、DPI は `GetDpiForWindow` で
読む（読み取る側のプロセスも PerMonitorV2 にする）。論理サイズ = ピクセル × 96 / DPI。1 ピクセルの差は許容する。

| # | 操作 | 期待する結果 |
|---|---|---|
| 1 | 100% のモニターで起動 | 1080×720 ピクセル |
| 2 | タイトルバーをドラッグして 200% へ移し、ボタンを離す | 離した後に 2160×1440 ピクセル（作業領域に入らなければその大きさまで。ただし 1640×1040 以上）。ドラッグ中に大きさが往復しない |
| 3 | 100% へ戻す | 1080×720 ピクセル |
| 4 | 100% で最小まで縮めて 200% へ移す | 1640×1040 ピクセル以上 |
| 5 | 200% で手動リサイズし、100% へ移して戻す | 選んだ論理サイズを保つ |
| 6 | 2 台の境界をまたぐ位置で離す | 両方向とも、離した後に画面の大半があった側のモニターに収まり、そのモニターの DPI で同じ論理サイズになる。大きさが往復しない |
| 7 | 200% で最大化 → 元に戻す。最大化したまま Win+Shift+矢印で別のモニターへ移す → 元に戻す | 最大化中は変わらない。戻した後は移動先の DPI で同じ論理サイズ |
| 8 | Win+矢印でスナップ → 解除（同じ DPI、異なる DPI の両方） | スナップ中の大きさを変えない。解除後は 7 と同じ |
| 9 | 閉じる / 最小化でトレイに入れ、トレイから開く（両方のモニター） | 大きさが変わらない |
| 10 | 200% のモニターを主モニターにして起動 | 2160×1440 ピクセル（作業領域の制限は 2 と同じ） |
| 11 | 表示中に、そのモニターの拡大率を設定で変える | 論理サイズを保つ |

記録: コミット、OS、モニター構成、各手順のピクセルと DPI、手順 2・4 のスクリーンショット。報告の規則は §7。

本体画面の大きさと位置はファイルに保存しないため、再起動後の復元は対象外（従来どおり既定の大きさで開く）。

## 付録A: 現状判定サマリーと再現手順（PR #43 / Codex-mac・VELO-49 記録）

> この付録は PR #43 で Codex-mac が記録した「現在の判定」サマリーと再現手順を、main の詳細
> runbook（§0〜§8）と統合したものです。ゲート定義・手順・判定基準の正本は上記 §0〜§8 であり、
> 本付録の判定表は Codex-mac の実行記録に基づくスナップショットです。A.1 のブラウザプロキシ系
> PASS は §0.1 の状態一覧（残存ゲートは未実施/BLOCKED）と範囲が重なるため、実測ログと突き合わせた
> 独立レビューで確定してから VELO-49 の進捗に反映すること（統合作業では既存の判定を変更していない）。

### A.1 現在の判定

| ゲート | 判定 | 根拠 / 残条件 |
|---|---|---|
| ブラウザプロキシのTCP分散 | PASS | Chrome/Edge/curlで2NIC分散を確認済み |
| LAN内Webサーバーの2NIC合算 | PASS | 2NIC平均4,630.0Mbps、1NIC平均2,347.4Mbps、3回、比率1.97x |
| インターネット宛て合算 | PARTIAL | 宛先サーバー・経路の上限を分離できる安定した測定先が未確保 |
| G2 MSI/SCM/イベントログ/再接続 | BLOCKED | Windows実機での承認済みインストール操作が必要 |
| M1 download正本iperf3 | BLOCKED | LAN内10GbE受信側と正本測定環境が必要 |
| B1〜B8 長時間/NICフラップ/復旧等 | BLOCKED | Windows実機、時間、必要に応じた物理操作が必要 |
| G1正式署名 | BLOCKED | 署名証明書とリリース承認が必要 |
| G3 WFP live検証 | BLOCKED | G1・ドライバー承認・安全性レビューが前提 |

> 2026-12-19 更新（VELO-49）: G2 とブラウザプロキシ §5.3 は実機で部分実施され
> **PARTIAL**、§5.2（2NIC合算）は受信側2経路不足で **BLOCKED** のまま。上表は
> PR #43 時点のスナップショットとして残し、最新判定は**付録B**を正本とする。

### A.2 既に再現できるブラウザプロキシ確認

通常のインターネット宛ては、Windowsの設定を変えず、明示設定したアプリだけを対象にします。

```powershell
& ".\src\MultiLAN.Cli\bin\Release\net10.0\multilan.exe" `
  proxy --port 18080 --log proxy.jsonl --stats-interval 5
```

Chrome等に `socks5://127.0.0.1:18080` を明示設定し、`proxy.jsonl` で `route=accelerated` と複数NICの記録を確認します。停止は起動した画面で `Ctrl+C` です。

### A.3 LAN内合算のテスト専用確認

LAN宛ては通常除外です。許可済みのMac等に大容量Webサーバーを立て、測定時だけ `--allow-lan-for-testing` を指定します。

```powershell
& ".\src\MultiLAN.Cli\bin\Release\net10.0\multilan.exe" `
  proxy --port 18080 --allow-lan-for-testing --log proxy.jsonl
```

単一NICの比較プロキシは、対象NICのifIndexを指定して別ポートで起動します。

```powershell
& ".\src\MultiLAN.Cli\bin\Release\net10.0\multilan.exe" `
  proxy --port 18081 --nic-exact <ifIndex> --allow-lan-for-testing --log proxy-single.jsonl
```

同一URL・同一接続数・同一回数で `scripts/verify-browser-proxy.ps1` を実行し、アプリ転送量、平均、中央値、ばらつき、NIC別カウンター、Windows設定前後を保存します。2NICの結果だけ転送量が少ない場合や、同一モードの再試行が極端に変動する場合は、サーバー側制限として測定を無効扱いにします。

### A.4 ブロック解除の条件

`VELO-49` は、次の条件が揃ったゲートから順に `BLOCKED` を解除します。

1. 承認済みWindows 11 x64実機と物理NIC 2本以上を確保する。
2. M1用にLAN内10GbE受信側と測定ポートを確保する。
3. G2を実施する場合だけ、MSI・SCM・イベントログ・GUI再接続の操作承認を得る。
4. B1〜B8は、長時間運転やスリープ・NICフラップを実施できる時間帯と復旧手順を確保する。
5. G1/G3は、署名・ドライバー承認・安全性レビューが完了するまで実施しない。

環境が揃わない項目は、解除予定日を推測せず、必要条件とともに `BLOCKED` のまま記録します。

## 付録B: VELO-49 実機実施記録（2026-12-19・Windows 11 x64 + Mac 受信側）

> 本付録は VELO-49 の初回実機実施の記録。実施は issue VELO-49 のスレッドでユーザーが
> 操作し Codex-mac が逐次案内した。証跡（コマンドトランスクリプト・スクリーンショット）は
> 同じスレッドにあり、MSI インストールログは測定側の
> `%USERPROFILE%\artifacts\g2\install-pr44.log`（`artifacts/` は gitignore 済み・非コミット）。
> 独立レビューは Claude-mac が実施（Changes requested: 速度表記の訂正 — 本付録に反映済み）。
> 判定基準の正本は §2.4 / §5 / §7 のままだ。

### B.1 環境

- 測定側: Windows 11 x64 実機（承認済みテストマシン）。MSI は PR #44 の Windows CI
  成果物 `velocix-msi-unsigned`（**未署名** — G1 未実施の成果物であり、署名済み
  インストーラーの検証ではない）。
- 受信側: Mac（`192.168.0.53`・`en29` 10GbE のみ active・Python SimpleHTTP ポート8080）。
  **実効物理NIC 1本 = 単一経路**。2NIC 分散・2.5Gbps 超の合算はこの構成では検証不能
  （ユーザー確認済み・対象外）。
- 経路: GUI（Service 経路）でプロキシを有効化 → `curl.exe --proxy http://127.0.0.1:18080`
  → LAN 内 Mac（許可済みテスト宛先）へ HTTP 転送。

### B.2 実施内容と結果（2026-12-19 13:06〜13:17 JST）

| # | 項目 | 結果 | 証跡（issue VELO-49 スレッド） |
|---|---|---|---|
| 1 | G2-a: MSI インストール（管理者 `msiexec /i ... /l*v`） | 終了コード `0`（成功） | コメント `01a28e69`（手順）・`01a28e6a`（結果 `0`） |
| 2 | G2: SCM 登録・サービス開始 | `MultiLAN` = `Running` / `Automatic` | コメント `01a28e6c`（`Get-Service` 出力） |
| 3 | G2-d: GUI⇄サービス実接続 | Dashboard「接続済み」 | コメント `01a28e6d` |
| 4 | §5.3: プロキシ有効化（SCM サービス経路） | 高速化有効状態「有効」、`127.0.0.1:18080` 待受 | コメント `01a28e6e` |
| 5 | プロキシ経由 小ページ取得 | `HTTP=200 SIZE=238` | コメント `01a28e6f` |
| 6 | プロキシ経由 256MiB 転送 | `HTTP=200 SIZE=268435456 SPEED=290477467B/s` — **約2.32Gbps**（単一NIC直接経路・高速化/合算ではない） | コメント `01a28e70` |
| 7 | GUI 転送統計表示（PR #44 の修正） | リクエスト2 / 送信 213 B / 受信 256.00 MB / 直接2 / NIC分散0 — 0B 問題解消 | スクリーンショット（コメント `01a28e71`）+ 確認 `01a28e72` |

**速度表記の訂正（独立レビュー反映）**: `290,477,467 B/s × 8 ÷ 1e9 ≈ 2.32 Gbps`。
スレッド中の「約2.90Gbps」は ×10 の計算誤りであり、**約2.32Gbps・単一NIC直接経路
（高速化・合算ではない）**が正しい値。2.90Gbps は単一 2.5GbE NIC の実効上限
（約2.35Gbps）を超えるため、スクリーンショットの「直接2 / NIC分散0」と矛盾する。

事前脈略（同一日・旧MSI・12:21〜12:38）: PR #44 インストール前に旧 MSI で基本経路
（小HTML `200`）と 256MiB×4 転送（190.7〜287.2 MB/s = 約1.53〜2.30Gbps）の成功を
確認したが、GUI の転送統計が 0B のまま表示される問題を再現。PR #44（直接経路バイトの
IPC 経由 Dashboard 統計への受け渡し・独立レビュー Qwen4-mac: Approve・Windows CI 成功）
を新 MSI として導入し、項目 7 で実機確認した。

### B.3 判定（§7 の報告ルールに従い、PARTIAL/BLOCKED を成功と書かない）

| ゲート | 判定 | 内訳 |
|---|---|---|
| G2（§2） | **PARTIAL** | 確認: G2-a（インストール exit 0）・サービス `Running/Automatic`・G2-d（GUI接続・統計表示）。未実施: G2-b（停止/開始/復旧/再起動）、G2-c（パイプ ACL 実強制）、イベントログ、アップグレード/アンインストール、遅延起動調整 |
| §5.3（SCM サービス経路） | **PARTIAL** | 確認: 有効化→待受→HTTP/256MiB 転送→統計表示。未実施: 停止/再有効化（ポート解放）、サービス停止時のプロキシ解放、WinINET/WinHTTP 不変確認 |
| §5.1（NIC 抜去中の継続） | **未実施** | 物理操作を実施せず |
| §5.2（2.5Gbps 超の合算） | **BLOCKED** | 受信側実効NIC 1本。実測 約2.32Gbps は単一NIC直接経路の値 |
| M1 download / M1 iperf3（§3/§4） | **未実施 / BLOCKED** | 従来どおり（LAN 内 10GbE 受信側・正本測定環境の確保が先） |
| B1〜B8（§6） | **未実施 / BLOCKED** | 従来どおり |
| G1 / G3（§8） | **BLOCKED** | 従来どおり（署名・ドライバー承認・安全性レビューが前提） |

### B.4 残りの解除条件

付録A.4 に加え、今回分では:

1. **G2 残項目**: 管理者操作の時間帯の確保（`sc stop/start`・強制終了・再起動）、
   非昇格・非管理者の通常ユーザーセッション（G2-c の ACL 拒否側確認）。
2. **§5.1**: NIC ケーブルの物理抜去・再接続操作の実施。
3. **§5.2 / 2NIC 分散**: 受信側で 2 経路（別 NIC の物理接続または別受信機）の確保。
   現状の受信側 Mac は `en29` のみ active で構成不能（2026-12-19 ユーザー確認）。
4. **§5.3 残項目**: プロキシ停止/再有効化とサービス停止時の解放、Windows 設定不変確認。

## 付録C: VELO-58 ブラウザ高速化 実機受入ゲート実施記録（2026-12-20・Windows 11 Home・Qwen4-win）

> 本付録は issue VELO-58 の実施記録。実施はエージェント（Qwen4-win）が非昇格ユーザー
> セッション（session 1・対話デスクトップ）で自律実行。証跡は `artifacts/browser-accel/`
> （gitignore 済み）を zip 化して issue に添付済み。QA ハーネス（リポジトリ外・
> 製品 DLL を直接駆動するスクラッチツール）も同一 zip に収録。判定基準の正本は
> §2.4 / §5.4 / §7 のままだ。**未実施・PARTIAL・BLOCKED は成功と書かない**（§7.3）。

### C.1 環境と制約

- 実機: Windows 11 Home build 26300、ユーザー `tarot`（**非管理者**）、pwsh 7.6.11、
  .NET SDK 10.0.405 + 8.0.428。コード: PR #50 マージコミット `bdc9a81`
  （`agent/qwen4-win/b4fae94166b9`）を本機でネイティブビルド。
- **本機ビルド+テスト**: `dotnet build MultiLAN.sln -c Release` 警告0/エラー0、
  `dotnet test` **570 件合格・0 失敗**（Core 372 / Presentation 66 / Service 53 /
  Cli 27 / Wfp.Windows 52）— PR #50 の CI（Windows 両ジョブ SUCCESS）と一致。
  証跡: `dotnet-test-windows.log`。
- NIC: Killer E3100G 2.5GbE Up（192.168.0.18）・USB Ethernet Up（192.168.0.107 + IPv6）・
  Tailscale Up（仮想）・Wi-Fi / TAP-Windows / Bluetooth Disconnected。
- WinINET 初期値: `ProxyEnable=0`・ProxyServer なし・`ProxyOverride=*.local`・
  AutoConfigURL なし・**AutoDetect DWORD なし → 実効状態は auto-detect (WPAD) 有効**
  （Windows 11 の既定。レジストリ DWORD 不在でも WinINET フラグは PROXY_TYPE_AUTO_DETECT
  を返す — `WinInetSystemProxyStore.Read()` は実効状態を正しく報告）。WinHTTP: 直接アクセス。
- サービス `MultiLAN`: 登録済み・Automatic・**Stopped**（非管理者では開始/停止/
  アンインストール不可）。
- 受信側 Mac（192.168.0.53:8080・VELO-49 のもの）は到達不能。許可済み測定先なし。
- issue 制約: ドライバー導入なし・**Windows ネットワーク設定の変更なし**・Firewall/署名
  変更なし・未署名ドライバー/未承認の管理者操作なし。アプリ自身の同意ゲーティング済み
  Apply/Restore フロー（被験機能）は対象; 競合を作るための手動レジストリ書き込み
  （ゲート B の一部）と HKLM ポリシーは対象外。

### C.2 実施内容

1. **Phase B（ハーネス・製品コード直接駆動）**: リポジトリ外の QA ハーネスが実物の
   `WinInetSystemProxyStore`（P/Invoke）+ `SystemProxyManager` +
   `JsonFileSystemProxyBackupStore` を駆動。
   - `status`/`Read()`: `IsAvailable=true`・`IsManagedByPolicy=false`・バックアップなし・
     現在値 `auto-detect (WPAD)` — **実 P/Invoke 読み取りが実機で動作**（dwOptionError=0・
     GlobalFree 経路通過）。証跡: `phase-b-01-pre-status.json`。
   - CLI ローカルプロキシ: `multilan proxy --port 18080` が 127.0.0.1:18080 で LISTEN、
     起動/終了とも正常（テストの安全網として使用）。証跡: `phase-b-04-listener.json`。
   - `Apply("127.0.0.1:18080", consent)` → **Conflict（AutoDetect）で拒否**: 設定不変・
     バックアップファイル非作成・WinHTTP 不変。証跡: `phase-b-05-roundtrip.json`。
     これにより Apply/Restore ラウンドトリップ（H1-1）は本機では実行不能（C.3 参照）。
2. **Phase C（実 GUI・UI Automation 駆動・非昇格セッション）**: `MultiLAN.Desktop.exe`
   （本機ビルド成果物）を通常起動し UIA で操作。
   - Dashboard 描画: サービス状態は「利用不可」（パイプ接続タイムアウトの正直な表示・
     偽データなし）、**物理候補 NIC 数 = 2**、NIC 一覧は 候補/除外/仮想VPN の状態付き、
     ローカルプロキシカード、ブラウザ高速化カード。証跡: `phase-c-02-window-texts.txt`。
   - ブラウザ高速化カード: 状態「無効（Windows プロキシは変更していません）」・
     診断「現在の Windows プロキシ設定: auto-detect (WPAD)」・対象外境界（QUIC/HTTP3・
     UDP・プロキシ非対応アプリ・TLS 復号）の明示 — **実機の実効状態を正直表示**。
   - 「更新」ボタン: NIC 一覧が再描画され候補数 2 のまま（手動更新経路の動作確認）。
     証跡: `phase-c-02b-window-texts-after-refresh.txt`。
   - 「ブラウザ高速化を有効化」→ **同意ダイアログ**（Endpoint 127.0.0.1:18080・
     退避/復元・WinINET のみ・管理者不要・競合時停止・対象外の全文、既定「いいえ」）→
     「はい(Y)」→ カードに **競合メッセージ**: 「プロキシの自動検出が有効です。
     上書きせず停止しました（現在の設定: auto-detect (WPAD)）。」
     証跡: `phase-c-03-consent-dialog.txt`・`phase-c-04-window-texts-after-conflict.txt`・
     `phase-c-09-summary.json`。
   - **拒否後の無変更検証**: レジストリ不変（ProxyEnable=0・ProxyServer なし）・
     バックアップファイル非作成・WinHTTP 直接アクセスのまま。
     証跡: `phase-c-05-registry-after-attempt.json`・`phase-c-07-final-registry.json`・
     `phase-c-08-final-winhttp.txt`。
   - ウィンドウを閉じる → **トレイ常駐 PASS**: プロセス生存・ウィンドウは UIA ツリーから
     消滅（非表示）。証跡: `phase-c-09-summary.json`（trayResidency）。
   - トレイメニュー/「終了」の UIA 自動操作: **本環境の Win11 通知領域は NotifyIcon を
     UIA に公開しない**（Shell_TrayWnd・オーバーフロー・全トップレベルを走査しても
     発見不能 — `phase-c2-01-topwindow-classes.txt`・`phase-c2-03-summary.json`）。
    メニューコード経路（`VelocixTrayIcon`: 閉じる=トレイ隠去・Exit=実終了・
     `App.OnExit` フック）はコードリーディングで確認。プロセスは QA 側で停止
     （適用していないため安全・WinINET 無変更）。
   - 最終状態 = 初期状態（無残置: レジストリ不変・バックアップなし・18080 リスナーなし・
     VELOCIX プロセスなし）。
3. **NIC 検出クロスチェック**: CLI `list --json`（既定フィルタ）= GUI の候補集合
   （Killer E3100G + USB Ethernet = 2 候補・Tailscale/TAP/Bluetooth/Wi-Fi は除外）。

### C.3 §5.4 ゲート判定（A〜E + issue 目標2）

| ゲート | 判定 | 内訳 |
|---|---|---|
| A: 通常起動 Chrome/Edge がプロキシ経由 | **BLOCKED** | Apply が AutoDetect 競合で拒否され、clean な基線を作れない（issue 制約でネットワーク設定変更不可）。許可済み測定先も不在（Mac 受信側到達不能）。前提証跡: CLI プロキシの LISTEN/正常終了は実機確認済み |
| B: 競合・ポリシー（上書きしない） | **PARTIAL** | **AutoDetect/WPAD 競合: 実機 PASS**（ハーネス + GUI 両経路で競合拒否・設定不変・バックアップ非作成・正直なメッセージ）。`IsManagedByPolicy=false` 実測（ポリシーキーなし）。ExistingProxy / AutoConfigScript / OrganizationPolicy の競合: **BLOCKED**（手動レジストリ書き込みは issue 制約対象外・HKLM は管理者必要） |
| C: 復元・ラウンドトリップ（H1-1 完全一致復元） | **BLOCKED** | 本機では Apply 不可（AutoDetect 既定競合）。解除条件: ユーザーが「自動検出設定」を無効化（またはその一回限り変更を明示承認）→ ハーネス `roundtrip` / `apply`+`restore`（別プロセス採用）で再実行可能 |
| D-7: トレイ常駐・復帰 | **PARTIAL** | 常駐（閉じる→トレイ隠去・プロセス生存）は**実機 PASS**。トレイメニュー開く/「終了」/ダブルクリック復帰はコード確認のみ（Win11 トレイが UIA 非公開 — 自動化不可。手動確認を推奨） |
| D-8: 終了時復元フック | **PARTIAL** | 非管理時 no-op 経路は実機確認（終了後も WinINET 無変更）。管理時の復元経路は C と同じく Apply 不可のため実機未検証。コード確認: `App.OnExit` → `ManagedByVelocix` → `Disable()` |
| D-9: サービス停止/アンインストール/再起動後の復元 | **BLOCKED** | サービスは元々 Stopped・非管理者では操作不可・現在ビルドの MSI 未入手（本机には旧 PR #44 の appset のみ） |
| E: 50× Apply/Restore ストレス（H1-2 ハンドルリーク） | **BLOCKED** | C と同じく Apply 不可。ハーネス `stress 50` は準備済み（ハンドル数サンプル計測込み） |
| issue 目標2: NIC 候補の表示/選択/再接続時更新 | **表示 PASS / 選択 未実装 / 更新 PARTIAL** | 表示: 実機 PASS（候補数 2・NIC 別状態・CLI と一致）。選択: **未実装**（コードレベル — GUI に NIC 選択 UI なし・BROWSER_PROXY §7.5 項目1 と一致。CLI プロキシは `--nic` 選択あり・GUI/システムプロキシ経路はエンジン自動選択）。更新: 手動「更新」は実機確認・SnapshotChanged イベント駆動はコード確認・NIC 再接続そのものは未検証（NIC の無効化/有効化には管理者権限が必要 + 実行中のユーザー通信への影響 + サービス停止中） |

> **注（2026-12-20・VELO-61 文書同期で追記）**: 上表の「選択: 未実装」は**実施対象コミット
> （PR #50・`bdc9a81`）の記述**であり、現行 main の状態ではない。GUI NIC 候補の明示/自動選択 UI
> （`nics.select` IPC + `NicSelectionPolicy` + ダッシュボードのチェックボックス/自動モード）は
> 後に **PR #52（`3ed9e3a`・VELO-56 継続）で実装済み**（クロスプラットフォームテスト 609 件合格・
> Windows CI 成功・独立レビュー VELO-59: マージ可）。ただし**その実機検証は未実施** — 実サービス
> 稼働下の選択の振る舞い・実トラフィックへの効果・切断/復旧時の選択再参加・M1 ゲートの実状態遷移・
> 実無線アダプタでの Wi-Fi 表示・MSI インストール済みサービスと GUI の実パイプ経由の疎通は
> VELO-59 レビューが未検証として列挙しており、成功扱いにしていない。

### C.4 発見事項（レビュー・製品判断へ）

1. **Win11 既定の WPAD がブラウザ高速化を本実機構成（標準構成の一例）で塞ぐ**: 「自動検出設定」は
   DWORD 不在でも実効有効（Win11 既定）。`SystemProxyManager` は設計どおり競合拒否するが、その結果
   **本実機ではユーザーが自動検出を切るまでブラウザ高速化有効化が不可能**（この一台の実測範囲であり、
   「すべての標準構成の Win11 マシンで塞ぐ」という一般化は証拠を超えていない — 独立レビュー
   Codex-mac の指摘により VELO-61 文書同期で表記を限定済み）。コード欠陥ではない（競合安全は仕様どおり）。
   対応案: (a) 同意ダイアログ/ドキュメントに事前案内を追加、(b) 将来の「競合解決」フローで自動検出の
   無効化を明示同意付きで提示、(c) 安全優先で現状維持 — いずれも製品判断（本受入のスコープ外）。
2. **NIC 一覧に WFP フィルダ/ファントム NIC の行が混入**: 「イーサネット-WFP Native MAC
   Layer LightWeight Filter-0000」等のネットワークコンポーネントと「イーサネット 4/5/6/9」
   「(カーネル デバッガー)」等のファントムデバイスが 除外 行として一覧される
   （データソースがコンポーネントごと列挙）。候補判定・候補数（2）は正しく、機能への
   影響なし — 表示のノイズとしてレビュー用所見。
3. **トレイの UIA 非公開**: Win11 の通知領域は NotifyIcon を UIA に公開しない（本環境）。
   自動化の限界であり製品欠陥ではない。トレイ操作は手動確認が必要。
4. USB Ethernet のリンク速度は OS 報告値 2.5 Gbps（表示は「OS 報告値」であり正直）。

### C.5 残りの解除条件

1. **C / E / H1-1 / H1-2（ラウンドトリップ・ストレス・クラッシュ復旧）**: ユーザーが
   「設定 > ネットワークとインターネット > プロキシ > 自動検出設定」を無効化する
   （またはその一回限り変更を明示承認）。以降はハーネス（zip 収録の
   `run-phase-b.ps1` / `QaHarness.exe`）で `roundtrip`・`stress 50`・
   `apply`→新プロセス `status`（バックアップ採用）→`restore` を再実行。
2. **B 残競合種（ExistingProxy / AutoConfigScript / OrganizationPolicy）**: 管理者の
  時間帯と、テスト用 HKCU/HKLM プロキシ/PAC 値の書き込み+後片付けの承認。
3. **D-9**: 管理者操作時間帯（サービス停止/開始・MSI インストール/アンインストール）と
   PR #50 ビルドの MSI（Windows CI 成果物）の入手。
4. **A（ブラウザ実測）**: 許可済み測定先（受信側）の確保 + 基線 1 の解除。
   NIC 別カウンターでの分散確認を含む。
5. ~~**独立レビュー（§7.5）**: 本付録の判定と添付エビデンス（生 JSON/UIA ダンプ）の
   突き合わせを Claude-mac または Codex-mac に依頼すること。~~
   **完了（2026-12-20・実施担当者 Qwen4-win とは別エージェントのレビュー 2 件）**:
   - Codex-win: **相違なし（証跡と文書の判定は整合）・レビュー承認可能**。
   - Codex-mac: **判定・数値・証跡は実質一致（承認）**。留保 1 点: 添付 zip に `dotnet build`
     生出力（警告0/エラー0）が含まれず、当該項目は zip 単独では再検証不能（判定への影響なし・
     PR #51 の記載に相違なし）。
   - Codex-mac の提案だった C.4 の WPAD 表記限定（「標準構成では」→「本実機構成では」）は
     VELO-61 文書同期で本付録に反映済み。残る zip への `dotnet build` 生出力追加は実機再実行を
     要するため担当者の任意項目のまま（VELO-61 では未対応 — 判定への影響なし）。

## 付録D: VELO-64 VELO-60/56 統合後差分 実機受入実施記録（2026-12-21・Windows 11 Home・Qwen4-win）

> issue VELO-64 §9 の実施記録。実施はエージェント（Qwen4-win）が murakumo の非昇格ユーザー
> セッションで自律実行（§9.1 順守・コンソールモード）。証跡は
> `velo64-qa-evidence-20261221.zip`（中身は `artifacts/velo64/` 一式 + QA ハーネスツール）で、
> issue VELO-64 の実施結果コメント（2026-12-20 18:13 UTC・コメント `01a294a8-5d07-7510-b8a7-ffe29b4d2dc4`）に添付済み。
> **独立レビュー完了**（VELO-65）: 準備 PR #55 = Codex-mac **APPROVED**（2026-12-20）・
> 実機証跡 = Codex-win **APPROVED WITH LIMITATIONS**（2026-12-20・runbook と内部整合・
> 未実施項目の行き過ぎた主張なし・**FAIL 証拠なし**）。本付録の aggregate 判定はレビューの
> 解釈（§9.3/§9.4 基準）に従う。**未実施・PARTIAL・BLOCKED は成功と書かない**（§7.3）。

### D.1 対象と環境

| 項目 | 値 |
|---|---|
| 対象コミット | main `373c6d3`（VELO-60/56/64/66 込み） |
| ビルド/テスト | 警告0/エラー0・**641/641 合格**（Wfp 52・Presentation 83・Cli 27・Core 389・Service 90 — macOS/CI の期待値と一致・差分なし） |
| 実施モード | `MultiLAN.Service.exe --console`・QA 専用パイプ `MultiLAN.Ipc.v1.qa64`（`MultiLANService__PipeName`） |
| トラフィック先 | `https://speed.cloudflare.com/__down?bytes=N` をローカルプロキシ経由（統計境界はターゲット不問 — §9.3。Mac 受信側は不使用） |
| NIC 状態 | `adapters-before.csv` ≡ `adapters-after.csv`（ネットワーク設定・プロキシ・ルート・DNS・アダプタ設定的一切変更なし） |

**環境注記（解釈に影響）**:

1. **旧 SCM サービスと共存**: SCM 登録サービス `MultiLAN`（**旧ビルド `0.1.0+37fc099`**・
   LocalService・自動起動・12/20 18:43 JST から稼働）が既定パイプ `MultiLAN.Ipc.v1` を保持。
   停止は SCM 操作 = 管理者境界 → **一切触れず**（QA は HEAD ビルドのみで実施）。
   G2-b/c・B3/B5 は BLOCKED のまま（§9.6）。
2. **GUI は QA インスタンスとペアリング不可**: `MultiLAN.Desktop` の既定パイプは
   `src/MultiLAN.Presentation/Services/Ipc/IpcServiceConnectionOptions.cs:15`
   （既定値 `IpcProtocol.DefaultPipeName`・`App.xaml.cs:39` は接続生成・上書きフックなし）
   → SCM サービスが既定パイプを保持する間、GUI は
   *旧 SCM ビルド*とペアリングする → GUI サブケース BLOCKED（サービス側 IPC 等価経路は
   完全に実施済み。誤った証拠を避けるため GUI スクリーンショットは未取得）。
3. **物理ケーブル作業は人手を要する** → ケーブル依存サブケースは BLOCKED（残手順は D.5）。

### D.2 ゲート判定（aggregate — VELO-65 レビューの解釈に従う）

| ゲート | aggregate 判定 | 内訳 |
|---|---|---|
| ビルド/テスト（§9.2 step 1） | **PASS** | 641/641・警告0/エラー0 |
| §9.2 V1 イベント駆動即時再検出 | **BLOCKED**（物理） | OS 通知実発火・レイテンシ・フラップ・集約・停止後破棄はケーブル作業必須。起動時配線（候補 2 NIC 検出・購読・IPC listening）のみ観察 |
| §9.3 V2 統計保持境界 | **PARTIAL** | 選択変更トリガのサブケースは **PASS**（D.3）— ケーブルトリガ再構築と転送中抜去（step 6）は BLOCKED |
| §9.4 V3 `nics.select` 実サービス経路 | **PARTIAL** | サービス側は **PASS**（同意・拒否・明示選択・Wi-Fi ラベル・restart→Auto）— GUI と選択 NIC の切断/再参加は BLOCKED |
| §9.5 V4 ライフサイクル | **PARTIAL** | proxy.stop/start サイクル **PASS**・graceful 停止 **PARTIAL**（D.4）・restart→Auto **PASS**・イベント再購読 BLOCKED |

### D.3 V2 主要証拠（選択変更トリガ・PASS 範囲）

- **累積保持**: totalBytesReceived 15.0MB → 44.8MB → 58.3MB → 73.3MB（複数回再構築またぎで
  単調増加・減少なし）。totalConnections 3→7→7→10。
- **二重計上なし**: S4 の per-NIC 増分（Killer 行）= 51,793,699 − 36,754,379 = **15,039,320 B** =
  同一 3 ダウンロードのプロキシ perNic `bytesDown` と**完全一致**。合計増分も per-NIC 増分の総和と一致。
- **ライブゲージ = current engine のみ**: 再構築途中に established 4→0・pending 0
  （累積 closed=7 は保持）。転送完了後S2/S4 のゲージは 0。
- **除去 NIC 行のアイデンティティ保持**: Killer のみに狭めた後、Ethernet 8（USB・ifIndex 18）行は
  最終既知の name/address（192.168.0.107）/ifIndex とカウンタ（attempts=2・recv=21,531,414）を
  保持（S3/S4 で不変）。
- **Auto モード分散**: 同時 4×20MB ダウンロードが両 NIC に **2/2 分散**
  （Killer +21,715,127 B・USB +21,531,414 B — LeastConnections）。
- **明示選択**: `accepted=3 accelerated=3 direct=0 failed=0`・perNic は選択 NIC のみ
  （connections=3・bytesDown=15,039,320）・非選択 NIC の行は不変。
- **ルートガード（ADR 0010 フェイルセーフ・欠陥ではない）**: USB のみ選択時、両 NIC の既定ルート
  メトリックが同点（0+20）で Windows の best IF が Killer（ifIndex 26）に解決 → バインド外 →
  `route-not-bound-nic` → `direct=3 fallbackToDirect=0`。best IF である Killer を選択すれば
  加速は正常（S4）。VELOCIX は Windows がルートしない経路へトラフィックを固定しない。
- **転送中接続**: 再構築時 on-flight 4 接続は ~10.8MB/20MB で截断され `closed` 計上
  （failed=0・cancelled=0）— エンジン dispose 設計（確立済み接続は再構築をまたがない）と整合。
  サービスは Running 維持・再構築後トラフィック正常。

### D.4 V4 graceful 停止（PARTIAL — ハーネス制約の誠実な記録）

- **実証済み**: インスタンス #2 が実 CTRL_C_EVENT を受信し完全な graceful シーケンスを出力
  （`Application is shutting down...` → `host stopping from state Running` → `IPC server stopped` →
  `Engine session disposed` → `host stopped (no Windows network configuration was changed)`）。
  プロセス終了・stderr 空（`service-console-v2.log`）。
- **未取得**: Ctrl+C 経路でのリテラル exit code 0 とポート 18080 解放の計測 — headless ハーネスの
  コンソール信号配送制限（4 試行: 1 成功 / 3 非配送。非配送時は送信側ハンドラも発火せず =
  配送失敗であってターゲット処理失敗ではない）。ポート解放は proxy.stop 経路で実証済み・
  host-stop 経路は同一の ProxyController stop を呼ぶ。**失敗から製品について結論しない**
  （詳細: verdicts.md・`v4-graceful3/4/5-results.txt`・`v4-final-results.txt`）。

### D.5 残る物理作業（人手/GUI 環境要・再派遣で即完了可能 — 数分規模）

1. **V1**: ケーブル抜去/再接続のイベント列（30s 周期より早い `NIC inventory changed (event)` 行・
   1/2 binding への再構築・短時間フラップ（<2s）の集約・停止後の非再検出）。
2. **V2 step 6**: 転送中の NIC 抜去 → in-flight 失敗処理。
3. **V3 step 4**: 明示選択中 NIC の抜去/再接続 → 選択維持と再参加。
4. **V4**: 再起動後のイベント再購読（イベント要）。
5. **V3 GUI**: テスト対象インスタンスと GUI がペアリングできる環境（既定パイプの解放 =
   SCM サービス停止またはパイプ上書きフック追加 + UI 操作可能なセッション）での実施。

### D.6 観察事項（レビュー用トリアージ — 判定ではない）

1. **IPC accept ループの fault 1/5**: クライアント接続ごとに `UnauthorizedAccessException` を
   1 回記録（accept ループが現クライアント接続中に次パイプインスタンスの再生成を試みるため・
   ACL は pipe squatting 防止上 INTERACTIVE へ `CreateNewInstance` を付与しない —
   `IpcServer.cs:396-422` + コメント）。500ms で自愈・リクエスト失敗ゼロ・サービス常時 Running。
   実施中は 20+ 回すべて 1/5（エスカレーションなし）。
2. **Ctrl+C 応答性 ↔ 過去 IPC トラフィックの相関（ハーネス側・未解決）**: 応答した唯一の
   インスタンス（#2）は IPC 接続ゼロ、非応答 3 件（#1/#5/#6）は全て IPC クライアント処理済み。
   メカニズム不明 — **製品欠陥とは主張しない**。
3. **起動時 inventory 行のトリガラベル `(manual)`**: 原文ママ記録（§9 ゲート対象外・評価せず）。

### D.7 境界順守と証跡

- 管理者操作・ネットワーク設定変更・ドライバー操作は**全て不実施**。NIC 状態は前後で同一。
- §5.2 の「>2.5Gbps 合算検証不能（ユーザー確認済み）」注記は**変更なし** — V2 は統計境界観測
  であり帯域判定ではない。SCM 固有用語 G2-b/c・B3/B5・M1 定量・G1/G3 は BLOCKED のまま（§9.6）。
- 証跡: issue VELO-64 コメント `01a294a8-5d07-7510-b8a7-ffe29b4d2dc4` 添付の
  `velo64-qa-evidence-20261221.zip`（verdicts.md・timeline.md・statistics/proxy/nics JSON 群・
  コンソールログ全インスタンス分・adapters CSV 群・環境記録・QA ハーネスツール — 再現可能）。
- 独立レビュー（VELO-65）: 準備 PR #55 = **APPROVED**（Codex-mac）・実機証跡 =
  **APPROVED WITH LIMITATIONS**（Codex-win — aggregate V2/V3 を PARTIAL 判定。本付録 D.2 に反映）。
- 実施後の状態: 全 QA インスタンス停止済み・ポート 18080 解放・QA パイプ削除済み
  （残るのは旧 SCM サービスのみ — 実施前と同一状態）。

## 付録E: VELO-72 残存ゲート 実機実施記録（2026-12-21・Windows 11 Home・Qwen4-win）

対象: main `ef12350`（VELO-69 マージ後・VELO-73 直後）。QA インスタンスは別パイプ
`MultiLAN.Ipc.v1.qa72`（`MultiLANService__PipeName` 環境変数）・コンソールモード。
SCM サービス（PID 7716・旧ビルド）は無干涉で実施中ずっと Running。
判定の正本は `artifacts/velo72/verdicts.md`（issue 添付 zip 収録）。

### E.1 実施結果サマリー

| 範囲 | 判定 |
|---|---|
| §9 サービス側サブケース（VEL-64 範囲の現 main 回帰: 基本フロー・`nics.select` 同意/明示/自動/不明・Auto 2 NIC 分散・統計 cumulative 保持 boundaries・stop/start・再起動後の非永続化・`proxy.start` 同意拒否・グレーストップ） | **全サブケース PASS**（回帰なし — VELO-69 のホスト変更は VELO-60/56 統合機能に退行を与えない） |
| §10.3 登録パス（製品 P/Invoke と同一の `RegisterSuspendResumeNotification` + `RegisterPowerSettingNotification(DISPLAY)`・製品インスタンスと並存） | **PASS**（両登録成功） |
| §10.3 ディスプレイサイクル（SC_MONITORPOWER） | **inconclusive** — 本機はアクティブディスプレイ 5 種（DisplayLink USB + 仮想含む）で console-level no-op・WM_POWERBROADCAST ゼロ（E.2-F2） |
| §10 実スリープ発火（S3・B8） | **BLOCKED** — ユーザーの物理操作（スリープ→復帰）必要 |
| §9.4 GUI サブケース | **BLOCKED** — GUI の既定パイプは `IpcServiceConnectionOptions.cs:15`（既定値 `IpcProtocol.DefaultPipeName`・`App.xaml.cs:39` は接続生成）・QA 別パイプに接続不可 |
| M1 download/iperf3・§5.1/5.2/5.3・G2-b/c・B1/B3/B5/B6/B7 | **BLOCKED**（管理者・物理ケーブル・受信側 iperf3 サーバ・ユーザー判断 — §9.6 の理由継続。受信 Mac 192.168.0.53 は ping 到達も TCP 22/5201/5202/8080 全 closed。**追補（2026-12-22・VELO-82 整合・2026-12-23 レビュー後是正）: M1 download/iperf3 のみ翌日に VELO-10 で実施（付録F — 受信側リスナ起動・定量中核 PASS・9 条件は PARTIAL: T2b/T7/30秒×5回未実施 — 付録F.2/F.6）— 当該日の BLOCKED 記録はそのまま保持（歴史的記録）。§5.1/5.2/5.3・G2-b/c・B1/B3/B5/B6/B7 は BLOCKED のまま**） |

統計整合: 全段階で perNic 合計==総計・NIC カウンタ増分==プロキシ統計・
cumulative は 2 回の engine rebuild + stop/start をまたいで消失なし
（0→30,060,681→50,113,051→80,191,845→82,200,871 B・14 connections）。

### E.2 新規所見（Codex レビュー向け — 製品/文書の改善提案）

**所見番号 F1〜F6 は `artifacts/velo72/verdicts.md` §5（正規）と 1:1 対応**（F2b は F2 の
付随項目）。実施結果 issue コメント（2026-12-21）の「F1 / F2・F2b / F3 / F4」も正規番号と一致。

| 番号 | 内容 | verdicts.md §5 | 本節（E.2） | issue コメント |
|---|---|---|---|---|
| F1 | `Failure` 未 log → §10.3 step 2 空転 | ✓ | ✓ 項目1 | ✓ |
| F2 | SC_MONITORPOWER が本機で no-op | ✓ | ✓ 項目2 | ✓（F2/F2b） |
| F2b | 電源イベントがサービスログに現れない | ✓ | ✓ 項目3 | ✓（F2/F2b） |
| F3 | CTRL_C_EVENT 0/2 vs CTRL_BREAK 3/3 | ✓ | ✓ 項目4 | ✓ |
| F4 | QA ハーネスの read-timeout 欠如 | ✓ | ✓ 項目5 | ✓ |
| F5 | UnauthorizedAccessException 1/5 は期待動作 | ✓ | ✓ 項目6 | —（未記載） |
| F6 | IPC メソッド一覧（リファレンス） | ✓ | ✓ 項目7 | —（未記載） |

1. **F1（可観測性）**: `WindowsPowerNotificationSource.Failure` は製品コードのどこでも
   consume/log されず → §10.3 step 2「起動ログに失敗記録がない」が**空転**。
   提案: 起動ログに登録結果（成功/失敗 + イベント種別）を必ず 1 行出力し、
   ゲートチェックを実質化する。
   → **VELO-74 で解消（2026-12-22）**: 登録結果が起動のたびに必ず 1 行出力される
   （`IPowerResumeSignalDiagnostics` 経由 — 成功 Information / 失敗 Warning + 記録済みの
   理由 / プラットフォーム未配線 Information）。§10.3 step 2 を更新済み。
2. **F2（ハードウェア依存）**: SC_MONITORPOWER ディスプレイサイクルは本機で no-op。
   display-GUID supplemental パスの実証には実ディスプレイ電源操作または実スリープが必要。
3. **F2b（可観測性）**: 電源イベントがサービスログに一切現れない。発火検証時に
   追跡できるログ行（受信イベント種別・時刻・再検出結果）を提案。
4. **F3（手順）**: ヘッドレス `GenerateConsoleCtrlEvent(CTRL_C_EVENT)` は本サービスに
   0/2 で無効（attach/send 成功でも無応答）。**`CTRL_BREAK_EVENT` は 3/3** で完全な正常終了
   シーケンス。コンソールモード停止手順は CTRL_BREAK 推奨に更新すること。
5. **F4（QA ハーネス）**: VELO-64 ハーネスのレスポンス読み（`NamedPipeClientStream.Read`）
   にタイムアウトなし → 稀なパイプ再生成ウィンドウで無期限ハング（本 run で 1 回観測）。
   read-timeout 追加を提案。
   → **VELO-74 で解消（2026-12-22）**: レスポンス読みに有限タイムアウトを追加
   （`scripts/lib/VelocixIpc.ps1`・既定 15 秒・`observe-longrun.ps1 -IpcReadTimeoutMs`）。
   期限到達時はパイプ名/メソッド/読み取りバイト数付きの診断メッセージで失敗し、
   既存の `ipcOk=false`/`ipcError` 記録経路そのまま観測は続く。クロスプラットフォーム
   回帰テスト `scripts/tests/Test-VelocixIpc.ps1` 追加。
   → **追補（2026-12-22・VELO-75 2 回目レビュー）**: 書き込みパスもバウンド
   （`Write-ExactStreamBytes` — Windows では相手 accept/読み取りなしの同期 Write が
   無期限ブロックし得る・Qwen4-win probe1/probe3 実測。`-IpcReadTimeoutMs` を双方向で
   再利用）。F4 回帰は 2 形状（42 項目: accept → 要求読み取り → 沈黙の読み取り
   タイムアウト経路 / accept されないパイプの書き込み・読み取り bounded 失敗）。
6. **F5（期待動作・再確認）**: accept ループの `UnauthorizedAccessException` 1/5 は
   VELO-64（D.6.1）と同じ挙動を本 run でも再確認 — 期待動作であり欠陥ではない。
7. **F6（リファレンス）**: IPC メソッド一覧（runbook 追記用）: `status` / `nics` /
   `statistics` / `proxy.status` / `proxy.start` / `proxy.stop` / `nics.select`。
   params: `{"userConsent":true}` / `{"nicNames":[...],"userConsent":true}`。
   pwsh から渡す JSON は plain single-quoted（バックスラッシュエスケープは不可）。

### E.3 境界順守と証跡

- ネットワーク設定不変を実機検証: アダプタ 6 種・WinINET・既定ルート 3 本・DNS・WinHTTP
  すべて実施前と同一（`network-config-comparison.md`）。管理者操作・ケーブル操作・
  ドライバー操作・スリープ操作は**全て不実施**。
- 実施後の状態: QA インスタンス 3 つ全て CTRL_BREAK でグレーストップ・ポート 18080 解放・
  QA パイプ削除済み（残るのは SCM の PID 7716 のみ — 実施前と同一）。
- 証跡: issue VELO-72 コメント添付の `velo72-evidence-*.zip`（verdicts.md・timeline.md・
  s1〜s9 JSON/ログ群・power-probe.log・service 3 instance分の stdout・m1 読み取り確認・
  QA ハーネスツール — 再現可能）。
- ハーネス欠陥の記録: `capture-env.ps1 -Part 2` は `-before` をハードコードしており
  事後再実行で上書き（比較は 22:29 の逐語記録と復元 CSV で実施・出所明記）。

## 付録F: VELO-10 M1 正本ゲート 実機実施記録（2026-12-22・Windows 11 + Mac 受信側・Codex-mac 受理）

> 本付録は 2026-12-22 の M1 ゲート（runbook §3/§4 — download + 正本 iperf3 経路）実機実施の記録。
> 実施は issue VELO-10 のスレッド（証跡添付 `velo10_iperf3_gate_PASS_20261222.zip`・67 エントリ）。
> **ゲートオーナー（Codex-mac）が 2026-12-22 に証跡を受理**（判定 JSON・per-run JSON・per-NIC CSV・
> 検証ノートを確認）→ VELO-10 は `blocked` 解除 → `in_review` → 人間確認ののち `done`。
> 定量基準の正本は `docs/VALIDATION_PLAN.md` §3.3 のまま — **本付録は基準を変更しない**。
> **9 条件の判定: PARTIAL** — 定量中核 4 項目（合算比・CoV・run 完了・送出検証 —
> `Get-M1GateVerdict` の判定範囲）は両方向 PASS だが、T2b（MultiConn・条件4）・
> T7（スリープ復帰後）・30秒×5回反復 CoV（条件6）は未実施（F.2/F.6 —
> PR #70 独立レビュー・Claude-mac 2026-12-23）。
> 2026-12-18 の upload PASS（CLI 受入経路・`DEVELOPMENT_STATUS.md` VELO-10 節）は**別記録**であり、
> 本付録はそれを書き換えない。実施は計測のみ — コード変更なし（VELO-10 自体は PR 不要と判断）。

### F.1 環境と受信側

- 測定側: Windows 11 x64 実機 `MURAKUMO`・**非管理者ユーザー**（`IsAdmin=False`）—
  ifIndex 26 Killer E3100G 2.5GbE（192.168.0.18）+ ifIndex 18 USB 2.5GbE（192.168.0.107）+
  Tailscale 併存（計測前後とも Up・3件の Tailscale ルート — 判定 JSON 基準）。
- 受信側: Mac `192.168.0.53`（en29 10GbE・VELO-49 承認済み受信機）—
  `multilan sink` :5201（PID 26488）/ `multilan source` :5202（PID 22468）/
  iperf3 サーバー :5301・:5302（最終 PIDs 43012/43013・永続 TMPDIR — F.4）。
  2026-12-21 VELO-72 で BLOCKED だった受信側 TCP（22/5201/5202/8080 全 closed・付録E）は、
  本実施でリスナを起動して解消した。SSH は LAN/Tailscale とも拒否のため、リスナは
  Mac 側エージェントがデタッチ起動（PPID 1・run 終了後も生存）。

### F.2 公式ゲート実行と判定（正本 `verify-bandwidth.ps1`）

```powershell
# アップロード
.\scripts\verify-bandwidth.ps1 -ServerIp 192.168.0.53 -ServerPort 5301 -Mode Both -Runs 3 -DurationSec 15
# ダウンロード
.\scripts\verify-bandwidth.ps1 -ServerIp 192.168.0.53 -ServerPort 5301 -Mode Both -Runs 3 -DurationSec 15 -Reverse
```

| 方向 | 判定 | Single | Aggregate | 比率 | CoV | NIC 送出検証 |
|---|---|---|---|---|---|---|
| upload | `Evaluated=true, Verdict=PASS` | 2.373 Gbps（6/6） | **4.746 Gbps**（3/3） | **2.000x** | 0.0001 | PASS 12 / FAIL 0 / NOT_OBSERVABLE 0 |
| download（`-Reverse`） | `Evaluated=true, Verdict=PASS` | 2.369–2.373 Gbps（6/6） | **4.744 Gbps**（3/3） | **1.999x** | 0.0001 | PASS 12 / FAIL 0 / NOT_OBSERVABLE 0 |

- NIC カウンタ二系統（全 24 項目 PASS・対象外 NIC 静寂も PASS）:
  if26 = `NetAdapterStatistics`（比 1.206 TX / 1.245–1.246 RX）、
  if18 = `PerfCounterRaw`（VELO-20 フォールバック・比 1.247–1.249 TX / 1.245–1.246 RX）。
- **一時的カウンタ破損（自然回復）**: 実施中に MURAKUMO の「Network Interface」性能カウンタ
  オブジェクトが破損する事象が発生し（16:31〜16:50 JST 窓・if18 RX のみ NOT_OBSERVABLE・
  修復は管理者必須の `lodctr /r` を要したが**不要になるほど自然回復**）、CLI マトリクス
  （F.3）の if18-RX NOT_OBSERVABLE 記録は**本ゲートで置き換え（supersede）**られた。
- **pktmon は恒久 NOT_OBSERVABLE（非管理者・pktmon ドライバアクセス拒否）** — ゲートオーナーの
  フォールバック則に従い報告し、egress は両方向 × 両 NIC の NIC カウンタ検証（24/24 PASS）で
  裏付け（**受理済み — 基準の緩和ではなく、許容された代替証拠**）。2026-12-18 upload PASS の
  pktmon 独立確認は別 run の歴史的証拠としてそのまま。
- Tailscale 非干渉（H3）: 両実行の前後とも Up（3件の Tailscale ルート — 判定 JSON 基準）・無影響。
- ネットワーク設定・ドライバー・Firewall・Secure Boot は**一切変更なし**（実施前後確認）。
- **9 条件との差異と解除条件（PR #70 独立レビュー・Claude-mac 2026-12-23 で記録）**:
  本 run の `Verdict=PASS` の判定範囲は **合算比・CoV・run 完了・送出検証の 4 項目のみ**
  （`Get-M1GateVerdict`）— **T2b（MultiConn・条件4）・T7（スリープ復帰後）・
  30秒×5回反復 CoV（条件6・マトリクスパラメータ。本実施は 15秒×3回）は未実施**であり、
  9 条件は未充足（正本ゲート判定は PARTIAL）。VELO-10 の受理コメントにもこれらの
  免除の記載はない。12/22 の CLI 受入（`accept-physical-nics.ps1 -Runs 5`・送出検証
  20/20 PASS）は T2b の補助証拠にはなるが正本経路の代替ではない（§0.3）。
  **解除条件**: (a) T2b `-Mode MultiConn`（ConnectionsPerNic=4/NIC・30秒・3回以上）を
  実施し全 NIC のカウンタで実送受信を確認、(b) T1/T2 **および T1d/T2d（`-Reverse`）**を
  30秒×5回で再実施し、**両方向とも** CoV ≤ 0.10、(c) T7（実スリープ復帰後）を実施 —
  またはゲートオーナーによる明示的な免除記録。
  ※ VELO-93（2026-12-24・tooling のみ・**ゲート状態は変更なし**）: 解除条件 (a)(b)(c)
  対応の機械判定項目（`Acceptance` ブロック — T2b / T7 / 反復充足・§4.4）と成果物検査
  （`validate-artifacts.ps1` の偽 PASS 検出 + 構成チェック・§11.2）が実装済み。
  実機での再実施自体は**未実施**のまま — 本付録の記録（15秒×3回・T2b/T7 未実施）は
  変更なし。新スキーマの成果物による再実施と独立レビュー（§7.5）が解除の経路。
  ※ **追補（2026-12-31・VELO-91）**: 解除条件 (b) の再実施は両方向で完了した（付録H.6）。
  (a) T2b と (c) T7 は未実施で、M1 正本ゲートは PARTIAL のまま。

### F.3 CLI 経路（download 補助エビデンス・`multilan benchmark --direction down`）

source peer（:5202）宛 9-run マトリクス
（`multilan benchmark --host 192.168.0.53 --port 5202 --direction down --duration 15 --connections N [--nic-exact IF] --json`）:

| グループ | run | 平均 | CoV |
|---|---|---|---|
| single if26（Killer） | 3 | 2369.5 Mbps | 0.0006 |
| single if18（USB） | 3 | 2367.0 Mbps | 0.0005 |
| aggregate（2 NIC・8 conn） | 3 | **4736.5 Mbps** | 0.0002 |

合算／single 平均 = **2.000x**（ゲート ≥1.8x）。9/9 run exit 0・全 run
`ConnectionsEstablished=Planned`・`UnicastInterfaceApplied` 全 true・エラー 0。
RX カウンタ: if26 VERIFIED（増分 13,200.7 MB 対アプリ 12,728 MB・×1.037 = TCP/IP
オーバーヘッド整合）。if18 RX は上記の一時的カウンタ破損で NOT_OBSERVABLE だった
（F.2 の公式ゲートで supersede）。

### F.4 H4 復元プローブ（DNS 初実行成功）と環境の根本原因

- **H4 DNS 復元プローブ PASS**（`accept-physical-nics.ps1 -ServerIp 192.168.0.53 -Runs 5
  -CheckTailscale -RestoreProbeDomain example.com ...` → `acceptance_20261222_162736.json`・exit 0）:
  Verdict PASS・AggregationRatioVsBest **1.922x**・Aggregate CoV 0.0204・Efficiency 0.963・
  **H4 全項目 true**（TcpReconnectOk / RoutesUnchanged（0.0.0.0/0 前後同一）/ DnsProbed /
  DnsOk）・送出検証 20/20 PASS。2026-12-18 upload PASS に含まれなかった DNS プローブが
  初実行成功（`-RestoreProbeDomain` 指定）。軽微な観察（判定への影響なし）: `DnsDetail` が
  空文字列 — `$_.IPToString`（メソッド）を `$_.IPAddressToString`（プロパティ）で呼ぶべき
  箇所の誤用と推測・**別 PR 修正を推奨**（本 issue の対象外）。
- **iperf3 受信側失敗の根本原因（再現実証済み）**: iperf3 サーバープロセスが継承した TMPDIR が
  エージェントセッション専用の `/tmp/multica-task-<id>`（セッション終了で harness が削除）を
 指しており、ストリーム作成時の `mkstemp` が ENOENT（`SERVER ERROR - unable to create a new
  stream`）→ 全 12 run 失敗。**リモート/ローカルの違いではなかった**。永続 TMPDIR
  （`$HOME/iperf3tmp`）+ IPv4 のみ再起動で解消 → 本ゲート PASS（再現性の注記として記録）。

### F.5 証跡の静的検証とツール既知問題（本付録はツールを修正しない）

- `validate-artifacts.ps1`: 42 ファイル中 40 PASS。**2 FAIL / 28 ERROR はすべて同一の偽陽性** —
  `scripts/lib/VelocixArtifactCheck.ps1` の `Get-ArtifactCsvColumns`（L185–191）が CSV の引用符を
  除去せずヘッダを split するため、`Export-Csv`（全フィールド引用符付き）出力の
  `velocix-verify_pernic_*.csv` 2 件で必須 14 列すべてを「missing」と誤報告（潜在バグ）。
  引用符対応の独立再パース（`Import-Csv`）で両ファイルの完全性を確認: 必須 14 列すべて存在・
  各 12 行のデータ・全行 `SendCheck=PASS`（`VALIDATION_NOTE.txt`）。**検証器の 1 行修正は後続
  別 PR**（本 issue は文書のみ・スクリプトの成功基準を変更しない）。
- 証跡一式: `velo10_iperf3_gate_PASS_20261222.zip`（67 エントリ: 判定 JSON×2 + 実行別生
  iperf3 JSON×36 + pernic/verify CSV×4 + smoke プローブ×4 + artifact-validation.json +
  README_FINAL.txt + VALIDATION_NOTE.txt）。試行履歴は既納 zip
  （`velo10_completion_gate_attempts_20261222.zip` / `velo10_download_iperf3_attempts_20261222.zip` /
  `velo10_iperf3_reprobe_20261222.zip`）。

### F.6 境界と残課題（混同しない）

- **本実施の範囲**: M1 download（§3）+ M1 正本 iperf3 経路（§4）+ H4 DNS プローブ +
  Tailscale 非干渉（CLI/正本両経路）— ただし M1 正本ゲート（9 条件）の判定は
  **PARTIAL**: T2b（MultiConn・条件4）・T7（スリープ復帰後）・30秒×5回反復 CoV
  （条件6）は未実施（F.2 — 差異と解除条件）。**G2 残項目（G2-b/c）・G3/WFP live・
  G1 署名・B1〜B8・§10 実スリープ発火・GUI/ケーブル/WPAD 依存サブケース・Tailscale 自体の
  停止/起動サイクルはすべて未実施/BLOCKED のまま**（§0.1・§9.6・付録B/C/D/E — 不変）。
- 結果は「**リンク合算の実証**」（LAN 内測定）であり「インターネット速度が倍になる」実証
  **ではない**（§4.1 — 上流 WAN は倍にならない）。
- 4.0〜4.7 Gbps 目標（`docs/REQUIREMENTS.md` §1）は**保証値ではない** — 今回実測
  （upload 4.746 / download 4.744 Gbps）は目標圏に到達した — もっともこれは保証ではなく、
  LAN 内実測の記録である。
- B7（Speedtest 形式）の定量ゲート依存（M1）は部分的に解消（M1 定量中核 PASS・
  9 条件は PARTIAL — F.2）— B7 本体は依然未実施（§9.6）。
- 受理時の明示的残制約（Codex-mac）: pktmon の管理者権限制限 + 検証器の引用符処理バグ（F.5）。

## 付録G: VELO-88 残存ゲートの実施試行と証跡レビュー（2026-12-23・Windows 11 実機・非管理者セッション）

> 実施は Windows 側の QA エージェント、本付録の作成と証跡レビューは Claude-mac。
> 証跡は issue VELO-88 の添付 5 ファイル（`preflight-all-live.json`、
> `longrun_{summary,samples,events,intervals}_20261223-202233.*`）。
> QA 側の文書コミット `ea8f702` は GitHub 認証エラーで push されておらず、内容を確認できていない。
> 本付録は添付証跡だけから書き起こした。
> **結論: 新たに PASS したゲートはない。帯域測定・管理者操作・ケーブル操作・スリープ操作は行っていない。**

### G.1 preflight（`-Scope All -ServerIp 192.168.0.53`・20:21 JST）

`NOT_READY`（exit 1）— PASS 14 / FAIL 2 / BLOCKED 4。

| 判定 | 項目 | 根拠 |
|---|---|---|
| FAIL | MultiConn シンク `:5301` | 接続拒否 |
| FAIL | 未署名 MSI | `VELOCIX-*-x64.msi` が見つからない |
| BLOCKED | NIC 候補の列挙 | NIC クエリが「アクセスは拒否されました」 |
| BLOCKED | 管理者権限（G2） | 非管理者セッション |
| BLOCKED | 管理者権限（B3/B5） | 同上 |
| BLOCKED | Tailscale の状態 | 検出できない |

PASS の読み方で注意が必要な項目:

- 「download 測定先 (multilan source)」の PASS は `:5201` への TCP 接続成功だけを示す。
  レビュー時に受信側 Mac で確認したところ、`:5201` と `:5202` で待ち受けていたのは iperf3 で、
  `multilan source` ではなかった（両プロセスとも preflight より前の 19:24 JST に起動）。**CLI 経路の download 測定の準備完了を意味しない。**

### G.2 サービス観測（`observe-longrun.ps1 -Attach`・30 秒・PID 7832）

ツール判定は `FAIL`: 3 サンプル中 IPC 成功 0 件、可用性 0 %。

- 3 件とも失敗理由は `Access to the path is denied`（パイプへの接続拒否）。プロセスは 3 回とも生存、
  working set は 55.9 MB。**サービス停止や異常の証拠ではなく、観測側が接続できなかった記録**である。
- summary の「Error 状態の未観測」「予期しない再起動なし」の `Pass: true` は、
  **IPC 成功サンプルが 0 件のため判定材料がない**（該当イベントが 0 件なら true になる）。健全性の根拠にしない。
- 製品のパイプ ACL は INTERACTIVE に ReadWrite を許可する（`IpcServer.CreatePipeSecurity`）ため、
  通常の対話ユーザーなら非管理者でも接続できる設計である。拒否の原因は**未確定**で、候補は次の 2 つ:
  1. 観測セッションのトークンに INTERACTIVE（`S-1-5-4`）がない。NIC クエリも拒否されたこととは整合する
     （2026-12-22 の付録F では、同じく非管理者で NIC カウンタを取得できていた）。
  2. インストール済みサービスが VELO-31 の ACL 修正より前のビルドである。
- 切り分け: 同じセッションで `whoami /groups | findstr S-1-5-4` を実行し、
  `(Get-CimInstance Win32_Service -Filter "Name='MultiLAN'").PathName` でバイナリの版を確認する。
- トークンを記録していないため、この拒否は G2-c（非対話・非管理者の拒否）の PASS 証拠にもならない。

### G.3 ゲート別の状態

| ゲート | 今回の判定 | 根拠 / 再開条件 |
|---|---|---|
| T2b（MultiConn） | **BLOCKED** | シンク `:5301` 不在 + NIC 列挙の拒否。受信側で `verify-bandwidth.ps1 -Sink -ListenPort 5301` を起動し、`Get-NetAdapter` が動くセッションで再開 |
| 30秒 × 5回 CoV（T1/T2/T1d/T2d） | **BLOCKED** | NIC 列挙の拒否。iperf3 `:5201` / `:5202` は待ち受けあり。平均・中央値・CoV は**測定値なし** |
| T7 / B8（スリープ復帰） | **BLOCKED** | 人によるスリープ→復帰の操作が必要 |
| G2 残項目（G2-b/c、イベントログ、アップグレード/アンインストール） | **BLOCKED** | 管理者セッション + MSI。G2-c は非対話の第二セッションも必要 |
| GUI 実機描画（G2-d の再確認） | **BLOCKED** | 今回の証跡なし。対話デスクトップセッションが必要（2026-12-19 の部分確認は付録B） |
| B1（5〜24 時間） | **BLOCKED** | IPC に接続できるセッションと連続した時間帯。30 秒観測は B1 の代替ではない |
| B2（NIC 抜き差し・再参加） | **BLOCKED** | 人によるケーブル操作 + IPC 接続 |
| B3 / B5（再起動・復旧 / 停止後の復元） | **BLOCKED** | 管理者権限 |
| B4（Tailscale 併存） | **BLOCKED** | Tailscale 状態と IPC を読めるセッション |
| B6（多数接続） | **BLOCKED** | IPC 接続 + 受信側シンク。**追補（VELO-301）: 受信側シンクと `multilan transfer` では判定できない。現行の手順・解除条件は §6.2** |
| B7（Speedtest 形式） | **BLOCKED** | M1 の残条件（T2b / T7 / 30秒×5回）に従属 |
| G1（署名） | **BLOCKED** | 署名証明書なし |
| G3（live WFP） | **BLOCKED** | 承認済みドライバー導入なし |

既存通信への影響、NIC 別カウンター、RTT/損失、CPU は今回**記録されていない**。

### G.4 静的検証

- 添付証跡の `validate-artifacts.ps1`: ERROR 0 / WARN 1（`preflight-all-live.json` は命名が §11.3 と異なり検査対象外）。
- 受入ツールのテスト 7 本（macOS・pwsh）: 全て合格、計 822 項目。QA 報告の Windows 実行は 872 項目 PASS だが、
  ログの添付がなく、差の 50 項目は確認できていない。
- QA が報告した CLI `list --json` の物理 2.5GbE 2 本の検出（Killer E3100G / USB）も、出力の添付がなく未確認。

## 付録H: VELO-91 非管理者観測の再試行と証跡レビュー（2026-12-24・Windows 11 実機・非管理者セッション）

> 実施は Codex-win（02:32〜02:36 JST）、本付録の作成とレビューは Claude-mac。
> Codex-win の文書コミット `b0ff790` は push されておらず、証跡ファイルも issue に添付されていない。
> 本付録は**実行ログ（コマンドと標準出力）から書き起こした**もので、証跡ファイルの原本は確認していない。
> **結論: 新たに PASS したゲートはない。帯域測定・管理者操作・ケーブル操作・スリープ操作は行っていない。**

### H.1 環境

- Windows 10.0.26300（Windows 11）、PowerShell 7.6.11、非管理者。
- サービス `MultiLAN` は Running（LocalService・自動開始・`C:\Program Files\VELOCIX\MultiLAN.Service.exe`）。
  PID 7832 は付録G と同じ。インストール済みバイナリの版は記録されていない。
- `multilan list --json`（インストール済み CLI・exit 0）: 物理候補 2 本。Killer E3100G（ifIndex 26）と
  USB Ethernet（ifIndex 18）、いずれも Up・2.5 Gbps・IPv4 あり。付録G.4 で未確認だった検出を実行ログで確認した。
  **候補の検出だけであり、帯域や分散の証拠ではない。**

### H.2 preflight

```powershell
pwsh -File scripts/preflight-acceptance.ps1 -Scope All -CliPath "C:\Program Files\VELOCIX\multilan.exe" -ReportPath artifacts/preflight-velo91-final.json
```

`NOT_READY`（exit 1）— PASS 11 / FAIL 2 / BLOCKED 5。同日の 3 回目の値で、1 回目は 6 / 7 / 5、2 回目は 10 / 3 / 5。
差は CLI パスの指定と成果物ディレクトリの作成によるもので、ゲートの前提条件が改善したわけではない。

| 判定 | 項目 | 根拠 |
|---|---|---|
| FAIL | 測定先アドレス | `-ServerIp` を指定せずに実行した（**実施側の指定漏れ**） |
| FAIL | 未署名 MSI | `VELOCIX-*-x64.msi` が見つからない |
| BLOCKED | NIC 候補の列挙 | NIC クエリが「アクセスは拒否されました」 |
| BLOCKED | 測定先への到達性 | 測定先の指定がないため probe 未実行 |
| BLOCKED | 管理者権限（G2） | 非管理者セッション |
| BLOCKED | 管理者権限（B3/B5） | 同上 |
| BLOCKED | Tailscale の状態 | `tailscale status` が tailscaled のパイプで Access is denied |

付録G では `-ServerIp 192.168.0.53` を指定していたため、PASS / FAIL の件数は比較できない。

### H.3 サービス観測

```powershell
pwsh -File scripts/observe-longrun.ps1 -Attach -ServicePid 7832 -DurationSec 35 -SampleIntervalSec 5 -OutputDir artifacts/longrun-velo91
```

ツール判定は `FAIL`（exit 1）: 7 サンプル中 IPC 成功 0 件、可用性 0 %、gap 1 件（最長 30 秒）。

- プロセスの working set は 57.2〜57.3 MB で取得できた。**サービス異常の証拠ではなく、観測側が接続できなかった記録**である。
- 「Error 状態の未観測」「予期しない再起動なし」の PASS は、付録G.2 と同じく IPC 成功 0 件では判定材料がない。
- 接続失敗の理由（`ipcError`）は実行ログに出ておらず、samples JSONL の確認が必要。
- 付録G.2 の切り分け（トークンの INTERACTIVE の有無、バイナリの版）は今回も行われていない。**原因は未確定のまま**。
  `Get-CimInstance Win32_Service` も拒否されたため、版は `(Get-Item '<exe>').VersionInfo` で確認する。
- `validate-artifacts.ps1`: 4 ファイル、ERROR 0 / WARN 0（exit 0）。証跡の整合性だけを示す。

### H.4 ゲート別の状態

> 下表は 2026-12-24 時点の判定。30秒 × 5回 CoV だけは 2026-12-31 の追試で実施した（H.6）。他の行は変わらない。

受信側 Mac（`192.168.0.53`・承認済み）は使用可能である。レビュー時（02:47 JST 頃）に iperf3 が `:5201` / `:5202` で
待ち受けており、起動は 12-23 19:24 JST なので今回の実施中も稼働していた。不足しているのは `:5301` のシンクだけである。

| ゲート | 今回の判定 | ブロッカー | 解除条件 |
|---|---|---|---|
| T2b（MultiConn） | **BLOCKED** | NIC 列挙の拒否 + シンク `:5301` 不在 | `Get-NetAdapter` が動く非管理者の対話セッション + 受信側で `verify-bandwidth.ps1 -Sink -ListenPort 5301` |
| 30秒 × 5回 CoV（T1/T2/T1d/T2d） | **BLOCKED** | NIC 列挙の拒否（正本スクリプトが `Get-NetAdapter` に依存） | 同セッションで `-ServerIp 192.168.0.53 -ServerPort 5201 -Mode Both -DurationSec 30 -Runs 5`、続けて `-Reverse`。シンクは不要。**追補: 2026-12-31 に両方向で実施済み（H.6）** |
| B2（NIC 抜き差し） | **BLOCKED** | IPC 接続不可 + ケーブル操作者なし | IPC に接続できるセッション + 人による各 NIC 3〜5 回の抜き差し |
| B4（Tailscale 併存） | **BLOCKED** | IPC 接続不可 + Tailscale 状態の読み取り拒否 | 両方を読める対話セッション + `multilan transfer` の送信先シンク |
| B6（多数接続） | **BLOCKED** | IPC 接続不可 + シンク不在 | IPC に接続できるセッション + 受信側シンクへ `multilan transfer --connections 100`。**追補（VELO-301）: 受信側シンクと `multilan transfer` では判定できない。現行の手順・解除条件は §6.2** |
| B8 / T7（スリープ復帰） | **BLOCKED** | IPC 接続不可 + スリープ操作者なし | IPC に接続できるセッション + 人によるスリープ→復帰 |

B1 / B3 / B5 / B7、G1、G2、G3 は対象外または管理者権限が必要なため、状態は付録G.3 から変わらない。

### H.5 所見: `sink` / `source` の `--help` が待ち受けを開始する（未修正）

- 実施中の `multilan source --help` は、ヘルプを表示せず `0.0.0.0:5201` で待ち受けを開始した。
  コマンドは約 14 秒で終了し、直後の確認で `multilan` プロセスは残っていなかった。ネットワーク設定の変更は記録されていない。
- macOS でも main `5aba198` で再現した（`source --port 45999 --help` が `*:45999` で待ち受け。確認後に停止）。
- 原因: `src/MultiLAN.Cli/Program.cs` の `Main` は先頭の引数だけで `--help` を判定し、`CmdSink` / `CmdSource` は
  余分なオプションを無視する。既定の bind が全インターフェースのため、意図せず LAN に公開される。
- 最小修正案: `Main` でサブコマンドの振り分け前に `--help` / `-h` を検査し、使用方法を表示して 0 を返す。
  修正は別 Issue の判断とする。それまでヘルプは `multilan --help` で確認する。

### H.6 追試: M1 正本 iperf3 経路の 30秒 × 5回（2026-12-31 JST・非昇格・Claude-win）

> **結論: upload / download とも定量中核 4 項目は PASS。M1 全体は T2b と T7 が未実施のため PARTIAL。**
> 結果は LAN 内の受信機に対するリンク合算の実証で、インターネット速度が倍になる実証ではない。

**環境**: H.1 と同じ Windows 機（10.0.26300）。候補はイーサネット 2（Killer E3100G・ifIndex 26・`192.168.0.152`）と
イーサネット 8（USB Ethernet・ifIndex 19・`192.168.0.105`）、いずれも Up・2.5 Gbps。USB 側の ifIndex は H.1 の 18 から
変わっている。受信側は承認済み Mac `192.168.0.53` の iperf3 `:5201` / `:5202`。Windows 側の iperf3 は 3.22.1。
昇格、設定変更、インストールは行っていない。

**測定**（対象 `13d21e0fb5e6`・upload 02:14〜02:23、download 02:23〜02:32）:

```powershell
pwsh -NoProfile -File scripts/verify-bandwidth.ps1 -ServerIp 192.168.0.53 -ServerPort 5201 -Mode Both -ParallelStreams 4 -DurationSec 30 -Runs 5 -OutputDir <証跡先>\upload
pwsh -NoProfile -File scripts/verify-bandwidth.ps1 -ServerIp 192.168.0.53 -ServerPort 5201 -Mode Both -Reverse -ParallelStreams 4 -DurationSec 30 -Runs 5 -OutputDir <証跡先>\download
```

| 方向 | 区分 | 反復 | 平均 Gbps | 最小〜最大 Gbps | CoV |
|---|---|---|---|---|---|
| upload | 単独 ifIndex 26 | 5/5 | 2.373 | 2.373〜2.373 | 0.00003 |
| upload | 単独 ifIndex 19 | 5/5 | 2.373 | 2.372〜2.374 | 0.0003 |
| upload | **合算** | 5/5 | **4.731** | 4.671〜4.746 | 0.0070 |
| download | 単独 ifIndex 26 | 5/5 | 2.373 | 2.371〜2.373 | 0.0005 |
| download | 単独 ifIndex 19 | 5/5 | 2.361 | 2.329〜2.370 | 0.0077 |
| download | **合算** | 5/5 | **4.742** | 4.740〜4.742 | 0.0002 |

- **判定**: 両方向とも `Gate.Verdict=PASS`、`Acceptance.Verdict=PARTIAL`（T2b / T7 が `NOT_EXECUTED`、反復は充足）。
  最速単独 NIC 比は upload 1.993x、download 1.998x（基準 1.8x 以上）。
- **測定回数**: 各方向で単独 10 回と合算 5 回、計 30 回。合算は NIC ごとに iperf3 を起動するため、生 JSON は 40 件。
- **NIC カウンタ**: 各方向 PASS 20 / FAIL 0 / NOT_OBSERVABLE 0。カウンタ増分 ÷ アプリ転送量は下表（基準 0.9 以上）。
  カウンタは iperf3 の集計から除かれる最初の 3 秒とヘッダーも含むため、1 を超える。単独測定中の対象外 NIC の増分は
  最大 3.79 MB（有効閾値は約 42 MB）。

| 方向 | ifIndex 26（`NetAdapterStatistics`） | ifIndex 19（`PerfCounterRaw`） |
|---|---|---|
| upload | 1.100〜1.104 | 1.139〜1.143 |
| download | 1.141〜1.142 | 1.139〜1.141 |

- **再送**: download は送信側（Mac）の値で iperf3 1 回あたり 2,014〜5,439。upload は iperf3 の JSON に値がなく欠測で、0 ではない。

**測定前の確認（何が何を確認したか）**:

| 確認 | 結果 | 範囲 |
|---|---|---|
| `verify-bandwidth.ps1 -ListOnly` | exit 0・候補 2 本 | **NIC の列挙だけ**。TCP ポートへは接続しない |
| 測定スクリプト自身の接続確認 | `:5201` / `:5202` へ接続でき、全測定が完了 | 到達性の証跡はこれによる。測定前に別途行った TCP 接続も成功したが、出力は証跡に含まれない |
| preflight（`13d21e0fb5e6`・M1-iperf3） | `NOT_READY` / exit 1（PASS 6 / FAIL 1 / BLOCKED 1） | FAIL は T2b 用シンク `:5301` の不在。BLOCKED は候補 NIC が 2 本以上のとき起きる `op_Addition` エラーで、アクセス拒否ではない |

preflight は `NOT_READY` のまま測定した。NIC の条件は `-ListOnly` で確認でき、`:5301` はこの測定で使わないためである。

**検査と独立再計算（別の確認）**:

- `validate-artifacts.ps1`: 47 ファイル、ERROR 0 / WARN 42（exit 0）。WARN はすべて `UNKNOWN_ARTIFACT` で、
  iperf3 生 JSON 40 件と集計 CSV 2 件は形式が未対応のため**中身を検査していない**。
- 独立レビュー（Qwen4-macbook）が生 JSON 40 件から平均・合算比・CoV を再計算し、上の表と一致した。検査器の WARN が
  解消したわけではない。集計 CSV 2 件を個別に照合したかは、レビューの記載からは確定できない。
- upload のカウンタ比は、レビューの記載（1.104 / 1.142〜1.143）より下限が低い。上の表は合算 1 回目を含む全 10 回の範囲。

**preflight の追試**（03:32 JST・対象 `c79604c5eea1`・非昇格。測定の再実行ではない）:

```powershell
pwsh -NoProfile -File scripts/preflight-acceptance.ps1 -Scope M1-iperf3 -ServerIp 192.168.0.53 -ServerPort 5201 -Mode Both -SkipReachability -ArtifactRoot <証跡先> -ReportPath <証跡先>\preflight-m1-iperf3.json
```

`PARTIALLY_EVALUATED` / exit 2（PASS 6 / FAIL 0 / BLOCKED 3）。NIC 候補 2 本を列挙して PASS となり、`op_Addition` は
VELO-274（PR #205）の修正後に再発しなかった。BLOCKED の 3 件（`:5201` / `:5202` / `:5301`）は `-SkipReachability` で
**確認しなかった**もので、到達できたとも、できなかったとも言えない。この JSON 1 件の成果物検査は ERROR 0 / WARN 0。

**証跡**（issue VELO-91 の添付）:

| ファイル | 添付 ID | SHA-256 |
|---|---|---|
| `velo91-h4-evidence-20261231.zip`（測定一式・元の preflight・検査結果） | `01a2c803-5b32-7d24-89e7-95281767c483` | `9075d9035d3fbd050486066e96a83211fc7403927da72d2691fe90f88f89e5d8` |
| `velo91-preflight-recheck-c79604c.zip`（preflight 追試） | `01a2c83a-b42a-7688-8284-bd3e4f027440` | `23e973a25bff4ffc36ad744c3ddd34a4aa38e1c1fefe6a245d16a70525beed5a` |

出典コメント: 測定結果 `01a2c803-5b49-7b20-a4e8-8cb1946a3a37`、独立レビュー `01a2c834-7442-71dc-8d1f-4a2d594de863`、
訂正と preflight 追試 `01a2c83a-b43f-7d1f-8883-eae6ee77ac18`。

**残り**: T2b（受信側で `:5301` のシンクが必要）と T7（人によるスリープ→復帰が必要）。解除条件は付録F.2。
