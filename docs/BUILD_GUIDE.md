# VELOCIX ビルド & CI ガイド（Phase 1 スキャフォールド）

作成: opencode-win (QA / CI) / 2026-12-16 (VELO-4)
位置づけ: Phase 1 の成果物を Windows 11 x64 上で第三者が再現可能な形でビルド・テストする手順と CI の運用方針。
関連: `docs/ROADMAP.md`（マイルストーン/ゲート）、`docs/VALIDATION_PLAN.md`（実機検証方針）、`scripts/verify-bandwidth.ps1`（実機検証スクリプト）。

## 0. 現状（本コミット時点）

- リポジトリには**まだビルド対象のプロジェクトが存在しない**。Phase 1 の C# ソリューション（`MultiLAN.sln`、`src/`、`tests/` 等）は VELO-2（Claude）で開発中・未マージ。
- そのため CI と `scripts/build.ps1` は**検出方式（固定パスなし）**で設計している:
  - ソリューション（`.sln` / `.slnx`）があれば → ソリューションごとに restore / build / test。
  - ソリューション無しでプロジェクト（`.csproj` / `.fsproj`）のみ → プロジェクトごとに restore / build（テストはスキップし、個別に `dotnet test` を実行）。
  - 何も無ければ → no-op（成功）。ソリューションがマージされると自動的にビルド/テスト対象になる。
- この設計は VELO-4 指示（「実装対象のプロジェクト構成が確定していない場合は、現状を記録し、壊れた固定パスを作らず最小限の汎用設定にする」）準拠。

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
- 手順: checkout（`actions/checkout@v7`）→ .NET SDK（`actions/setup-dotnet@v6`、`10.0.x`）→ `scripts/build.ps1 -Configuration Release`。
- `permissions: contents: read`（最小権限）、`timeout-minutes: 20`、同一 ref の古い実行は concurrency でキャンセル。
- **成功条件に含めないもの**（VELO-4 指示）:
  - 実機帯域検証（`scripts/verify-bandwidth.ps1`）— 物理 NIC・LAN 内許可済み iperf3 サーバー・M1 ゲートの 10GbE サーバー構成が必要。手動実行（セクション 3）。
  - ドライバー導入、ネットワーク設定変更、管理者権限を要する操作 — CI は実行しない。
  - **Windows サービスの登録・起動（Phase 4 `MultiLAN.Service`）** — SCM 登録は管理者権限を要するため CI の成否条件にしない。CI ではクロスプラットフォームの自動テスト（実パイプ/Unix ドメインソケット経由の IPC 結合テストを含む、セクション 7）のみ。

## 3. 境界: CI テスト vs 実機検証

| 項目 | CI で実行？ | 環境・前提 |
|---|---|---|
| PowerShell 構文チェック（`scripts/*.ps1`） | はい | windows-latest runner（`build.ps1` step 1） |
| .NET 単体/結合テスト（モック中心、`dotnet test`） | はい（プロジェクト導入後） | 同上 |
| 実機帯域検証（`verify-bandwidth.ps1`、仮説 H1–H4） | **いいえ — 手動** | Windows 11 x64 実機、物理 2.5GbE×2、LAN 内許可済み iperf3 サーバー（10GbE 推奨） |
| M1 ゲート定量判定（Aggregate >= 1.8x 最速単独 NIC、CoV <= 0.10 等） | **いいえ — 手動** | 同上。詳細は `docs/VALIDATION_PLAN.md` |

境界の原則: **CI は「ビルドが通り、実機を要さない単体/結合テストが通る」ことのみを保証する。**
帯域合算の実現可能性は実機検証（M1 ゲート）でのみ判定する。CI の成功は帯域の実証ではない。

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
- .NET SDK（プロジェクト導入後。方針はセクション 4）。

手順:

```powershell
cd <リポジトリ ルート>
.\scripts\build.ps1
```

現時点（ビルド対象プロジェクト無し）での期待出力（要点）:

```text
=== [1/3] PowerShell 構文チェック (scripts/*.ps1, 静的パース) ===
  [OK] build.ps1
  [OK] verify-bandwidth.ps1
=== [2/3] プロジェクト検出 ===
... ビルド対象なし (no-op) ...
RESULT: NO_PROJECTS (成功扱い。実機帯域検証は対象外 ...)
```

実機帯域検証（CI 対象外・手動）: `docs/VALIDATION_PLAN.md` セクション 6 と `scripts/verify-bandwidth.ps1` の冒頭コメント（`Get-Help`）を参照。**初回は必ず `-ListOnly` を実行すること。**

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

- **GitHub Actions windows-latest runner 上での実行**: 結果は PR のチェックとして報告する（VELO-4 のコメント参照）。未実行の場合は成功扱いにしない。
- Phase 1 実際のプロジェクトのビルド/テスト: プロジェクト未存在のため未検証（VELO-2 マージ後に再検証）。
- 実機帯域検証（M1 ゲート）: Windows 11 x64 実機 + LAN 内 10GbE サーバーが必要。未実施。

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

### 7.2 Windows サービス登録（**管理者権限必須・CI 対象外・実機未検証**）

以下は Windows 11 実機でのみ実行・検証可能。本コミット時点では**未実施**（macOS 上の
開発・自動テストのみ。誠実な報告方針に従い未検証を未検証と明示する）。

```powershell
# 管理者 PowerShell:
dotnet publish src/MultiLAN.Service -c Release -o C:\tools\multilan-service
sc.exe create MultiLAN binPath= "C:\tools\multilan-service\MultiLAN.Service.exe" start= auto
sc.exe start MultiLAN
# 確認: サービス管理スナップイン / Get-Service MultiLAN
# 削除: sc.exe stop MultiLAN; sc.exe delete MultiLAN
```

- サービス名は `MultiLAN`（`MultiLANServiceOptions.DefaultServiceName`）。
- パイプ ACL（SYSTEM + Administrators FullControl / INTERACTIVE ReadWrite）は
  サービス側でパイプ生成時に設定する。非対話・非管理者ユーザーは接続拒否される
  （GUI 側は「権限不足」として明示表示 — エラー契約は ADR 0004）。
- GUI（`MultiLAN.Desktop`）はパイプ `MultiLAN.Ipc.v1` へ 5 秒ごとにポーリング接続する。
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