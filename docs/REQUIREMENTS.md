# VELOCIX 要求仕様（Requirements Specification）

復元: Qwen4-mac (Multica) / 2026-12-21 (VELO-73)
根拠: issue VELO-2「MultiLAN Accelerator for Windows 開発指示書の理解とPhase 0/1実装」の指示書本文（2026-12-16）
　　　＋ 既存リポジトリ文書（`docs/ROADMAP.md` / `docs/VALIDATION_PLAN.md` / `docs/ARCHITECTURE.md` / `docs/adr/` / `README.md`）

## 0. 位置づけと由来（必読）

- 復元前の dangling 参照は VELOCIX のプロジェクト説明内（「詳細な要求仕様は
  docs/REQUIREMENTS.md を参照すること」）のみだった — runbook / ROADMAP は本ファイルを参照せず
  別の文書を正本として列挙しており、リポジトリ内の言及 3 件（`DEVELOPMENT_STATUS.md` VELO-71 節
  ×2・`docs/adr/0009` 対応表 ×1）はすべてその不在の記録である。このファイルは **VELO-73 まで
  リポジトリに実在しなかった**（git 履歴でも任意のパス名で追加されたことがないことを確認 —
  VELO-45 / VELO-71 監査と同じ指摘）。VELO-2 指示書の予定リポジトリ構成には含まれていたが、
  一度も作成されなかった。
- 本文書は 2026-12-21（VELO-73）に、**VELO-2 指示書（issue 本文）と既存リポジトリ文書の事実だけ**
  から復元した必要最小限の仕様書である。**VELO-2 指示書の原文と食い違う場合は指示書原文を優先する。**
  指示書原文の正本は Multica の issue VELO-2 の description にある。
- 本文書は**要求仕様であり、状況報告書ではない**。本文書自身は受入・検証状態について**独自判定・
  主張を一切行わない**。§8「要求 ↔ 現行状況の対応」も本文書による独自判定ではなく、**既存の SSOT
  のスナップショット**にすぎない: 状態の正本は `docs/ACCEPTANCE_RUNBOOK.md` §0.1 ＋
  `DEVELOPMENT_STATUS.md`「実機受入ゲート — 未検証項目の状態」＋ 付録B/C/D であり、§8 はその
  スナップショットを参照するポインタとしてのみ扱う（正本が常に優先）。
- 領域別の正本文書（本文書の代替ではない）:

| 内容 | 正本 |
|---|---|
| マイルストーン M0〜M8 とゲート（次へ進む条件） | `docs/ROADMAP.md` |
| M1 定量ゲート（9 条件）・テストマトリクス T1〜T7 | `docs/VALIDATION_PLAN.md` §3.2/§3.3 |
| 設計・コンポーネント構成・設計原則 | `docs/ARCHITECTURE.md` ＋ `docs/adr/`（0001〜0017） |
| 主機能（ブラウザ・一般通信向けローカルプロキシ）の範囲と受入 | `docs/BROWSER_PROXY.md` |
| Service/インストーラーのゲート G1〜G4 定義 | `docs/RELEASE_AND_INSTALL.md` §3/§8/§10 |
| ビルド・実機受入手順（§7 サービス登録 / §9 物理 NIC / §11 長時間） | `docs/BUILD_GUIDE.md` |
| 残存 Windows 実機ゲートの実行手順と状態 | `docs/ACCEPTANCE_RUNBOOK.md` |
| 技術選定の決定記録（.NET 10、ユーザーモード分散、Adaptive の位置づけ等） | `docs/adr/0001`〜`0016` |

## 1. 目的と制約（指示書より）

- Windows 11 x64 上で、同一ルーターに接続された**複数の物理ネットワークアダプターを同時利用**し、
  通信を異なる物理 NIC へ**接続単位で分散**して実効スループットを向上させるネイティブ Windows
  アプリケーションを作る。単なる監視ツールや優先 NIC 切替ツールではない。
- 複数接続（Webブラウザー、ゲームランチャー、ダウンロードツールなど）を分散する。
  **単一 TCP 接続を複数 LAN へ分割することは必須としない。**
- **外部 VPN サーバーやルーター側 LACP を必要としない方式を優先**する。異なるメーカー、
  3 本以上の有線 LAN、1/2.5/5/10GbE 混在に対応する。
- Windows 通常通信に悪影響を与えない。**回線・ルーター・通信先の性能を超えられないこと**を明示する。
- 実効スループット目標（十分な上流帯域下・**保証値ではない**）:

| 物理構成 | 実効目標 |
|---|---|
| 2.5Gbps × 1 | 2.2〜2.4Gbps |
| 2.5Gbps × 2 | 4.0〜4.7Gbps |
| 5Gbps × 2 | 8.0〜9.4Gbps |
| 10Gbps × 2 | 16〜18.8Gbps |

- 最終目標は 2.5Gbps×2 で実効 4.0Gbps 以上（理想 4.5〜4.7Gbps）。**この目標の実機検証は
  未完了である（§8 参照）— 本文書の記載によって達成扱いにしてはならない。**

## 2. 対象環境と動的検出（指示書より）

- 想定環境: ASRock X670E Taichi / NVIDIA RTX 5090・5060 Ti / Killer E3100G 2.5GbE /
  USB Ethernet 2.5Gbps / Killer Wi-Fi 6E AX1675x / TP-Link Archer BE900 / Tailscale 導入済みの
  Windows 11 x64。
- **NIC名・IPアドレス・インターフェース番号などはハードコードせず動的検出する。**
- 取得項目: アダプター名・デバイス名・InterfaceIndex/GUID/LUID、MAC、IPv4/IPv6、サブネット、
  ゲートウェイ、DNS、リンク速度、状態、メトリック、送受信バイト/パケット、エラー/ドロップ、MTU、
  物理/仮想、USB/PCIe 接続。IP や InterfaceIndex 変更を検出して状態を更新する。
- 仮想アダプターは既定で除外する: Tailscale、TAP-Windows、WireGuard、Hyper-V、WSL、VMware、
  VirtualBox、Docker、Bluetooth PAN、Loopback、その他 VPN。Wi-Fi は任意利用とする。

## 3. 経路制御と負荷分散（指示書より・採用済み調整あり）

- NIC 指定送出: `setsockopt`、`IP_UNICAST_IF`、`IPV6_UNICAST_IF`、`bind`、`connect`、`ConnectEx`、
  `GetAdaptersAddresses`、`GetIfEntry2`、`GetBestRoute2`、`GetIpForwardTable2`、
  `NotifyIpInterfaceChange`、`NotifyUnicastIpAddressChange` を調査・適用する。
- 同一サブネット/同一ゲートウェイ/異なるローカル IP、意図した送受信 NIC、ARP、IPv6 Neighbor
  Discovery、ルーティング、バイトオーダーを検証する。**bind だけで経路を保証せず、NIC カウンタと
  パケットキャプチャで確認する。グローバルルーティング変更は極力避ける。**
- 負荷分散は Round Robin / Weighted Round Robin / Least Connections / Adaptive Bandwidth
  Balancing を選択可能にする。既存 TCP は原則同一 NIC に固定する（確立済みフローの不移動）。
- **調整の記録**: 指示書は既定を Adaptive としたが、ROADMAP Rev 2 の独立レビュー（Claude）と
  Codex 指示で「M1〜M2 の既定は決定論的方式（Least Connections）、Adaptive は opt-in」に変更
  （`docs/ROADMAP.md` M2 節・`docs/adr/0007-adaptive-bandwidth-balancing.md` 決定 7）。

## 4. 機能要件（指示書より・実装の現在地は README/ARCHITECTURE）

- **通信エンジン**: Winsock/IOCP、NIC 指定 TCP、IPv4/IPv6、接続単位の負荷分散、バッファ、統計、
  タイムアウト、キャンセル契約（`docs/adr/0003`）。
- **プロキシ**: HTTP CONNECT、SOCKS5、TCP 中継、接続ごとの NIC 指定、タイムアウト、ループ防止。
  **TLS 復号・中間者証明書は行わない**（`docs/adr/0005`/`0006`/`0010`）。
- **主機能の定義（進化の記録）**: 指示書では WFP 透過制御後にアプリ別設定で有効化する想定だったが、
  現在の主機能は「明示設定したアプリのみが対象のローカルプロキシ（ブラウザ・一般通信向け）」であり、
  WFP なしでユーザーモード段階として提供する（`README.md`・`docs/BROWSER_PROXY.md`・
  `docs/adr/0010`/`0012`）。
- **ベンチマーク**: NIC単独/全NIC/自動分散、ダウンロード/アップロード/双方向、RTT、長時間安定性を
  測定。接続数 1/2/4/8/16/32/64、時間 10秒/30秒/60秒/5分を設定可能にする。測定先は**許可された
  HTTP または iperf3 サーバー**とし、第三者 Speedtest の規約に反する自動大量通信はしない
  （Ookla は公式アプリ/ブラウザー版で実機テスト）。NIC別/合計/最大/平均速度、RTT、損失、CPU、
  メモリ、再送、失敗数をアプリケーション転送量から計算し CSV/JSON へ出力する。
  **リンク速度の単純加算や仮想 NIC の二重計上はしない。**
- **GUI**: Windows 11 向け C#/WPF。ダーク/ライト、高 DPI、多画面、ウルトラワイド、
  日本語/英語に対応。ダッシュボードには有効状態、物理 LAN 数、**リンク帯域と実測速度の区別**、
  速度、接続数、分散モード、グラフ、Service 状態、CPU/メモリを表示する。アダプター画面、
  30秒〜24時間のリアルタイムグラフ（1秒既定・変更可能）、アプリ別の自動/特定 NIC/除外/Windows
  標準設定、ミニモニター（常に最前面・透過・クリック透過・復元）を実装する。
- **Windows Service**: 自動起動、監視、フェイルオーバー、Named Pipe、設定管理、スリープ復帰、
  USB NIC 追加削除、異常復旧。異常 NIC は新規接続を正常 NIC へ振り分け、復旧後にヘルスチェックして
  再参加させる（`docs/adr/0008`/`0015`/`0016`）。既存 TCP 切断の可能性を考慮する。
- **WFP（後続フェーズ）**: ユーザーモードプロキシで帯域向上を実証した後に着手する。対象アプリの
  新規 TCP 接続を判定し、必要時に Loopback プロキシへリダイレクトして元の宛先を保持する。
  自身のプロキシ除外・ループ防止・IPv4/IPv6・VPN 除外・障害時バイパスを実装する。TCP 優先、
  UDP/QUIC は別フェーズ（`docs/adr/0009`/`0012`/`0013`/`0014`）。**未対応プロトコルは遮断せず
  通常通信へ戻す。**

## 5. VPN 共存・セキュリティ要件（指示書より）

- Tailscale、VPN、ローカル/NAS/SMB/RDP、DHCP、ARP、IPv6 ND、マルチキャスト、ブロードキャスト、
  Loopback、リンクローカルは既定除外する。固定 IP 範囲だけでなく実ルート、ネットワーク
  コンパートメント、NIC 情報を使う。
- VPN キルスイッチやセキュリティポリシーを迂回しない。経路判断不能なら適用しない。
- Loopback 限定プロキシ、Named Pipe ACL、最小権限、TLS 非復号、資格情報非保存、
  **Defender/Firewall/Secure Boot/メモリ整合性を無効化しない**ことを守る。
- ドライバーは正式署名要件に従い、署名なしの場合はユーザーモード版を独立動作させ、
  ドライバー版は開発 VM までとする（`docs/RELEASE_AND_INSTALL.md` ゲート G1）。
- 起動時 Service、ログイン時 GUI、トレイ常駐、緊急停止、プロキシ停止時の設定復元を実装する。

## 6. テストと成功条件（指示書より）

- テスト対象: LAN 1本/2本/3本以上、同一/異なるメーカー、USB/オンボード、同一/異なるゲートウェイ、
  同一/異なるサブネット、IPv4/IPv6/混在、Tailscale/VPN、切断・取り外し、スリープ復帰、再起動、
  異常終了。
- 実機検証アプリ: Chrome、Edge、Ookla Speedtest、Steam、curl、PowerShell、Tailscale、
  Windows ファイル共有。**未検証は未検証と明示し、成功扱いにしない。**
- 最低限の成功条件: 物理 NIC 検出、NIC 指定の独立 TCP、複数 NIC 同時通信、両 NIC の実送受信確認、
  単独 NIC を超える再現可能な合計スループット、Tailscale 非干渉、停止後の正常復元。
- 定量判定は `docs/VALIDATION_PLAN.md`（M1 ゲート 9 条件・T1〜T7、5 回反復・CoV・NIC カウンタ
  による送出検証）が正本。同一条件で複数回測定し平均・中央値・ばらつきを比較する。
  **GUI 表示だけで成功と判断しない。**
- モックと実測を区別する。TODO だけを残して実装済みとしない。

## 7. プロセス要件（指示書より）

- 実装ごとにビルドし、テストを追加・実行し、エラーの根本原因を調査する。
- フェーズごとに Git コミットを作成し、`DEVELOPMENT_STATUS.md` を更新する。
- **管理者権限、ドライバー導入、既存ネットワーク設定変更は承認を得る。**
- Windows 実機がない場合は必要な実機検証を明示し、実行可能な検証スクリプトを作成する。
- 技術構成の基準: C#/WPF、サポート期間内の .NET LTS、MVVM、C++20 以降、Winsock2、IOCP、
  Windows IP Helper API、WFP、Windows Service、Named Pipe、WDK、JSON、構造化ログとローテーション、
  MSBuild/CMake、xUnit/GoogleTest、WiX Toolset。採用バージョンは最新安定版と公式ドキュメントで
  確認して決定し、代替ライブラリは ADR に理由を記録する（実績: .NET 10 — `docs/adr/0001`）。
- フェーズ構成（Phase 0〜8）は `docs/ROADMAP.md` の Milestone M0〜M8 に対応づけて管理する。

## 8. 要求 ↔ 現行状況の対応（スナップショット・記載日は各行に従う・正本は runbook）

**この節は参照ポインタであり、状態の正本ではない。** 最新状態は必ず
`docs/ACCEPTANCE_RUNBOOK.md` §0.1 と `DEVELOPMENT_STATUS.md`「実機受入ゲート」節・付録B/C/D/E/F を
参照すること（このスナップショットは正本より劣後する — 陳腐化しうる）。

| 要求領域 | 現行状況（記載日は各行に従う・runbook §0.1 と整合） |
|---|---|
| 物理 NIC 検出・NIC 指定 TCP・CLI 計測（§2/§3） | コードレベル実装済み。upload 方向の CLI 受入ゲートは **PASS**（2026-12-18・VELO-10/26・合算比 1.967x/2.00x — upload 記録の範囲は CLI 受入経路） |
| 帯域合算の正本定量ゲート（M1・§6） | **PARTIAL（2026-12-22 に実施・定量中核 PASS — VELO-10・runbook 付録F・30秒×5回反復は 2026-12-31 に両方向で実施済み（定量中核 PASS）— 付録H.6）** — 正本 `verify-bandwidth.ps1` upload 4.746 Gbps・2.000x / download 4.744 Gbps・1.999x（2026-12-22・15秒×3回）、30秒×5回 upload 4.731 Gbps・1.993x・CoV 0.0070 / download 4.742 Gbps・1.998x・CoV 0.0002（2026-12-31・NIC カウンタ PASS 20/FAIL 0）— 両方向 `Verdict=PASS`・pktmon は非管理者で NOT_OBSERVABLE → フォールバック受理 — ただし **T2b（MultiConn）・T7（スリープ復帰後）は未実施（9 条件は未充足・付録F.2）**。4.0〜4.7Gbps 目標圏への到達は LAN 内実測の記録であって保証値ではない |
| ブラウザ・一般通信向けプロキシ（主機能・§4） | Windows 実機で Chrome/Edge の 2 NIC 分散を NIC カウンターで確認済み。**合計帯域の向上は未検証**。残受入項目は PARTIAL/BLOCKED（runbook §0.1/§5） |
| GUI（§4） | コードレベルで**部分実装**（NIC 別/合計の実測速度と グラフは VELO-99、24時間表示・更新間隔の変更・サービスの CPU/メモリ表示・アプリ別設定・ミニモニターは VELO-103 で追加）。**Windows 実機での実行・描画は部分検証済み**（2026-12-25 実機観測・VELO-112（`641ebca`）＋同日の DPI 修正再確認（`ed287ec`・記録は issue VELO-103）: 基本描画・高 DPI・テーマ（ダーク/ライト・日英）・複数モニターへの配置・トレイ・ミニモニターの基本動作（最前面/不透明度/クリック透過/位置の保存と復元）・更新間隔の境界入力・24 時間範囲の描画と平均注記・欠測/サービス再起動時の表示・アプリ別設定の追加/変更/削除と同意フロー・アイドル時の CPU/メモリ値は PASS。ミニモニターが DPI の異なるモニターで欠ける不具合は FAIL → `ed287ec` で修正し、同日の再確認（移動/再起動後復元/初期化/境界ドロップ）は PASS）。**更新周期は VELO-257 で計測済み（2026-12-30・WPF Release + G2 モック — 既定 1 秒の定常中央値 1010.866 ms / 変更後 0.5 秒の 513.262 ms・欠測 0 — runbook §2.7）。負荷時の CPU/メモリは VELO-263 で隔離した製品サービスホスト＋合成負荷により観測済み（製品の `MultiLANServiceHost` をテストハーネスから起動し WPF を名前付きパイプで照合・非昇格・SCM 登録済み `LocalService` は不使用 — CPU 表示は IPC 値と 19/19 件一致・メモリ表示は IPC 値と 20/20 件一致（単位 `MB`）だが IPC のワーキングセットは外部 Win32 計測（同一 PID）と 19/20 件で 1,560–1,592 KiB 大きく照合幅 1 MiB を外れ、残り 1 件は −176 KiB で照合幅内 — 原因は VELO-281 で再現・修正した計測方法の問題（サービスが値を読むときの一時バッファーが自分の値に含まれる）と推定 — 当時のバッファーサイズは未記録・物理 NIC 帯域負荷ではない）。24 時間範囲は VELO-265（合成スナップショットの描画性能）と VELO-266（短時間の壁時計スモーク）を記録済み。実時間 24 時間の連続表示は VELO-284 で完了済み（2026-12-31～2027-01-01・合成 IPC（G2 モック）での WPF 描画に限る観測 — `completed`・表示時間 86,400.02 秒 / 実経過 86,401.11 秒・有効更新 85,468 回・最大更新空白 3.57 秒 — runbook §2.8。実サービスでの B1・物理 NIC 負荷・G2 全体の証跡ではない）。未実施: `LocalService` でのアプリ別設定の保存と `config` の ACL（管理者権限要）・モニターの物理的な取り外し・物理 NIC 帯域負荷下での CPU/メモリ**。**アプリ別設定は保存のみで、通信への適用は未実装**（WFP・G3 が前提 — 適用経路の実機検証は G3 以降）。詳細は `docs/ACCEPTANCE_RUNBOOK.md` §0.1 の VELO-103 行 |
| Windows Service（§4/§5） | コードレベル実装済み。G2 は **PARTIAL**（インストール/サービス開始/GUI接続を確認・G2-b/c 等未実施 — runbook §2/付録B） |
| WFP 透過リダイレクト（§4） | 設計境界 + コードレベル実装済み・live 未検証。**G3 は未着手**（G1+M1 前提 — `docs/adr/0012`） |
| UDP/QUIC（§4） | **ユーザーモード UDP はコードレベル実装済み**（VELO-51/52・`docs/adr/0013` UDP フロー NIC 固定 seam / `docs/adr/0014` フロー単位 NIC 分散 + ユーザーモード UDP relay・CLI `relay-udp`・ループバック/契約テスト合格）。`IP_UNICAST_IF`(UDP) の egress 実効性（IPv6 NIC 固定を含む）と帯域合算は**実機未検証**（VELO-10 ゲートへ委任 — `docs/adr/0009` U1）。**QUIC は非実装 — 非採用維持**（`docs/adr/0009` 決定 2）。QUIC spike / WFP 由来 UDP relay は後続（未実装） |
| 長時間運転・スリープ復帰・NIC 抜き差し等（§6） | B1〜B8・電源復帰実機検証は**すべて未実施**（runbook §6/§9/§10） |
| リリース（署名・MSI・マニュアル）（§5/§7） | MSI パッケージング + 静的検査は CI レベルで実施済み。**G1 コード署名未着手・実機インストール検証は PARTIAL** |

> **更新（VELO-80・2026-12-22）**: 上表の UDP/QUIC 行を現行実装と正本文書
> （`README.md`「設計と開発状況」/ `DEVELOPMENT_STATUS.md` Phase 6 /
> `docs/adr/0009`/`0013`/`0014`）に整合 — UDP seam/relay のコードレベル実装と
> 実機未検証（egress・帯域・IPv6 NIC 固定）、QUIC 非採用の境界を明示した。
> 他の行の状況と Windows 実機ゲート（M1 / G1〜G3 / WFP / 署名 / ネットワーク設定）は変更しない。

> **更新（VELO-82・2026-12-22・2026-12-23 レビュー後是正）**: 上表の M1 行を VELO-10 の
> 2026-12-22 実機証跡（runbook **付録F** — upload/download 両方向 `Verdict=PASS`・
> 定量中核。9 条件は PARTIAL: T2b/T7/30秒×5回未実施 — 付録F.2/F.6）に整合。
> 他の行の状況は変更しない（G2 PARTIAL・G1/G3 未着手・B1〜B8 未実施・GUI 未検証はそのまま）。
> この節はスナップショットである性質は変えない — 正本は runbook §0.1。

> **更新（VELO-93・2026-12-24・tooling のみ — ゲート状態は変更なし）**: M1 行の
> **状況は変更しない**（T2b/T7/30秒×5回反復 CoV は実機でなお未実施・9 条件 PARTIAL のまま）。
> 解除条件 (a)(b)(c)（付録F.2）に対応する**機械判定 tooling** を実装した:
> `verify-bandwidth.ps1` の `Acceptance` ブロック（T2b / T7 / 反復充足 — 未実施を
> PASS にしない）、T7 証跡スキーマ（`-T7EvidenceFile`）、`validate-artifacts.ps1` の
> 偽 PASS 検出 + M1 受入構成チェック（runbook §4.2/§4.4/§11.2）。実機での再実施と
> 独立レビュー（runbook §7.5）が解除の経路として残る。

> **更新（VELO-209・2026-12-28）**: 上表の GUI 行を Windows 実機の受入記録に整合 —
> 「Windows 実機での実行・描画品質は未検証」を「部分検証済み」＋残項目の明示に更新
> （証跡: 2026-12-25 の実機観測 — VELO-112（`641ebca` の GUI 受入）と同日の DPI 修正
> 再確認（`ed287ec`・記録は issue VELO-103）— `docs/ACCEPTANCE_RUNBOOK.md` §0.1 の
> VELO-103 行・`DEVELOPMENT_STATUS.md` VELO-103 節）。確認済み範囲（基本描画・高 DPI・
> テーマ・トレイ・ミニモニターの基本動作・更新間隔の境界入力・24 時間範囲の描画・
> アプリ別設定の同意フロー等 PASS・ミニモニターの DPI 不具合は修正後同日再確認 PASS）と
> 残項目（`LocalService` での保存と `config` の ACL・モニターの物理的な取り外し・24 時間の
> 連続表示・負荷時の CPU 値・実際の更新周期は未計測）を分離して明記した。アプリ別設定は
> 保存のみで通信への適用は未実装のまま（WFP・G3 が前提 — 適用経路の実機検証は G3 以降）。
> 補足（軽微な既知の点 — `DEVELOPMENT_STATUS.md` VELO-103 節）: モニター境界をまたいで
> 保存したミニモニターの位置は復元時に少しずれることがある（内容は欠けない）、本体画面の
> DPI 変更時のサイズ（VELO-114 で修正済み: 論理サイズを保ち最小 820×520 を確保）は Windows 実機で
> 手順 1〜9 PASS（VELO-115・`a0c7d85`）、手順 10（200% モニターを主として起動）・11（表示中の
> スケール変更）は未実施（所有者の表示設定変更が必要 — `docs/ACCEPTANCE_RUNBOOK.md` §12）。
> 他の行の状況と Windows 実機ゲート（G1/G3・B1〜B8 等）は変更しない — 文書整合のみで
> ゲートの移動はない（状態の正本は `docs/ACCEPTANCE_RUNBOOK.md` §0.1 のまま）。

> **更新（VELO-91・2026-12-31・文書整合のみ — ゲートの移動なし）**: 上表の M1 行を
> VELO-91 の 2026-12-31 実機記録（runbook **付録H.6** — 非昇格セッションで Claude-win
> 実施・Qwen4-macbook 独立レビュー済み）に整合。マトリクス定義の **30秒×5回反復 CoV は両方向で実施済み**
> （upload 4.731 Gbps・1.993x・CoV 0.0070 / download 4.742 Gbps・1.998x・CoV 0.0002・
> NIC カウンタ PASS 20/FAIL 0・定量中核 PASS）。**T2b（MultiConn）・T7（スリープ復帰後）は
> 未実施のまま — M1 は PARTIAL**（9 条件は未充足 — 付録F.2 の解除条件はそのまま）。
> 他の行の状況と Windows 実機ゲート（G1/G3・B1〜B8 等）は変更しない — 文書整合のみで
> ゲートの移動はない（状態の正本は `docs/ACCEPTANCE_RUNBOOK.md` §0.1 と付録H.6 のまま）。

> **更新（VELO-280・2026-12-31・文書整合のみ — ゲートの移動なし）**: 上表の GUI 行の残項目を
> VELO-257/263/265/266 の記録に整合（正本は `docs/ACCEPTANCE_RUNBOOK.md` §0.1 の VELO-103 行と
> §2.7・証跡は各 issue の添付）。更新周期は VELO-257（2026-12-30・Win11 26H2 `26300.10251`・
> 非昇格・WPF Release + G2 モック — `MockServiceConnection.SampleStatistics()` + `MockNicInventory`）
> で計測済み: 既定 1 秒は定常 25 区間の中央値 1010.866 ms（1003.610–1019.571）、設定変更後の
> 0.5 秒は中央値 513.262 ms（510.607–517.706）、いずれも欠測 0（§2.7）。負荷時の CPU/メモリは
> VELO-263（同日・非昇格の隔離環境 — 製品の `MultiLANServiceHost`（PID 4224）をテストハーネスから
> 起動し、WPF `DashboardView`（PID 91028）の表示を名前付きパイプ経由で照合・NIC はテスト用データ・
> SCM 登録済み `LocalService` と標準のアプリ起動は不使用・合成負荷を 2026-12-30 16:40 JST に CPU 1
> ワーカーと 64 MiB のページタッチ済み割り当てで負荷）で観測済み: CPU 表示は IPC 値と 19/19 件一致
> （32 論理プロセッサ = 100% 基準）、メモリ表示は IPC 値（WorkingSetBytes ÷ 1 MiB・単位 `MB`）と
> 20/20 件一致。IPC のワーキングセットは外部 Win32 計測（同一 PID・要求前後の最大値）と 19/20 件で
> 1,560–1,592 KiB 大きく（すべて正方向）照合幅 1 MiB を外れ、残り 1 件は −176 KiB で照合幅内
> （実装上の原因は当時未確定 — VELO-281 で再現・修正した機序によると推定（当時のバッファーサイズは未記録）・ホスト内自己プローブでも 1,580–1,588 KiB の差を 3/3 件再現）。負荷前 0.1–0.6% /
> 41.36–43.91 MB・負荷中 3.1–3.8% / 111.92–114.67 MB・停止後 0.1–0.8% / 46.42–51.03 MB。
> 物理 NIC の帯域負荷ではない。24 時間範囲は VELO-265（PR #195・86,402 件の合成スナップショット
> による描画性能 — 初期 24 時間切り替え 14.99 ms + 8.01 ms・連続更新 p95 19.44 ms / 2.03 ms）と
> VELO-266（PR #196・`tests/MultiLAN.Throughput.WpfSoak` の短時間スモーク — 正常系 12.04 秒 /
> 11 更新 / 最大空白 1.20 秒 / exit 0・IPC 停止は 5.02 秒の空白を検出し exit 3・ウィンドウを閉じた
> 中断は exit 2・いずれも例外 0）を記録済み。**実時間での 24 時間の連続表示は未実施のまま**
> （VELO-266 のスモークは B ゲートを動かさない）。未実施は `LocalService` でのアプリ別設定の保存と
> `config` の ACL・モニターの物理的な取り外し・実時間 24 時間の連続表示・物理 NIC 帯域負荷下での
> CPU/メモリのまま。他の行の状況と Windows 実機ゲート（G1/G3・B1〜B8・MSI/G2/M1 等）は変更しない
> — 文書整合のみでゲートの移動はない（状態の正本は `docs/ACCEPTANCE_RUNBOOK.md` §0.1 のまま）。

> **更新（VELO-293・2027-01-01・文書整合のみ — ゲートの移動なし）**: 上表の GUI 行の残項目を
> VELO-284 の記録に整合（正本は `docs/ACCEPTANCE_RUNBOOK.md` §0.1 の VELO-103 行と §2.8・証跡は
> Multica VELO-284 の Claude-win Run `01a2c975-ee1a-74c8-afe5-d5fa06c7e41c` と Codex-win の独立照合
> コメント `01a2cea9-c8b9-76d6-8fbe-e0b9a562e02b` の添付 `summary.json`、`memory.jsonl`）。
> 実時間 24 時間の連続表示は VELO-284 で完了: 2026-12-31 09:19:13 ～ 2027-01-01 09:19:18 JST に
> Claude-win が Windows 11（ビルド `26300`・.NET `10.0.16`）の非昇格対話セッションで main
> `290a0d3a882031cbcc7d6f1e017d0ba01eca3c7b` の Release 版 `tests/MultiLAN.Throughput.WpfSoak` を
> `--duration-seconds 86400` で実行 — `completed`（終了コード 0・例外 0 件・終了処理成功）・
> 表示時間 86,400.02 秒 / 実経過時間 86,401.11 秒・送受信両グラフの有効更新 85,468 回・
> 最大更新空白 3.57 秒（停止判定 5 秒）・表示開始 1 時間以降の Private Bytes は 278.9～290.0 MiB
> （線形回帰の傾き +0.07 MiB/時）。**この観測の適用範囲は合成 IPC（G2 モック）での WPF 描画に限る** —
> 実サービス・物理 NIC を使う確認ではなく、**実サービスでの B1、物理 NIC 帯域負荷、G2 全体の受入には
> それぞれの実機証跡が必要（M1/G1/G3・B1〜B8・MSI/G2 の判定は変更なし）**。未実施は `LocalService` での
> アプリ別設定の保存と `config` の ACL・モニターの物理的な取り外し・物理 NIC 帯域負荷下での CPU/メモリ
> のまま。他の行の状況と Windows 実機ゲートは変更しない — 文書整合のみでゲートの移動はない
> （状態の正本は `docs/ACCEPTANCE_RUNBOOK.md` §0.1 のまま）。

## 9. 予定リポジトリ構成と実構成の乖離（記録）

VELO-2 指示書は `docs/` に REQUIREMENTS / ARCHITECTURE / NETWORK_DESIGN / DRIVER_DESIGN /
SECURITY / TEST_PLAN / PERFORMANCE / USER_MANUAL / BUILD_GUIDE / DEVELOPMENT_STATUS および
ルートに AGENTS.md / LICENSE / CHANGELOG.md を予定していた。実構成との対応（VELO-73 調査時点）:

| 予定 | 実構成 |
|---|---|
| `docs/REQUIREMENTS.md` | **本文書（VELO-73 で復元）** |
| `DEVELOPMENT_STATUS.md`（docs/ 配下予定） | リポジトリルートに実在（参照はすべてルートの向きで整合 — 修正不要） |
| `docs/ARCHITECTURE.md` | 実在（`docs/ARCHITECTURE.md`） |
| `docs/BUILD_GUIDE.md` | 実在（`docs/BUILD_GUIDE.md`） |
| `docs/NETWORK_DESIGN.md` / `docs/DRIVER_DESIGN.md` / `docs/SECURITY.md` | 未作成。設計は `docs/ARCHITECTURE.md` + ADR（0012 等）に分散 |
| `docs/TEST_PLAN.md` / `docs/PERFORMANCE.md` | 未作成。検証計画は `docs/VALIDATION_PLAN.md` + `docs/BUILD_GUIDE.md` §11 が実体 |
| `docs/USER_MANUAL.md` / `LICENSE` / `CHANGELOG.md` / `AGENTS.md` | 未作成（リリース関連手順は `docs/RELEASE_AND_INSTALL.md` が実体）。**いずれも全文書から参照されておらず参照切れはない**（`rg` で確認 — VELO-73）。作成は VELO-73 のスコープ外 |

> **更新（VELO-76・2026-12-22）**: 上表の「未作成」は VELO-73 調査時点の記録。その後 VELO-76 で
> `docs/NETWORK_DESIGN.md` / `docs/DRIVER_DESIGN.md` / `docs/SECURITY.md` / `docs/TEST_PLAN.md` /
> `docs/PERFORMANCE.md` / `docs/USER_MANUAL.md` / ルート `CHANGELOG.md` を作成した。いずれも
> **参照整理文書**であり、設計・受入状態・リリース手順の正本は従来どおり
> `docs/ARCHITECTURE.md` + `docs/adr/` / `docs/VALIDATION_PLAN.md` / `docs/ACCEPTANCE_RUNBOOK.md` /
> `docs/RELEASE_AND_INSTALL.md`（§0 の正本文書表は変更しない）。
> `LICENSE` は**保留**: ライセンス種別をリポジトリ履歴（いかなるライセンスファイルも追加されたことがない）・
> ビルドメタデータ（csproj / `installer/release-manifest.json` にライセンス記載なし）・公開情報
> （リポジトリは非公開で GitHub のライセンス検出なし）のいずれからも確定できず、所有者の明示的な判断が
> 必要（VELO-76 で明示的ブロッカーとして報告 — 勝手に種別を選択しない方針）。
> `AGENTS.md` は VELO-76 のスコープ外（未作成のまま）。
