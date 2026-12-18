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

**実装しない / 成功扱いにしないもの（将来ゲート — `docs/RELEASE_AND_INSTALL.md` セクション 8）:**

- コード署名（G1）。このプロジェクトが生成する MSI は **未署名**。
- Windows 実機でのインストール・サービス登録 / 開始 / 停止 / 復旧・アップグレード・
  アンインストールの検証（G2）。CI も本手順も **インストールは行わない**。
- WFP ドライバー（G3）。いかなる `.sys` も収録しない。
- ネットワーク設定・レジストリ（サービス登録を除く）・セキュリティ機能への変更。

## カスタムアクションの最小化

ファイル配置・サービス登録 / 制御・ショートカット・メジャーアップグレード・ロールバックは
すべてネイティブ Windows Installer テーブルで宣言している。拡張カスタムアクションは
**失敗時復旧（`util:ServiceConfig`）の 1 系統のみ**。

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
| `scripts/inspect-msi.ps1` | **Windows のみ** | ビルド済み MSI の File / ServiceInstall / ServiceControl / Property テーブル検査 |

CI の成功は「MSI の再現可能なビルドとレイアウト/サービス登録表の静的整合」であって、
Windows 実機でのインストール成功・サービス実登録・署名ではない。
