# VELOCIX ビルド & CI ガイド（Phase 1 スキャフォールド）

作成: opencode-win (QA / CI) / 2026-12-16 (VELO-4)
更新: opencode-mac (QA / 補助実装) / 2026-12-17 (VELO-8 — セクション 9: 物理 NIC 実機受入ゲート手順)
更新: opencode-mac (QA / 補助実装) / 2026-12-17 (VELO-9 — セクション 10: リリースマニフェスト検証)
位置づけ: Phase 1 の成果物を Windows 11 x64 上で第三者が再現可能な形でビルド・テストする手順と CI の運用方針。
関連: `docs/ROADMAP.md`（マイルストーン/ゲート）、`docs/VALIDATION_PLAN.md`（実機検証方針）、`scripts/verify-bandwidth.ps1`（実機検証スクリプト）、`scripts/nic-inventory.ps1` / `scripts/accept-physical-nics.ps1`（物理 NIC 受入ツール、セクション 9）、`docs/RELEASE_AND_INSTALL.md`（リリース/インストーラー設計、セクション 10）。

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
| 物理 NIC 受入ゲート（`nic-inventory.ps1` / `accept-physical-nics.ps1`、VELO-8） | **いいえ — 手動** | Windows 11 x64 実機、物理 NIC 2 本以上、LAN 内生 TCP 受信側（`multilan sink` 等）。手順はセクション 9 |
| リリースマニフェスト検証（`verify-release-manifest.ps1`、VELO-9） | はい | 静的整合 + publish 構成検査（読み取り専用）。実 MSI/サービス登録/署名は含めない — セクション 10 |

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

- **GitHub Actions windows-latest runner 上での実行**: 結果は PR のチェックとして報告する（VELO-4 のコメント参照）。未実行の場合は成功扱いにしない。
- Phase 1 実際のプロジェクトのビルド/テスト: プロジェクト未存在のため未検証（VELO-2 マージ後に再検証）。
- 実機帯域検証（M1 ゲート）: Windows 11 x64 実機 + LAN 内 10GbE サーバーが必要。未実施。

### 6.1 VELO-8 受入ツールの検証状況（2026-12-17、macOS / pwsh 7.7.1 / .NET SDK 10.0.405）

実施済み（macOS 上。Windows 実機ではない — 誠実な報告）:

- `scripts/lib/VelocixAcceptance.ps1` / `nic-inventory.ps1` / `accept-physical-nics.ps1` /
  `tests/Test-VelocixAcceptance.ps1` の構文パース OK（CI の `build.ps1` step 1 と同じ
  静的パースを再帰で全 `scripts/*.ps1`（6 ファイル）に対し実施、失敗 0）。
- `tests/Test-VelocixAcceptance.ps1`: 純粋関数ロジック 81 項目 PASS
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
  `tests/Test-VelocixAcceptance.ps1` → 92 項目 PASS（`Test-NicExactNameAmbiguity`
  11 項目新規・合成データ）。

未実施・未検証（Windows 実機でのみ可能）:

- `accept-physical-nics.ps1` の **Windows 実機実行全体**（`--nic-exact` 経由の単独 NIC
  ベースライン、NIC カウンタ検証、Windows のアダプター Id（GUID）照合の実データ）。
  セクション 9 の手順で実施すること。macOS のループバック走査は Windows 上の
  NIC バインド（`IP_UNICAST_IF`）検証ではない。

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
8. H4: 停止後復元 — 既定ルート (0.0.0.0/0) の前後比較 + 受信側 TCP 再接続 +（任意）DNS。
9. 永続化: `artifacts\acceptance\` に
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

## 10. リリースマニフェスト検証（VELO-9）

設計の正本は `docs/RELEASE_AND_INSTALL.md`。機械可読 SSOT は
`installer/release-manifest.json`（配布対象ファイル一覧・設定の初期値・インストール/
アンインストール範囲・安全フラグ・将来ゲート G1–G4）。

### 10.1 実行方法（読み取り専用・任意 OS）

```powershell
# 静的チェックのみ（マニフェスト <-> リポジトリ実物の整合。リポジトリへの変更なし）
pwsh -File scripts/verify-release-manifest.ps1

# + publish 構成検査（各コンポーネントを win-x64 framework-dependent で publish し、
#   requiredFiles の存在と runtimeconfig.json のランタイム宣言を実物検証。
#   一時ディレクトリへ成果物を書き込むが、ソース/ネットワーク/サービス登録には触れない）
pwsh -File scripts/verify-release-manifest.ps1 -CheckPublishOutput

# 検証ロジック自身の単体テスト（合成データ 107 項目 + 実リポジトリ統合スモーク）
pwsh -File scripts/tests/Test-VelocixReleaseManifest.ps1
```

終了コード: 0 = 全チェック合格 / 1 = error 指摘あり。

### 10.2 CI での実行

`.github/workflows/windows-ci.yml` が 10.1 の 3 つをすべて実行する
（ロジックテスト → 静的検証 → publish 構成検査）。

### 10.3 検証しないもの（→ 将来ゲート）

実 MSI のビルド/インストール/アップグレード/アンインストール（G4 — WiX プロジェクト未存在）、
SCM でのサービス登録・開始/停止/復旧・イベントログ・実パイプ ACL（G2）、コード署名（G1）、
WFP ドライバー（G3）、Windows 実機での GUI 実行。**CI の成功は「マニフェストと
リポジトリ/publish 成果物の静的整合」であり、Windows インストールの成功ではない**
（セクション 3 の境界原則と同じ）。

### 10.4 保守メモ

- `appsettings.json` の既定値を変えたら manifest の `configDefaults` も更新する
  （検証が不一致を検出して失敗する — 設定ドリフトをレビュー可視にするため）。
- IPC の破壊的変更は `IpcProtocol.Version` bump + パイプ名変更 + manifest 更新
  （検証がコード定数との同期を強制する）。
- 新しいコンポーネントは manifest に追加する（csproj の実在・AssemblyName/TFM/
  entryPoint を検証）。詳細は `docs/RELEASE_AND_INSTALL.md` セクション 9.4。