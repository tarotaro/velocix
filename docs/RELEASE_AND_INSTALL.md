# VELOCIX リリース パッケージング & インストーラー設計（VELO-9、MSI 実装 VELO-22）

作成: opencode-mac (QA / 補助実装) / 2026-12-17
更新: Claude-mac (主任開発者 / 品質管理) / 2026-12-18 — WiX MSI パッケージング（ゲート G4）を
**コードと CI の検査可能な形で実装**（`installer/wix/`、`scripts/publish-components.ps1`、
`scripts/inspect-msi.ps1`、`Directory.Build.props` によるバージョン同期）。本書の設計契約は
そのまま正本で、「設計のみ」だった部分（下表・セクション 2.6/2.7・3.2・8・9・10）を実装状況に同期した。
コード署名（G1）・実機サービス登録（G2）・WFP（G3）は引き続き未実装・未検証。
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
| `scripts/lib/VelocixReleaseManifest.ps1` | 検証ロジック（純粋関数・OS 中立）。VELO-22 で `Get-MSBuildProperty` / `Get-DirectoryBuildPropsVersion` / `Test-PackagingConsistency` を追加 |
| `scripts/verify-release-manifest.ps1` | マニフェスト ↔ リポジトリ実物の静的検証（読み取り専用）。バージョン同期・WiX 同一性・`-CheckPublishOutput` で publish 構成 + アセンブリバージョンを検証 |
| `scripts/inspect-msi.ps1` | **ビルド済み MSI の静的レイアウト検査（Windows 専用）**。File / ServiceInstall / ServiceControl / Property（ProductCode/UpgradeCode/ProductVersion）を manifest と突き合わせる。インストールはしない |
| `scripts/tests/Test-VelocixReleaseManifest.ps1` | 検証ロジックの単体テスト（合成データ 124 項目） |
| CI（`.github/workflows/windows-ci.yml`） | 上記ロジックテスト + マニフェスト/バージョン/WiX 検証 + publish 構成検査 + **WiX で MSI をビルドしレイアウト/サービス登録表を静的検査**し、未署名 MSI を成果物として保存 |

**このタスクで実行しないもの（すべて将来の明示的な承認・検証ゲート — セクション 8）:**

- WFP ドライバーの導入・実装（G3 — Phase 5、M1 ゲート通過が前提条件）。いかなる `.sys` も収録しない。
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
  ランタイムを検出し、未検出時は**明確なエラー**で中断する（G4 の実装要件 — 沈黙フォールバックしない）。
- サイズが小さく、ランタイムのセキュリティ更新を OS/ランタイム更新経路で受けられる。
- 自己完結（self-contained）配布はオフライン環境向けの代替。サイズと更新経路のトレードオフがあるため、
  最終判断は MSI 実装ゲート（G4）で行う。current manifest は framework-dependent を宣言し、
  CI の publish 構成検査が同じ形状（`-r win-x64 --self-contained false`）で検証する。

### 1.3 インストールレイアウト（設計）

```text
%ProgramFiles%\VELOCIX\            ←  binaries + appsettings.json（プログラムの既定値。アップグレードで置換）
%ProgramData%\Microsoft\Windows\Start Menu\Programs\VELOCIX\   ← ショートカット（全ユーザー）
%ProgramData%\VELOCIX\             ← （予定）マシン全体の設定 + ログ（セクション 4）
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
| 復旧 | 失敗時 restart | **実装済み（VELO-22）**: `util:ServiceConfig`（FirstFailure/SecondFailure=restart、60s 遅延、リセット 1 日）。`Program.cs` は開始失敗時に非ゼロ終了コードを返す設計（SCM 復旧が反応可能） |
| 登録機構 | **実装済み（VELO-22）**: WiX MSI の `ServiceInstall`/`ServiceControl`（ネイティブ テーブル・宣言的）。暫定の手動 `sc.exe`（`docs/BUILD_GUIDE.md` §7.2）も引き続き可 | MSI 定義は `installer/wix/Service.wxs`。**実機での実登録/開始/停止/復旧の検証は管理者ゲート G2。CI はテーブルを静的検査するのみでインストールしない** |

### 3.3 イベントログ

`Program.cs` は Windows で `AddEventLog()` を登録済み（コンソールログは全 OS で共通）。
イベントログソースのレジストリ登録（`HKLM\SYSTEM\CurrentControlSet\Services\EventLog\...`）は
管理者操作であり、**G2 の実機検証項目**（現在のコードパスがソースを自動登録するのかも実機で確認する）。
未登録環境でのログ出力は G2 通過まで保証しない。

### 3.4 GUI と Service の起動順序

**ハードな起動順序依存は作らない**（ADR 0004 のエラー契約がすべての順序を許容する）:

- サービスは SCM により起動時自動開始（ユーザーの GUI 起動と無関係）。
- GUI はいつでも起動できる。サービス未接続でも**明示的な unavailable 表示**で動作し、クラッシュしない。
- GUI ⇄ サービスは 5 秒ポーリング + リクエストごとの短命パイプ接続（`NamedPipeIpcTransport`）のため、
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

## 4. 設定・ログの保存場所

| 保存先 | 内容 | 現状 |
|---|---|---|
| `%ProgramFiles%\VELOCIX\` | バイナリ + `appsettings.json`（プログラムの既定値。ユーザー編集せず、アップグレードで置換） | レイアウト設計（G4） |
| `%ProgramData%\VELOCIX\` | （予定）マシン全体のユーザー設定（正本は Service・ARCHITECTURE §5: アトミック永続化 temp+rename、`schemaVersion` + 楽観的ロック）+ `logs\` | **未作成** — 現状サービスはファイルを書かない（コンソール + イベントログのみ） |
| `%LOCALAPPDATA%\VELOCIX\` | （予定）ユーザー別 GUI 設定（テーマ/言語） | **未作成** — 現状 GUI 設定は永続化しない |
| Windows イベントログ | サービスの運用ログ（`AddEventLog`、Windows のみ） | コード実装済み。ソース登録 + 実出力は G2 |

不変条件:

- **資格情報・TLS 鍵は保存も転送もしない**（ADR 0004 §8）。IPC ペイロードにも認証情報を持たせない。
- 宣言されたルート（manifest `paths`）外のファイルは書かない・消さない。CI がパスの安全境界を強制
  （`%VAR%` ルート始まり・`..` 禁止・絶対パス禁止 — セクション 9）。
- ネットワーク設定・レジストリ（G2 のイベントログソースを除く）には一切触れない。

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
- 現状は**実アンインストーラーは存在しない**。本节は設計 + 機械検証可能な契約であり、
  実装は G4。

## 6. アップグレードとロールバック

- **アップグレード経路（G4 実装）:** MSI メジャーアップグレード。サービス停止 → ファイル置換 →
  サービス開始（SCM `ServiceControl`）。停止ウィンドウ中、GUI は `Unavailable` 表示 → 復旧後に自動再接続。
- **統計リセットの明示:** サービス再起動時、エンジンセッションの統計はリセットされる
  （候補 NIC 集合変化時の挙動と共通 — ADR 0004 §10、`DEVELOPMENT_STATUS.md`）。
  アップグレードはライブ統計をクリアする。リリースノートに明記する。
- **設定の保護:** MSI は `%ProgramData%` / `%LOCALAPPDATA%` に書き込まない（ユーザーデータは不変）。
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
| G1 | コード署名 | 全バイナリ + 将来 MSI の Authenticode 署名。証明書調達、CI 署名パイプライン、SmartScreen レピュテーション | 明示的承認 + 証明書調達 |
| G2 | 実機サービス登録 | Windows 11 実機での SCM 登録・開始/停止/復旧、イベントログソース、実パイプ ACL 強制（非対話ユーザー拒否）、GUI⇄サービス実接続、スリープ復帰時の NIC 再検出 | 管理者権限 + Windows 11 x64 実機。手順: `docs/BUILD_GUIDE.md` §7、`DEVELOPMENT_STATUS.md` 実機受入ゲート 8 |
| G3 | WFP ドライバー（Phase 5） | トラフィック誘導用カーネルドライバー + ドライバー署名（WHQL/attestation）+ HVCI/メモリ整合性との互換性。**テスト署名は開発 VM まで** | **M1 ゲート（物理 NIC 帯域合算の実機実証）通過が前提**。明示的承認。本 manifest のいかなるパッケージにも含まれない |
| G4 | MSI パッケージング | **一部実装済み（VELO-22）**: WiX v5 MSI（`ServiceInstall`/`ServiceControl`、メジャーアップグレード/ロールバック、Start Menu）、マージ publish、ビルド済み MSI のレイアウト/サービス登録表の静的検査、`product.version` ↔ アセンブリ/`.wixproj` 同期検証を実装（`installer/wix/`・`scripts/inspect-msi.ps1`・`Directory.Build.props`）。**未実装（本ゲートに残る）**: 署名付きインストーラー（G1 前提）、インストーラー UX でのランタイム前提検出、リリース publish パイプライン、実機インストール/登録検証（G2）。CI がビルドする MSI は未署名でインストールもしない | G1–G3 のいずれも完了を待たないが、**公開リリースは M1–M8 全ゲート**（ROADMAP） |

**ゲートルール:** G1–G4 のいずれも未通過の間、本設計のいかなる部分も「インストール可能」「署名済み」
「サービス登録済み」として報告してはならない。未検証の成功を完成と書かない（スクワッドルール）。

## 9. CI と静的検証

### 9.1 実行するもの

| 検証 | ローカル（任意 OS） | CI（windows-ci.yml） |
|---|---|---|
| `scripts/tests/Test-VelocixReleaseManifest.ps1` — 検証ロジックの単体テスト（合成データ 124 項目 + 実リポジトリ統合スモーク） | 可 | **はい** |
| `scripts/verify-release-manifest.ps1` — マニフェスト ↔ リポジトリ実物の静的整合 + バージョン同期（`Directory.Build.props`）+ WiX 同一性（`.wixproj`）（読み取り専用） | 可 | **はい** |
| `scripts/verify-release-manifest.ps1 -CheckPublishOutput` — 各コンポーネントを win-x64 framework-dependent で publish し、`requiredFiles` + `runtimeconfig.json` のランタイム宣言 + 実アセンブリバージョン ↔ manifest を検証 | 可（win-x64 向け publish は macOS/Linux でも可） | **はい** |
| **`scripts/publish-components.ps1` + `dotnet build installer/wix` + `scripts/inspect-msi.ps1`** — マージ publish → WiX v5 で MSI ビルド → ビルド済み MSI の File / ServiceInstall / ServiceControl / Property テーブルを manifest と突き合わせ | publish/検証ロジックは任意 OS。**MSI ビルド + inspect は Windows のみ** | **はい（Windows runner）** |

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
- **コード署名**（G1 — MSI は未署名）、**WFP ドライバー**（G3）。
- Windows 実機での GUI 実行、実インストール体験、WiX ビルド + `inspect-msi.ps1` の
  Windows CI runner 上での実行結果（PR の CI run で確認すること — macOS 実施結果のみで
  Windows 成功と報告しない）。

## 11. 参照

- `docs/adr/0001-target-framework.md` — .NET 10 LTS。
- `docs/adr/0004-service-host-and-ipc.md` — サービスホスト・IPC・エラー契約・セキュリティ。
- `docs/ARCHITECTURE.md` §4（セキュリティと権限）・§5（設定モデル — 正本 Service・アトミック永続化）。
- `docs/BUILD_GUIDE.md` §7（サービスの実行と登録）、§10（マニフェスト検証）。
- `DEVELOPMENT_STATUS.md` — 実機受入ゲート一覧（サービス登録・GUI・帯域合算）。
- `installer/release-manifest.json` — 本設計の機械可読 SSOT。
