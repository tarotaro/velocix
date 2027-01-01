# VELOCIX ビルド & CI ガイド

作成: opencode-win (QA / CI) / 2026-12-16 (VELO-4)
更新: opencode-mac (QA / 補助実装) / 2026-12-17 (VELO-8 — セクション 9: 物理 NIC 実機受入ゲート手順)
更新: opencode-mac (QA / 補助実装) / 2026-12-17 (VELO-9 — セクション 10: リリースマニフェスト検証)
更新: Qwen4-mac (Multica) / 2026-12-17 (VELO-16 — セクション 11: Phase 7 長時間運転・復旧・Tailscale 併存 検証計画 + 観測仕様)
更新: Qwen4-mac (Multica) / 2026-12-18 (VELO-24 — セクション 0/2/3/6/10 を VELO-22 の WiX MSI 実装状況と未検証ゲートに同期)
更新: Qwen4-mac (Multica) / 2026-12-19 (VELO-38 — セクション 6.3 の `-InterfaceIndex` 互換対応を VELO-20/27 の解消済み状態に同期)
更新: Qwen4-mac (Multica) / 2026-12-19 (VELO-41 — セクション 2/3/10: リリース publish 共通入口 `scripts/build-release.ps1` + ランタイム前提静的検査 `scripts/verify-release-prerequisites.ps1` + `package-msi` ジョブの前提検査ステップとペイロード成果物)
更新: Qwen4-mac (Multica) / 2026-12-19 (VELO-46 — セクション 0/10.3: プロジェクト数（11 プロジェクト）と WFP Phase 5 の実装状態（VELO-32/40/43/44・ADR 0012）と未検証ゲート（G1/G2/G3）を同期)
更新: Qwen4-mac (Multica) / 2026-12-19 (VELO-47 — §7.2/§10.3/§11.3: 残存ゲート（G2・download・正本 iperf3・ブラウザプロキシ・B1〜B8）の単一 runbook `docs/ACCEPTANCE_RUNBOOK.md` への参照を追加)
更新: Qwen4-mac (Multica) / 2026-12-21 (VELO-71 — §11.3 B8 行: VELO-69 の電源復帰信号によるイベント駆動補完への参照を追加（`docs/ACCEPTANCE_RUNBOOK.md` §10 — 周期フォールバック観測はそのまま・状態は未実施のまま）。文書整合のみ)
更新: Qwen4-mac (Multica) / 2026-12-22 (VELO-74/75 — §3/§8/§11.2: IPC クライアント `scripts/lib/VelocixIpc.ps1`（VELO-74 に抽出・有限読み取りタイムアウト）の行追加 + `Test-VelocixIpc.ps1`（36 項目）を Windows CI ステージに組み込み（VELO-75 レビュー修正: サーバー側フィクスチャ書き込みは WriteAsync 非ブロッキング）。文書 + テスト + CI のみ — 製品コード変更なし)
更新: Qwen4-mac (Multica) / 2026-12-22 (VELO-74/75 2 回目レビュー — §3/§11.2: IPC クライアントの**書き込みパスもバウンド**（`Write-ExactStreamBytes`・Windows では相手 accept 時の同期 Write が無期限ブロック — Qwen4-win probe1/probe3 実測）+ `Test-VelocixIpc.ps1` F4 回帰 2 形状分割（42 項目）。ライブラリ + テストのみ — 製品コード変更なし)
更新: Qwen4-macbook (Multica) / 2026-12-28 (VELO-185 — §10.1/§10.2/§10.3: G4 の残の記述をインストール時 .NET ランタイム存在検出の実装済み状態（VELO-48 実装 + VELO-68 フレームワーク単位検出への改修）と静的検査（`inspect-msi.ps1` 現行スコープ）に同期。実機での検出動作は G4 の残（G2）・署名付きインストーラーは G1 のまま。文書のみ — 製品コード変更なし)
位置づけ: VELOCIX の成果物を Windows 11 x64 上で第三者が再現可能な形でビルド・テストする手順と CI の運用方針。
関連: `docs/ROADMAP.md`（マイルストーン/ゲート）、`docs/VALIDATION_PLAN.md`（実機検証方針）、`scripts/verify-bandwidth.ps1`（実機検証スクリプト）、`scripts/nic-inventory.ps1` / `scripts/accept-physical-nics.ps1`（物理 NIC 受入ツール、セクション 9）、`docs/RELEASE_AND_INSTALL.md`（リリース/インストーラー設計 + MSI パッケージング、セクション 10）、`scripts/publish-components.ps1` / `scripts/inspect-msi.ps1`（MSI ペイロード/静的検査、セクション 10）、`scripts/observe-longrun.ps1`（長時間観測ハーネス、セクション 11）。

## 0. 現状（本コミット時点）

- リポジトリにはビルド対象のソリューションが存在する: `MultiLAN.sln`（ソース 6 + テスト 5 = 11 プロジェクト・**.NET 10**、ADR 0001）は VELO-2 で導入・マージ済みで、CI がビルド/テストする。
- Phase 5 WFP（VELO-32/40/43/44）で `src/MultiLAN.Wfp.Windows`（`net10.0-windows`・`EnableWindowsTargeting` で非 Windows でもビルド可）と `tests/MultiLAN.Wfp.Windows.Tests`（純粋ロジックの契約テスト・任意 OS + Windows CI で実行）が追加された。managed ポリシー seam / arm plan / FWPM ユーザーモード arm/teardown 結線はコードレベル実装済みでクロスプラットフォーム ユニットテスト合格。**ただしドライバー導入・署名（G1）・live WFP 登録・実トラフィック誘導・HVCI/Secure Boot 互換は未着手・未検証（G3）** — WFP オジェクト/フィルターを一切登録せず、Service/CLI にも未結線（`docs/adr/0012-wfp-redirect-boundary.md`）。
- リリースパッケージング（VELO-22）として WiX v5 の MSI 定義（`installer/wix/`）が追加され、CI の独立 `package-msi` ジョブがマージ publish → MSI ビルド → 静的検査を行う（セクション 10.2）。**CI の MSI は未署名で、インストールもしない**。
- リリース publish パイプライン（VELO-41）として、共通入口 `scripts/build-release.ps1`（バージョン入力整合 → マージ publish → ランタイム前提検査 → [Windows] MSI ビルド + 検査）と、成果物の .NET ランタイム / Windows x64 前提を明示的な PASS/FAIL で検査する `scripts/verify-release-prerequisites.ps1`（任意 OS・静的）が追加された。`package-msi` ジョブは前提検査ステップと publish ペイロード成果物（`velocix-publish-payload`）を保存する（セクション 10.2）。**前提検査は「成果物の前提宣言」の静的検査であり、ターゲットマシンへのランタイムインストール済み・インストール成功の証明ではない（G2）**。
- CI と `scripts/build.ps1` は**検出方式（固定パスなし）**で設計している（VELO-4 指示「実装対象のプロジェクト構成が確定していない場合は、現状を記録し、壊れた固定パスを作らず最小限の汎用設定にする」— 検出設計はそのまま維持）:
  - ソリューション（`.sln` / `.slnx`）があれば → ソリューションごとに restore / build / test。
  - ソリューション無しでプロジェクト（`.csproj` / `.fsproj`）のみ → プロジェクトごとに restore / build（テストはスキップし、個別に `dotnet test` を実行）。
  - 何も無ければ → no-op（成功）。

## 1. 共通入口: `scripts/build.ps1`

ローカルと CI は同じ入口を利用する。

```powershell
# フル実行（構文チェック + 検出 + restore/build/test、Release）
.\scripts\build.ps1

# Debug ビルドのみ（テスト省略）
.\scripts\build.ps1 -Configuration Debug -SkipTests
```

実行順と終了コード:

| Step | 内容 | 失敗条件 |
|---|---|---|
| 1 | PowerShell 構文チェック（`scripts/*.ps1` の静的パース。実行しない） | パースエラー |
| 2 | プロジェクト検出（`.sln`/`.slnx` → `.csproj`/`.fsproj` フォールバック。`bin`/`obj`/`artifacts`/`.git` 等は除外） | — |
| 3 | `dotnet restore` / `build` / `test`（`-SkipTests` 省略時） | dotnet の終了コード != 0 |

- 終了コード: **0 = 成功（ビルド対象無しの no-op を含む）/ 非 0 = 失敗**。
- パラメータ: `-Configuration`（Debug / Release、既定 Release）、`-SkipTests`、`-RepoRoot`（ルートの上書き。テスト用）。
- 必要環境: PowerShell 5.1 以上（**7 推奨** — CI は `shell: pwsh`）、dotnet SDK（ビルド対象が存在する場合のみ）。
- `.vcxproj`（C++）のみの検出時は**明示的に失敗**する。本スクリプトは dotnet CLI でビルド可能なプロジェクトのみを扱う（セクション 4「既知の制限」）。

## 2. CI ワークフロー: `.github/workflows/windows-ci.yml`

- Runner: **windows-latest**（Windows）。トリガー: `main` への push / 全 PR。
- ジョブ（両方とも成功が必要）:
  - `build-test` — checkout（`actions/checkout@v7`）→ .NET SDK（`actions/setup-dotnet@v6`、`10.0.x`）→ `scripts/build.ps1 -Configuration Release` + スクリプトのロジックテスト + リリースマニフェスト検証（セクション 10）。
  - `package-msi`（VELO-22 / VELO-41）— マニフェスト/バージョン/WiX 同一性の静的検証 → マージ publish → **リリース前提の静的検査（VELO-41: .NET 10 ランタイム宣言 / x64 / framework-dependent の PASS/FAIL）** → WiX 5 で MSI ビルド → ビルド済み MSI の静的検査 → 未署名 MSI 成果物 + **publish ペイロード成果物（`velocix-publish-payload`・VELO-41）**のアップロード（セクション 10.2）。build-test とは独立したジョブ（パッケージング検証を単体で観測可能にするため。テストゲートは緩和しない）。
- `permissions: contents: read`（最小権限）、`timeout-minutes: 20`、同一 ref の古い実行は concurrency でキャンセル。
- **成功条件に含めないもの**（VELO-4 指示）:
  - 実機帯域検証（`scripts/verify-bandwidth.ps1`）— 物理 NIC・LAN 内許可済み iperf3 サーバー・M1 ゲートの 10GbE サーバー構成が必要。手動実行（セクション 3）。
  - ドライバー導入、ネットワーク設定変更、管理者権限を要する操作 — CI は実行しない。
  - **Windows サービスの登録・起動（Phase 4 `MultiLAN.Service`）** — SCM 登録は管理者権限を要するため CI の成否条件にしない。CI ではクロスプラットフォームの自動テスト（実パイプ/Unix ドメインソケット経由の IPC 結合テストを含む、セクション 7）のみ。
  - **実 MSI のインストール/アップグレード/アンインストールの実行とコード署名** — CI は MSI をビルドし静的検査するのみ（未署名・インストールしない）。実機検証はゲート G2、署名は G1（セクション 10.3）。

## 3. 境界: CI テスト vs 実機検証

| 項目 | CI で実行？ | 環境・前提 |
|---|---|---|
| PowerShell 構文チェック（`scripts/*.ps1`） | はい | windows-latest runner（`build.ps1` step 1） |
| .NET 単体/結合テスト（モック中心、`dotnet test`） | はい（プロジェクト導入後） | 同上 |
| 実機帯域検証（`verify-bandwidth.ps1`、仮説 H1–H4） | **いいえ — 手動** | Windows 11 x64 実機、物理 2.5GbE×2、LAN 内許可済み iperf3 サーバー（10GbE 推奨） |
| M1 ゲート定量判定（Aggregate >= 1.8x 最速単独 NIC、CoV <= 0.10 等） | **いいえ — 手動** | 同上。詳細は `docs/VALIDATION_PLAN.md` |
| 物理 NIC 受入ゲート（`nic-inventory.ps1` / `accept-physical-nics.ps1`、VELO-8） | **いいえ — 手動** | Windows 11 x64 実機、物理 NIC 2 本以上、LAN 内生 TCP 受信側（`multilan sink` 等）。手順はセクション 9 |
| リリースマニフェスト検証（`verify-release-manifest.ps1`、VELO-9） | はい | 静的整合 + publish 構成検査（読み取り専用）。MSI のインストール/サービス登録/署名は含めない — セクション 10 |
| MSI パッケージング + 静的検査（`publish-components.ps1` → WiX v5 ビルド → `inspect-msi.ps1`、VELO-22） | はい（`package-msi` ジョブ・Windows） | 未署名 MSI をビルドしレイアウト/サービス登録表を静的検査。**インストールしない・サービスを登録しない・署名しない** — セクション 10.2/10.3 |
| リリース前提の静的検査（`verify-release-prerequisites.ps1`、VELO-41） | はい（`package-msi` ジョブ・任意 OS でローカル可） | マージ publish 成果物の .NET 10 ランタイム宣言 / Windows x64（PE）/ framework-dependent を PASS/FAIL で検査。**ターゲットマシンへのランタイムインストール済み・インストール成功の証明ではない** — セクション 10.2/10.3 |
| リリース成果物の再現生成 共通入口（`build-release.ps1`、VELO-41） | はい（MSI ビルドのみ Windows） | バージョン入力整合 → マージ publish → 前提検査 →（`-BuildMsi`・Windows）MSI ビルド + 静的検査。セクション 10.1 |
| 長時間観測 解析ロジック（`Test-VelocixLongRun.ps1`、VELO-16） | はい | 合成データによるロジック検証（OS 中立）。実機の長時間運転・SCM・物理 NIC 挙動は含めない — セクション 11 |
| IPC クライアント ロジック + 読み取り/書き込みタイムアウト（`Test-VelocixIpc.ps1`、VELO-74） | はい（windows-ci ステージ） | 合成パイプによるロジック検証（OS 中立・有限タイムアウト回帰 2 形状含む）。Windows 実機の名前パイプ/ACL 挙動は含めない — セクション 11 |
| 長時間運転 / NIC フラップ / 再起動 / Tailscale 併存 観測（`observe-longrun.ps1`、VELO-16） | **いいえ — 手動** | Windows 11 x64 実機 + SCM 登録済みサービス（B3 のみ管理者権限）。手順はセクション 11.3 |

境界の原則: **CI は「ビルドが通り、実機を要さない単体/結合テストが通る」ことのみを保証する。**
帯域合算の実現可能性は実機検証（M1 ゲート）でのみ判定する。CI の成功は帯域の実証ではない。
長時間観測のロジックテストの成功も、5〜24 時間の長時間安定性の証明ではない（セクション 11.1）。

## 4. SDK / 構成 / 対象ランタイム

- **SDK**: CI は .NET 10（現行 LTS、`docs/VALIDATION_PLAN.md` セクション 5 参照）を `10.0.x` でインストールする。
  - `dotnet` CLI が実際に使う SDK は **`global.json`（導入された場合）が正本**。別 SDK を固定する `global.json` が導入されたら、ワークフローの `dotnet-version` を合わせて更新すること（放置すると呼び出し時に明確なエラーになる）。
  - ローカル: プロジェクトの TFM がビルドできる任意の SDK（`global.json` 導入後はそれに従う）。
- **構成**: CI は Release。ローカルの既定も Release（`-Configuration Debug` で切替）。
- **対象ランタイム**: 未確定 — VELO-2 のプロジェクト導入で確定する。Phase 0 アーキテクチャ案は .NET 10（Desktop/Service/Core）＋ C++20（NetworkEngine）を予定（`docs/ARCHITECTURE.md`、ADR 未起票）。
- **既知の制限**（プロジェクト導入時に拡張すること):
  - `build.ps1` は dotnet CLI でビルド可能なプロジェクトのみ対象。C++ プロジェクト（`.vcxproj`）は Msbuild/Vsbuild への拡張が必要。
  - ソリューション内に C++ プロジェクトが含まれる場合、`dotnet build`（dotnet CLI）は失敗し得る → その時点で `build.ps1` を拡張する。
  - テストプロジェクトの無いソリューションに対する `dotnet test` は、ローカル SDK 7.0.203 で exit 0 を確認済み（誤失敗しない）。VELO-2 マージ（テストプロジェクト存在時）後に再確認する。

## 5. ローカル再現手順（Windows 11 x64）

前提:

- PowerShell 5.1 以上（7 推奨: `winget install Microsoft.PowerShell`）。
- .NET 10 SDK（`MultiLAN.sln` は `net10.0` ターゲット。方針はセクション 4）。

手順:

```powershell
cd <リポジトリ ルート>
.\scripts\build.ps1
```

現時点（`MultiLAN.sln` が検出される）での期待出力（要点）:

```text
=== VELOCIX build/test (scripts/build.ps1) ===
...
=== [1/3] PowerShell 構文チェック (scripts/*.ps1, 静的パース) ===
  [OK] ...
=== [2/3] プロジェクト検出 ===
ソリューション (1):
  - MultiLAN.sln
=== [3/3] restore / build / test ===
  SDK: 10.0.x
--- Solution: MultiLAN.sln ---
  ... restore / build / test ...
RESULT: OK
```

（ビルド対象が何も無い場合は `RESULT: NO_PROJECTS`（no-op・exit 0）だが、
現行リポジトリにはソリューションが存在するため該当しない。）

実機帯域検証（CI 対象外・手動）: `docs/VALIDATION_PLAN.md` セクション 6 と `scripts/verify-bandwidth.ps1` の冒頭コメント（`Get-Help`）を参照。**初回は必ず `-ListOnly` を実行すること。**

物理 NIC 受入ゲート（CI 対象外・手動、VELO-8）: セクション 9（`scripts/nic-inventory.ps1` → `scripts/accept-physical-nics.ps1`）。**初回は必ず `nic-inventory.ps1`（読み取り専用）を実行すること。**

## 6. 検証状況（誠実な報告 — 未検証を完成と書かない）

実施済み（2026-12-16、macOS 上の PowerShell 7.4.6 / .NET SDK 7.0.203。Windows 実機ではない）:

- ワークフロー YAML の静的確認（パーサによる読み込み）。
- PowerShell 構文チェック: `build.ps1`、`verify-bandwidth.ps1` ともパース OK。
- `scripts/build.ps1` の実行動作（一時ソリューションで全分岐を検証）:
  - no-op 分岐（プロジェクト無し）→ exit 0。
  - ソリューション分岐 → restore / build / test 実行、exit 0。
  - プロジェクトのみ分岐（ソリューション無し）→ 個別 build、テストスキップ警告、exit 0。
  - 構文エラーある `scripts/*.ps1` → 検出して exit 1。
  - `.vcxproj` のみ → 明確なエラーで exit 1。
- テストプロジェクトの無いソリューションに対する `dotnet test` の exit 0（セクション 4）。

未実施・未検証:

- **GitHub Actions windows-latest runner 上での実行**: 結果は PR のチェックとして報告する（VELO-4 のコメント参照）。未実行の場合は成功扱いにしない。（更新: 以降の全 PR / `main` push で CI が実行され、結果は `DEVELOPMENT_STATUS.md` の検証ログに記録されている。）
- Phase 1 実際のプロジェクトのビルド/テスト:（VELO-4 時点ではプロジェクト未存在。）VELO-2 ソリューションはマージ済みで、`MultiLAN.sln` のビルド/テストは windows-latest CI で実行される — 結果は `DEVELOPMENT_STATUS.md` 参照。
- 実機帯域検証（M1 ゲート）: Windows 11 x64 実機 + LAN 内 10GbE サーバーが必要。未実施。
  （更新: 2026-12-22 に VELO-10 で実施済み・upload/download 両方向 定量中核 PASS・
  30秒×5回反復は 2026-12-31 に両方向で実施済み（定量中核 PASS — 付録H.6）・
  9 条件は PARTIAL のまま — T2b/T7 は未実施・`docs/ACCEPTANCE_RUNBOOK.md` 付録F.2/F.6/H.6 参照。）

### 6.1 VELO-8 受入ツールの検証状況（2026-12-17、macOS / pwsh 7.7.1 / .NET SDK 10.0.405）

実施済み（macOS 上。Windows 実機ではない — 誠実な報告）:

- `scripts/lib/VelocixAcceptance.ps1` / `nic-inventory.ps1` / `accept-physical-nics.ps1` /
  `scripts/tests/Test-VelocixAcceptance.ps1` の構文パース OK（CI の `build.ps1` step 1 と同じ
  静的パースを再帰で全 `scripts/*.ps1`（6 ファイル）に対し実施、失敗 0）。
- `scripts/tests/Test-VelocixAcceptance.ps1`: 純粋関数ロジック 81 項目 PASS
  （統計 / NIC フィルター判定 / `--nic` 曖昧性検出 / JSON・CSV 入出力の正常系・異常系）。
  **期待値はすべて合成データ由来** — 実測ではない。
- JSON パーサーの実 CLI クロスチェック: `MultiLAN.Cli` を .NET 10 でビルドし、
  macOS 上で `list --json` と `sink` + `transfer --json`（loopback）を実行、
  実出力を `ConvertFrom-AdapterListJson` / `ConvertFrom-TransferStats` に通して
  全フィールドの読み取りを確認（実機形状の完了後スナップショット
  `Established=0 / Closed=N / Failed=0` もフィクスチャとしてテストに収録）。
- 既存 .NET テスト: `dotnet test MultiLAN.sln -c Release` — 141 件全パス
  （Core 74 / Presentation 41 / Service 26、失敗 0。本 PR はスクリプト・ドキュメントのみのため影響なし）。

未実施・未検証（Windows 実機でのみ可能）:

- `nic-inventory.ps1` / `accept-physical-nics.ps1` の **Windows 実機実行全体**
  （`Get-NetAdapter` / `Get-NetAdapterStatistics` / `Get-NetRoute` 等の
  Windows 固有情報の取得と、物理 NIC を用いた実測）。セクション 9 の手順で実施すること。
- 帯域合算の定量実証（M1 ゲート）は本ツールの範囲外 — `VALIDATION_PLAN.md` セクション 3.3
  （`verify-bandwidth.ps1` + iperf3）が正本。

### 6.2 VELO-12（`--nic-exact` 完全一致 NIC 指定）の検証状況（2026-12-17、macOS / pwsh 7.7.1 / .NET SDK 11.0.101）

実施済み（macOS 上。Windows 実機ではない — 誠実な報告）:

- `dotnet build MultiLAN.sln -c Release` → 成功（警告 0 / エラー 0・9 プロジェクト）。
- `dotnet test MultiLAN.sln -c Release` → 191 件全パス（Core 101 / Presentation 41 /
  Service 26 / **Cli 23 新規**、失敗 0）。新規 `tests/MultiLAN.Cli.Tests`:
  `NicSelection` の解決ルール（一意・名/Id/ifIndex・大文字小文字・部分一致ではない・
  同名曖昧・候補外/IPv4 なしの個別結果・`--nic` 後方互換）+ ビルド済み `multilan.dll`
  の終了コード契約（**失敗パスと `--help` のみ — トラフィックは開かない**）。
- CLI 実行走査（macOS・ループバック・実アダプター名）: `--nic-exact <ifIndex>` /
  `<name>` / `<NAME>`（大文字違い）は exit 0・対象 1 NIC のみ転送。候補外アダプター
  （`lo0`）・不一致・`--nic`+`--nic-exact` 同時指定は**送信前に** exit 2・個別エラー。
- 全 `scripts/*.ps1`（9 ファイル）静的パース OK。
  `scripts/tests/Test-VelocixAcceptance.ps1` → 92 項目 PASS（`Test-NicExactNameAmbiguity`
  11 項目新規・合成データ）。

未実施・未検証（Windows 実機でのみ可能）:

- `accept-physical-nics.ps1` の **Windows 実機実行全体**（`--nic-exact` 経由の単独 NIC
  ベースライン、NIC カウンタ検証、Windows のアダプター Id（GUID）照合の実データ）。
  セクション 9 の手順で実施すること。macOS のループバック走査は Windows 上の
  NIC バインド（`IP_UNICAST_IF`）検証ではない。

### 6.3 VELO-18（nic-inventory 統計互換）の検証状況（2026-12-17、Windows 11 実機 / pwsh 7.6.11 + Windows PowerShell 5.1）

背景: Windows 11 ホスト差分で `nic-inventory.ps1` が `Get-NetAdapterStatistics` の箇所で
停止する。原因の実測（本機・NetAdapter モジュール 2.0.0.0）: 同 cmdlet には
`ByName`（`-Name`）/ `ByInstanceID`（`-InterfaceDescription`）のパラメーターセットしか
存在せず **`-InterfaceIndex` は存在しない**。これを渡すと `ParameterBindingException`
（`-ErrorAction` では抑止できない終了時エラー）→ スクリプトが exit 1（修正前の再現済み）。
加えて、個体により WMI/CIM 応答スタールで無期限ハングし得る防御としてアダプター単位の
タイムアウトを設けた。

修正内容（`scripts/nic-inventory.ps1` + `scripts/lib/VelocixAcceptance.ps1`）:

- `Get-NetAdapterStatisticsPlan`（純粋関数）: `(Get-Command ...).Parameters.Keys` から
  セレクターを計画（優先順 InterfaceIndex > Name > InterfaceDescription・大小文字無視）。
  cmdlet 自体が無い / いずれも非対応のときはカウンタ採取をスキップしてインベントリを
  継続する（カウンタは null + 診断表示）。
- `Invoke-AdapterStatisticsSnapshot`: 各アダプターの取得を子ランスペース +
  タイムアウト（既定 10 秒/アダプター）で実行。タイムアウトしたアダプターは
  Timeout 記録として打ち切り、スクリプトは完走する（打ち切りランスペースは
  Dispose のみで開放 — Stop は呼ばない。ハングしたガッターでも Dispose が即座に
  戻りプロセスが正常終了することを実測済み）。取得ロジックは注入式のため
  Windows 実機なしでモック検証可能。
- 診断: 「統計インスタンスなし」（`CmdletizationQuery_NotFound*` — 仮想 / 一部
  非対応アダプターでは正常的な状態）はサマリーに count としてのみ表示。
  タイムアウト / 予期しないエラーはアダプター名付きで警告。カウンタのない候補 NIC は
  個別に警告（カウンタ検証 — VELO-10 の送出検証 — ができないため）。
- JSON / CSV の出力スキーマ・NIC 識別・仮想 NIC 除外判定は変更なし。

実施済み（Windows 11 実機 — Killer E3100G 2.5GbE + USB Ethernet + Tailscale 構成、
`VALIDATION_PLAN.md` セクション 2 の想定と一致）:

- `nic-inventory.ps1` 完走: 修正前は exit 1（`ParameterBindingException`）→ 修正後は
  pwsh 7.6.11 で完走。本機モジュールは `-InterfaceIndex` 非対応のため `-Name`
  セレクターを選択（フォールバックの動作確認）。
- 実カウンタ採取: 統計インスタンスを持つアダプター（Killer E3100G / Wi-Fi / Tailscale）は
  SentBytes / ReceivedBytes が入る。TAP-Windows / Bluetooth / USB Ethernet はインスタンス
  なし（`CmdletizationQuery_NotFound_Name` / ObjectNotFound — locale 非依存の識別子）→
  診断サマリーに分類され、警告ではない。
- タイムアウト機構: 模擬的なハング（Start-Sleep 60 秒）が TimeoutSec で打ち切られ、
  後続アダプターの処理が継続することを計測（モックテストにも同様に収録）。
- `scripts/tests/Test-NicInventoryStatistics.ps1`（新規・CI 追加済み）: セレクター計画 +
  モックガッター（正常 / 例外 / $null / ハング / プロパティ欠如 / 空入力 /
  セレクター受け渡し / 不正ガッターテキスト）の全パス。
- `scripts/tests/Test-VelocixAcceptance.ps1`: 既存の純粋関数の回帰なし。
- 全 `scripts/*.ps1` の静的パース OK（`build.ps1` step 1 と同じ検査）。

未実施・未検証（誠実な報告）:

- Windows PowerShell 5.1 でのスクリプト全体実行は未検証。リポジトリのスクリプトは
  UTF-8（BOM なし）規約であり、5.1 は非日本語ロケールホスト（本機: 英語ロケール）で
  BOM なし UTF-8 の日本語を ANSI として誤デコードし構文解析に失敗する
  （**修正前のスクリプトでも同一に失敗するため既存の制限** — 本修正のスコープ外。
  日本語ロケール環境では 5.1 も動作する見込みだが未確認）。VELO-18 の機構
  （子ランスペース / タイムアウト / 注入式ガッター）は 5.1 上で ASCII のみの
  テストハーネスにより別途検証済み（タイムアウト / 例外捕捉 / 実 cmdlet の
  オートロード / 実 `-Name` 呼び出し / インスタンスなし分類の全経路 PASS）。
- `dotnet build / test` は本機で未実行（本機の SDK は 8.0.428 のみでソリューションは
  net10.0 ターゲット — **既存の環境制約**。本 PR は `src/` / `tests/` の .NET コードを
  変更しておらず、CI は .NET 10（setup-dotnet）で実行される）。
- `-InterfaceIndex` セレクターの経路はモック検証のみ（本機モジュールは当該パラメーターを
  サポートしないため、サポート環境での実機経路は未計測）。
- 実際の WMI ストール（ドライバー / プロバイダー起因の実ハング）は再現できていない —
  タイムアウト経路は模擬ハングでの検証。
- **帯域合算・受信側 sink・Tailscale 併存・停止後復元は本修正の範囲外であり、
  成功扱いしていない**（VELO-10 の実機ゲート — セクション 9）。同じ
  `-InterfaceIndex` パターンは `accept-physical-nics.ps1` / `verify-bandwidth.ps1`
  にも存在していた（本 issue の変更対象外）— **VELO-20 で解消済み**: 前者の計測経路は
  VELO-18 のセレクター計画 + アダプターごとタイムアウト + `PerfCounterRaw`
  フォールバックに結線済み（PR #18・MURAKUMO 実機検証済み）、後者は VELO-27 で
  同機構 + PASS/FAIL/NOT_OBSERVABLE の三値判定に結線済み（PR #23）。M1 ゲート
  （正本 iperf3 経路）自体は当時 LAN 内 iperf3 サーバー不在のため**未実行**だった
  （更新: 2026-12-22 に VELO-10 で受信側リスナ起動ののち実施済み・両方向 定量中核 PASS・
  30秒×5回反復は 2026-12-31 に両方向で実施済み（定量中核 PASS — 付録H.6）・
  9 条件は PARTIAL のまま — T2b/T7 は未実施・`docs/ACCEPTANCE_RUNBOOK.md` 付録F.2/F.6/H.6）。

## 7. Phase 4: Windows サービスの実行と登録（`MultiLAN.Service`）

設計は `docs/adr/0004-service-host-and-ipc.md`。ホストロジックは OS 中立で、コンソール実行と
SCM 実行で同一コードパスを使う。

### 7.1 コンソールモード（開発・テスト用・管理者不要）

どの OS でもそのまま実行できる（NIC 検出は読み取りのみ）。

```powershell
dotnet run --project src/MultiLAN.Service -- --console
# またはビルド済み DLL から:
dotnet src/MultiLAN.Service/bin/Release/net10.0/MultiLAN.Service.dll --console
```

- `--console` は Windows でのみ意味を持つ（SCM から起動された場合でもコンソールモード強制）。
  非 Windows では常にコンソールモード。
- 停止は Ctrl+C（Windows コンソール）/ SIGTERM。停止時にネットワーク設定への変更は行わない。
- 設定は `appsettings.json` の `MultiLANService` セクション（パイプ名・サイズ上限・
  同時接続数・再検出間隔など。既定値は同ファイル参照）。
- コンソールモードは既定でファイルログを書かない。必要なら環境変数
  `MultiLANService__FileLog__Directory` に絶対パスを指定する（`docs/RELEASE_AND_INSTALL.md` §3.3）。
- コンソールモードではアプリ別設定もファイルに保存しない。必要なら環境変数
  `MultiLANService__AppRulesFile` に絶対パスを指定する（VELO-103）。
- 分散方式も、コンソールモードでは `MultiLANService__EngineStrategyFile` に絶対パスを指定しない限り
  読み込みも保存もしない（VELO-294）。

### 7.2 Windows サービス登録（**管理者権限必須・CI 対象外・実機未検証**）

以下は Windows 11 実機でのみ実行・検証可能。本コミット時点では**未実施**（macOS 上の
開発・自動テストのみ。誠実な報告方針に従い未検証を未検証と明示する）。
実機ゲート G2 の実行手順（MSI インストール・SCM ライフサイクル・イベントログ・パイプ ACL・
GUI 実接続の統合チェックリスト）は `docs/ACCEPTANCE_RUNBOOK.md` §2 を参照。

```powershell
# 管理者 PowerShell:
dotnet publish src/MultiLAN.Service -c Release -o C:\tools\multilan-service
sc.exe create MultiLAN binPath= "C:\tools\multilan-service\MultiLAN.Service.exe" start= auto
# データディレクトリ: MSI を使わない場合は、MSI と同じ権限を手動で設定する
#   （S-1-5-19 = LocalService、S-1-3-4 = OWNER RIGHTS — RELEASE_AND_INSTALL §3.3 / §4.1）
# 既存ディレクトリの明示的な ACE が残らないよう、先に /reset で継承 ACL へ戻してから /inheritance:r で継承を外し、必要な SID だけ付与する
# （/grant:r は指定 SID の許可を置き換えるだけで、他の SID の既存許可は消さないため）
New-Item -ItemType Directory -Force "$env:ProgramData\VELOCIX\config" | Out-Null
icacls "$env:ProgramData\VELOCIX" /reset
icacls "$env:ProgramData\VELOCIX" /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" "*S-1-5-19:RX" "*S-1-3-4:(OI)(CI)(RC)"
icacls "$env:ProgramData\VELOCIX\config" /reset
icacls "$env:ProgramData\VELOCIX\config" /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" "*S-1-5-19:(OI)(CI)M" "*S-1-3-4:(OI)(CI)(RC)"
# 確認: 次の SID 以外（Users など）が表示されないこと。表示されたらこの手順をやり直す
icacls "$env:ProgramData\VELOCIX" ; icacls "$env:ProgramData\VELOCIX\config"
New-Item -ItemType Directory -Force "$env:ProgramData\VELOCIX\logs" | Out-Null
icacls "$env:ProgramData\VELOCIX\logs" /reset
icacls "$env:ProgramData\VELOCIX\logs" /inheritance:r /grant "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" "*S-1-5-19:(OI)(CI)M"
sc.exe start MultiLAN
# 確認: サービス管理スナップイン / Get-Service MultiLAN
# 削除: sc.exe stop MultiLAN; sc.exe delete MultiLAN
```

- サービス名は `MultiLAN`（`MultiLANServiceOptions.DefaultServiceName`）。
- パイプ ACL（SYSTEM + Administrators FullControl / INTERACTIVE ReadWrite + Synchronize — VELO-31 で
  ReadData|WriteData のみだった不具合を修正、ADR 0011 §6）は サービス側でパイプ生成時に設定する。非対話・非管理者ユーザーは接続拒否される
  （GUI 側は「権限不足」として明示表示 — エラー契約は ADR 0004）。
- GUI（`MultiLAN.Desktop`）はパイプ `MultiLAN.Ipc.v1` へ 1 秒ごとにポーリング接続する。
  サービス停止中は unavailable 表示で通常動作。

### 7.3 CI で実行されるもの / されないもの

| 項目 | CI | 備考 |
|---|---|---|
| `MultiLAN.Service` のビルド・単体/結合テスト（実パイプ IPC・E2E 転送統計） | はい | クロスプラットフォーム（Windows runner では実際の名前パイプ API 経由） |
| SCM 登録・開始/停止/復旧・実 ACL 強制・イベントログ・電源イベント | **いいえ — 実機手動** | 上記 7.2 の手順と `DEVELOPMENT_STATUS.md` の実機受入ゲート 8 参照 |

## 8. 保守メモ（変更時は本ガイドも更新すること）

- `global.json` を導入したら: ワークフローの `dotnet-version` を整合させる（セクション 4）。
- C++ プロジェクトを導入したら: `build.ps1` を Msbuild/Vsbuild へ拡張し、セクション 1 / 4 を更新。
- VELO-2 ソリューションがマージされたら: CI が実際にビルド/テストすることを確認し、セクション 0 の現状記述とセクション 6 の検証状況を更新。
- 実機検証を CI の成功条件に追加しないこと（セクション 2 / 3 の境界 — スクワッドルール「モックと実測を区別し、未検証は未検証と明示する」）。
- サービスのログ文言（`MultiLANServiceHost` / `EngineSession` / `IpcServer`）を変えたら
  `scripts/lib/VelocixLongRun.ps1` の `Measure-ServiceLogEvidence` パターンと
  `docs/BUILD_GUIDE.md` セクション 11.5 を更新する（ログエビデンス集計の同期）。
- IPC プロトコル（`IpcProtocol` / メソッド / フィールド）を変えたら
  `scripts/lib/VelocixIpc.ps1` の IPC クライアント（`observe-longrun.ps1` が利用 —
  VELO-74 に抽出。ロジックテストは `scripts/tests/Test-VelocixIpc.ps1`）とセクション 11.5 の
  サンプルスキーマを更新する（観測ハーネスはプロトコルバージョン 1 の読み取り専用メソッドのみを
  使用する。VELO-31 の `proxy.start` / `proxy.stop` 書き込みメソッドは使わない — ADR 0011）。

## 9. 物理 NIC 実機受入ゲート手順（VELO-8）

Windows 11 x64 実機で、製品 CLI（`MultiLAN.Cli`）と LAN 内の外部 TCP 受信側を組み合わせた
**単独 NIC / 複数 NIC の再現可能な比較測定**と、**実送出 NIC 確認（NIC カウンタ検証）**を
第三者が実行する手順。ツールのロジックは macOS 上で静的検証済みだが、**スクリプト自体の
Windows 実機実行は未検証**（セクション 6.1）。

### 9.1 必要環境・準備

| 項目 | 要件 |
|---|---|
| 測定側マシン | Windows 11 x64、物理 NIC 2 本以上（Up・IPv4 あり）、PowerShell 5.1 以上（7 推奨） |
| 受信側マシン | LAN 内で到達可能な任意のマシン。**.NET 10 SDK** またはビルド済み `multilan`（受信側は `multilan sink` のみで可） |
| 測定側のビルド | .NET 10 SDK（スクリプトが `dotnet build src/MultiLAN.Cli -c Release` を自動実行）または `-CliPath` / `-SkipBuild` で既ビルド指定 |
| Tailscale（任意） | H3（Tailscale 併存）を検証する場合のみ。`-CheckTailscale` 指定時は Tailscale の存在が**必須**（不在なら FAIL — 黙って成功にしない） |
| 権限 | **管理者権限不要**。ドライバー導入なし。Windows ネットワーク設定の変更なし（読み取りのみ） |

受信側の起動（**受信側マシンで**・常駐させる）:

```powershell
multilan sink --port 5201
# または（リポジトリから）:
.\scripts\verify-bandwidth.ps1 -Sink -ListenPort 5201
```

> **注意: `iperf3 -s` は `multilan transfer` と非互換。** iperf3 は独自制御プロトコルを
> 要求し、`multilan transfer` の生バイト列書き込みを受け付けない。iperf3 ベースの帯域
> 測定は `scripts/verify-bandwidth.ps1`（M1 ゲート、セクション 3）の役割であり、本ゲート
> では使用しない。受信側は必ず**生 TCP シンク**（`multilan sink` 等）であること。

### 9.2 手順

```powershell
cd <リポジトリ ルート>

# 1. 事前診断（読み取り専用・トラフィック生成なし・初回は必須）
.\scripts\nic-inventory.ps1 -SampleIntervalSec 10
#    → 全アダプター / 物理候補判定（除外理由付き）/ ifIndex / IP / リンク速度 /
#      Get-NetAdapterStatistics カウンタ差分 / Tailscale 状態 / 既定ルート
#    → 候補 NIC が 2 本未満ならここで中断してアダプター状態を確認

# 2. 受入測定（単独 NIC ベースライン → 複数 NIC 同時 → 検証 → 判定 → 永続化）
.\scripts\accept-physical-nics.ps1 -ServerIp 192.168.1.50 -Runs 3 -CheckTailscale

# （任意）復元チェックに DNS プローブを追加:
#   -RestoreProbeDomain example.com
```

スクリプトが自動で実施する内容（`accept-physical-nics.ps1`）:

1. 受信側の生 TCP 接続 + 64 バイト カナリア書き込みの事前チェック（接続性確認）。
2. `multilan list --json` による製品の候補 NIC 検出 + `Get-NetAdapter` 診断との
   cross-check（判定差は**情報のみ** — 両者は判定基準が異なる）。
3. NIC 指定の曖昧性事前検出（9.3 参照）。CLI が `--nic-exact` をサポートする場合は
   `multilan --help` の出力で判定し、完全一致する名前が全アダプター中複数個ある
   NIC のみ BLOCKED。非対応の古い CLI では `--nic` 部分一致の曖昧性検出にフォールバック。
4. 単独 NIC ベースライン: 候補ごとに `multilan transfer --nic-exact <name>`
   （`--nic-exact` 非対応の古い CLI では `--nic <name>`）を `-Runs` 回。
   各 run で (a) 対象 NIC のカウンタ増分 >= `MinSentRatio`(0.9) x アプリ転送量、
   (b) 対象外 NIC の静寂（<= max(1MB, 転送量 x 0.5%)）、(c) PerNic に対象外 NICが
   混入していないこと、を検証。
5. 複数 NIC 同時: 全候補を `--connections`（NIC 数 x `ConnectionsPerNic`）で
   `multilan transfer`（`--nic` 不使用）を `-Runs` 回。全 NIC で転送成立
   （分散成立）+ NIC ごとのカウンタ検証。
6. 統計: 平均・中央値・CoV（変動係数）+ 合算比（Aggregate 平均 / 最速単独 NIC 平均）
   と合算効率（Aggregate 平均 / 単独平均の合計）。
7. H3（`-CheckTailscale` 時）: Tailscale アダプター/ルート/`tailscale status` の前後比較。
8. H4: 停止後復元 — 受信側 TCP 再接続 +（任意）DNS で PASS / FAIL を決める。
   既定ルート (0.0.0.0/0) と、その経路が使う IPv4 インターフェースメトリックの前後比較は
   **記録のみで、判定には影響しない**（VELO-119）。JSON の `Restore`:
   - `RouteStatus`: `Unchanged` / `Changed` / `Indeterminate`（取得失敗・欠測で判定不能）。理由は `RouteDetail`。
   - `RoutesUnchanged`: true / false / **null = 判定不能**。
   - `RoutesBefore` / `RoutesAfter`: 従来の文字列形式。既定経路 0 件は空配列、**取得失敗は null**。
   - `RouteSnapshotBefore` / `RouteSnapshotAfter`: 取得状態と `InterfaceMetric` を含む詳細。
   - `RouteStatus` がない VELO-119 より前の成果物では、`RoutesUnchanged=true` かつ前後が空の場合、
     取得失敗と区別できない。インターフェースメトリックの変化も検出していない。
9. 永続化: 起動ごとに `artifacts\acceptance\run_<stamp>_<GUID>\` を作成する（親は `-OutputDir` で指定可能）。
   コンソールの「実行証跡」に表示されるディレクトリを単位に、同じ実行の JSON・CSV・生ログを参照する。
   CLI ヘルプ、list、transfer と任意の Tailscale 観測は、標準出力と対応する `.err` が対になる。
   - `acceptance_<stamp>.json` — 実行パラメータ・候補・統計・チェック一覧・総合判定・run 一覧・注記
   - `acceptance_runs_<stamp>.csv` / `acceptance_pernic_<stamp>.csv` — run ごと / NIC ごとの
     カウンタ増分・比・Verified
   - `list_<stamp>.json` / `transfer_*.json` — CLI の生 JSON（再解析可能な原件）

### 9.3 判定の読み方

| 判定 | 終了コード | 意味 |
|---|---|---|
| PASS | 0 | 全チェック充足（送出検証・分散・定量条件・H3/H4） |
| PARTIAL | 0 | 測定は完了したが比較が不完全（候補 1 本のみ / NIC 指定が曖昧で BLOCKED NIC あり / 単独ベースライン未測定）。**PARTIAL を成功扱いにしない** — 理由（`VerdictNotes`）を確認すること |
| FAIL | 1 | 実測信号が基準未達、または H3/H4 失敗、または送出検証失敗 |

**NIC 指定と曖昧性（VELO-12: `--nic-exact`）**:

- `multilan transfer --nic-exact <name|id|ifIndex>` は**完全一致**で NIC を 1 本に
  絞り込む（部分一致なし・トリムなし・大文字小文字を区別しない OrdinalIgnoreCase）。
  照合対象はアダプター名 / アダプター Id（Windows の GUID）/ IPv4 ifIndex
  （`multilan list --json` の `IPv4InterfaceIndex`・10 進整数のみ・0 は不一致）。
  **送信前に検証**され、不一致・複数一致（曖昧 — 推測で実行しない）・候補外
  アダプター（除外理由を表示）・候補だが有効 IPv4 なしのいずれも exit 2 で個別の
  エラー終了する（トラフィックなし）。`--nic` との同時指定も exit 2（排他）。
- 本スクリプトは `multilan --help` の出力で `--nic-exact` サポートを判定する
  （古い CLI は未知のオプションを黙って無視し得るため仮定しない）。対応 CLI では
  単独 NIC ベースラインが `--nic-exact <name>` を使用し、「Ethernet」と
  「Ethernet 2」の包含関係による曖昧性は解消される。BLOCKED になるのは
  **完全一致する名前が重複する NIC**のみ（判定は `list --all --json` の全件名による
  事前チェック。Id / ifIndex は Windows 上でアダプターごとに一意なため、名前以外の
  クロスフィールド衝突は CLI の exit 2 = 送信前失敗が受け皿）。
- `--nic-exact` 非対応の古い CLI では従来どおり `--nic <name>`（部分一致・
  `Contains`）にフォールバックする。この場合、他候補名がターゲット名を含む構成では
  単独 NIC を一意に指定できず、本スクリプトは実行前に曖昧性を検出し該当 NIC の
  単独ベースラインを **BLOCKED**（run 0 行として記録、統計に混入させない）として
  総合判定を PARTIAL にする。→ `--nic-exact` 対応 CLI への更新で解消。
- 複数 NIC 測定（NIC 指定フラグ不使用）はどちらのモードでも影響を受けない。

**注意**:
- スループットはアプリレベル（CLI の書き込みバイト数）。実送出の主要根拠は NIC カウンタ検証。
- 経過時間は CLI プロセス起動 + 接続確立を含む → スループットは**下限値**。
- カウンタ増分には実行中の他トラフィック（Tailscale keepalive 等）ノイズが含まれ得る →
  測定中は他の大容量転送を行わないこと。
- 本スクリプトの判定は「製品 CLI の実機受入ゲート」。**M1 ゲートの帯域合算定量基準
  （Aggregate >= 1.8x 等）の正本は `docs/VALIDATION_PLAN.md` セクション 3.3**
  （`verify-bandwidth.ps1` + iperf3 サーバー）。本ツールは `-MinAggregationRatio` /
  `-MaxCoV` で同じ既定値を参考チェックするが、M1 ゲート判定の代替ではない。
- トラフィックは `-ServerIp` で明示指定した受信側へのみ送信する（既定値なし =
  意図しない宛先を作らない）。既定転送量は控えめ（4 接続 x 8MB/接続/run）。
  実行前にスクリプトが予定転送量と送信先を表示する。

### 9.4 ツール自身のロジック検証（macOS / CI でも可）

```powershell
pwsh -File scripts/tests/Test-VelocixAcceptance.ps1   # 純粋関数 92 項目（合成データ）
```

このテストはスクリプトの**ロジック**（統計・フィルター判定・JSON パース）を検証するもので
あり、実機での帯域計測や Windows 固有情報の取得は検証しない。それらは 9.1–9.3 の
実機手順が正本。

## 10. リリースマニフェスト検証 & MSI パッケージング（VELO-9 / VELO-22 / VELO-41）

設計の正本は `docs/RELEASE_AND_INSTALL.md`。機械可読 SSOT は
`installer/release-manifest.json`（配布対象ファイル一覧・設定の初期値・インストール/
アンインストール範囲・安全フラグ・将来ゲート G1–G4）。VELO-22 がゲート G4 を一部
（WiX v5 MSI 定義 `installer/wix/` + マージ publish + ビルド済み MSI の静的検査 +
バージョン同期）として実装した（セクション 10.2/10.3）。VELO-41 がリリース publish
パイプライン（再現可能な共通入口 `scripts/build-release.ps1` + ランタイム前提 静的検査
`scripts/verify-release-prerequisites.ps1` + CI 前提検査ステップ / ペイロード成果物保存）を
実装した（セクション 10.1/10.2）。インストール時 .NET ランタイム存在検出は VELO-48 が
実装し、VELO-68 がレビュー P1/P2 のフレームワーク単位検出（`netfx:DotNetCompatibilityCheck`）
へ改修した（セクション 10.1〜10.3）。

### 10.1 実行方法（読み取り専用・任意 OS）

```powershell
# 静的チェックのみ（マニフェスト <-> リポジトリ実物の整合。リポジトリへの変更なし）
pwsh -File scripts/verify-release-manifest.ps1

# + publish 構成検査（各コンポーネントを win-x64 framework-dependent で publish し、
#   requiredFiles の存在と runtimeconfig.json のランタイム宣言を実物検証。
#   一時ディレクトリへ成果物を書き込むが、ソース/ネットワーク/サービス登録には触れない）
pwsh -File scripts/verify-release-manifest.ps1 -CheckPublishOutput

# 検証ロジック自身の単体テスト（合成データ + VELO-41 の前提検査ロジック +
#   実リポジトリ統合スモーク）
pwsh -File scripts/tests/Test-VelocixReleaseManifest.ps1
```

終了コード: 0 = 全チェック合格 / 1 = error 指摘あり。

**リリース成果物の再現生成 共通入口（VELO-41）:**

```powershell
# publish 成果物 + ランタイム前提検査（macOS/Linux でも可 — win-x64 向け）
pwsh -File scripts/build-release.ps1

# フルパイプライン（+ WiX MSI ビルド + inspect-msi.ps1 静的検査。Windows のみ）
pwsh -File scripts/build-release.ps1 -BuildMsi

# マージ publish 成果物の前提検査のみ（既存の installer/wix/publish を検査）
pwsh -File scripts/verify-release-prerequisites.ps1
```

`build-release.ps1` のフェーズ: **[1/4]** バージョン入力整合（manifest ↔
`Directory.Build.props` ↔ `.wixproj` — 乖離なら成果物を生成する前に失敗）→
**[2/4]** マージ publish（`publish-components.ps1`）→ **[3/4]** リリース前提の静的検査
（`verify-release-prerequisites.ps1` — .NET 10 ランタイム宣言 / PE x64 /
framework-dependent / アセンブリバージョンを明示的な PASS/FAIL で検査）→
**[4/4]**（`-BuildMsi` のみ・Windows 専用）MSI ビルド + `inspect-msi.ps1`。
終了コード: 0 = 全フェーズ合格 / 1 = いずれかのフェーズ失敗（[NG] 行に check 名・
ファイル名・実値が出る）/ 2 = `-BuildMsi` を非 Windows で指定（検査不能）。

**前提検査（`verify-release-prerequisites.ps1`）の境界:** これは「成果物が manifest の
配布前提（Windows 11 x64 / .NET 10 / framework-dependent）を正しく宣言しているか」の
静的検査（PE ヘッダーとアセンブリメタデータのみを読み、実行しない）である。
**ターゲットマシンに .NET ランタイムがインストール済みであること・MSI のインストールが
成功すること・署名済みであることの証明ではない**（ゲート G1/G2 — セクション 10.3）。
インストール時のランタイム存在検出は本スクリプトの役割ではなく、MSI 自体に実装済み
（VELO-48 実装 + VELO-68 フレームワーク単位検出への改修 — `netfx:DotNetCompatibilityCheck`
+ `Launch` 条件・`docs/RELEASE_AND_INSTALL.md` §3.6）で、CI が静的検査する（セクション 10.2
ステップ 5）。**MSI を実機で実行した際の検出/停止動作は未検証（G2 — G4 の残項目、
`docs/ACCEPTANCE_RUNBOOK.md` §8）。**

### 10.2 CI での実行

`.github/workflows/windows-ci.yml` の `build-test` ジョブが 10.1 の 3 つをすべて実行する
（ロジックテスト → 静的検証 → publish 構成検査）。加えて VELO-22 の独立 `package-msi`
ジョブ（windows-latest。VELO-41 で前提検査 + ペイロード成果物保存を追加）が以下を
順に実行する:

1. `scripts/verify-release-manifest.ps1` — マニフェスト ↔ リポジトリ / バージョン同期
   （`Directory.Build.props`）/ WiX 同一性（`.wixproj`）の静的整合（読み取り専用）。
2. `scripts/publish-components.ps1` — 3 コンポーネントを win-x64 framework-dependent で
   単一ディレクトリへマージ publish（MSI ペイロード・`*.pdb` 除外）。
3. `scripts/verify-release-prerequisites.ps1`（VELO-41）— マージ publish 成果物の
   リリース前提 静的検査（.NET 10 ランタイム宣言 / PE x64 / framework-dependent /
   アセンブリバージョン = product.version）。失敗時は [NG] 行に check 名・ファイル名・
   実値が出る（原因特定可能なログ）。MSI ビルドより前に実行し fail fast する。
4. `dotnet build installer/wix/MultiLAN.Installer.wixproj` — WiX v5 で
   `VELOCIX-<version>-x64.msi` をビルド（v5 固定 = v6/v7 の OSMF EULA ゲート回避）。
5. `scripts/inspect-msi.ps1`（Windows 専用）— ビルド済み MSI を Windows Installer
   データベースとして開き（読み取り専用）manifest と突き合わせる静的検査: Property /
   File / ServiceInstall / ServiceControl（レイアウト・サービス登録）、ログディレクトリの
   DACL（Directory / CreateFolder / MsiLockPermissionsEx — VELO-98）、インストール時
   ランタイム検出の足場（`Wix4NetFxDotNetCheck` / CustomAction / Binary / シーケンス /
   `LaunchCondition` — VELO-48/68）、Authenticode 署名状態 `NotSigned`（VELO-94 /
   ADR 0017）。**インストールしない。**
6. 未署名 MSI 成果物のアップロード（`velocix-msi-unsigned`）。
7. マージ publish ペイロード成果物のアップロード（`velocix-publish-payload`・VELO-41 —
   独立レビューが MSI ペイロード自体を CI 成果物として確認できるようにする）。

Windows CI runner で確認済み（VELO-22: run 50169494913 / commit `34f595a`）: MSI
ビルド成功、`inspect-msi.ps1` PASS（File 46 ファイル・サービス登録/プロパティテーブルの
manifest 整合・error 0 / warning 0）。VELO-41 の前提検査ステップ + ペイロード成果物と
VELO-48/68 の検出足場検査（ステップ 5）の CI 実行結果は該当 PR の CI run を正本とする
（macOS ローカルでは
`build-release.ps1` フェーズ 1–3 の PASS を確認済み — Windows 実機でのインストール
成功ではない）。詳細は `docs/RELEASE_AND_INSTALL.md` セクション 9/10 と
`DEVELOPMENT_STATUS.md` の VELO-22 セクション。

### 10.3 検証しないもの（→ 将来ゲート）

MSI の**ビルド**と静的検査は実装済みで Windows CI で確認済み（VELO-22 — セクション 10.2）。
リリース publish パイプライン（再現可能な共通入口 + 前提検査 + ペイロード成果物保存）は
VELO-41 で実装済み（セクション 10.1/10.2）。インストール時 .NET ランタイム存在検出は
VELO-48/68 で実装済みで、CI が静的検査する（セクション 10.1/10.2）。
**未実施（成功扱いにしない）**: MSI のインストール/アップグレード/アンインストールの
**実行**と SCM でのサービス登録・開始/停止/復旧・イベントログ・実パイプ ACL 強制（G2 —
実行 runbook は `docs/ACCEPTANCE_RUNBOOK.md` §2）、
コード署名（G1 — **CI がビルドする MSI は未署名で、CI はインストールしない**）、
WFP ドライバーの導入・署名と live WFP 登録・実トラフィック誘導（G3 — managed
arm/teardown 結線は VELO-44 でコードレベル実装済みだが、live 検証は未実施）、
インストーラー UX での実機ランタイム検出動作（G4 の残 —
検出・停止条件は VELO-48/68 で WiX の `netfx:DotNetCompatibilityCheck` + `Launch` 条件として
実装済みでセクション 10.2 ステップ 5 が静的検査するが、MSI を実機で実行する G2 は未実施 —
`docs/ACCEPTANCE_RUNBOOK.md` §8）、Windows 実機での GUI 実行。**CI の MSI の成功は「再現可能な
ビルド + レイアウト/サービス登録表/検出足場の静的整合 + 成果物の前提宣言の静的整合 +
署名状態（`NotSigned`）の静的強制」であり、Windows インストールの成功ではない**
（セクション 3 の境界原則と同じ）。

### 10.4 保守メモ

- `appsettings.json` の既定値を変えたら manifest の `configDefaults` も更新する
  （検証が不一致を検出して失敗する — 設定ドリフトをレビュー可視にするため）。
- IPC の破壊的変更は `IpcProtocol.Version` bump + パイプ名変更 + manifest 更新
  （検証がコード定数との同期を強制する）。
- 新しいコンポーネントは manifest に追加する（csproj の実在・AssemblyName/TFM/
  entryPoint を検証）。詳細は `docs/RELEASE_AND_INSTALL.md` セクション 9.4。
- 製品バージョンの更新は `Directory.Build.props` の `VelocixProductVersion`・
  manifest の `product.version`・`installer/wix/MultiLAN.Installer.wixproj` の
  `ProductVersion` を同値にする（`Test-PackagingConsistency` / CI が不一致を検出して
  失敗する — セクション 10.2）。
- MSI の同一性（ProductName / UpgradeCode / ServiceName 等）を変えるしたら
  `installer/wix/MultiLAN.Installer.wixproj` と manifest の `packaging` / `service` を
  同時に更新する（検証が不一致を失敗させる）。

## 11. Phase 7: 長時間運転・復旧・Tailscale 併存 検証計画（VELO-16）

`docs/ROADMAP.md` の Phase 7（プロファイリング、リーク、高帯域、長時間 5〜24 時間、再起動、
多数接続、NIC 切断復旧、Tailscale 実機、Speedtest）について、**Windows 実機なしで先行できる
検証（計画・観測仕様・ロジック検証）**と、**後に Windows 11 実機で実施するゲート手順**を
定義する。帯域合算そのものは本节のスコープではない — M1 ゲート
（`docs/VALIDATION_PLAN.md`・`scripts/verify-bandwidth.ps1`）と物理 NIC 受入
（`scripts/accept-physical-nics.ps1`・セクション 9）が正本。

### 11.1 スコープと原則

- 検証対象はサービスの**ライフサイクルと可観測性**: 長時間運転、NIC 抜き差し（フラップ）と
  安全な再参加、サービス再起動・復旧、Tailscale 併存、停止後の復元、多数接続。
- **読み取り専用**: 観測は Phase 4 の IPC 読み取り専用メソッド（status / nics / statistics）のみ。
  ドライバー導入・ネットワーク設定変更・管理者権限・トラフィック生成はしない
  （Phase 4 サービスはトラフィックを誘導しないため、既定の長時間観測では統計はゼロのままで正常）。
- **モックと実測を区別する**（スクワッドルール）: 合成データによるロジック検証（Tier A）は
  実機検証として書かない。未実施の Windows 項目（Tier B）は成功に数えない。
- 判定の性格: 短時間観測の PASS は「観測パイプラインとサービスライフサイクルが当該時間帯に
  健全だったこと」を示すものであり、5〜24 時間の長時間安定性の**証明ではない**。

### 11.2 Tier A: macOS / CI で実行可能（実機不要）

| 項目 | コマンド | 検証状況（2026-12-17・macOS / pwsh 7.7.1） |
|---|---|---|
| 長時間観測 解析ロジック（合成データ 127 項目） | `pwsh -File scripts/tests/Test-VelocixLongRun.ps1` | 実施済み・全合格 |
| IPC クライアント ロジック + 読み取り/書き込みタイムアウト（合成パイプ 42 項目・VELO-74） | `pwsh -File scripts/tests/Test-VelocixIpc.ps1` | 実施済み・全合格（2026-12-22・本机 42/42 × 3 回 — 2 回目レビュー修正: 書き込みパスもバウンド `Write-ExactStreamBytes`・F4 回帰 2 形状（accept→読み取り→沈黙 / accept されないパイプ）。Windows CI ステージで完走を再現観測） |
| 受入ツール ロジック（合成データ 92 項目） | `pwsh -File scripts/tests/Test-VelocixAcceptance.ps1` | 実施済み・全合格 |
| .NET 単体/結合テスト（263 件） | `dotnet test MultiLAN.sln -c Release` | 実施済み・全合格 |
| 観測ハーネス smoke（managed: サービス自動起動 + IPC サンプリング + 判定） | `pwsh -File scripts/observe-longrun.ps1 -DurationSec 25 -SampleIntervalSec 5` | 実施済み・5/5 サンプル・PASS |
| 観測ハーネス smoke（attach: 外部起動サービスへ接続 + プロセス追跡） | `pwsh -File scripts/observe-longrun.ps1 -Attach -ServicePid <pid> -DurationSec 15` | 実施済み・3/3 サンプル・PASS |

Tier A が**証明しないもの**（明示 — 未検証のまま完成と書かない）:
Windows 実機での実際の NIC リンクイベント検知（ケーブル抜き差し → OS 報告の変化）、
実名前パイプ ACL の強制、SCM での登録・再起動・復旧、物理 NIC の帯域合算、
Windows 上の Tailscale アダプタの実際の挙動、長時間運転にわたるメモリ挙動、
`observe-longrun.ps1` 自体の Windows 実機実行（macOS 上の実行走査のみ）。

### 11.3 Tier B: Windows 11 実機ゲート（すべて未実施 — 成功に数えない）

前提: Windows 11 x64 実機、物理 NIC 2 本以上、.NET 10 ランタイム（または SDK）、
PowerShell 5.1 以上（7 推奨）。再起動シナリオ（B3）は SCM 登録済みサービスが前提
（セクション 7.2 — 管理者権限必須・CI 対象外）。

> B1〜B8 の実行手順・権限/物理操作・エビデンス保存先・PASS/PARTIAL/FAIL 判定の統合 runbook は
> `docs/ACCEPTANCE_RUNBOOK.md` §6（G2 等の残存ゲート全体は同文書）。本表がシナリオの正本。

| # | シナリオ | 手順（要点） | 証拠 / 判定 | 状態 |
|---|---|---|---|---|
| B1 | 長時間運転 5〜24 時間 | `observe-longrun.ps1 -Attach -ServicePid (Get-CimInstance -ClassName Win32_Service -Filter "Name='MultiLAN'").ProcessId -DurationSec 28800`（8 時間）または `86400`（24 時間）。別ターミナルで観測し、サービスログも保存（pid は `Get-CimInstance` で取得 — `Get-Service` には PID プロパティがなく `(Get-Service MultiLAN).PID` は `$null`: VELO-97） | summary JSON: 可用性 >= 99%、Error 状態なし、予期しない再起動なし、メモリ傾向は報告のみ（リーク absence の証明ではない） | **未実施** |
| B2 | NIC フラップ / 再参加 | 観測中にケーブルを抜き差し（各 NIC 3〜5 回・間隔 30 秒以上）。`Get-NetAdapter` でリンク状態を確認しながら | events CSV: `health-change`（Available→Stopped→Revalidating→Available 相当の遷移列）、`stats-reset` がエンジン再構築として説明可能、`uptime-reset` なし（サービスは再起動しない） | **未実施** |
| B3 | サービス再起動 / 復旧 | 観測を 2 回に分ける（各 `-DurationSec 600 -SampleIntervalSec 10 -ExpectRestart`）。**B3-a**: `sc.exe stop` → `Stopped` を待って `sc.exe start`（`-MinAvailabilityPercent 93`）。**B3-b**: `Stop-Process -Name MultiLAN.Service -Force` → SCM 復旧設定による自動再起動（`-MinAvailabilityPercent 83`） | `uptime-reset` 1 件 / `ipc-gap` / `process-gone`、再起動後の `Running` 復帰、B3-a は Graceful 停止の exit 0。操作から復帰までの時間が B3-a 30 秒 / B3-b 90 秒以内（`measure-restart-recovery.ps1`・暫定基準・必須）。再起動中の失敗サンプルも可用性に含める。判定式と下限の根拠は `docs/ACCEPTANCE_RUNBOOK.md` §6.1 | **未実施** |
| B4 | Tailscale 併存 | Tailscale 起動状態での観測 + `multilan transfer` トラフィック（M1 ゲートとの組み合わせ、H3） | `utun*`/Tailscale が候補から除外される（`nics` の isCandidate/healthReason）、健康状態の荒れなし、帯域への非干渉（`docs/VALIDATION_PLAN.md` の H3） | **未実施** |
| B5 | 停止後の復元 | サービス停止・削除後のネットワーク状態チェック | 既定ルート/DNS/アダプタ設定の復元（停止前の読み取りスナップショットと比較 — `nic-inventory.ps1`）、残留ルートなし | **未実施** |
| B6 | 多数接続 | 観測中に、製品ホストのプロキシ経由・Accelerate 経路で 100 接続以上を同時に保持する。宛先は所有者が承認した公開 IPv4 とし、先に少数接続で経路と物理 NIC を確認する。`multilan transfer`（CLI 内の別エンジン）とループバック・プライベート宛て（Direct）は使えない | `statistics`: totalConnections/established の増加、`proxy.status`: accepted/active/accelerated が接続数と一致、IPC の可用性低下なし、予期しない stats-reset なし。手順・判定・保留条件は `docs/ACCEPTANCE_RUNBOOK.md` §6.2 | **未実施** |
| B7 | Speedtest 形式 | 定量ゲートは M1（`multilan sink` + `verify-bandwidth.ps1`・セクション 9 / VALIDATION_PLAN）。Speedtest 公式アプリ/ブラウザは**ユーザー向け参照のみ**（11.6） | M1 の定量判定（Aggregate >= 1.8x・CoV <= 0.10 等）が正本。公式アプリの値は参照記録 | **未実施** |
| B8 | スリープ復帰 | 観測中にスリープ → 復帰（VALIDATION_PLAN の T7） | 周期再検出（既定 30 秒）による NIC 再検出、健康状態の復帰、統計の破綻なし、IPC gap の発現と復旧。VELO-69 以降は復帰時のイベント駆動即時再検出も対象（`docs/ACCEPTANCE_RUNBOOK.md` §10 — 周期フォールバック観測はそのまま） | **未実施** |

各シナリオで収集する成果物: `artifacts/longrun/` の一式（samples JSONL / events CSV /
intervals CSV / summary JSON + サービスログ）と `DEVELOPMENT_STATUS.md` の検証ログ更新
（実施済み / 未実施 / 部分実施を明示 — 未実施を成功と書かない）。

### 11.4 観測ハーネス: `scripts/observe-longrun.ps1`

2 つのモード（どちらもの読み取り専用・ネットワーク設定変更なし・管理者権限不要）:

- **managed（既定）**: スクリプトが `MultiLAN.Service`（コンソールモード）を起動して観測し、
  終了後に停止・後始末する。任意 OS で可（macOS/Linux はコンソールモード + Unix ドメイン
  ソケット IPC、Windows はコンソールモードまたは `-ServicePath` 指定の exe）。
- **attach（`-Attach`）**: 起動中のサービス（SCM サービスや別ターミナルのコンソールモード）に
  接続して観測する。`-ServicePid` 指定時はプロセス生死とワーキングセットもサンプリングする。
  再起動シナリオ（B3）は「別ターミナル/管理者で `sc.exe stop` → `sc.exe start`」する間このモードで
  観測を継続し、`-ExpectRestart` と `-MinAvailabilityPercent`（runbook §6.1 の値）を併用する。
  追跡する pid は開始時のものだけなので、再起動後に `process-back` は出ない。

```powershell
# macOS/Linux smoke（サービスを自動起動・5 分観測）
./scripts/observe-longrun.ps1 -DurationSec 300

# Windows: SCM サービスにアタッチして 8 時間観測（B1）
# ※ pid は Get-CimInstance で取得する。Get-Service の ServiceController には
#    PID プロパティがなく (Get-Service MultiLAN).PID は $null（VELO-97）。
#    -ServicePid は ValidateRange(1, …) のため $null / 0 を渡すと引数エラー
#    で開始できない（fail-fast — 黙って無効にはならない。レビュー修正で文言訂正）。
./scripts/observe-longrun.ps1 -Attach `
    -ServicePid (Get-CimInstance -ClassName Win32_Service -Filter "Name='MultiLAN'").ProcessId `
    -DurationSec 28800

# 再起動シナリオ（B3-a: 別ターミナルで sc.exe stop → sc.exe start する間。
# B3-b の強制終了 → SCM 復旧では -MinAvailabilityPercent 83。根拠は runbook §6.1）
./scripts/observe-longrun.ps1 -Attach -ServicePid 4321 -DurationSec 600 -SampleIntervalSec 10 `
    -ExpectRestart -MinAvailabilityPercent 93
```

主要パラメータ: `-DurationSec`（既定 300）/ `-SampleIntervalSec`（既定 10）/ `-PipeName`
（既定 `MultiLAN.Ipc.v1` = サービス側 `appsettings.json` の PipeName と一致させること）/
`-MinAvailabilityPercent`（既定 99）/ `-MaxMemoryGrowthMBPerHour`（既定 0 = 報告のみ・
FAIL にしない）/ `-ExpectRestart` / `-OutputDir`（既定 `.\artifacts\longrun`）。

成果物（`-OutputDir` 配下・実行時刻付き）:

| ファイル | 内容 |
|---|---|
| `longrun_samples_<stamp>.jsonl` | サンプル原件（1 行 = 1 サンプル・追記専用）。IPC 3 メソッド + プロセス情報のスナップショット |
| `longrun_events_<stamp>.csv` | イベント 1 行 = 1 イベント（Index + Type で一意）。11.5 の種別 |
| `longrun_intervals_<stamp>.csv` | インターバルスループット（監査用）。無効行は Valid=false / Note 付きで残す |
| `longrun_summary_<stamp>.json` | パラメータ・要約・判定（Checks/Notes）・ログエビデンス・注記 |
| `service_log_<stamp>.log` / `service_log_err_<stamp>.log` | サービスの stdout/stderr（managed モードのみ） |

一式は観測の開始前に確保する。同じ `<stamp>` のファイルが 1 つでもあれば書き換えず、一式すべてを `<stamp>_2`,
`<stamp>_3`, ... にする（VELO-156）。途中で中断した回には 0 バイトのファイルが残る（完了した観測ではない）。

終了コード: **0 = 判定 PASS / 1 = 判定 FAIL**（チェック一覧と注記が画面と summary JSON に残る）。

既知の制限（誠実な報告）:

- スクリプト自体の Windows 実機実行は未検証（macOS 上の実行走査のみ。解析ロジックは
  合成データで 127 項目検証済み — 11.2）。
- NIC カウンタ（`Get-NetAdapterStatistics`）サンプリングは含まない（Windows 固有情報。
  実送出 NIC の検証は `accept-physical-nics.ps1` の役割 — セクション 9）。
- Unix で attach するサービスと別 `TMPDIR` の場合、.NET の名前パイプ → Unix ドメイン
  ソケット写像先が異なり接続できない（同一環境からの起動なら一致する）。
- managed モードの終了時停止は Windows では `Stop-Process`（強制終了）であり、Graceful 停止
  （`sc stop` / Ctrl+C）の検証は B3 の手順で別途実施する（Unix では SIGTERM = Graceful）。
- 同一パイプ名で複数サービスを同時起動しないこと（名前パイプ/ Unix ソケットは 1 名 = 1 リッスン）。

### 11.5 観測仕様: サンプル / イベント / 二重計上防止 / 判定

**サンプルスキーマ**（JSONL 1 行。IPC の camelCase・文字列 enum をそのまま写像）:

```jsonc
{
  "seq": 1, "timestampUtc": "2026-12-17T00:00:00.000Z",
  "ipcOk": true, "ipcError": null, "processAlive": true,
  "status":     { "state": "Running", "version": "1.0.0.0", "uptimeSeconds": 0,
                  "accelerationActive": false, "candidateNicCount": 2, "detail": null },
  "statistics": { "totalBytesSent": 0, "totalBytesReceived": 0, "totalConnections": 0,
                  "established": 0, "closed": 0, "failed": 0, "cancelled": 0,
                  "pending": 0, "strategy": "LeastConnections" },
  "nics": [ { "name": "…", "isCandidate": true, "healthState": "Available", "healthReason": "" } ],
  "process": { "pid": 4321, "workingSetMB": 66.5 }
}
```

`ipcOk=false` の行は `ipcError` のみを持つ（IPC 到達失敗の記録 — 観測は継続する）。

**イベント種別**（隣接サンプルペアからのみ算出）:

| Type | 意味 | Severity |
|---|---|---|
| `service-state-change` | `status.state` の変化 | Error 遷移は Error / Stopping・Stopped は既定 Warning（`-ExpectRestart` なら Info）/ それ以外 Info |
| `uptime-reset` | `uptimeSeconds` の減少（サービスプロセス再起動の兆候） | 既定 Warning（`-ExpectRestart` なら Info） |
| `stats-reset` | `totalBytesSent` の減少（エンジン再構築 / 再起動） | 再起動を伴えば Info（説明可能）/ 伴わなければ Warning（NIC インベントリ変化によるエンジン再構築は既知の挙動 — ログエビデンスと突き合わせ） |
| `ipc-gap` | 連続する IPC 到達失敗（1 イベントに集約: Count + DurationSec = 初回失敗 → 復旧確認） | Warning |
| `process-gone` / `process-back` | `processAlive` の反転（attach + `-ServicePid` 時のみ） | Warning / Info |
| `health-change` | NIC ごとの `healthState` 変化（From/To/Nic/理由） | Info |
| `nic-added` / `nic-removed` | 候補インベントリの増減（先頭サンプルは cold start の基準 — emit しない） | Info |
| `timestamp-regression` | サンプル時刻の逆行（観測側の異常） | Error |

**二重計上防止の規則**（`scripts/lib/VelocixLongRun.ps1` の実装と一致させること）:

- R1: イベントとデルタは**隣接サンプルペア**からのみ算出する（各遷移はちょうど 1 回記録）。
- R2: サンプルは追記専用（1 行 = 1 サンプル）。再解析しても行数が増えない。
- R3: 統計リセット / IPC gap を挟むインターバルはスループット統計から除外する
  （行自体は intervals CSV に Valid=false / Note 付きで残す — 静かに消さない）。
- R4: 要約はインターバル速率の**合計**を出さない（平均・中央値・最大のみ。総バイト数は
  stats-reset が 0 件のときのみ最初〜最後のデルタ）。
- R5: uptime / 統計のリセットは「負のデルタ」ではなくイベントとして記録する。
- R6: 実行終了時点で進行中の IPC gap も記録する（静かに消さない）。

**判定（PASS / FAIL）**:

- FAIL 条件（いずれか）: IPC 成功サンプル 0 件 / IPC 可用性 < `-MinAvailabilityPercent` /
  サービス Error 状態の観測 / 予期しないサービス再起動（`-ExpectRestart` 未指定時の
  `uptime-reset`）/ **再起動シナリオ（`-ExpectRestart` 指定時）での再起動
  （`uptime-reset`）の観測 0 件**（VELO-97 — 実施されていない再起動を PASS にしない）/
  **観測時間が `max(DurationSec / 2, DurationSec - max(2 x SampleIntervalSec, 120 秒))`
  未満**（VELO-97 — 大幅不足を PASS にしない。`/ 2` の下限は VELO-97 レビュー修正 —
  旧式は要求時間 120 秒以下だと下限 0 になりチェックが消えていた。成果物検査
  `Test-LongRunSummaryArtifact` も同じ式で Verdict=PASS との整合を検査する）/
  **サービスが観測の完走前に終了（`EarlyServiceExit=true`）**（VELO-97 レビュー修正 —
  打ち切り観測は終了コード 0 でも完全な観測として PASS にしない。成果物検査も
  `EarlyServiceExit=true` と Verdict=PASS の同居を `INCONSISTENT_PASS` ERROR にする）/
  タイムスタンプ逆行 / サンプル JSON パースエラー / managed モードでのサービス終了コード 0 以外。
- 下限との比較は丸め前の値で行う（VELO-142）。可用性は `100 × OkSampleCount >= 下限 × SampleCount`、
  観測時間は先頭〜末尾サンプルの時刻差（`Summary.ObservedDurationTicks`・100 ns 単位）を使う。
  `AvailabilityPercent`（小数 2 桁）と `ObservedDurationSec`（小数 1 桁）は表示用。
  `ObservedDurationTicks` がない既存 JSON は `FirstObservedUtc` / `LastObservedUtc` の差で判定する。
  件数または時刻が欠ける場合、判定は該当チェックを FAIL にする。成果物検査も同じ比較を行い、
  Verdict=PASS なのに件数・`Parameters.MinAvailabilityPercent`・丸め前の観測時間のどれかを
  復元できなければ `MISSING_FIELD` ERROR にする。
- 可用性の分母は全サンプル。`-ExpectRestart` を指定しても
  再起動中の失敗サンプルは除外されず、下限も自動では変わらない（B3 の値は runbook §6.1）。
- IPC 成功サンプル 0 件のとき、Error 状態 / 再起動 / 時刻単調のチェックは
  「未観測」を充足と扱わない（VELO-97 — 証拠を要するチェックはすべて未達）。
- 成果物検査の PASS 整合性（VELO-97 レビュー修正 + 再レビュー修正）:
  Verdict=PASS のとき、突き合わせに使うフィールドが**欠落または null**なら
  `MISSING_FIELD` ERROR（証跡不完全を PASS にしない — 旧実装はスキップして
  通していた）。対象: `Summary` / `Parameters` 自体、
  `Summary.ObservedDurationSec`、`Parameters.DurationSec` /
  `Parameters.SampleIntervalSec` / `Parameters.ExpectRestart`、
  `EarlyServiceExit`（最上位）、`-ExpectRestart=true` 時の
  `Summary.RestartCount`。`OkSampleCount` は中核必須（欠落は従来どおり
  `MISSING_FIELD`）で「存在するが null」も追加報告。harness はすべて常に
  記録するため正常な成果物には影響しない。
- 注記のみ（FAIL にしないもの）: メモリ増加がしきい値超過（GC 影響を含むヒューリスティック —
  リーク調査の推奨として記録）/ 説明のない stats-reset（エンジン再構築は既知の挙動）/
  個々の IPC gap（可用性チェックが評価する）。

**保守**: サービス側のログ文言（`MultiLANServiceHost` / `EngineSession` / `IpcServer` の
英語メッセージ）を変えたら `Measure-ServiceLogEvidence` のパターン
（`scripts/lib/VelocixLongRun.ps1`）と本セクションを更新すること（変更漏れは
ログエビデンスの集計漏れになる — 黙って失敗しないが、証拠が薄れる）。

### 11.6 Speedtest 形式検証の方針（sink は iperf3 ではなく生 TCP）

- **定量ゲートは M1**（`docs/VALIDATION_PLAN.md` セクション 3.3・`scripts/verify-bandwidth.ps1`）:
  受信側は LAN 内の**生 TCP シンク**（`multilan sink`）。iperf3 は `multilan transfer` の
  フレーミング（生 TCP ストリーム）と制御プロトコルが互換ではないため受信側に使えない
  （セクション 9 / `accept-physical-nics.ps1` の注記と同じ方針）。
- **再現性**: 同一条件（同じ受信側・同じ時間帯・同じ NIC 構成）で複数回測定し、
  平均・中央値・最大・CoV を報告する（1 回の値で判定しない — VALIDATION_PLAN セクション 3.3）。
- **Speedtest 公式アプリ / ブラウザはユーザー向け参照のみ**（ROADMAP Phase 7 の記述どおり）。
  公式アプリの値は CDN / 並列接続 / 測定点の違いで再現性が低く、**定量ゲートにしない**。
  記録する場合は「参照値（公式アプリ・測定点不明）」と明記する。
- Phase 4 サービスはトラフィックを誘導しないため、`observe-longrun.ps1` の単独実行では
  統計はゼロのままで正常。トラフィックを伴う検証は負荷を別途流し、観測ハーネスの events / availability と
  突き合わせる。B4 は `multilan transfer`、B6 は製品ホストのプロキシ経由の負荷を使う（`multilan transfer` は
  CLI 内のエンジンを使うため、サービスの `statistics` には現れない — runbook §6.2）。

### 11.7 検証状況（誠実な報告 — 2026-12-17・macOS / pwsh 7.7.1 / .NET SDK 11.0.101）

実施済み（Tier A — セクション 11.2 の表）:

- `Test-VelocixLongRun.ps1` 127 項目全合格（合成データによる解析ロジック検証）。
- `Test-VelocixAcceptance.ps1` 92 項目全合格（回帰なし）。
- `dotnet test MultiLAN.sln -c Release` 263 件全合格（回帰なし）。
- `observe-longrun.ps1` の実行走査（macOS）: managed モード 5/5 サンプル・IPC 可用性 100%・
  サービス・ライフサイクル（started → inventoryChanged → engineCreated → 停止 exit 0）をログエビデンス
  で確認・判定 PASS。attach モード 3/3 サンプル + プロセス/メモリ追跡・判定 PASS。
- スモーク観測中に検出し修正した実バグ: IPC レスポンス長さ前置の読み取りで
  PowerShell の `-shl` が `[byte]` 被演算子だと byte 内でラップされ、256 バイトを超える
  レスポンス（nics / statistics）を切り捨てていた（`observe-longrun.ps1` の `[int]` 昇格で修正）。

未検証（Tier B — セクション 11.3 の B1〜B8 は**すべて未実施**。Windows 11 実機でのみ
実施可能）。`observe-longrun.ps1` 自体の Windows 実機実行も未検証。
