# VELOCIX WiX MSI パッケージング（VELO-22 / ゲート G4）

`installer/release-manifest.json` と `docs/RELEASE_AND_INSTALL.md` を正本とする、
VELOCIX Network Accelerator の Windows MSI 定義（WiX Toolset v5・宣言的）。

## これは何か / 何ではないか

**実装済み（このディレクトリ + CI が検査可能な形）:**

- 3 つの公開対象（`multilan` CLI / `MultiLAN.Service` / `MultiLAN.Desktop`）と共有ライブラリ・
  framework-dependent 依存 DLL・`appsettings.json` を `%ProgramFiles%\VELOCIX` に収録する
  宣言的レイアウト（`Files.wxs` が マージ publish 成果物をハーベスト）。
- Windows サービス登録: `ServiceInstall` / `ServiceControl`（ネイティブ Windows Installer
  テーブル）+ `util:ServiceConfig` による失敗時 restart 復旧（`Service.wxs`）。
- メジャーアップグレード / ダウングレード防止 / 失敗時ネイティブロールバック（`Package.wxs`）。
- アンインストール時の Start Menu フォルダー削除（`Shortcuts.wxs`、宣言的 `RemoveFolder`）。
- 全ユーザー Start Menu ショートカット（advertised = コンポーネントのキーパスは実行ファイル自身。
  追加のレジストリ値不要）。
- **インストール時の .NET 10 ランタイム存在検出（VELO-48・`Package.wxs`）**: ネイティブ
  `AppSearch`/`RegistrySearch` + `Launch` 条件で、.NET 10（x64）ランタイムが未検出なら
  インストールを**明確なエラーメッセージで停止**する（沈黙フォールバックしない）。検出キーは実
  インストーラーの登録形式そのもの — `InstalledVersions\x64\sharedhost` の `Version` 値
  （導入済みランタイムの完全バージョン文字列）+ MSI 条件式の前方一致（substring）演算子
  `<< "10."` によるメジャー系列一致（= framework-dependent の最小バージョン契約）。**ランタイムの自動ダウンロード／自動インストール
  は行わない**（公式配布先を案内するのみ）。SSOT は `release-manifest.json` の
  `packaging.runtimePrerequisite`。

**実装しない / 成功扱いにしないもの（将来ゲート — `docs/RELEASE_AND_INSTALL.md` セクション 8）:**

- コード署名（G1）。このプロジェクトが生成する MSI は **未署名**。
- Windows 実機でのインストール・サービス登録 / 開始 / 停止 / 復旧・アップグレード・
  アンインストールの検証（G2）、および**実機でのランタイム検出の実動作**（検出 → 停止/許可、
  ならびに上記「誠実な境界」の native-MSI 限界の実挙動 — G2）。CI も本手順も **インストールは
  行わない**。
- WFP ドライバー（G3）。いかなる `.sys` も収録しない。
- ネットワーク設定・レジストリ（サービス登録を除く）・セキュリティ機能への変更。

## カスタムアクションの最小化

ファイル配置・サービス登録 / 制御・ショートカット・メジャーアップグレード・ロールバック・
**ランタイム存在検出**はすべてネイティブ Windows Installer テーブル（`AppSearch` /
`RegLocator` / `LaunchCondition`）で宣言している。拡張カスタムアクションは
**失敗時復旧（`util:ServiceConfig`）の 1 系統のみ**。

## インストール時 .NET ランタイム存在検出（VELO-48・ゲート G4 残項目）

framework-dependent 配布のため、対象マシンに .NET 10（x64）ランタイムが存在することを
インストール時に確認する。`Package.wxs` が

```text
HKLM\SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedhost  の値 "Version"
```

を `RegistrySearch` で読み（64bit ビューと WOW6432Node ビューの両方を探索。ハイブ位置が
環境で異なるため）、未検出なら `Launch` 条件でインストールを停止する。

- **なぜ `sharedhost\Version` か（実インストーラーの登録形式）**: .NET の host インストーラーは
  導入済みランタイムの完全バージョン（例 `10.0.16`）を 1 本の文字列値としてこのキーに書く
  （dotnet/runtime `src/installer/pkg/sfx/installers/host.wxs` の `cmpSharedHostVersionRegistry`）。
  `sharedfx\<framework>` 配下は「正確なパッチバージョン 1 つにつき 1 値」（値名 = `10.0.16` 等）で
  ベースライン値 `10.0.0` は存在せず、素の MSI は値名列挙できない（カスタムアクション / Burn
  バンドルは方針どおり不使用）。
- **最小バージョン契約**: `Launch` 条件は MSI 条件式の前方一致（substring）演算子
  `<< "<major>."`（左の文字列が右で始まる）によるメジャー系列一致。末尾ドット付きのため
  9.x / 100.x を誤受理しない。SQL/WQL の `LIKE "%"` は MSI 条件式に存在せず、使うとビルド時
  ICE03/WIX0204 失敗となる（package-msi CI で実測）。framework-dependent アプリは同一メジャー
  を要求し下位マイナー/パッチへロールフォワードする（Microsoft のロールフォワード契約）ため、
  これは「minimum 10.0.0 充足」と一致する。
- 製品が必要とするフレームワーク（`Microsoft.WindowsDesktop.App` = WPF GUI、`Microsoft.NETCore.App`
  = Service + CLI）は manifest `requiredFrameworks` に documentation として宣言する。ネイティブ検査
  では区別できないため、公式 .NET 10 **Desktop** Runtime のダウンロード案内でカバーする
  （Desktop 導入で両方入るため）。
- メッセージは「.NET 10 (x64) を入手して再実行」「**Setup はランタイムをダウンロード/インストール
  しない**」を明示（沈黙フォールバックしない）。MSI `LaunchCondition.Description` 列制限 255 文字
  以内（ICE03/WIX1076）を静的検査で強制。
- `Installed OR ...` ガードにより、新規インストールのみをブロック（アンインストール/メンテナンスは通す）。

**誠実な境界:** これはインストーラー**認可 + 静的検査**である。既知の native-MSI 限界 —
(1) 未登録の x-copy 導入は検出できない（そのマシンは `DOTNET_ROOT` なしでは
framework-dependent アプリを動かせない）、(2) `sharedhost\Version` は最後に登録されたホストバージョン
を反映するため 10.x とより新しいメジャーが同居するマシンは 10.x があっても停止しうる（誤停止。
黙って許可しない）、(3) Desktop / ベースランタイムの区別はできない、(4) 最後の .NET
アンインストール後の stale 値はインストールを許可しうる（初回起動時に apphost 自身の明確なエラー
で失敗する）— および**実機での実際の検出/ブロック/許可の動作は G2**（CI では一切実行しない）。
認可の静的整合は `scripts/verify-release-manifest.ps1`（`Test-InstallerRuntimeCheck`・任意 OS）と、
ビルド済み MSI の `RegLocator` / `LaunchCondition`（含メッセージ長）を検査する
`scripts/inspect-msi.ps1`（Windows 専用）が担う。

## WiX のバージョン（v5 固定）

WiX v6 / v7 は Open Source Maintenance Fee（OSMF）の EULA 承認（`WIX7015`）を要求するため、
CI が無人で復元・ビルドできるよう **v5（OSMF 以前）に固定**している
（`WixToolset.Sdk/5.0.2` + `WixToolset.Util.wixext 5.0.2`）。v5 はモダンな v4 スキーマ名前空間を使う。

## ローカルでのビルド（Windows のみ）

MSI のビルドは **Windows でのみ**可能（WiX の MSI 生成は Windows 専用）。リポジトリ ルートで:

**共通入口（VELO-41・推奨）:** `pwsh -File scripts/build-release.ps1 -BuildMsi` —
バージョン入力整合 → マージ publish → リリース前提 静的検査
（`scripts/verify-release-prerequisites.ps1`）→ MSI ビルド + `inspect-msi.ps1` を
1 本の入口から実行する（Windows 専用）。publish 成果物 + 前提検査のみ
（macOS/Linux 也可）は `-BuildMsi` なしで実行する。以下の個別スクリプトもそのまま可用。

```powershell
# 1) MSI ペイロード（マージ publish）を生成（macOS/Linux でも実行可）
pwsh -File scripts/publish-components.ps1 -OutputDir installer/wix/publish

# 2) MSI をビルド（Windows のみ。WixToolset.Sdk を NuGet から自動復元）
dotnet build installer/wix/MultiLAN.Installer.wixproj -c Release `
  -p:VelocixPayloadDir=$PWD\installer\wix\publish
# → installer/wix/bin/x64/Release/VELOCIX-0.1.0-x64.msi（未署名）

# 3) ビルド済み MSI の静的レイアウト検査（Windows のみ）
pwsh -File scripts/inspect-msi.ps1
```

`MultiLAN.sln` には **意図的に含めていない**（WiX は Windows 専用ビルドのため、クロス
プラットフォームのソリューション restore/build を壊さないため）。CI では専用ステップで
ビルドする（`.github/workflows/windows-ci.yml`）。

## MSI 同一性の単一ソース

`MultiLAN.Installer.wixproj` の `ProductName` / `Manufacturer` / `ProductVersion` /
`UpgradeCode` / `ServiceName` / `ServiceDisplayName` は `installer/release-manifest.json`
（`product` / `packaging` / `service`）をミラーする。両者がずれると
`scripts/verify-release-manifest.ps1`（`Test-PackagingConsistency`）が CI を失敗させる。
製品バージョンの実体は `Directory.Build.props`（`VelocixProductVersion`）で、全アセンブリ
バージョンと manifest `product.version` に同期している。

## 検証（レイヤ）

| 検証 | 実行場所 | 内容 |
|---|---|---|
| `scripts/verify-release-manifest.ps1` | 任意 OS（読み取り専用） | manifest ↔ リポジトリ・`Directory.Build.props`・`.wixproj` の静的整合 |
| `scripts/verify-release-manifest.ps1 -CheckPublishOutput` | 任意 OS（win-x64 publish） | publish 成果物の `requiredFiles` + アセンブリバージョン |
| `dotnet build MultiLAN.Installer.wixproj` | **Windows のみ** | 再現可能な MSI ビルド |
| `scripts/inspect-msi.ps1` | **Windows のみ** | ビルド済み MSI の File / ServiceInstall / ServiceControl / Property / LaunchCondition / RegLocator テーブル検査 |
| `scripts/verify-release-manifest.ps1`（`Test-InstallerRuntimeCheck`） | 任意 OS（読み取り専用） | `Package.wxs` のランタイム検出認可 ↔ manifest `packaging.runtimePrerequisite` の静的整合 |

CI の成功は「MSI の再現可能なビルドとレイアウト/サービス登録表の静的整合」であって、
Windows 実機でのインストール成功・サービス実登録・署名ではない。
