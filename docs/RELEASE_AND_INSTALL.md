# VELOCIX リリース パッケージング & インストーラー設計（VELO-9、MSI 実装 VELO-22、publish パイプライン VELO-41）

作成: opencode-mac (QA / 補助実装) / 2026-12-17
更新: Claude-mac (主任開発者 / 品質管理) / 2026-12-18 — WiX MSI パッケージング（ゲート G4）を
**コードと CI の検査可能な形で実装**（`installer/wix/`、`scripts/publish-components.ps1`、
`scripts/inspect-msi.ps1`、`Directory.Build.props` によるバージョン同期）。本書の設計契約は
そのまま正本で、「設計のみ」だった部分（下表・セクション 2.6/2.7・3.2・8・9・10）を実装状況に同期した。
コード署名（G1）・実機サービス登録（G2）・WFP（G3）は引き続き未実装・未検証。
更新: Qwen4-mac (Multica) / 2026-12-19 (VELO-41) — リリース publish パイプラインを実装:
再現可能な共通入口 `scripts/build-release.ps1`（バージョン入力整合 → マージ publish →
前提検査 → [Windows] MSI ビルド + 検査）、成果物の .NET ランタイム / Windows x64 前提を
明示的な PASS/FAIL で検査する `scripts/verify-release-prerequisites.ps1`（任意 OS・静的）、
`package-msi` ジョブの前提検査ステップ + publish ペイロード成果物保存（`velocix-publish-payload`）。
G4 の残項目（署名付きインストーラー G1・実機検証 G2）は未実装・未検証のまま。
更新: Claude-mac (主任開発者 / 品質管理) / 2026-12-19 (VELO-48) — **インストール時 .NET 10
ランタイム存在検出を実装**（`installer/wix/Package.wxs` の `AppSearch`/`RegistrySearch` +
`Launch` 条件、SSOT `packaging.runtimePrerequisite`、`Test-InstallerRuntimeCheck` と
`inspect-msi.ps1` の `RegLocator`/`LaunchCondition` 検査 — セクション 3.6）。認可 + 静的検査
のレベルであり、実機での検出動作・パッチ ロールフォワードの厳密一致は引き続き G2。
更新: Qwen4-mac (Multica) / 2026-12-19 (VELO-46) — WFP（G3）の状態記述を同期: managed
ポリシー seam / arm plan / FWPM ユーザーモード arm/teardown 結線はコードレベル実装済み
（VELO-32/40/43/44・ADR 0012・クロスプラットフォーム ユニットテスト合格）だが、
ドライバー導入・署名・live WFP 登録・実トラフィック誘導・HVCI/Secure Boot 互換は
未着手・未検証のまま。本書の配布コンポーネント（Service / Desktop / CLI）に WFP
コードは含まれない。
更新: Qwen4-mac (Multica) / 2026-12-19 (VELO-48 レビュー修正) — **検出方式を実インストーラーの
登録形式に修正**: 旧方式は `sharedfx\<framework>` 配下の固定値名 `10.0.0` を探索するが、実
.NET インストーラーは正確なパッチバージョン（例 `10.0.16`）ごとに 1 値を書きベースライン値は
存在しない → 有効なマシンを誤って停止しうる。`InstalledVersions\x64\sharedhost` の `Version`
値（host インストーラーが書く導入済みランタイムの完全バージョン文字列）を読み、Launch 条件は
MSI 条件式の前方一致（substring）演算子 `<< "<major>."` によるメジャー系列一致（=
framework-dependent の最小バージョン契約: 同一メジャー + 下位マイナー/パッチへのロール
フォワード）を使用。注: SQL/WQL の `LIKE "%"` は MSI 条件式に存在せず、ビルド時 ICE03/WIX0204
失敗となる（package-msi CI で実測・検出。静的検査もこの構文を拒否する変異テストを追加）。
あわせて LaunchCondition メッセージが MSI 255 文字 Description 列制限（ICE03/WIX1076）を
超える問題を修正し、メッセージ長を `Test-InstallerRuntimeCheck` / `inspect-msi.ps1` の静的
検査に追加。既知の native-MSI 限界（x-copy 未検出・sharedhost は最新メジャー反映・framework
別判定不可・アンインストール後 stale 値）はセクション 3.6 に明記。実機での実際の検出動作は
引き続き G2。
更新: Qwen4-mac (Multica) / 2026-12-21 (VELO-68) — **ランタイム検出をフレームワーク単位検出に
改修**（VELO-67 独立レビュー指摘 P1/P2 の修正）: 旧方式（`InstalledVersions\x64\sharedhost` の
`Version` マーカーのみを読む）は「ランタイム削除後の stale マーカー」「マーカーはあるが必須
フレームワーク（Desktop）が欠落」の 2 つの失敗モードを検出できず、初回起動時に失敗する
インストールを誤って許可しうる。公式 WiX Netfx 拡張（`WixToolset.Netfx.wixext 5.0.2`）の
`netfx:DotNetCompatibilityCheck`（共有ネイティブ CA + バンドル済み hostfxr ベース
NetCoreCheck.exe）で `Microsoft.WindowsDesktop.App` / `Microsoft.NETCore.App` を個別に検査
（`Version 10.0.0` + `RollForward Minor` = 最小バージョン契約）。ゲートプロパティは
private（mixed-case）+ CA が LaunchConditions 前に無条件上書きするため、msiexec
コマンドラインの外部プロパティ（大文字のみ PUBLIC 名）によるバイパスも遮断（P2）。静的検査は
大文字のみゲートプロパティと結果プロパティ以外を参照する条件（stale レジストリマーカーの
再導入を含む）を拒否する。実機での実際の検出 → 停止/許可の動作は引き続き G2。
更新: Qwen4-mac (Multica) / 2026-12-24 (VELO-94) — **G1 コード署名の方針と CI 適用境界を確定**
（`docs/adr/0017-code-signing-policy-g1.md` + manifest `signing` セクション + `Test-SigningPolicy`
静的検査 + `inspect-msi.ps1` の署名状態検査 — セクション 8.1/9）。署名対象（publish ペイロードの
PE + MSI・将来の `.sys` は除外 = G3 経路）・タイムスタンプ必須・開発/リリースビルド分離・
未署名成果物の公開防止ゲートを機械検証可能にした。**実署名は行っていない**（G1-b は未着手・
BLOCKED — 所有者決定 + 証明書調達が必要）。G2/G3/M1 の状態は変更なし。
位置づけ: 既存の Core / Desktop / Service / CLI 成果物を、将来の **Windows 11 x64 配布**へつなげる
リリース・インストーラー設計。物理 NIC 帯域合算の実機受入や WFP ドライバー実装には着手しない。
関連: `docs/adr/0001-target-framework.md`（.NET 10）、`docs/adr/0004-service-host-and-ipc.md`（Service/IPC）、
`docs/ARCHITECTURE.md` セクション 4・5（セキュリティ/設定モデル）、`docs/BUILD_GUIDE.md` セクション 7・10、
`DEVELOPMENT_STATUS.md`（実機受入ゲート一覧）。

## 0. スコープ

**納品物（設計 VELO-9 + MSI 実装・静的検証 VELO-22）:**

| 成果物 | 内容 |
|---|---|
| 本書 | 配布構成・バージョニング・インストール/アンインストール・アップグレード/ロールバック・権限境界・将来ゲートの設計 |
| `installer/release-manifest.json` | 上記 + MSI パッケージング同一性（`packaging`）の機械可読 SSOT。**データのみ — 実行されるものではない** |
| `installer/wix/`（`*.wixproj` + `*.wxs` + README） | **WiX v5 MSI 定義（宣言的）**。`ServiceInstall`/`ServiceControl`、メジャーアップグレード、ロールバック、Start Menu ショートカットをネイティブ Windows Installer テーブルで実装（カスタムアクションは失敗時復旧の 1 系統のみ） |
| `Directory.Build.props` | 製品バージョン単一ソース（`VelocixProductVersion`）。全アセンブリバージョンを manifest `product.version` に同期 |
| `scripts/publish-components.ps1` | 3 コンポーネントを win-x64 framework-dependent で単一ディレクトリへマージ publish（MSI ペイロード生成） |
| `scripts/build-release.ps1` | **リリース成果物の再現生成 共通入口（VELO-41）**。[1/4] バージョン入力整合（manifest ↔ `Directory.Build.props` ↔ `.wixproj`）→ [2/4] マージ publish → [3/4] ランタイム前提 静的検査 → [4/4]（`-BuildMsi`・Windows のみ）MSI ビルド + `inspect-msi.ps1`。インストール・署名はしない |
| `scripts/lib/VelocixReleaseManifest.ps1` | 検証ロジック（純粋関数・OS 中立）。VELO-22 で `Get-MSBuildProperty` / `Get-DirectoryBuildPropsVersion` / `Test-PackagingConsistency` を追加。VELO-41 で `Get-PeMachineId` / `Get-RuntimeConfigFrameworkEntries` / `Get-TargetRuntimeMajorVersion` / `Get-SelfContainedRuntimeMarkers` / `Test-ReleasePrerequisites` を追加 |
| `scripts/verify-release-manifest.ps1` | マニフェスト ↔ リポジトリ実物の静的検証（読み取り専用）。バージョン同期・WiX 同一性・`-CheckPublishOutput` で publish 構成 + アセンブリバージョンを検証 |
| `scripts/verify-release-prerequisites.ps1` | **publish 成果物のランタイム前提 静的検査（VELO-41・任意 OS）**。runtimeconfig.json の .NET 10 ランタイム宣言 / PE マシン AMD64（Windows x64 前提）/ framework-dependent 契約（ランタイム本体の非同梱）/ アセンブリバージョンを明示的な PASS/FAIL で検査。ファイル本体は実行しない。実機でのランタイムインストール済み・インストール成功の証明ではない（G2） |
| `scripts/inspect-msi.ps1` | **ビルド済み MSI の静的レイアウト検査（Windows 専用）**。File / ServiceInstall / ServiceControl / Property（ProductCode/UpgradeCode/ProductVersion）を manifest と突き合わせる。インストールはしない |
| `scripts/tests/Test-VelocixReleaseManifest.ps1` | 検証ロジックの単体テスト（合成データ 166 項目 — VELO-41 で前提検査ロジック +42） |
| CI（`.github/workflows/windows-ci.yml`） | 上記ロジックテスト + マニフェスト/バージョン/WiX 検証 + publish 構成検査 + **WiX で MSI をビルドしレイアウト/サービス登録表を静的検査**し、未署名 MSI を成果物として保存。VELO-41 で **publish ペイロードの前提検査ステップ + ペイロード成果物（`velocix-publish-payload`）保存**を追加 |

**このタスクで実行しないもの（すべて将来の明示的な承認・検証ゲート — セクション 8）:**

- WFP ドライバーの導入・実装（G3 — Phase 5、M1 ゲート通過が前提条件）。いかなる `.sys` も収録しない
  （managed arm/teardown 結線は VELO-44 でコードレベル実装済みだが、本書の配布コンポーネントに
  含まれず、WFP オジェクトも一切登録しない）。
- コード署名（G1）。CI がビルドする MSI は **未署名**。
- Windows 実機でのインストール・サービス登録 / 開始 / 停止 / 復旧・アップグレード・アンインストール・
  管理者操作（G2）。**CI も本手順も実 MSI をインストールしない**。
- Windows ネットワーク設定（ルート/DNS/IP/アダプター/ファイアウォール）の変更。
- Windows Defender / Firewall / Secure Boot / メモリ整合性（HVCI）の無効化。**いずれも行わないし、
  要求もしない。**

設計の制約は manifest の `safety` フラグと `uninstall.neverTouch` として機械検証可能にしてあり、
CI が反転を検出して失敗する（セクション 9）。CI の成功は「MSI の再現可能なビルドと
レイアウト/サービス登録表の静的整合」であって、Windows 実機でのインストール成功ではない。

## 1. 配布構成

### 1.1 コンポーネント

配布単位は 1 プロダクト（`VELOCIX`、内部名 `MultiLAN`）＝ 3 つの実行可能ファイル + 共有ライブラリ:

| コンポーネント | 種別 | TFM | エントリポイント | 必要なランタイム | 動作 OS |
|---|---|---|---|---|---|
| `MultiLAN.Desktop` | GUI（WPF ダッシュボード） | `net10.0-windows` | `MultiLAN.Desktop.exe` | Microsoft.WindowsDesktop.App 10.0 | Windows のみ |
| `MultiLAN.Service` | Windows サービス / コンソール | `net10.0` | `MultiLAN.Service.exe` | Microsoft.NETCore.App 10.0 | サービス or コンソール |
| `multilan`（CLI） | 診断・受入測定 CLI | `net10.0` | `multilan.exe` | Microsoft.NETCore.App 10.0 | クロスプラットフォーム |

`MultiLAN.Core` / `MultiLAN.Presentation` はライブラリであり、各実行可能ファイルの publish 成果物に
**同梱**される（単独では配布しない）。テストプロジェクト・受入スクリプト（`scripts/accept-physical-nics.ps1` 等）は
**製品パッケージに含めない**（開発者・受入実行者向けツールであり、製品境界外）。

### 1.2 デプロイ方式: framework-dependent（宣言）

manifest の `target.deployment = framework-dependent`。理由:

- .NET 10 ランタイム（Desktop GUI は Windows Desktop ランタイム）を前提にする。インストーラーは
  ランタイムを検出し、未検出時は**明確なエラー**で中断する（沈黙フォールバックしない）。
  **実装済み（VELO-48 / VELO-68 改修）**: `Package.wxs` の `netfx:DotNetCompatibilityCheck`
  によるフレームワーク単位存在検出 + `Launch` 条件（認可 + 静的検査。実機での検出動作は
  G2 — セクション 3.6）。
- サイズが小さく、ランタイムのセキュリティ更新を OS/ランタイム更新経路で受けられる。
- 自己完結（self-contained）配布はオフライン環境向けの代替。サイズと更新経路のトレードオフがあるため、
  最終判断は MSI 実装ゲート（G4）で行う。current manifest は framework-dependent を宣言し、
  CI の publish 構成検査が同じ形状（`-r win-x64 --self-contained false`）で検証する。

### 1.3 インストールレイアウト（設計）

```text
%ProgramFiles%\VELOCIX\            ←  binaries + appsettings.json（プログラムの既定値。アップグレードで置換）
%ProgramData%\Microsoft\Windows\Start Menu\Programs\VELOCIX\   ← ショートカット（全ユーザー）
%ProgramData%\VELOCIX\logs\        ← サービスのログ（MSI が ACL 付きで作成 — セクション 3.3 / 4）
%ProgramData%\VELOCIX\config\      ← マシン全体の設定（MSI が ACL 付きで作成 — セクション 4.1）
%LOCALAPPDATA%\VELOCIX\            ← （予定）ユーザー別 GUI 設定（セクション 4）
```

- `PATH` 環境変数は変更しない（システム設定変更の範囲が広がるため。CLI の呼び出しは
  インストールディレクトリからの完全パスまたはショートカットで行う。PATH 追加は将来の明示的な選択肢）。
- レジストリは書かない（イベントログソース登録は G2 の一部として別扱い — セクション 3.3）。
- ポータブル（zip）配布は G4 の選択肢として残す。ファイルレイアウトは同一で、サービス登録のみ
  手動（`sc.exe`、`docs/BUILD_GUIDE.md` セクション 7.2）になる。

### 1.4 配布対象ファイル一覧

正は `installer/release-manifest.json` の `components[].requiredFiles`（Desktop 6 / Service 6 / CLI 5 ファイル +
各 `runtimeconfig.json` のランタイム宣言）。CI の `-CheckPublishOutput` が publish 実物と照合する
（セクション 9）。一覧の変更は manifest のレビュー必須変更になる。

## 2. バージョニング方針

1. **プロダクトバージョンは SemVer 2.0.0**（`MAJOR.MINOR.PATCH[-prerelease][+build]`）。
   全コンポーネントで**同一番号**を使う（1 本のプロダクトとして一起居させるため。コンポーネント別バージョンは
   結合コストが高く、単体配布の予定はない）。現在 baseline = `0.1.0`。
2. **0.x はプレリリース。** M1 ゲート（物理 NIC 帯域合算の実機実証）通過 + レビュー完了まで 0.x を維持し、
   初回一般リリース（ROADMAP M8 / Phase 8）で 1.0.0。プレリリースビルドは `-alpha.N` / `-beta.N` ラベルを使用。
3. **IPC プロトコルバージョンは独立した整数**（現在 1）。ワイヤ形式の破壊的変更は
   `IpcProtocol.Version` の bump + **新しいパイプ名**（`MultiLAN.Ipc.v1` → `.v2`）として切り出し、
   完全一致のみ受理する（ADR 0004 §3）。これにより新旧 GUI/Service が黙って混ざらない。
4. **設定の初期値は manifest にピン止め。** `appsettings.json` の既定値を変えるなら manifest も更新する
   （CI が両者の不一致を検出して失敗）→ 設定ドリフトがレビュー可視の変更になる。
   将来のユーザー設定（ProgramData 配下）には `schemaVersion` フィールドを必須とし、
   スキーマversion + 楽観的ロック + アトミック永続化（ARCHITECTURE §5）を守る。
5. **manifest 自体のスキーマバージョン**は `manifestVersion`（整数）。スキーマ変更で bump し、
   検証ロジック（`Test-ReleaseManifest`）がサポート範囲外を拒否する。
6. **バージョン同期（VELO-22 で解消 — かつての不一致）:** かつては全 csproj が `<Version>` 未設定で、
   実アセンブリバージョンは MSBuild 既定の **1.0.0**、manifest は `0.1.0` を主張して食い違っていた。
   VELO-22 で **`Directory.Build.props`（リポジトリ ルート）に単一ソース `VelocixProductVersion`** を置き、
   全プロジェクトの `Version` / `AssemblyVersion` / `FileVersion` をそれに束縛した。これで publish 成果物の
   実アセンブリバージョンは `0.1.0` となり manifest `product.version` と一致する。
7. **同期の機械検証（VELO-22 で実装）:** `scripts/verify-release-manifest.ps1`（`Test-PackagingConsistency`）が
   `Directory.Build.props` のバージョン ↔ manifest `product.version` の一致を**どの OS でも**静的検証し、
   `-CheckPublishOutput` では publish 成果物の実アセンブリバージョン ↔ manifest も検証する。
   加えて `.wixproj` の MSI 同一性（`ProductName` / `ProductVersion` / `Manufacturer` / `UpgradeCode` /
   `ServiceName` / `ServiceDisplayName`）と manifest の一致も検証する。いずれかがずれると CI が失敗する
   （設定ドリフトがレビュー可視の失敗になる）。`Directory.Build.props` / manifest / `.wixproj` の 3 箇所の
   バージョン リテラルは、この検証が同値に保つ。

## 3. インストール設計（サービス登録を含む）

### 3.1 権限境界

| 操作 | 管理者権限 | 状態 |
|---|---|---|
| インストール / アンインストール（Program Files + SCM） | **必須** | 設計（G2/G4 で実機検証） |
| サービスのコンソールモード実行（開発・`--console`） | 不要 | 実装済み（macOS で実走行確認済み、Windows 実機は G2） |
| GUI の起動・利用 | 不要 | 実装済み（Windows 実機での実行は未検証） |
| NIC 検出（`System.Net.NetworkInformation`） | 不要（読み取りのみ） | 実装済み |
| イベントログソース登録（レジストリ） | 必須 | G2 の検証項目（セクション 3.3） |

GUI は**一切昇格しない**（UAC プロンプトを出さない）。サービス開始/停止は SCM 経由のみ
（インストーラー or 管理者が `sc.exe`）。将来の「GUI からのサービス制御」は明示的なゲート事項。

### 3.2 サービス登録パラメータ（設計）

| 項目 | 値 | 根拠 |
|---|---|---|
| サービス名 | `MultiLAN` | `MultiLANServiceOptions.DefaultServiceName` と一致を CI で強制 |
| 表示名 | `VELOCIX Network Accelerator Service` | manifest `service.displayName` |
| 実行アカウント | `LocalService`（最小権限） | ARCHITECTURE §4。NIC 検出は読み取りのみで管理者不要。パイプ ACL はサービスプロセスがパイプ生成時に設定するため LocalService で動作可能（実機強制は G2） |
| 起動種別 | automatic（MSI v1 = 標準自動起動） | MSI は `Start="auto"` で登録。**遅延起動（delayed-auto-start）は G2 の実機ハードニング項目**: ネイティブ `MsiServiceConfig DelayedAutoStart` は不具合が報告されているため MSI v1 では使わず、G2 で `sc config MultiLAN start= delayed-auto`（手順書）で調整する。GUI はサービス不在を許容するため起動順序のハード依存なし（セクション 3.4） |
| 復旧 | 失敗時 restart | **実装済み（VELO-22）**: `util:ServiceConfig`（FirstFailure/SecondFailure=restart、60s 遅延、リセット 1 日）。開始失敗と IPC の再試行上限超過では、停止完了を SCM に報告せず終了コード 1 でプロセスを終了する（VELO-87・ADR 0004 §9。SCM の実復旧は G2 で未検証）。3 回目の失敗では再起動しない |
| 登録機構 | **実装済み（VELO-22）**: WiX MSI の `ServiceInstall`/`ServiceControl`（ネイティブ テーブル・宣言的）。暫定の手動 `sc.exe`（`docs/BUILD_GUIDE.md` §7.2）も引き続き可 | MSI 定義は `installer/wix/Service.wxs`。**実機での実登録/開始/停止/復旧の検証は管理者ゲート G2。CI はテーブルを静的検査するのみでインストールしない** |

### 3.3 イベントログとファイルログ

`Program.cs` は Windows で `AddEventLog()` を登録済み（コンソールログは全 OS で共通）。
イベントログソースのレジストリ登録（`HKLM\SYSTEM\CurrentControlSet\Services\EventLog\...`）は
管理者操作であり、**G2 の実機検証項目**（現在のコードパスがソースを自動登録するのかも実機で確認する）。
未登録環境でのログ出力は G2 通過まで保証しない。

.NET の既定では、イベントログに出るのは Warning 以上だけである。受入証跡（`proxy.start -> ok` の監査行、
NIC 変化、電源通知の登録結果）は Information なので、**ファイルログ**（VELO-98）に残す:

| 項目 | 内容 |
|---|---|
| 保存先 | `%ProgramData%\VELOCIX\logs\service-NNNNNN.jsonl`（番号が最大のものが現在のファイル） |
| 形式 | 1 行 1 JSON（UTF-8）。`time`（UTC）/ `level` / `category` / `pid` / `message` / `properties` / `exception`（型とメッセージのみ） |
| 上限 | 1 ファイル 5 MiB × 10 世代（合計 50 MiB）。超えると最も古いファイルを削除する。再起動時は現在のファイルに追記する |
| 設定 | `appsettings.json` の `MultiLANService:FileLog`（`Enabled` / `MaxFileBytes` / `MaxFiles` / 任意の `Directory`）。不正な値は既定値に戻し、警告を出す |
| 記録範囲 | `MultiLAN.*` は Information 以上、その他は Warning 以上（`Logging:VelocixFile`）。GUI のポーリングによる読み取り成功の行は、証跡を押し流すため記録しない |
| 障害時 | 書き込みは専用スレッドで行う。失敗してもサービスは動き続け、5 秒ごとに再試行する。待ち行列（2048 行）があふれた分は捨て、捨てた行数を復旧後に記録する |
| 機密情報 | 通信内容・資格情報はもともとログに出さない。加えて、資格情報に見える文字列（`Authorization`、`password=`、URL 内のユーザー情報、秘密鍵など）を `[redacted]` に置き換える。書式で判別できない値までは検出できない |
| コンソールモード | 既定では書かない。`MultiLANService__FileLog__Directory` に絶対パスを指定したときだけ書く |

**書き込み権限:** MSI が `logs` を作成し、SYSTEM / Administrators = フルコントロール、`LocalService` = 変更、
それ以外 = アクセス不可とする（継承なし。正本は manifest `service.logDirectory`、`inspect-msi.ps1` が
ビルド済み MSI と照合する）。そのため**ログの閲覧には管理者権限が必要**。

```powershell
# 管理者 PowerShell。5.1 では -Encoding UTF8 が必須
Get-Content "$env:ProgramData\VELOCIX\logs\service-*.jsonl" -Encoding UTF8 | Select-String 'proxy.start -> ok'
```

**制約:** 上限があるため、パイプに接続できるローカルユーザーが不正な要求を大量に送ると、古い証跡は押し出される。
受入実施後は早めにログを保存する。SCM 配下（LocalService）での書き込み、ACL の実強制、既存の `logs` への ACL 適用は
**G2 で未検証**。

### 3.4 GUI と Service の起動順序

**ハードな起動順序依存は作らない**（ADR 0004 のエラー契約がすべての順序を許容する）:

- サービスは SCM により起動時自動開始（ユーザーの GUI 起動と無関係）。
- GUI はいつでも起動できる。サービス未接続でも**明示的な unavailable 表示**で動作し、クラッシュしない。
- GUI ⇄ サービスは 1 秒ポーリング + リクエストごとの短命パイプ接続（`NamedPipeIpcTransport`）のため、
  サービスの再起動・アップグレードは次ポーリングで自動的に追いつく（GUI の再起動不要）。

| 状況 | GUI の挙動 |
|---|---|
| サービス未インストール | `Unavailable`（明示。「Phase 4」表示ではなく実状態） |
| サービス起動中 / 再起動中 / アップグレード中 | `Unavailable` → 復旧後に自動再接続 |
| パイプ ACL 拒否（権限不足） | `Error`（「権限不足」を明示） |
| プロトコルバージョン不一致（新旧混在） | `Error`（`ProtocolMismatch`）— 嘘データを出さない |
| 不正リクエスト / サービス側エラー | `Error`（エラーコード付き） |

（エラー契約の詳細 = ADR 0004 §7。実機での全分岐検証は G2。）

### 3.5 ファイアウォール / リスナー

サービスは**インバウンドのネットワークリスナーを持たない**（IPC は ACL 付きローカル名前パイプ、
エンジンはアウトバウンド TCP クライアントのみ）。したがってファイアウォールルールの変更は不要で、
インストーラーはファイアウォールに触れない。manifest `safety.opensInboundPorts = false` を CI で強制。

### 3.6 インストール時 .NET ランタイム存在検出（実装済み・VELO-48 / VELO-68 改修 / ゲート G4 残項目）

framework-dependent 配布（セクション 1.2）のため、対象マシンに .NET 10（x64）ランタイムが
存在することをインストール時に確認し、**未検出なら明確なエラーで停止**する（沈黙フォールバック
しない）。正本（SSOT）は `installer/release-manifest.json` の `packaging.runtimePrerequisite`。
VELO-68（VELO-67 独立レビュー指摘 P1/P2）で VELO-48 のレジストリマーカー方式を
**フレームワーク単位検出**に置き換えた。

| 項目 | 内容 |
|---|---|
| 機構 | `installer/wix/Package.wxs` の公式 WiX Netfx 拡張（`WixToolset.Netfx.wixext 5.0.2`）`netfx:DotNetCompatibilityCheck`（`Wix4NetFxDotNetCheck` 検査テーブル + 拡張共有ネイティブ CA + バンドル済み NetCoreCheck.exe）+ `Launch` 条件（`LaunchCondition`）。CA は拡張 Provided の共有 CA 1 個 + 検査テーブル 2 行のみ — 自前 CA / Burn バンドル / ターゲットへの .NET 依存なし（採用根拠は `Package.wxs` ヘッダー） |
| 検出方法 | CA が `Wix4NetFxDotNetCheck` の行ごとにバンドル込みの**ネイティブ NetCoreCheck.exe**（hostfxr ベース）を `-n <framework> -v 10.0.0 -r Minor` で実行し、終了コードを**無条件**に結果プロパティへ書き込む（0 = 互換ランタイムあり・12289 = ランタイム未導入・12290 = 必須フレームワーク未導入・13 = プラットフォーム不一致）。検査失敗時も CA は成功を返す（インフラ障害のみ中断）→ 常に Launch 条件 + 明確なメッセージが届く（裸のエラーコードを出さない）。CA は両シーケンス（InstallExecuteSequence / InstallUISequence）で `Before="LaunchConditions"` |
| 対象 framework | `Microsoft.WindowsDesktop.App`（WPF GUI）/ `Microsoft.NETCore.App`（Service + CLI）— **フレームワーク単位で個別に検査**（VELO-48 はネイティブ検査で区別できず documentation 宣言だったが、hostfxr クエリで各フレームワークを実際に検証） |
| 最小バージョン契約 | `Version="10.0.0"` + `RollForward="Minor"`: インストール済み 10.x すべて（>= 10.0.0）を受理・9.x と 11.x は拒否（framework-dependent アプリは同一メジャーを要求し下位マイナー/パッチへロールフォワードする — Microsoft のロールフォワード契約）。`RollForward="Major"` はメジャーを越えてロールフォワードしうるため不使用 |
| 外部偽装遮断（P2） | 結果プロパティ `VelocixDesktopRuntimeCheck` / `VelocixCoreRuntimeCheck` は **private（mixed-case）** MSI プロパティ。`msiexec` コマンドラインから設定可能なのは大文字のみの PUBLIC 名のみ（Microsoft Property Reference）→ 外部からの偽装不可。CA がさらに LaunchConditions 前に両プロパティを**無条件上書き**（二重防御）。静的検査は大文字のみのゲートプロパティと、結果プロパティ以外を参照する条件（stale レジストリマーカーの再導入を含む）を拒否 |
| メッセージ | 「.NET 10 (x64) を入手して再実行」+「**Setup はランタイムをダウンロード/インストールしない**」（公式配布先を案内）。MSI `LaunchCondition.Description` 列制限 255 文字以内（ICE03/WIX1076）を静的検査で強制 |
| ガード | `Installed OR (両結果 = 0)` により新規インストールのみブロック（アンインストール/メンテナンスは通す） |
| 静的検証 | `Test-InstallerRuntimeCheck`（`scripts/verify-release-manifest.ps1`・任意 OS）が manifest ↔ `.wxs` 認可の整合（mechanism / platform / rollForward の固定値・フレームワーク単位検査要素・プロパティ private 性・ゲートの全結果 `= 0` 要求・メッセージ文言 + 長・ガード）を、`scripts/inspect-msi.ps1`（Windows 専用）がビルド済み MSI の `Wix4NetFxDotNetCheck` / `CustomAction` / `Binary` / シーケンス（CA が LaunchConditions の前）/ `LaunchCondition`（含メッセージ長）を検査 |

**なぜレジストリマーカー方式を置き換えたか（レビュー P1）:** `InstalledVersions\x64\sharedhost` の
`Version` マーカーは (1) ランタイム削除後に **stale** になりうる、(2) **フレームワーク欠落**
（ベースランタイムのみで Desktop なし）と同居しうる — いずれも初回起動時に失敗するインストールを
誤って許可しうる。NetCoreCheck はフレームワークごとに hostfxr に問い合わせるため、この 2 つの
失敗モードの双方に対して権威ある判定になる。

**誠実な境界:** これはインストーラー**認可 + 静的検査**である。**実機での実際の検出 →
ブロック/許可の動作 — 未登録の x-copy 導入（検出が hostfxr の解決経路に依存するケース）や
hostfxr 解決の端数動作を含む — は G2**（セクション 8。CI では一切実行しない）。

## 4. 設定・ログの保存場所

| 保存先 | 内容 | 現状 |
|---|---|---|
| `%ProgramFiles%\VELOCIX\` | バイナリ + `appsettings.json`（プログラムの既定値。ユーザー編集せず、アップグレードで置換） | レイアウト設計（G4） |
| `%ProgramData%\VELOCIX\logs\` | サービスの構造化ログ（JSON Lines・5 MiB × 10 世代 — セクション 3.3） | **コード実装済み（VELO-98）**。SCM 配下の実出力と ACL は G2 |
| `%ProgramData%\VELOCIX\config\` | マシン全体のユーザー設定（正本は Service・ARCHITECTURE §5: アトミック永続化 temp+rename、`schemaVersion` + 楽観的ロック） | ディレクトリと ACL は **MSI に定義済み（VELO-110 — セクション 4.1）**。実機での適用は G2 |
| `%LOCALAPPDATA%\VELOCIX\` | （予定）ユーザー別 GUI 設定（テーマ/言語） | **未作成** — 現状 GUI 設定は永続化しない |
| Windows イベントログ | サービスの運用ログ（`AddEventLog`、Windows のみ） | コード実装済み。ソース登録 + 実出力は G2 |

不変条件:

- **資格情報・TLS 鍵は保存も転送もしない**（ADR 0004 §8）。IPC ペイロードにも認証情報を持たせない。
- 宣言されたルート（manifest `paths`）外のファイルは書かない・消さない。CI がパスの安全境界を強制
  （`%VAR%` ルート始まり・`..` 禁止・絶対パス禁止 — セクション 9）。
- MSI のレジストリ変更はサービス登録やイベントログソースなどのインストール処理の範囲に限る。
  GUI のユーザー単位のスタートアップ登録はセクション 5.1 を参照。

### 4.1 設定ディレクトリの ACL（VELO-110）

正本は manifest `service.configDirectory` / `service.dataDirectory`。`inspect-msi.ps1` がビルド済み MSI と照合する。
どちらも `ProgramData` の既定 ACL を継承しない。

| 対象 | SYSTEM / Administrators | `LocalService` | 所有者（OWNER RIGHTS） | それ以外 |
|---|---|---|---|---|
| `%ProgramData%\VELOCIX` | フルコントロール | 一覧のみ（継承しない） | ACL の読み取りのみ | なし |
| `%ProgramData%\VELOCIX\config` | フルコントロール | 変更（ACL と所有者の変更は不可） | ACL の読み取りのみ | なし |

- **親も保護する理由:** 親を操作できるユーザーは、`config` の名前を変えて別のディレクトリに差し替えられる。
- **所有者を制限する理由:** 所有者は通常、いつでも ACL を書き換えられる。インストール前に一般ユーザーが
  ディレクトリを作っていた場合に、権限を取り戻せないようにする。
- **修復・再インストール:** MSI はディレクトリと ACL だけを定義し、ファイルを配布も削除もしない。
  そのため既存の設定は上書きされない設計である。アンインストールは空のディレクトリだけを削除する。
- **障害時:** 設定を読めない、または書けない場合もサービスは止めず、通常の Windows 経路に戻す（fail-open）。
- **残る制約:** 初回インストール前に一般ユーザーが置いたファイルも、既存設定として保持される。
  `VELOCIX` があらかじめ別の場所へのジャンクションになっていた場合も、MSI 定義だけでは防げない。
  設定を通信に適用する前（G3）に、サービス側の検証で扱う。
- **未検証（G2）:** MSI による実際の適用、修復・再インストール・アップグレード、`LocalService` での読み書き、
  既存ファイルへの ACL の反映。手順は `docs/ACCEPTANCE_RUNBOOK.md` §2.2 の G2-e。

## 5. アンインストール（保持／削除範囲）

| 範囲 | 内容 |
|---|---|
| **削除** | `%ProgramFiles%\VELOCIX`（バイナリ）、全ユーザー Start Menu ショートカット、サービス登録（MSI `ServiceControl` / `sc delete`） |
| **保持（既定）** | `%ProgramData%\VELOCIX`（設定 + ログ — ユーザーデータ）、`%LOCALAPPDATA%\VELOCIX`（GUI 設定） |
| **絶対触らない** | Windows ネットワーク設定（ルート/DNS/IP/アダプター/ファイアウォールルール）、Tailscale/VPN の状態、Windows セキュリティ機能（Defender/Firewall/Secure Boot/HVCI）、宣言ルート外のすべてのファイル |

設計判断:

- **アンインストール ≠ データ消去。** 再インストール時に設定が残る（アップグレード往復でも安全）。
  明示的な完全削除（purge）は将来の MSI オプション（G4）で、既定では行わない。
- 削除範囲は `installRoot` / `startMenuRoot` 配下に**限定**され、保持範囲は
  `programDataRoot` / `userLocalRoot` 配下に限定される — CI がこの不変条件を検証する。
- プロダクトはネットワーク設定を変更しないため、「停止後の設定復元」処理は存在しない
  （復元対象が最初からない = Windows 標準動作が常に既定状態、ARCHITECTURE 原則 3）。
- アンインストールの削除範囲は WiX の MSI 定義で管理する。実機での削除確認は G2/G4 で行う。

### 5.1 GUI のサインイン時起動

GUI の「登録する」は、現在のユーザーの `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` に
`VELOCIX Dashboard` を作成します。値は起動中の GUI と同じディレクトリの `MultiLAN.Desktop.exe` への
引用符付き絶対パスです。「登録を解除」はこの値だけを削除します。Windows のスタートアップ設定と
組織のポリシーは実際に起動するかどうかに影響します。
[Microsoft の Run キー仕様](https://learn.microsoft.com/windows/win32/setupapi/run-and-runonce-registry-keys)

| MSI 操作 | 登録したユーザーへの影響（WiX 定義と GUI 実装から確認） |
|---|---|
| 修復・同じインストール先への更新 | Run 値は残り、実行ファイルが同じパスにあれば次回のサインインで通常どおり使用できる |
| 別のインストール先への更新 | 古いパスが残る。新しい GUI の表示設定で明示的に登録し直す |
| アンインストール | 実行ファイル、全ユーザーの Start Menu ショートカット、サービス登録は MSI の削除対象。Run 値は各ユーザーに残るため、事前に GUI で解除する。同じ場所への再インストール時は残った登録で再び起動し得る |

サインインし直しての自動起動と、MSI 操作後の自動起動は実機未検証です。

## 6. アップグレードとロールバック

- **アップグレード経路（G4 実装）:** MSI メジャーアップグレード。サービス停止 → ファイル置換 →
  サービス開始（SCM `ServiceControl`）。停止ウィンドウ中、GUI は `Unavailable` 表示 → 復旧後に自動再接続。
- **統計リセットの明示:** サービス再起動時、エンジンセッションの統計はリセットされる
  （候補 NIC 集合変化時の挙動と共通 — ADR 0004 §10、`DEVELOPMENT_STATUS.md`）。
  アップグレードはライブ統計をクリアする。リリースノートに明記する。
- **設定の保護:** MSI は `%ProgramData%\VELOCIX` とその下の `logs` / `config` を作成して ACL を設定するだけで、`%ProgramData%\VELOCIX` / `%LOCALAPPDATA%` 配下のファイルの内容は変更しない（ユーザーデータは不変）。
  `appsettings.json` の既定値のみ置換される（既定値変更は manifest レビュー経由 = セクション 2.4）。
  将来のユーザー設定は `schemaVersion` ガード + 楽観的ロックでクロスバージョンの破損を防ぐ。
- **バージョン乖離（新旧バージョンの混在）:** IPC は完全一致のみ受理 → 混在は
  `ProtocolMismatch` / `Unavailable` として**明示的に失敗**する。パイプ名に `.v1` を持たせるため、
  旧新が黙って互いに話することはない（セクション 2.3）。
- **ロールバック:** インストール失敗時は MSI ネイティブのロールバック。成功後のダウングレードは
  「アンインストール → 前バージョン再インストール」（設定は ProgramData に保持されるため復元される）。
  G4 v1 ではその場ダウングレードツールは作らない（手順書で担保）。
- **ネットワーク状態の復元は不要:** プロダクトはネットワーク設定を変更しないため、
  アップグレード/ロールバックで復元すべき状態がない（セクション 5）。

## 7. セキュリティ上の不変条件（本設計全体）

1. Windows Defender / Firewall / Secure Boot / メモリ整合性（HVCI）は**常に有効のまま**。
   除外設定の要求・セキュリティ機能の無効化は行わない。
2. いかなる配布物にも**ドライバーを含まない**（G3 は将来・Phase 5・M1 ゲート後・署名要件付き）。
3. インバウンドポートなし（IPC = ACL 付きローカルパイプのみ: SYSTEM/Administrators FullControl +
   INTERACTIVE ReadWrite + Synchronize、それ以外は拒否 — ADR 0004 §8 / ADR 0011 §6）。ユーザーが GUI で
   有効化したときのみローカルプロキシが loopback（既定 127.0.0.1:18080）で待受する（外部公開なし — ADR 0011）。
4. インストールは管理者権限を要する（`safety.installRequiresElevation = true` を CI で強制 —
   権限境界の偽装 = 検証失敗）。コンソールモードは管理者不要
   （`safety.consoleModeRequiresElevation = false` に pin — `true` は検証失敗）。
5. 資格情報・TLS 鍵は保存も転送もしない。
6. 上記 1–5 は manifest の `safety` フラグ / `uninstall.neverTouch` として宣言され、
   **CI が反転を検出して失敗する**（セクション 9）。

## 8. 将来ゲート（明示的な承認・検証が必要 — 本タスクでは実行しない）

| ID | ゲート | 内容 | 前提・必要もの |
|---|---|---|---|
| G1 | コード署名 | **G1-a（方針 / CI 設計）は VELO-94 で定義済み**: 署名方針・対象・CI 適用境界を `docs/adr/0017-code-signing-policy-g1.md`（SSOT への pointer は manifest `signing` セクション）で確定 — 対象 = publish ペイロード内の全 PE（`*.exe` / `*.dll`）+ MSI、将来の `*.sys` は除外（G3 の attestation/WHQL 経路）、RFC 3161 タイムスタンプ必須、開発/リリースビルド分離、未署名成果物の公開防止ゲート（静的検査 `Test-SigningPolicy` + `inspect-msi.ps1` の署名状態検査 — セクション 9）。**G1-b（実署名 + 署名済み成果物の実機検証）は未着手・BLOCKED**: 所有者決定（証明書種別 OV/EV・発行主体/署名サービス・鍵保管と CI 統合・TSA・署名頻度・SmartScreen レピュテーション受容 — manifest `signing.openDecisions`）+ 証明書調達 + 署名パイプライン実装が前提。**実署名は行っていない。CI は一切署名しない**（CI の MSI は未署名のまま・成果物名 `velocix-msi-unsigned`） | G1-b: 明示的承認 + 所有者決定 + 証明書調達（外部契約は本リポジトリの作業範囲外） |
| G2 | 実機サービス登録 | Windows 11 実機での SCM 登録・開始/停止/復旧、イベントログソース、実パイプ ACL 強制（非対話ユーザー拒否）、GUI⇄サービス実接続、スリープ復帰時の NIC 再検出 | 管理者権限 + Windows 11 x64 実機。手順: `docs/BUILD_GUIDE.md` §7、`DEVELOPMENT_STATUS.md` 実機受入ゲート 8 |
| G3 | WFP ドライバー（Phase 5） | トラフィック誘導用カーネルドライバー + ドライバー署名（WHQL/attestation）+ HVCI/メモリ整合性との互換性 + live WFP 登録・実トラフィック誘導。**テスト署名は開発 VM まで**。managed ポリシー seam / arm plan / FWPM ユーザーモード arm/teardown 結線はコードレベル実装済み（VELO-32/40/43/44・ADR 0012・クロスプラットフォーム ユニットテスト合格）だが、WFP オジェクト/フィルターを一切登録しておらず、live 検証は未実施 | **M1 ゲート（物理 NIC 帯域合算の実機実証）通過が前提**。明示的承認。本 manifest のいかなるパッケージにも含まれない |
| G4 | MSI パッケージング | **一部実装済み（VELO-22 + VELO-41 + VELO-48/68）**: WiX v5 MSI（`ServiceInstall`/`ServiceControl`、メジャーアップグレード/ロールバック、Start Menu）、マージ publish、ビルド済み MSI のレイアウト/サービス登録表の静的検査、`product.version` ↔ アセンブリ/`.wixproj` 同期検証（`installer/wix/`・`scripts/inspect-msi.ps1`・`Directory.Build.props`）。**VELO-41 でリリース publish パイプラインを実装**: 再現可能な共通入口 `scripts/build-release.ps1`（同一のバージョン入力から publish 成果物 + MSI を生成）、成果物の .NET ランタイム / Windows x64 前提を明示的な PASS/FAIL で検査する `scripts/verify-release-prerequisites.ps1`（静的・任意 OS）、CI の前提検査ステップ + ペイロード成果物保存。**インストール時 .NET 10 ランタイム存在検出（VELO-48 実装 + VELO-68 改修・レビュー P1/P2）**: 公式 WiX Netfx 拡張（`WixToolset.Netfx.wixext 5.0.2`）の `netfx:DotNetCompatibilityCheck` による**フレームワーク単位**存在検出（`Microsoft.WindowsDesktop.App` / `Microsoft.NETCore.App` を hostfxr ベースのバンドル済み NetCoreCheck.exe で個別検査・`Version 10.0.0` + `RollForward Minor` = 最小バージョン契約）+ `Launch` 条件（どちらか不足なら明確なエラーで停止・自動導入なし。メッセージは MSI 255 文字制限内。旧 VELO-48 の `sharedhost` レジストリマーカー方式は stale マーカー / フレームワーク欠落を検出できないため置換。ゲートプロパティは private 名 + CA の無条件上書きで msiexec コマンドライン偽装も遮断）、SSOT `packaging.runtimePrerequisite`、`Test-InstallerRuntimeCheck`（任意 OS）+ `inspect-msi.ps1` の `Wix4NetFxDotNetCheck`/`CustomAction`/`Binary`/シーケンス/`LaunchCondition` 検査（Windows）— セクション 3.6。**未実装（本ゲートに残る）**: 署名付きインストーラー（G1 前提）、実機インストール/登録検証 + **実機でのランタイム検出の実動作（検出 → 停止/許可、ならびにセクション 3.6 に明記した x-copy 導入・hostfxr 解決端数の実挙動）**（G2。VELO-41/48/68 の検査はいずれも静的であり実機動作の証明ではない）。CI がビルドする MSI は未署名でインストールもしない | G1–G3 のいずれも完了を待たないが、**正式版の公開には M1–M8 全ゲート（ROADMAP）と §8.1 の署名要件が必須**。公開ベータは未署名 MSI の Pre-release 配布であり、ゲート通過を意味しない — 条件は下方「公開ベータの配布手順」参照 |

**ゲートルール:** G1–G4 のいずれも未通過の間、本設計のいかなる部分も「インストール可能」「署名済み」
「サービス登録済み」として報告してはならない。未検証の成功を完成と書かない（スクワッドルール）。

> G2（実機インストール/サービス登録）の実行手順 — MSI インストール・SCM ライフサイクル・
> イベントログ・パイプ ACL・GUI 実接続の統合チェックリストと PASS/PARTIAL/FAIL 判定は
> `docs/ACCEPTANCE_RUNBOOK.md` §2（他の残存実機ゲート全体も同文書）。

### 公開ベータの配布手順

ベータ版は未署名の Windows MSI を GitHub Releases の Pre-release として配布する。初回は以下の設定を使う。

- タグ `v0.1.1-beta.1`
- タイトル **VELOCIX 0.1.1 Beta 1**
- 添付ファイル `VELOCIX-0.1.1-x64.msi`

対象コミットで Windows CI の MSI 検査が成功したことを確認し、同じコミットの `velocix-msi-unsigned` 成果物から MSI を取り出す。GitHub Releases の下書きでそのコミットをタグの対象に選び、MSI を添付する。**This is a pre-release** を選択し、次の日英の文をリリース説明の冒頭に記載してから公開する。

> テスト用の未署名インストーラーです。Windows で発行元を確認できない旨の警告が表示される場合があります。
>
> This unsigned installer is intended for testing. Windows may warn that the publisher could not be verified.

以降のベータでもバージョンとベータ番号を更新して同じ手順を使う。

**ベータと正式版の条件の境界:**

- **公開ベータが満たす条件:** 対象コミットで Windows CI の MSI 検査が成功した**未署名 MSI**
  のみ（成果物名 `velocix-msi-unsigned`）、ベータタグ、GitHub Releases の **Pre-release**
  設定、上記の日英の未署名・発行元確認不可の警告文の記載。ベータの配布は M1–M8 ゲートや
  G1 署名の通過を意味しない — 未通過ゲートの現状は `docs/ACCEPTANCE_RUNBOOK.md` §0.1 が正本。
- **正式版にのみ適用される条件:** M1–M8 全ゲートの通過（ROADMAP M8「全ゲート通過」）に加え、
  §8.1 / ADR 0017 の署名要件 — 同梱の全 EXE/DLL と MSI への有効な Authenticode 署名 +
  RFC 3161 タイムスタンプ、公開前の署名検証と実機証跡。この全検証ゲートは G1-b の未実装項目
  であり（ADR 0017 検査 3）、証明書種別などの未決定条件は manifest `signing.openDecisions`
  の所有者判断として残る。

### 8.1 G1 コード署名の方針（VELO-94 — 方針/CI 設計レベル。実署名は行っていない）

G1 の署名方針・対象・CI 適用境界の SSOT は **`docs/adr/0017-code-signing-policy-g1.md`**
（機械可読の宣言は `installer/release-manifest.json` の `signing` セクション）。要点:

- **対象（正式版の公開前に必須）:** マージ publish ペイロード内の**すべての PE バイナリ**
  （`*.exe` / `*.dll`）+ **MSI**。ベンダー由来バイナリ（WiX Netfx 拡張の `netfxca.dll` 等）も
  同梱 PE という均一ルールで対象。例外なしの均一ルール = 機械検証可能。
- **除外:** 将来のカーネルドライバー `*.sys` は G1 の Authenticode 経路**対象外** —
  カーネルモードは attestation/WHQL 署名で **G3** の範囲（ADR 0012・`docs/DRIVER_DESIGN.md`）。
  非 PE ファイル・開発ビルドも対象外（開発ビルドは永遠に署名しない）。
- **未決定（所有者の意思決定が必要 — manifest `signing.openDecisions`）:** 証明書種別
  （OV vs EV）・発行主体/署名サービス・鍵保管と CI 統合（secrets / OIDC 連合 / トークン）・
  TSA・署名頻度・SmartScreen レピュテーション受容。いずれも**選択・契約・調達していない**。
- **CI の境界（本タスクで静的検査を実装）:** `Test-SigningPolicy`（任意 OS — `verify-release-manifest.ps1`
  + `build-release.ps1` フェーズ 1 + CI に組み込み済み）が manifest `signing` ↔ リポジトリ実物 ↔
  ワークフローの整合を検査し、`inspect-msi.ps1`（Windows）がビルド済み MSI の実際の
  Authenticode 状態（`verifiedSignedArtifacts = false` の間は `NotSigned` 必須）を照合する。
  **CI は一切署名しない。** CI の PASS は「方針宣言の静的整合」の合格であって実署名の検証ではない。
- **完了条件の分離:** **G1-a**（方針/CI 設計 — 本項目・独立レビュー通過で完了）と
  **G1-b**（実署名 + 署名済み成果物の実機検証 — 未着手・BLOCKED、引き継ぎ条件は
  ADR 0017 決定 5）。`signing.verifiedSignedArtifacts` は `false` に pin されており、
  `true` にする変更は実署名 + 署名検証 + 実機検証の証跡と独立レビューを必須とする
  （CI が反転を検出して失敗する）。

## 9. CI と静的検証

### 9.1 実行するもの

| 検証 | ローカル（任意 OS） | CI（windows-ci.yml） |
|---|---|---|
| `scripts/tests/Test-VelocixReleaseManifest.ps1` — 検証ロジックの単体テスト（合成データ + 実リポジトリ統合スモーク。VELO-41 で前提検査 +42、VELO-48 でランタイム検出、VELO-68 でフレームワーク単位検出 + P1/P2 回帰ロックに書き換え） | 可 | **はい** |
| `scripts/verify-release-manifest.ps1` — マニフェスト ↔ リポジトリ実物の静的整合 + バージョン同期（`Directory.Build.props`）+ WiX 同一性（`.wixproj`）+ **インストール時ランタイム検出認可（`Test-InstallerRuntimeCheck`・VELO-48/68）** + **G1 署名方針の静的整合（`Test-SigningPolicy`・VELO-94 — セクション 8.1）**（読み取り専用） | 可 | **はい** |
| `scripts/verify-release-manifest.ps1 -CheckPublishOutput` — 各コンポーネントを win-x64 framework-dependent で publish し、`requiredFiles` + `runtimeconfig.json` のランタイム宣言 + 実アセンブリバージョン ↔ manifest を検証 | 可（win-x64 向け publish は macOS/Linux でも可） | **はい** |
| **`scripts/verify-release-prerequisites.ps1`（VELO-41）** — マージ publish 成果物の .NET 10 ランタイム宣言（runtimeconfig.json）/ Windows x64（PE マシン AMD64）/ framework-dependent 契約 / アセンブリバージョンを PASS/FAIL で検査（静的・PE ヘッダーとメタデータのみ） | 可 | **はい（`package-msi`・MSI ビルドより前）** |
| **`scripts/build-release.ps1`（VELO-41）** — 上記を 1 本の入口から: バージョン入力整合 → マージ publish → 前提検査 →（`-BuildMsi`・Windows）MSI ビルド + inspect | publish/検査は任意 OS。**`-BuildMsi` は Windows のみ** | （CI は同じスクリプトを個別ステップで実行） |
| **`scripts/publish-components.ps1` + `dotnet build installer/wix` + `scripts/inspect-msi.ps1`** — マージ publish → WiX v5 で MSI ビルド → ビルド済み MSI の File / ServiceInstall / ServiceControl / Property / **Wix4NetFxDotNetCheck / CustomAction / Binary / シーケンス / LaunchCondition（ランタイム検出・VELO-48/68）** / **Authenticode 署名状態（`verifiedSignedArtifacts = false` の間は `NotSigned` 必須・VELO-94）** テーブルを manifest と突き合わせ | publish/検証ロジックは任意 OS。**MSI ビルド + inspect は Windows のみ** | **はい（Windows runner）** |

### 9.2 静的検証チェック一覧

**`Test-ReleaseManifest`（manifest ↔ リポジトリ）:**

- **構造:** `manifestVersion` サポート範囲、`product`（SemVer・名称）、`target` 宣言。
- **配布対象ファイル一覧:** 各コンポーネントの `project` 実在、csproj の `AssemblyName` /
  `TargetFramework` との一致、`entryPoint` = assemblyName + `.exe`、`requiredFiles` / `runtime` の宣言、
  id の一意性、gui/service の存在。
- **設定の初期値:** `configDefaults` ↔ `src/MultiLAN.Service/appsettings.json` の**双方向**深比較
  （設定変更は manifest 更新を強制）。`ipc` の size 上限との整合。
- **コード定数との一致:** サービス名 ↔ `MultiLANServiceOptions.DefaultServiceName`、
  パイプ名/プロトコルバージョン/サイズ上限 ↔ `IpcProtocol`（`64 * 1024` 等の算術式も評価）。
- **アンインストールの保持／削除範囲:** 削除 ⊆ `installRoot`/`startMenuRoot`、
  保持 ⊆ `programDataRoot`/`userLocalRoot`、`neverTouch` 必須、`..` / 絶対パス禁止。
- **安全フラグ:** ネットワーク設定変更・セキュリティ機能無効化・ドライバー導入・インバウンドポートは
  すべて `false` 必須、インストールは昇格必須（`installRequiresElevation = true`）、
  コンソールモードは管理者不要で固定（`consoleModeRequiresElevation = false` に pin —
  `true` は権限境界の誤宣言として拒否）。
- **将来ゲート:** `futureGates` が `requiresApproval = true` で宣言されていること。
- **実機検証フラグ:** `service.verifiedOnRealMachine` / `packaging.verifiedOnRealMachine` は
  `true` にできない（未検証を主張しない）。

**`Test-PackagingConsistency`（manifest ↔ バージョン単一ソース ↔ WiX プロジェクト）— VELO-22:**

- **バージョン同期:** `Directory.Build.props`（`VelocixProductVersion`）↔ manifest `product.version`。
- **packaging セクション:** `wixProject` / `manufacturer` / `upgradeCode` / `installScope` /
  `architecture` の宣言、`packaging.verifiedOnRealMachine` が true でないこと、`wixProject` の実在。
- **WiX 同一性:** `.wixproj` の `ProductName` / `ProductVersion` / `Manufacturer` / `UpgradeCode` /
  `ServiceName` / `ServiceDisplayName` が manifest（`product` / `packaging` / `service`）と一致。

**`inspect-msi.ps1`（ビルド済み MSI ↔ manifest）— Windows 専用・VELO-22:**

- **Property:** `ProductName` / `ProductVersion` / `Manufacturer` / `UpgradeCode` が manifest と一致、
  `ProductCode` が GUID として存在。
- **File テーブル:** `requiredFiles` がすべて収録、禁止パターン（`*.pdb` / `*.sys` ドライバー /
  `*Tests.dll` / `accept-*.ps1` / テストランナー）が非収録。
- **ServiceInstall / ServiceControl:** `serviceName` の行が存在、`StartType=auto(2)` /
  `ServiceType=ownProcess(16)` / `StartName=LocalService`、`displayName` 一致。
- **Authenticode 署名状態（`msi-signature-state`・VELO-94 / ADR 0017）:**
  `signing.verifiedSignedArtifacts = false` の間（現状は常に pin）、ビルド済み MSI の
  `Get-AuthenticodeSignature` 状態が `NotSigned` でなければならない（判定ロジック
  `Test-MSISignatureState` は純粋関数として任意 OS でユニットテスト済み）。未署名 MSI の
  「署名済み」振る舞いと、意図せず署名/改変された MSI の CI 成果物への混入の両方を遮断する。
  状態の読取り不能は error（判定不能を PASS にしない）。実署名 + 署名済み検証は G1-b（未着手）。

**`verify-release-prerequisites.ps1` / `Test-ReleasePrerequisites`（publish 成果物 ↔ manifest target）— 任意 OS・VELO-41:**

- **entryPoint:** 成果物内に存在（`prereq:entrypoint:<id>`）。
- **ランタイム宣言:** `<assemblyName>.runtimeconfig.json` が `component.runtime`
  （Microsoft.WindowsDesktop.App / Microsoft.NETCore.App）を target のメジャーバージョン
  （".NET 10" → 10）で宣言（`prereq:runtimeconfig:<id>` / `prereq:runtime:<id>`）
  = .NET ランタイム前提の成果物側宣言。
- **x64:** entryPoint（win-x64 RID の apphost）の PE マシン = AMD64、主アセンブリ dll は
  AMD64 / AnyCPU、ペイロード全体の `*.exe` / `*.dll` が x64/AnyCPU の外にない
  （`prereq:x64:<id>` / `prereq:architecture`）= Windows x64 前提の成果物側宣言。
  PE ヘッダーの先頭数バイトのみを読み、ファイル本体は実行しない。
- **framework-dependent:** ランタイム本体（coreclr.dll / hostfxr.dll /
  System.Private.CoreLib.dll 等）を非同梱（`prereq:framework-dependent` —
  target.deployment との矛盾検出）。
- **バージョン:** 主アセンブリのバージョン core = manifest.product.version core
  （`prereq:assembly-version:<id>` — 「同一のバージョン入力」の成果物側確認。
  主アセンブリの不在・メタデータ読取り不能も error）。

**`Test-SigningPolicy`（manifest `signing` ↔ リポジトリ実物 ↔ CI ワークフロー）— 任意 OS・VELO-94 / ADR 0017:**

- **signing セクション:** 存在（G1 方針の機械可読 SSOT）、`policyDocument` の宣言と実在、
  `status` が許可値（`policy-defined` / `implemented` / `verified` — 大文字小文字を区別する
  完全一致。`'Verified'` 等の大文字違いは拒否）、
  `timestampRequired = true`（RFC 3161 タイムスタンプなし署名の禁止 —
  タイムスタンプなし署名は証明書**有効期限切れ**と同時に検証不能になる）。
- **未検証 pin:** `verifiedSignedArtifacts` は `true` にできない（実署名 + 署名検証 +
  実機検証の証跡と独立レビューが必要 — G1-b 移行。`verifiedOnRealMachine` pin と同じ契約）。
  `status = 'verified'` は pin と矛盾するため拒否。
- **対象網羅（集合 pin）:** `scope.include` / `scope.exclude` は方針宣言値の集合
  （include = `*.exe` / `*.dll` / `*.msi`、exclude = `*.sys` のみ — ドライバーは G3 の
  attestation/WHQL 経路）と**大文字小文字を区別する集合完全一致**でなければならない
  （列挙変異 `*.ms?` / `*.s?s` 等・追加・削除・重複・ワイルドカードは全て失敗 —
  方針変更にはコード + manifest の同時更新と独立レビューが必要）。
  網羅検査（`requiredFiles` の PE / MSI が `scope.include` にカバーされること）は
  pin 緩和時の防御として残る。
- **未署名成果物の公開防止ゲート（静的部分）:** `ciArtifacts.msi` は `unsigned` を含む名称が必須
  （pin false の間）。`ciArtifacts.workflow` の実在に加え、**`.github/workflows/` 以下の全
  `*.yml` / `*.yaml` を走査**し、全 `upload-artifact` ステップについて:
  (a) 成果物名が静的に解決可能なこと（`name:` 欠落 / 式 / 非標準フォーマット = **失敗** —
  解決できない upload を黙って通過させない）、
  (b) `ciArtifacts` 宣言と一致すること（未宣言の追加 = 迂回として失敗）、
  (c) `path` が `ciArtifacts.paths` の宣言と**完全一致**すること（成果物ごとの許可 path を
  manifest が SSOT として宣言 — MSI 出力ディレクトリへの持ち込み・式 path・
  path 欠落 = upload-artifact デフォルトのワークスペース全体の遮断。宣言済み成果物の
  path 宣言欠落・未宣言エントリも失敗 — 再レビュー R1）、
  (d) **件数照合**（コメント行を除く `actions/upload-artifact` 出現行数 = 解析済み
  ステップ数 — 引用符付き `uses:` / `"uses":` キー / フロー記法等の解析できない書き方が
  あっても失敗 — 再レビュー R2）を検査する。MSI 成果物が**全ワークフローのいずれか**に
  実在すること（**fail-closed** — 名称変更・削除・解決不能は全て失敗し、
  manifest の同時更新を強制する）。解析はキー順・引用符・末尾コメント・`- uses:` 同行・
  `if:` 挟み・ブロックスカラ `path` を扱う（独立レビュー M1 + 再レビュー R1/R2
  回帰テスト済み）。
- **G1 ゲート整合:** `futureGates` に G1 が存在し `requiresApproval = true`。
  `verifiedSignedArtifacts = false` の間、G1 の `status` は**許可値方式**
  （`not-started` / `in-progress` / `blocked*` のみ通す — `done` / `signed` / `approved` /
  `closed` / `released` 等の完了・完了示唆値は全て拒否。未実施を PASS にしない）。
- **限界（誠実な報告）:** これらは「**方針宣言の静的整合**」の検査であり、実署名の検証ではない。
  **対象外（明示）:** `upload-artifact` 以外の公開手段（`gh release` /
  `action-gh-release` 等の GitHub Release 公開・ローカル composite action 内の upload）と
  **フォーク版 action**（`someone/upload-artifact` 等）は検出しない —
  正式版の公開ゲートは検査 3（ADR 0017 決定 3・G1-b で実装）が全署名対象の
  署名検証と一起で担う。実 MSI の実際の署名状態は `inspect-msi.ps1`（Windows 専用）が
  別途照合する。

### 9.3 検証しないもの（→ ゲート）

実 MSI のインストール/アップグレード/アンインストールの**実行**、SCM でのサービス挙動・
イベントログ・実パイプ ACL（G2）、コード署名（G1）、WFP（G3）、Windows 実機での GUI 実行・
実インストール体験。**CI の成功は「マニフェストとリポジトリ・publish 成果物・ビルド済み MSI の
静的整合」であり、Windows インストールの成功ではない。** MSI は CI 上で**ビルドと静的検査のみ**。

### 9.4 拡張方法

- 新しい設定既定値: `appsettings.json` と manifest を同時に更新（検証が不一致を失敗させる）。
- 新しいコンポーネント: manifest に追加（csproj の実在を検証）。
- IPC の破壊的変更: `IpcProtocol.Version` bump + パイプ名変更 + manifest 更新（CI が同期を強制）。
- MSI 同一性の変更（ProductName / UpgradeCode 等）: `installer/wix/MultiLAN.Installer.wixproj` と
  manifest `packaging` を同時に更新（`Test-PackagingConsistency` が不一致を失敗させる）。
- 製品バージョンの更新: `Directory.Build.props` の `VelocixProductVersion`・manifest `product.version`・
  `.wixproj` の `ProductVersion` を同値に更新（CI が 3 箇所の同期を強制）。
- MSI ペイロード/検査の拡張（G4 以降）: `scripts/inspect-msi.ps1` に MSI テーブル検査を追加し、
  署名（G1）・実機インストール検証（G2）を別ゲートとして段階的に組み込む。
- リリース前提の拡張（G4 以降）: `Get-SelfContainedRuntimeMarkers` のマーカー一覧の追加や
  `Test-ReleasePrerequisites` へのチェック追加（純粋関数 + 単体テスト
  `Test-VelocixReleaseManifest.ps1` — 合成フィクスチャで正常系/変異を検証する）。
  インストール時ランタイム存在検出は VELO-48 で実装・VELO-68 でフレームワーク単位検出に改修済み
  （`Package.wxs` + `Test-InstallerRuntimeCheck` + `inspect-msi.ps1` の `Wix4NetFxDotNetCheck` 等検査 —
  セクション 3.6）。拡張時は manifest `packaging.runtimePrerequisite`（SSOT）と `.wxs` 認可を同時更新
  する（検査が不一致を失敗させる）。実機での実際の検出 → 停止/許可の動作と hostfxr 解決端数は G2。

## 10. 検証状況（誠実な報告 — 未検証を完成と書かない）

実施済み（VELO-22、2026-12-18、macOS / pwsh 7.7.1 / .NET SDK 11.0.101 で `net10.0` をビルド）:

- 全 `scripts/*.ps1`（11 ファイル）の静的パース OK。全 `installer/wix/*.wxs` +
  `*.wixproj` + `Directory.Build.props` の XML well-formed OK（`xmllint`）。
- `scripts/tests/Test-VelocixReleaseManifest.ps1` → **124 項目すべて合格**
  （既存 107 + VELO-22 の `Get-MSBuildProperty` / `Get-DirectoryBuildPropsVersion` /
  `Test-PackagingConsistency` の正常系・変異。**期待値はすべて合成データ由来**）。
- `scripts/verify-release-manifest.ps1`（静的）→ PASS（error 0 / warning 0）。バージョン同期
  （`Directory.Build.props` 0.1.0 ↔ manifest 0.1.0）と WiX 同一性（`.wixproj` ↔ manifest）を含む。
- `scripts/verify-release-manifest.ps1 -CheckPublishOutput` → PASS: 3 コンポーネントを
  **win-x64 framework-dependent** で publish し、`requiredFiles`（Desktop 6 / Service 6 / CLI 5）・
  `runtimeconfig.json` のランタイム宣言・**実アセンブリバージョン = 0.1.0**（`Directory.Build.props`
  同期の実測確認）を検証。**publish 成果物の形状検証であり、Windows インストールの成功ではない。**
- `scripts/publish-components.ps1` → マージ publish 46 ファイル、`requiredFiles` 充足、`*.pdb` なし、
  テスト DLL / ドライバー / 受入スクリプトの混入なし（macOS で win-x64 向けに実測）。
- 既存 .NET テスト: `dotnet build` / `dotnet test MultiLAN.sln -c Release` → 全パス
  （`Directory.Build.props` 追加後も回帰なし）。

実施済み（VELO-41、2026-12-19、macOS / pwsh 7.7.1 / .NET SDK 11.0.101 で `net10.0` をビルド）:

- `scripts/tests/Test-VelocixReleaseManifest.ps1` → **166 項目すべて合格**
  （VELO-22 まで 124 + VELO-41 の PE ヘッダー読取り / runtimeconfig エントリ /
  自己完結ランタイム検出 / `Test-ReleasePrerequisites` 正常系 + 変異 10 種 = +42。
  **期待値はすべて合成データ由来** — 合成 PE フィクスチャは実アセンブリではない）。
- `scripts/build-release.ps1`（フェーズ 1–3）→ PASS: バージョン入力整合（manifest
  0.1.0 ↔ `Directory.Build.props` 0.1.0）→ マージ publish（win-x64
  framework-dependent）→ リリース前提 静的検査 PASS（error 0 / warning 0 —
  runtimeconfig.json が Microsoft.WindowsDesktop.App / Microsoft.NETCore.App @ 10.0.0 を
  宣言、全 PE マシン = AMD64 / AnyCPU、ランタイム本体非同梱）。
- 失敗経路の実測: publish 出力不在 → exit 2（検査不能）/ runtimeconfig の
  バージョン 9.0.0 + entryPoint 削除 → FAIL（error 2、[NG] 行に check 名と実値）/
  `-BuildMsi` を macOS で指定 → exit 2（Windows 専用・検査不能）。
- `scripts/verify-release-manifest.ps1`（静的）→ PASS（回帰なし — error 0 / warning 0）。
- **これらは「再現可能な成果物生成 + 静的検査」の合格であり、Windows 実機での
  インストール成功・署名ではない。** VELO-41 の前提検査ステップと
  `velocix-publish-payload` 成果物の CI（Windows runner）実行結果は該当 PR の
  CI run を正本とする。

実施済み（VELO-68、2026-12-21、macOS / pwsh 7.7.1 / .NET SDK 11.0.101）:

- `scripts/tests/Test-VelocixReleaseManifest.ps1` → **190 項目すべて合格**。ランタイム検出の
  フィクスチャ/変異をフレームワーク単位ゲート（netfx:DotNetCompatibilityCheck + Launch 条件）へ
  書き換え、P1/P2 の回帰ロックを追加: 検査要素欠落・stale レジストリマーカー条件の再導入・
  一部結果プロパティのみのゲート・大文字のみゲートプロパティ（msiexec 偽装）・
  Version / RollForward / Platform 不一致・旧 mechanism への巻き戻し・platform / rollForward /
  checks 網羅性の manifest 側変異など。
- `scripts/verify-release-manifest.ps1`（静的）→ PASS（error 0 / warning 0 — 回帰なし）。
- **これらは「認可 + manifest 整合の静的検査」の合格であり**、実 MSI のビルド +
  `inspect-msi.ps1` 検査は Windows 専用（Windows CI runner が正本 — macOS では「MSI ビルド成功」
  と報告しない）。実機での実際の検出 → 停止/許可の動作は G2 のまま未実施。

実施済み（VELO-94、2026-12-24、macOS / pwsh 7.7.1 — G1 コード署名方針 / CI 設計）:

- `scripts/tests/Test-VelocixReleaseManifest.ps1` → **284 項目すべて合格**
  （VELO-68 まで 190 + VELO-94 の `Get-CiUploadArtifactSteps` / `Test-SigningPolicy` /
  `Test-MSISignatureState` + 実リポジトリ統合スモーク = +94。内訳: 初回 +36、
  **独立レビュー（要修正）後の M1/M3 迂回パターン回帰 +43**、
  **再レビュー（要修正 R1/R2）後の回帰 +15** — レビュアーが実測した
  全迂回（path/name キー逆順・引用符・式・name 欠落・`if:` 挟み・末尾コメント・
  別ファイル・MSI の他成果物への path 持ち込み（**出力ディレクトリ指定を含む —
  現在は `ciArtifacts.paths` 完全一致必須**）・exclude による均一ルール無効化・
  大文字違い status・G1 status の禁止語方式迂回・**解析できない uses: の書き方
  （引用符 / `"uses":` キー / フロー記法 — 現在は件数照合で fail-closed）**等）が
  error になることのロック。
  **期待値はすべて合成データ由来** — 合成ワークフロー YAML フィクスチャは実 CI ではない）。
- 再レビュー R1/R2 の再測定（実 `windows-ci.yml` + 実 manifest のコピーに 1 件ずつ
  変異を適用）: レビュアー表の error 0 7 件（payload の path = MSI 出力ディレクトリ
  3 件・uses: の引用符 / キー / フロー記法 4 件）を **7/7 検出**、
  ベースライン（変異なし）は error 0（誤検出なし）。
- `scripts/verify-release-manifest.ps1`（静的）→ PASS（error 0 / warning 0 — 実 manifest の
  `signing` セクションが `Test-SigningPolicy` の全検査を通過。回帰なし）。
- fail-closed ゲートの実測: 実リポジトリのレイアウトコピーで CI 成果物名を
  `velocix-msi-unsigned` → `velocix-msi` に変更 → `Test-SigningPolicy` が検出
  （未宣言の成果物 + MSI 成果物不在の error — 公開防止ゲートが機能することの確認）。
- **これらは「G1 方針宣言（ADR 0017 + manifest `signing`）の静的整合」の合格であり、
  実署名・署名済み成果物の実機検証ではない**（G1-b — 未着手・BLOCKED）。
  `inspect-msi.ps1` の `msi-signature-state` 検査の Windows 上での実行は
  Windows CI runner の該当 PR の CI run が正本（macOS では「MSI 署名検査成功」と報告しない）。

未実施（この環境では成功扱いにしない）:

- **実 MSI のビルド**は Windows 専用（WiX の MSI 生成は macOS では「未定義動作」）。この環境では
  WiX 認可は XML well-formed + スキーマに基づく手作業レビューまで。**MSI の実ビルドと
  `inspect-msi.ps1` によるテーブル検査は Windows CI runner が正本** — macOS 結果のみで
  「MSI ビルド成功」とは報告しない。**→ Windows CI（`package-msi` ジョブ）で確認済み**:
  `VELOCIX-0.1.0-x64.msi` を WiX 5 でビルドし、`inspect-msi.ps1` が File 46 ファイル・
  ServiceInstall / ServiceControl / Property（ProductCode/UpgradeCode/ProductVersion）の
  manifest 整合を PASS（error 0 / warning 0）、未署名成果物 `velocix-msi-unsigned` を生成。
- **実 MSI のインストール・アップグレード・アンインストールの実行**（G2 — 管理者 + 実機必須）。
- **SCM でのサービス登録・開始/停止/復旧、イベントログ、実パイプ ACL 強制**（G2）。
- **コード署名**（G1 — MSI は未署名。方針 / CI 設計は VELO-94 で定義済みだが
  **実署名・署名済み成果物の実機検証は G1-b として未着手・BLOCKED** —
  セクション 8.1 / `docs/adr/0017-code-signing-policy-g1.md`）、**WFP ドライバー**（G3）。
- Windows 実機での GUI 実行、実インストール体験、WiX ビルド + `inspect-msi.ps1` の
  Windows CI runner 上での実行結果（PR の CI run で確認すること — macOS 実施結果のみで
  Windows 成功と報告しない）。

## 11. 参照

- `docs/adr/0001-target-framework.md` — .NET 10 LTS。
- `docs/adr/0004-service-host-and-ipc.md` — サービスホスト・IPC・エラー契約・セキュリティ。
- `docs/adr/0017-code-signing-policy-g1.md` — G1 コード署名の方針と CI 適用境界（VELO-94 — セクション 8.1）。
- `docs/ARCHITECTURE.md` §4（セキュリティと権限）・§5（設定モデル — 正本 Service・アトミック永続化）。
- `docs/BUILD_GUIDE.md` §7（サービスの実行と登録）、§10（マニフェスト検証）。
- `DEVELOPMENT_STATUS.md` — 実機受入ゲート一覧（サービス登録・GUI・帯域合算）。
- `installer/release-manifest.json` — 本設計の機械可読 SSOT。
