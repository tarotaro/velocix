# VELOCIX テスト計画（参照整理）

作成: Qwen4-mac (Multica) / 2026-12-22 (VELO-76)

位置づけ: 本書は VELOCIX のテスト全体像（自動テスト・静的検証・Windows 実機ゲート）の
**参照整理文書**である。正本:

| 内容 | 正本 |
|---|---|
| M1 定量ゲート（9 条件）・テストマトリクス T1〜T7 | `docs/VALIDATION_PLAN.md` §3.2/§3.3 |
| ビルド・CI・実機受入スクリプトの手順 | `docs/BUILD_GUIDE.md`（§7 サービス登録 / §9 物理 NIC / §11 長時間） |
| 残存 Windows 実機ゲートの手順・権限・エビデンス・判定 | `docs/ACCEPTANCE_RUNBOOK.md`（状態一覧は §0.1） |
| 各項目の実機検証状態 | `DEVELOPMENT_STATUS.md`「実機受入ゲート — 未検証項目の状態」 |
| 長時間運転ゲート B1〜B8 のシナリオ | `docs/BUILD_GUIDE.md` §11.3 |
| リリースマニフェスト/MSI の静的検証 | `docs/RELEASE_AND_INSTALL.md` §9 |

**本書は設計・受入状態を再判定しない**。状態の記載はスナップショットのポインタであり、
正本が常に優先する。

## 1. テストの層（上から実機へ）

### 1.1 クロスプラットフォーム自動テスト（任意 OS・Windows CI で毎コミット）

- xUnit ユニット + ループバック結合テスト: `tests/MultiLAN.Core.Tests`（NIC フィルタ・
  バイトオーダー・プランナー・エンジン・プロキシ・DestinationPolicy・SystemProxy 等）。
- `tests/MultiLAN.Service.Tests`: サービスホスト/IPC の単体 + 実パイプ経由の結合テスト
  （E2E 転送統計含む）。
- `tests/MultiLAN.Presentation.Tests`: ビューモデル/変換/IPC クライアント/NIC 選択の単体。
- `tests/MultiLAN.Cli.Tests`: CLI の NIC 選択・終了コード契約（トラフィックは開かない）。
- `tests/MultiLAN.Wfp.Windows.Tests`: WFP arm plan / 設置可能性 / fail-open の契約テスト
  （純粋ロジックのみ・P/Invoke なし・任意 OS と Windows CI で実行）。
- 実行: `scripts/build.ps1`（共通入口）または `dotnet test MultiLAN.sln -c Release`。
  CI: `.github/workflows/windows-ci.yml` の `build-test` ジョブ（windows-latest・.NET 10 SDK）。

**この層が証明しないもの**: Windows 実機での `IP_UNICAST_IF` の送出 NIC 確定、実パイプ ACL の強制、
SCM の挙動、実NICでの帯域。macOS 上では `IP_UNICAST_IF` が拒否されフォールバックする（想定動作）。

### 1.2 スクリプトロジックのテスト（合成データ・任意 OS）

`scripts/tests/` の検証ロジック単体テスト（すべて合成データ由来 — 実機検証ではない）:

- `Test-VelocixReleaseManifest.ps1` — マニフェスト/バージョン同期/WiX 同一性/前提検査/
  ランタイム検出認可の静的検査ロジック。
- `Test-VelocixLongRun.ps1` — 長時間観測の解析ロジック。
- `Test-VelocixAcceptance.ps1` — 物理 NIC 受入ツールの判定ロジック。
- `Test-VerifyBandwidthTransport.ps1` — `verify-bandwidth.ps1` の iperf3 JSON 解析と JSON/CSV 出力。任意の再送回数・損失率の欠測（VELO-116）と必須値の欠落・null・不正値の除外（VELO-146）を検証する。
- `Test-LocalBenchmark.ps1` — `test-local-benchmark.ps1` の NIC 指定の適用結果表示と形式エラー（合成レポート・VELO-158）、ローカル IPv6 バインドの引数・listen・ifIndex・転送レポートの検証（合成レポート・VELO-271）、位置引数のパラメーター順序とスコープ ID 0 の拒否の回帰（合成レポート・VELO-271 レビュー修正）。あわせて listen ラインをポート直後の実 CLI の区切りまで照合し、前方一致アドレスを benchmark 起動前に拒否する回帰（合成レポート・VELO-271 再レビュー修正）。
- `Test-ExportIperf3Rtt.ps1` — 保存済み iperf3 JSON からのストリーム別 RTT 出力（単位・欠落・不正値・測定エラー・VELO-160）。
- `Test-VerifyBrowserProxy.ps1` — `verify-browser-proxy.ps1` の接続失敗の判定と速度統計からの除外（模擬 curl・VELO-147）、各モードの測定経路（実 curl・ループバックのみ・VELO-149）。
- `Test-VerifyBandwidthRatio.ps1` — `verify-bandwidth.ps1` の最速単独 NIC 比を未丸めで判定すること（境界直下・一致・直上・基準ゼロ・欠測・VELO-140）。3 NIC 構成で 3 本目が集計に入り、その欠測・失敗や 3 NIC の定量充足を M1 の PASS にしないこと（VELO-267）。Windows PowerShell 5.1 でも実行する。
- `Test-VerifyBandwidthPorts.ps1` — `verify-bandwidth.ps1` の測定モード別のポート割り当て（Single / MultiConn は 1 ポート、Aggregate / Both は NIC 別の連続ポートと範囲超過の拒否・VELO-276）。Windows PowerShell 5.1 でも実行する。
- `Test-TailscaleEvidence.ps1` — `verify-bandwidth.ps1` が測定前後に残す Tailscale のアダプターとルートの証跡（合成データ・VELO-331）。`Test-VerifyBandwidthPorts.ps1` から呼び出し、Windows PowerShell 5.1 でも実行する。
- `Test-PublishComponents.ps1` — `publish-components.ps1` の出力先の保護、再実行、失敗後の再実行（模擬 publish・VELO-152）。
- `Test-VelocixIpc.ps1` — IPC クライアント ロジック + 読み取り/書き込みタイムアウト（VELO-74）。
- `Test-NicInventoryStatistics.ps1` — `nic-inventory` の統計互換ロジック（VELO-18/20）。
- `Test-NicInventoryDns.ps1` — `nic-inventory` のアダプター別 IPv4/IPv6 DNS サーバーの JSON/CSV 出力（模擬コマンドレット・VELO-165）。
- `Test-NicInventoryIPv6.ps1` — IPv6 アドレス・プレフィックスと DNS の同時出力および IPv4 候補判定（模擬コマンドレット・VELO-128）。
- `Test-DiagnoseNicStatistics.ps1` — `diagnose-nic-statistics.ps1` のサンプリング増分（リセット・欠落・取得元変更は null + 理由・VELO-159）。
- `Test-VelocixDefaultRoute.ps1` — H4 の IPv4 既定経路・インターフェースメトリックの前後比較（不変 / 変化 / 判定不能）。

### 1.3 静的検証（読み取り専用・任意 OS / Windows）

`docs/RELEASE_AND_INSTALL.md` §9 の一覧（`verify-release-manifest.ps1`・
`verify-release-prerequisites.ps1`・`inspect-msi.ps1`（Windows 専用）・
`verify-release-prerequisites.ps1` の publish 成果物検査）。CI の `package-msi` ジョブが
MSI のビルド + レイアウト/サービス登録表の静的検査までを行う。
**CI の成功は「静的整合」であり、Windows インストールの成功ではない**（同 §9.3）。

### 1.4 Windows 11 実機ゲート（受入の正本 — 状態は runbook §0.1）

| ゲート | 内容 | 手順 |
|---|---|---|
| M1 download | download 方向の実機検証（CLI 経路 + iperf3 `-Reverse` 経路） | `docs/ACCEPTANCE_RUNBOOK.md` §3 |
| M1 iperf3 | 正本定量ゲート `verify-bandwidth.ps1`（T1/T2/T2b 等・9 条件・`docs/VALIDATION_PLAN.md` §3.3） | 同 §4 |
| G2 | 実機インストール / サービス登録（MSI・SCM・イベントログ・パイプ ACL・GUI 実接続） | 同 §2 |
| ブラウザプロキシ残項目 | NIC 抜去中の通信継続・2.5Gbps 超の合算実証・SCM 経由プロキシ経路 | 同 §5 |
| ブラウザ高速化（WinINET） | ゲート A〜E（同意導線・トレイ・復元・NIC 表示/選択） | 同 §5.4 |
| VELO-60/56 統合後差分 | イベント駆動再検出・統計保持境界・`nics.select` 実サービス経路 | 同 §9 |
| VELO-69 電源復帰信号 | OS 電源通知の実発火・復帰レイテンシ | 同 §10 |
| VELO-102 TCP RTT | `SIO_TCP_INFO` の実取得・物理 NIC ごとの RTT | 同 §0.1（G2 / B ゲートと併せて実施） |
| B1〜B8 | 長時間運転 / NIC フラップ / 再起動 / Tailscale 併存 / 復元 / 多数接続 / Speedtest 形式 / スリープ復帰 | 同 §6（シナリオ正本は `docs/BUILD_GUIDE.md` §11.3） |
| 物理 NIC 受入（upload） | `accept-physical-nics.ps1` による単独/複数 NIC 比較 | `docs/BUILD_GUIDE.md` §9（**2026-12-18 に PASS — 範囲は upload・CLI 受入経路のみ**） |

実行の共通前提（環境・権限・物理操作・推奨順序・セーフティ）は `docs/ACCEPTANCE_RUNBOOK.md` §1。

## 2. 定量判定の原則（`docs/VALIDATION_PLAN.md` §3.3 の要約 — 正本は同文書）

M1 ゲート（2 NIC 構成の合算実証）は以下を**すべて**満たすこと:

1. 物理 NIC の正しい検出・分類（仮想/VPN 除外・対象 NIC が候補に入る）。
2. NIC 指定の独立 TCP 接続の確立。
3. 複数 NIC での同時通信（T2）。
4. T2b: 同一宛先への複数接続が NIC ごとに分散され、全 NIC のカウンタで実送受信確認（H2b）。
5. Aggregate 平均 >= 1.8 x 最速単独 NIC 平均（合算効率も併記）。
6. 5 回反復の CoV <= 0.10。
7. 全テストで送出検証合格（対象 NIC 増分 >= 0.9 x アプリ転送量・対象外 NIC は閾値以下で静寂）。
8. Tailscale 非干渉（H3・T5）。
9. 停止後の正常復元（H4）。

## 3. テスト運用のルール（横断ルール — `docs/ROADMAP.md`・`docs/REQUIREMENTS.md` §6〜§7）

- **モックと実測を区別する**。合成データによるロジック検証は実機検証として書かない。
- **未検証は未検証と明示し、成功扱いにしない**。TODO だけを残して実装済みとしない。
- **GUI 表示だけで成功と判断しない**。アプリ転送量だけで送出 NIC を判断しない
  （NIC カウンタ + 必要に応じ pktmon で確認）。
- 同一条件で複数回測定し、平均・中央値・ばらつき（CoV）を報告する。
- 実機検証アプリ: Chrome / Edge / Ookla Speedtest（公式アプリ/ブラウザのみ・自動大量通信はしない）/
  Steam / curl / PowerShell / Tailscale / Windows ファイル共有。
- 管理者権限・ドライバー導入・既存ネットワーク設定変更は承認を得る。
- 実装ごとにビルドし、テストを追加・実行する。フェーズごとに `DEVELOPMENT_STATUS.md` を更新する。

## 4. テスト環境

- **開発/CI 環境**: macOS（開発エージェント）・GitHub Actions windows-latest（CI）。
  ここでのテストは 1.1〜1.3 の層のみを証明する。
- **実機環境（参考構成 MURAKUMO）**: Windows 11 x64・ASRock X670E Taichi 相当・
  Killer E3100G 2.5GbE（オンボード）+ USB Ethernet 2.5GbE・Killer Wi-Fi 6E AX1675x（既定除外）・
  TP-Link Archer BE900・Tailscale 導入済み（`docs/REQUIREMENTS.md` §2・`docs/VALIDATION_PLAN.md` §2）。
- **測定先のルール**: トラフィックは明示指定した受信側/URL のみへ送信。M1 は LAN 内 10GbE
  サーバー必須・許可済み。第三者 Speedtest 等への自動大量通信はしない。
- 実機ゲートの実施記録は `docs/ACCEPTANCE_RUNBOOK.md` 付録B/C/D/E/F + issue 添付のエビデンス。

## 5. 現在の状態（スナップショットのポインタ — 正本は runbook §0.1）

- 実施済み: upload 方向の CLI 受入ゲート（PASS・範囲限定）、**M1 正本 iperf3 経路 +
  download 方向（2026-12-22 に実施 — 両方向 `Verdict=PASS`・定量中核 PASS — 付録F.2/F.6。
  30秒×5回反復は 2026-12-31 に両方向で実施済み・定量中核 PASS — 付録H.6。
  9 条件は PARTIAL のまま: T2b/T7 は未実施）**、G2 の一部（PARTIAL）、
  ブラウザプロキシの分散確認、VELO-60/56 差分のサービス側サブケース（PASS）、
  VELO-69 の登録パス（PASS）。
- 未実施 / BLOCKED: 2.5Gbps 超の合算実証、
  G1 署名、G3 WFP、B1〜B8、および runbook §0.1 に列挙される各サブ項目。
- 正確な状態・解除条件は必ず `docs/ACCEPTANCE_RUNBOOK.md` §0.1 + 付録を参照すること
  （本書の記載は陳腐化しうる）。

## 6. テストコード・スクリプトの保守

- 自動テストの追加は対応する PR に含める（`docs/ROADMAP.md` 横断ルール）。
- 受入スクリプトの判定ロジック変更は `scripts/tests/` の合成データテストを追加して検証する
  （VELO-19/20 の教訓: 判定ロジックの欠陥が FAIL/PASS を誤認しうる —
  `DEVELOPMENT_STATUS.md` VELO-10 節）。
- 実機ゲートを実施したら、判定・エビデンス・限界を runbook の付録フォーマットで記録し、
  `DEVELOPMENT_STATUS.md` と同期する（VELO-49/58/64/72 のパターン）。
