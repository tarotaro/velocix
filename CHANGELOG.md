# Changelog

VELOCIX Network Accelerator の変更履歴。

作成: Qwen4-mac (Multica) / 2026-12-22 (VELO-76)

形式は [Keep a Changelog](https://keepachangelog.com/ja/1.1.0/) と [Semantic Versioning](https://semver.org/lang/ja/) の方針に準じますが、
本プロジェクトの「未検証を成功と書かない」ルール（`docs/ROADMAP.md` 横断ルール）に合わせ、
各エントリで **実装済み（コードレベル）と実機検証済みを明確に分離**しています。

## 位置づけ（必读）

- 本書は変更履歴の**要約**であり、検証・受入状態の**正本ではありません**。
  状態の正本は `docs/ACCEPTANCE_RUNBOOK.md` §0.1 と `DEVELOPMENT_STATUS.md`
  「実機受入ゲート — 未検証項目の状態」です（食い違う場合はそちらを優先）。
- 「実装済み」はコードレベルの実装（+ クロスプラットフォーム ユニット/結合テスト合格）を意味し、
  **Windows 実機での検証を意味しません**。
- プロダクトバージョンの単一ソースは `Directory.Build.props` の `VelocixProductVersion`
  （`installer/release-manifest.json` の `product.version` と CI が同期を検証）。
  0.x はプレリリース（`docs/RELEASE_AND_INSTALL.md` §2）で、初回一般リリース
  （ROADMAP M8 / Phase 8）は未実施です。git タグは未作成。
- フェーズごとの実装範囲・検証ログの詳述は `DEVELOPMENT_STATUS.md` が正本です。

## [Unreleased] — 0.1.0 ベースライン（未リリース）

現在 `main` に蓄積されている機能と検証状態の要約。リリース済みのバージョンはありません。

### 追加 — 実装済み（コードレベル・クロスプラットフォーム テスト合格）

- **Phase 1 — CLI ファースト**: 動的 NIC 検出 + 仮想/VPN/無線の既定除外フィルタ（`AdapterFilter`）、
  NIC 指定 TCP（`bind` + `IP_UNICAST_IF`/`IPV6_UNICAST_IF`）、接続分散プランナー
  （RR / Weighted / Least Connections）、ベンチマークエンジン、CLI
  `list` / `benchmark` / `sink`（`docs/adr/0002`）。
- **Phase 2 — 通信エンジンとプロキシ**: ユーザーモード非同期接続エンジン（`ConnectionEngine`・
  Windows 上で IOCP）+ 接続統計 + キャンセル契約（`docs/adr/0003`、CLI `transfer`）、
  HTTP CONNECT / SOCKS5（no-auth）フォワードプロキシ中継（`docs/adr/0005`、CLI `--proxy`）、
  ユーザーモード TCP 中継リッスン（`docs/adr/0006`、CLI `relay`）、Adaptive 分散方式
  （opt-in・`docs/adr/0007`、CLI `--strategy adaptive`）、NIC 健康状態と安全な再参加
  （`docs/adr/0008`、Service 経路）。
- **Phase 3 — WPF ダッシュボード GUI**: MVVM + クロスプラットフォーム Presentation 層、
  サービス状態・NIC 一覧・リンク速度（OS 報告値）・転送統計の表示、日英/ダーク・ライト/高 DPI 対応
  （VELO-6・描画品質の実機検証は未実施）。
  NIC 別・合計の実測速度と 30 秒〜10 分のリアルタイムグラフ、GUI の更新間隔 5 秒 → 1 秒
  （VELO-99・グラフの描画は実機未検証）。
  24 時間までのグラフ、更新間隔の変更（0.5〜10 秒）、サービスの CPU / メモリ表示、アプリ別設定の編集と保存
  （**通信には未適用**）、ミニモニター（VELO-103・Windows での動作は未検証）。
  速度グラフの NIC 名と色は、24 時間の履歴から消えたら解放する（VELO-136・長時間の実機運転は未検証）。
  NIC が一時的に仮想と判定されている間に別アプリの設定を保存しても、元の NIC 指定を残すよう修正（VELO-135・Windows 実機では未検証）。
- **検出した物理有線 LAN 数**: 切断中やアドレス未割当の NIC も含む数を、候補数とは別にダッシュボードへ表示
  （VELO-313・合成データで表示を確認）。Windows がハードウェアではないと報告する NIC は除く（VELO-315）。
  Windows のフィルター項目、内部インターフェース、取り外した NIC も除く（VELO-316）。有線 LAN 2 本の実機で 13 だった表示が 2 になった。
- **本体画面の DPI 変更**: DPI の異なるモニターへ移しても論理サイズを保ち、最小サイズ（820×520）を下回らないようにした
  （VELO-114）。2 台の境界で離したときは片方のモニターへ収める（VELO-115 の実機確認で検出した不具合の修正。
  Windows 実機で runbook §12 の手順 1〜9 を確認済み。手順 10・11 は未実施）。
- **接続統計の TCP RTT**: OS の実測値（`SIO_TCP_INFO`）を接続レイテンシとは別に、統計・IPC・CLI・GUI へ追加。
  取得できない場合は「未実測」/ `n/a`（VELO-102・Windows 実機の物理 NIC では未検証）。
- **NIC 別のエラー・破棄カウンター**: CLI `list` の JSON / CSV に、受信・送信それぞれの累積エラー数と破棄数を追加。
  取得できない値は `null` / 空欄（VELO-117・Windows 実機では実測ゼロの一致のみ確認、非ゼロ値は未検証）。
- **NIC 別の送受信パケット数**: CLI `list` の JSON / CSV に、受信・送信それぞれの累積パケット数
  （unicast + non-unicast 合計）を追加。取得できない値は `null` / 空欄で、実測 `0` とは区別する
  （VELO-127・Windows 実機では実装者による読み取り専用照合で非ゼロ・ゼロ・欠測を確認。独立の実機照合は未検証）。
- **NIC 別の送受信バイト数**: CLI `list` の JSON / CSV に、受信・送信それぞれの累積バイト数を追加。
  取得できない値は `null` / 空欄で、実測 `0` とは区別する
  （VELO-312・macOS でのコードレベル検証のみ。Windows 実機では未検証）。
- **NIC 別のハードウェアインターフェースフラグ**: CLI `list` の JSON / CSV に、OS が報告する物理
  ハードウェア裏付けフラグ `HardwareInterface` を追加（診断専用・NIC 選択には使わない）。
  取得できない場合は `null` / 空欄（VELO-314・macOS でのコードレベル検証のみ。Windows 実機では未検証）。
- **ベンチマークの CPU・メモリ**: `multilan benchmark` の表・JSON・CSV に、ベンチプロセス自身の CPU 時間・使用率と
  測定前後のワーキングセットを追加（VELO-121・Windows 実機では未検証）。
- **ベンチマークの失敗接続数**: `multilan benchmark` の JSON・CSV に、NIC 別と方向別合計の失敗接続数を追加。単方向測定で
  記録されていなかった接続タイムアウトも `Errors` に残す（VELO-157・Windows 実機では未検証）。
- **Phase 4 — Windows Service + ローカル IPC**: サービスホスト（SCM / `--console` 共通ロジック）、
  名前パイプ IPC 読み取りメソッド（`status` / `nics` / `statistics`・`docs/adr/0004`）、
  同意必須の `proxy.start` / `proxy.stop` とサービス常駐ローカルプロキシ（`docs/adr/0011`）、
  NIC 候補の明示/自動選択 `nics.select`（VELO-56）、イベント駆動の即時 NIC 再検出 +
  エンジン再構築またぎの統計累積保持（`docs/adr/0015`）、電源復帰信号による即時再検出
  （`docs/adr/0016`）。
- **サービスの分散方式の保存**: 4 方式から明示的に選んで保存し、次回のサービス起動から使う
  （GUI「分散方式の設定」・VELO-295、IPC `engine.strategy` / `engine.strategy.set`、
  `scripts/select-service-strategy.ps1`・VELO-294・インストール済みサービスでは未検証）。サービスの再起動前に
  読み取った状態に基づく保存は、サービスが拒否する（VELO-296）。分散方式の応答が遅い間も、GUI の状態と
  速度グラフの更新は続く（VELO-297）。
- **主機能 — ブラウザ・一般通信向けローカルプロキシ**: loopback 専用 SOCKS5 / HTTP CONNECT /
  平文 HTTP プロキシ（既定 `127.0.0.1:18080`・TLS 非復号・Windows 設定不変・
  `docs/adr/0010`、CLI `proxy`・VELO-29/30）、GUI からの有効化導線（確認ダイアログ付き・
  `docs/adr/0011`・VELO-31）、WinINET システムプロキシの明示同意ワンクリック
  「ブラウザ高速化」（退避→適用→厳密復元・競合検出で停止・`docs/BROWSER_PROXY.md` §7・
  VELO-54/56）。
- **Phase 5 — WFP の実装境界（透過リダイレクトはまだ）**: managed ポリシー seam /
  リダイレクト ライフサイクル・保持スキャフォールド / arm plan / FWPM ユーザーモード
  arm/teardown 結線（`docs/adr/0012`・VELO-32/40/43/44）。**実トラフィックは一切誘導しません** —
  WFP オジェクトは登録せず、Service/CLI にも未結線です。
- **Phase 6 — UDP（コードレベルのみ）**: UDP フローの NIC 固定 seam（`docs/adr/0013`）と
  ユーザーモード UDP relay（loopback 既定・`docs/adr/0014`、CLI `relay-udp`・VELO-51/52）。
  QUIC は非採用維持（`docs/adr/0009`）。実機での egress 実効性は未検証。
- **download 方向のユーザーモード測定**: CLI `benchmark --direction down` + `source`
  サブコマンド（VELO-35・macOS の決定論的テストで検証・**実機 download 帯域は
  2026-12-22 に VELO-10 で実測（CLI 経路合算 2.000x）** — 下記「検証済み」節・`docs/ACCEPTANCE_RUNBOOK.md` 付録F）。
- **リリース基盤（G4 の一部）**: WiX v5 MSI 定義（`installer/wix/`・`ServiceInstall`/`ServiceControl`・
  メジャーアップグレード/ロールバック）、マージ publish（`scripts/publish-components.ps1`）、
  リリース publish パイプライン（`scripts/build-release.ps1`）、成果物前提の静的検査
  （`scripts/verify-release-prerequisites.ps1`）、ビルド済み MSI の静的検査
  （`scripts/inspect-msi.ps1`）、インストール時 .NET 10 ランタイムのフレームワーク単位検出
  （`docs/RELEASE_AND_INSTALL.md` §3.6・VELO-9/22/41/48/68）。
  **CI がビルドする MSI は未署名で、インストール検証は完了していません（G1/G2）。**
- **実機受入・観測ツール**: `scripts/nic-inventory.ps1` / `accept-physical-nics.ps1`（物理 NIC 受入）、
  `scripts/verify-bandwidth.ps1`（M1 正本 iperf3 経路）、`scripts/verify-browser-proxy.ps1`、
  `scripts/observe-longrun.ps1`（B1〜B8 観測ハーネス）。
- **実施前 preflight・成果物静的バリデーション（VELO-78）**: `scripts/preflight-acceptance.ps1`
  （残存ゲート実施前の読み取り専用 1 コマンド診断・PASS/FAIL/BLOCKED 3 値・終了コード 0/1/2・
  `scripts/lib/VelocixPreflight.ps1`）、`scripts/validate-artifacts.ps1`（成果物 JSON/CSV/JSONL の
  整合性検査・単独/合算混同と不完全証跡の PASS 扱い禁止・`scripts/lib/VelocixArtifactCheck.ps1`）。
  いずれもゲート status の書き換えない。判定ロジックはクロスプラットフォームテスト済み
  （`scripts/tests/Test-VelocixPreflight.ps1` / `Test-VelocixArtifactCheck.ps1`・CI 組み込み）。
  **Windows 実機での実行記録はなし**（手順は `docs/ACCEPTANCE_RUNBOOK.md` §11）。
- **文書（VELO-76・本コミット）**: `CHANGELOG.md`（本書）、`docs/USER_MANUAL.md`、
  `docs/NETWORK_DESIGN.md`、`docs/DRIVER_DESIGN.md`、`docs/SECURITY.md`、`docs/TEST_PLAN.md`、
  `docs/PERFORMANCE.md` を追加（いずれも参照整理文書 — 設計・受入状態の正本は既存文書）。
  `LICENSE` はライセンス種別が所有者判断で確定できないため**保留**（VELO-76 の報告参照 —
  リポジトリ履歴・ビルドメタデータ・公開情報いずれにもライセンス記載なし）。

- **設定ディレクトリの保護（VELO-110）**: MSI が `%ProgramData%\VELOCIX\config` を作成し、書き込みを
  SYSTEM / Administrators / LocalService に限定する。既存の設定ファイルは変更しない。**実機でのインストールは未検証（G2）**

### 修正 — 実装済み（コードレベル）

- **プロキシの片方向通信が5分で切れる問題（VELO-292）**: 無通信の期限を送受信で共有し、両方向とも転送がない場合だけ
  接続を閉じる。閉じた理由は接続記録に残す。通信全体が徐々に遅くなる症状は調査中で、本修正で解消したとは扱わない。
- **NIC 統計の欠測表示（VELO-268）**: サービスに接続中で統計のない NIC を「サービス未接続」ではなく「統計未取得」と表示する。
- **長時間速度グラフ（VELO-161）** 集計境界をまたぐ測定は各区間と重なる時間で加重平均する。
- **速度グラフの負の累積バイト数（VELO-184）** 負値を含む NIC と不完全な合計を未実測として扱う。
- **速度グラフの未計測区間（VELO-153）**: 測定対象の物理 NIC がない区間は「未実測」と表示し、グラフの線を切る。
  Windows 実機での表示は未検証。
- **送出検証の下限判定（VELO-143）**: NIC カウンター増分とアプリ転送量の比を小数 3 桁に丸めてから下限と比べていたため、
  下限未満（例: 0.8996、下限 0.9）が PASS になる不具合を修正。丸め前の比で判定する。表示の桁数は変更なし。
  過去の実機結果の再判定は未実施
- **M1 の合算比の判定精度（VELO-140）**: `verify-bandwidth.ps1` が、丸めた値で 1.8 倍に達した測定（例: 1.7996 倍）や、
  単独 NIC の平均が 0 の測定を合格にしていた不具合を修正。
- **ベンチマークの NIC 指定フラグ（VELO-139）**: `UnicastInterfaceApplied` が最後に記録された接続の値になり、一部接続の
  未適用を隠すことがあった不具合を修正。確立した全接続で適用された場合だけ true になる。Windows 実機では未検証
- **帯域検証の再送回数・損失率（VELO-116）**: `verify-bandwidth.ps1` が、iperf3 の報告しない再送回数を 0 と
  記録していた不具合を修正（欠測は JSON の `null` / CSV の空欄）。結果 CSV と NIC 別 CSV に
  `Retransmits`・`LostPercent` 列を追加。実機の iperf3 では未検証
- **保存済み iperf3 測定の RTT 出力（VELO-160）**: `scripts/export-iperf3-rtt.ps1` が、iperf3 の生 JSON から
  ストリーム別の RTT を CSV / JSON に出力する。iperf3 の Windows 版は RTT を記録しないため、その JSON では
  「未計測」になる。Windows 実機の測定ファイルでは未検証
- **サービスのファイルログ（VELO-98）**: 受入証跡を `%ProgramData%\VELOCIX\logs` に JSON Lines で残す（5 MiB × 10 世代）。
  書き込みに失敗してもサービスは止まらない。SCM 配下での動作と ACL は実機未検証（G2）
- **サービスの異常終了（VELO-87）**: IPC の再試行上限超過と起動失敗で、サービスが終了コード 1 で終了する
  ようにしました。以前は応答しないまま残る、または正常停止として報告され、自動復旧の対象になりませんでした。
  **実機での SCM 自動復旧は未検証です（G2）。**
- **転送統計の一時的な二重計上（VELO-100）**: NIC の追加・削除・再接続と統計の取得が重なると、累積バイト数が
  一時的に過大になることがある不具合を修正しました。**実機での NIC 抜き差しは未検証です。**
- **受入スクリプトの既定経路比較（VELO-119）**: H4 で既定経路の取得に失敗しても「不変」と記録していた不具合を
  修正しました。取得できない場合は「判定不能」とし、IPv4 インターフェースメトリックだけの変化も検出します。
  H4 の合否条件（TCP 再接続と DNS）は変わりません。**物理 NIC での再実行は未実施です。**

### 検証済み（Windows 11 実機 — 範囲を限定して記録）

- **upload 方向の CLI 受入ゲート PASS**（2026-12-18・VELO-10/26・`accept-physical-nics.ps1` +
  NIC カウンタ + pktmon の二系統証拠）: 合算比 1.967x ≥ 1.8x（5 run・CoV 0.0372）、
  1 GB/接続再測定 2.00x / 4.696 Gbps（CoV 0.0004）。**当該 run の範囲は upload 方向・
  CLI 受入経路のみ。**
- **M1 正本定量ゲート（iperf3 経路）+ download 方向 — 2026-12-22 に実施・定量中核 PASS**
  （9 条件は PARTIAL — VELO-10・`docs/ACCEPTANCE_RUNBOOK.md` **付録F**）: 正本
  `verify-bandwidth.ps1` で upload 合算 4.746 Gbps・2.000x / download 合算
  4.744 Gbps・1.999x（両方向 `Evaluated=true, Verdict=PASS`・NIC カウンタ二系統
  24 checks PASS）— ただし **T2b（MultiConn）・T7（スリープ復帰後）・30秒×5回反復
  CoV は未実施**（付録F.2/F.6 — PR #70 独立レビュー）。pktmon は非管理者で
  NOT_OBSERVABLE → NIC カウンタフォールバックをゲートオーナー受理。
  H4 DNS 復元プローブも初実行成功。**「リンク合算の実証」（LAN 内測定）であり、
  インターネット速度の向上保証ではない。**
- NIC 検出・候補フィルタの正しさ、`bind` + `IP_UNICAST_IF` による送出 NIC の実測確認、
  Tailscale 併存時の非干渉と停止後の既定ルート不変（CLI 経路・H3/H4）。
- ブラウザプロキシの Chrome / Edge 2 NIC 分散（NIC カウンター確認・`docs/BROWSER_PROXY.md` §3）。
  **合計帯域の向上は未検証**（測定先が律速）。
- G2（実機インストール/サービス登録）は **PARTIAL**: MSI インストール・サービス開始・
  GUI⇄サービス接続・SCM 経由のプロキシ有効化を確認（2026-12-19 VELO-49）。
  ブラウザ高速化は WPAD 競合拒否 PASS / トレイ常駐・終了時フック PARTIAL /
  Apply・Restore ラウンドトリップ等は BLOCKED（2026-12-20 VELO-58・付録C）。
- VELO-60/56 統合後差分のサービス側サブケース: 実機で全 PASS・退行なし
  （2026-12-21 VELO-72 回帰・`docs/ACCEPTANCE_RUNBOOK.md` 付録E）。ケーブル/GUI サブケースは BLOCKED。
- VELO-69 電源復帰信号: ネイティブ登録パス PASS（実機・`docs/ACCEPTANCE_RUNBOOK.md` 付録E）。
  **実スリープからの発火は未検証**（物理操作必要・BLOCKED）。

### 未検証（Windows 実機ゲート — 未実施/BLOCKED・成功扱いにしない）

- ~~**M1 定量ゲートの正本 iperf3 経路**（`verify-bandwidth.ps1`・T1/T2/T2b・9 条件）~~ →
  **2026-12-22 に実施・定量中核 PASS（9 条件は PARTIAL — T2b/T7/30秒×5回未実施**・
  上記「検証済み」節・runbook 付録F.2/F.6 — pktmon の独立確認は
  2026-12-18 upload run が唯一の実績）。
- ~~**download 方向の実機検証**（T1d/T2d・実効帯域・カウンタ整合・Tailscale 共存）~~ →
  **2026-12-22 に実施・定量中核 PASS**（runbook 付録F — Tailscale 非干渉含む・
  マトリクス定義の 30秒×5回は 15秒×3回で実施 — 付録F.6）。
- **2.5Gbps を超える合計帯域の向上実証**（ブラウザ・一般通信とも。許可済み・十分な測定先が未確保）。
- **G1 コード署名**（未着手・証明書調達必要）、**G3 WFP live 検証**（ドライバー導入・署名・
  live WFP 登録・実トラフィック誘導・HVCI/Secure Boot 互換 — すべて未実施）。
- **B1〜B8 長時間運転ゲート**（5〜24 時間運転 / NIC フラップ / 再起動 / Tailscale 併存 /
  復元 / 多数接続 / Speedtest 形式 / スリープ復帰 — すべて未実施）。
- GUI の描画品質・テーマ/言語/高 DPI の実表示、SCM ライフサイクル（停止/開始/復旧/再起動）、
  実パイプ ACL の強制、イベントログ出力、WinINET 復元の Apply/Restore ラウンドトリップ実機検証。

### 既知の制約

- 単一 TCP 接続の分割は行わない（接続単位の分散のみ）。回線・ルーター・通信先の性能を超えられず、
  リンク速度の単純加算は保証値ではない。
- プロキシの NIC バインドは起動時スナップショット（NIC の新しい IP の動的取込には再起動が必要 —
  `docs/BROWSER_PROXY.md` §5.2）。確立済み接続は NIC を移動しない。
- NIC 固定は IPv4 のみ（IPv6 宛先は安全側の Direct 接続 — `docs/BROWSER_PROXY.md` §5.1）。
- TLS は復号しない。資格情報を保存も転送もしない。Windows の Defender / Firewall /
  Secure Boot / メモリ整合性を無効化しない。
- WFP コードは実トラフィックを誘導しない（`docs/adr/0012` の fail-open 境界）。

詳細は `DEVELOPMENT_STATUS.md`「既知の制約 / TODO」が正本。

## 変更履歴の保守について

- 製品コードの変更を伴う PR では、本ファイルの [Unreleased] 節を更新すること
  （`DEVELOPMENT_STATUS.md` の更新とセット。`docs/ROADMAP.md` 横断ルール）。
- リリース（タグ作成）時に [Unreleased] をバージョン節へ切り出し、日付を付与する。
- 検証状態の記載は必ず `docs/ACCEPTANCE_RUNBOOK.md` §0.1 / `DEVELOPMENT_STATUS.md` と突合し、
  実機未検証の項目を「検証済み」節に入れないこと。