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
- サービスのログディレクトリ `%ProgramData%\VELOCIX\logs` の作成と ACL（`CreateFolder` + ネイティブ
  `MsiLockPermissionsEx`・`Service.wxs`・VELO-98）。
- サービスの設定ディレクトリ `%ProgramData%\VELOCIX\config` と親の `%ProgramData%\VELOCIX` の作成と ACL
  （同じ方式・VELO-110）。ファイルは配布も削除もしない。
- メジャーアップグレード / ダウングレード防止 / 失敗時ネイティブロールバック（`Package.wxs`）。
- アンインストール時の Start Menu フォルダー削除（`Shortcuts.wxs`、宣言的 `RemoveFolder`）。
- 全ユーザー Start Menu ショートカット（advertised = コンポーネントのキーパスは実行ファイル自身。
  追加のレジストリ値不要）。
- **インストール時の .NET 10 x64 ランタイム存在検出（VELO-48 / VELO-68 改修・`Package.wxs`）**:
  公式 WiX Netfx 拡張（`WixToolset.Netfx.wixext 5.0.2`）の `netfx:DotNetCompatibilityCheck`
  で、必須の x64 共有フレームワーク（`Microsoft.WindowsDesktop.App` / `Microsoft.NETCore.App`）を
  **フレームワーク単位**に検証（拡張の共有ネイティブ CA がバンドル済み hostfxr ベースの
  NetCoreCheck.exe を実行）。未検出ならインストールを**明確なエラーメッセージで停止**する
  （沈黙フォールバックしない）。**ランタイムの自動ダウンロード／自動インストールは行わない**
  （公式配布先を案内するのみ）。SSOT は `release-manifest.json` の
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

ファイル配置・サービス登録 / 制御・ショートカット・メジャーアップグレード・ロールバックは
すべてネイティブ Windows Installer テーブルで宣言している。カスタムアクションは
**拡張提供の 2 系統のみ**（自前の CA は一切ない）:

- 失敗時復旧 — `util:ServiceConfig`（Util 拡張・`Service.wxs`）。
- .NET 互換性検査 — `netfx:DotNetCompatibilityCheck`（Netfx 拡張の共有ネイティブ CA +
  バンドル済み NetCoreCheck.exe・`Package.wxs`・VELO-68）。フレームワーク単位の検出に
  hostfxr クエリが必要であり、素の MSI（レジストリ値名列挙なし・hostfxr 不明）では不可能なため。
  採用根拠は `Package.wxs` ヘッダーコメントに記録（Burn 書き換えなし・ターゲットへの .NET
  依存なし・CA の氾濫なし — 共有 CA 1 個 + 検査テーブル 2 行）。

## インストール時 .NET ランタイム存在検出（VELO-48 / VELO-68 改修・ゲート G4 残項目）

framework-dependent 配布のため、対象マシンに .NET 10（x64）ランタイムが存在することを
インストール時に確認する。VELO-68（VELO-67 独立レビュー指摘 P1/P2）で、VELO-48 の
レジストリマーカー方式（`InstalledVersions\x64\sharedhost` の `Version` 値のみを読む）を
**フレームワーク単位検出**に置き換えた。

- `Package.wxs` が `netfx:DotNetCompatibilityCheck` を 2 つ宣言する
  （`RuntimeType="desktop"` / `"core"`・`Platform="x64"`・`Version="10.0.0"`・
  `RollForward="Minor"`）。各要素が MSI の `Wix4NetFxDotNetCheck` テーブルに検査行を記録する。
- 拡張の共有ネイティブカスタムアクション（`Wix4NetFxDotNetCompatibilityCheck_X64`・
  netfxca.dll・InstallExecuteSequence / InstallUISequence の**両方**で
  `Before="LaunchConditions"` に scheduling）が、行ごとに拡張バンドル込みの
  **ネイティブ NetCoreCheck.exe**（hostfxr ベース — ターゲットに .NET 不要）を
  `-n <framework> -v 10.0.0 -r Minor` で実行し、終了コードを**無条件**に検査結果プロパティへ
  書き込む（0 = 互換ランタイムあり・12289 = ランタイム未導入・12290 = 必須フレームワーク未導入・
  13 = プラットフォームバイナリ実行不可）。検査自体の失敗では CA は成功を返し
  （インフラ障害のみ中断）、常に `Launch` 条件 + 明確なメッセージが届く。
- `Launch` 条件 `Installed OR (VelocixDesktopRuntimeCheck = 0 AND VelocixCoreRuntimeCheck = 0)`
  が、どちらかのフレームワーク不足ならインストールを停止し、公式 .NET 10 Desktop Runtime
  （x64）のダウンロード先を案内する明確なメッセージ（MSI 255 文字以内・ICE03/WIX1076）を出す。

- **なぜレジストリマーカーではなくなったか（レビュー P1）**: `sharedhost` の `Version`
  マーカーはランタイム削除後に **stale** になりうるし、**フレームワーク欠落**
  （ベースランタイムのみで Desktop なし）と同居しうる — いずれも初回起動時に失敗する
  インストールを誤って許可しうる。NetCoreCheck はフレームワークごとに hostfxr に問い合わせるため、
  この 2 つの失敗モード（ホストマーカーはあるがフレームワーク欠落 / 削除後の stale マーカー）の
  どちらに対しても権威ある判定になる。
- **なぜ外部から偽装できないか（レビュー P2）**: `msiexec` コマンドラインから設定可能な
  PUBLIC プロパティ名は**大文字のみ**（Microsoft "Property Reference" — 小文字を含まない名前は
  public）。検査結果プロパティは**private（mixed-case）**なので外部から設定できず、しかも CAが
  LaunchConditions の実行前に両プロパティを**無条件で上書き**する（二重防御）。静的検査
  （`Test-InstallerRuntimeCheck`）も大文字のみのゲートプロパティと、結果プロパティ以外を参照する
  ゲート条件（stale レジストリマーカーの再導入を含む）を拒否する。
- **最小バージョン契約**: `Version="10.0.0"` + `RollForward="Minor"` は「インストール済み
  10.x すべて（>= 10.0.0）を受理・9.x と 11.x は拒否」を表現する（framework-dependent アプリは
  同一メジャーを要求し下位マイナー/パッチへロールフォワードする — Microsoft のロールフォワード
  契約）。`RollForward="Major"` はメジャーを越えてロールフォワードしうるため使わない。
- メッセージは「.NET 10 (x64) を入手して再実行」「**Setup はランタイムをダウンロード/インストール
  しない**」を明示（沈黙フォールバックしない）。MSI `LaunchCondition.Description` 列制限 255 文字
  以内（ICE03/WIX1076）を静的検査で強制。
- `Installed OR ...` ガードにより、新規インストールのみをブロック（アンインストール/メンテナンスは通す）。

**誠実な境界:** これはインストーラー**認可 + 静的検査**である。**実機での実際の検出 →
ブロック/許可の動作 — 未登録の x-copy 導入（検出が hostfxr の解決経路 Depends に依存するケース）や
hostfxr 解決の端数動作を含む — は G2**（セクション 8。CI では一切実行しない）。認可の静的整合は
`scripts/verify-release-manifest.ps1`（`Test-InstallerRuntimeCheck`・任意 OS）と、ビルド済み MSI の
`Wix4NetFxDotNetCheck` / `CustomAction` / `Binary` / シーケンス / `LaunchCondition`
（含メッセージ長・ゲートプロパティの private 性）を検査する `scripts/inspect-msi.ps1`
（Windows 専用）が担う。

## WiX のバージョン（v5 固定）

WiX v6 / v7 は Open Source Maintenance Fee（OSMF）の EULA 承認（`WIX7015`）を要求するため、
CI が無人で復元・ビルドできるよう **v5（OSMF 以前）に固定**している
（`WixToolset.Sdk/5.0.2` + `WixToolset.Util.wixext 5.0.2` + `WixToolset.Netfx.wixext 5.0.2`）。
v5 はモダンな v4 スキーマ名前空間を使う。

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

`publish-components.ps1` が消去するのは、前回自分で生成し、その後変更されていないファイルだけ
（出力先の隣の `<OutputDir>.velocix-publish.json` に記録したハッシュで確認する）。それ以外の
内容やリンクがあれば、何も消去せずに失敗する。この記録を持たない以前の版の出力が残っている
場合は、初回だけ `installer/wix/publish` を手動で削除する（VELO-152）。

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
| `scripts/inspect-msi.ps1` | **Windows のみ** | ビルド済み MSI の File / ServiceInstall / ServiceControl / Property / Wix4NetFxDotNetCheck / CustomAction / Binary / シーケンス / LaunchCondition テーブル検査 |
| `scripts/verify-release-manifest.ps1`（`Test-InstallerRuntimeCheck`） | 任意 OS（読み取り専用） | `Package.wxs` のランタイム検出認可 ↔ manifest `packaging.runtimePrerequisite` の静的整合 |

CI の成功は「MSI の再現可能なビルドとレイアウト/サービス登録表の静的整合」であって、
Windows 実機でのインストール成功・サービス実登録・署名ではない。
