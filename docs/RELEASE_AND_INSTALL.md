# VELOCIX リリース パッケージング & インストーラー設計（VELO-9）

作成: opencode-mac (QA / 補助実装) / 2026-12-17
位置づけ: 既存の Core / Desktop / Service / CLI 成果物を、将来の **Windows 11 x64 配布**へつなげる
リリース・インストーラー設計。物理 NIC 帯域合算の実機受入や WFP ドライバー実装には着手しない。
関連: `docs/adr/0001-target-framework.md`（.NET 10）、`docs/adr/0004-service-host-and-ipc.md`（Service/IPC）、
`docs/ARCHITECTURE.md` セクション 4・5（セキュリティ/設定モデル）、`docs/BUILD_GUIDE.md` セクション 7・10、
`DEVELOPMENT_STATUS.md`（実機受入ゲート一覧）。

## 0. スコープ

**このタスクが納品するもの（設計 + 静的検証のみ）:**

| 成果物 | 内容 |
|---|---|
| 本書 | 配布構成・バージョニング・インストール/アンインストール・アップグレード/ロールバック・権限境界・将来ゲートの設計 |
| `installer/release-manifest.json` | 上記の機械可読 SSOT（配布対象ファイル一覧・設定の初期値・パス・安全フラグ・将来ゲート）。**データのみ — 実行されるものではない** |
| `scripts/lib/VelocixReleaseManifest.ps1` | 検証ロジック（純粋関数・OS 中立） |
| `scripts/verify-release-manifest.ps1` | マニフェスト ↔ リポジトリ実物の静的検証（読み取り専用）。`-CheckPublishOutput` で publish 成果物のパッケージ構成検査 |
| `scripts/tests/Test-VelocixReleaseManifest.ps1` | 検証ロジックの単体テスト（合成データ 107 項目） |
| CI（`.github/workflows/windows-ci.yml`） | 上記ロジックテスト + マニフェスト検証 + publish 構成検査を Windows runner で実行 |

**このタスクで実行しないもの（すべて将来の明示的な承認・検証ゲート — セクション 8）:**

- WFP ドライバーの導入・実装（G3 — Phase 5、M1 ゲート通過が前提条件）。
- コード署名（G1）、MSI の実装（G4）、Windows 実機でのサービス登録・管理者操作（G2）。
- Windows ネットワーク設定（ルート/DNS/IP/アダプター/ファイアウォール）の変更。
- Windows Defender / Firewall / Secure Boot / メモリ整合性（HVCI）の無効化。**いずれも行わないし、
  要求もしない。**
- 実 MSI のビルド・インストール・アンインストール（WiX プロジェクトは存在しない）。

設計の制約は manifest の `safety` フラグと `uninstall.neverTouch` として機械検証可能にしてあり、
CI が反転を検出して失敗する（セクション 9）。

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
6. **現状の不一致（明示 — 未検証を成功と書かない境界）:** マニフェストは `product.version = 0.1.0` を
   主張するが、全 csproj は `<Version>` 未設定であり、実アセンブリバージョンは MSBuild の既定値
   **1.0.0** のまま — **manifest と実アセンブリは今すでに食い違っている**。CI の `product-version`
   チェックは SemVer 構文のみを検証し、実アセンブリ/csproj への束縛は行わない（G4 まで未束縛）。
   つまり「0.1.0」は現在の配布物の実測バージョンの宣言ではなく、**設計上の意思決定値**である。
7. **G4 の実装要件（未実装）:** 上記を解消するため、全 csproj の `<Version>` を単一ソース
   （例: `Directory.Build.props`）でマニフェストの `product.version` と同期し、アセンブリバージョン
   （現在未設定 = デフォルト 1.0.0）も製品バージョンに揃える。同期検証（publish 成果物の
   アセンブリバージョン ↔ manifest）を G4 に追加し、リリースゲートとしてマニフェスト検証の
   PASS を必須化する。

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
| 起動種別 | automatic（**遅延起動推奨**） | GUI はサービス不在を許容するため起動順序のハード依存なし（セクション 3.4） |
| 復旧 | 失敗時 restart（`sc failure`） | `Program.cs` は開始失敗時に非ゼロ終了コードを返す設計（SCM 復旧が反応可能） |
| 登録機構 | 予定: WiX MSI の `ServiceInstall`/`ServiceControl` テーブル（宣言的・カスタムアクションコードなし）。暫定: 手動 `sc.exe`（`docs/BUILD_GUIDE.md` §7.2） | いずれも管理者ゲート（G2/G4）。**本タスク・CI では実行しない** |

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
   INTERACTIVE ReadWrite、それ以外は拒否 — ADR 0004 §8）。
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
| G4 | MSI パッケージング | WiX MSI（`ServiceInstall`/`ServiceControl`、アップグレード/ロールバック）、リリース publish パイプライン、ランタイム前提の検出、署名付きインストーラー。本 manifest を配布 SSOT として消費し、ビルド済みパッケージのレイアウト検査 + `product.version` ↔ csproj/アセンブリバージョンの同期検証（セクション 2.6–2.7）を追加 | G1–G3 のいずれも完了を待たないが、**公開リリースは M1–M8 全ゲート**（ROADMAP） |

**ゲートルール:** G1–G4 のいずれも未通過の間、本設計のいかなる部分も「インストール可能」「署名済み」
「サービス登録済み」として報告してはならない。未検証の成功を完成と書かない（スクワッドルール）。

## 9. CI と静的検証

### 9.1 実行するもの

| 検証 | ローカル（任意 OS） | CI（windows-ci.yml） |
|---|---|---|
| `scripts/tests/Test-VelocixReleaseManifest.ps1` — 検証ロジックの単体テスト（合成データ 107 項目 + 実リポジトリ統合スモーク） | 可 | **はい** |
| `scripts/verify-release-manifest.ps1` — マニフェスト ↔ リポジトリ実物の静的整合（読み取り専用） | 可 | **はい** |
| `scripts/verify-release-manifest.ps1 -CheckPublishOutput` — 各コンポーネントを win-x64 framework-dependent で publish し、`requiredFiles` の存在 + `runtimeconfig.json` のランタイム宣言を検証 | 可（win-x64 向け publish は macOS/Linux でも可） | **はい** |

### 9.2 静的検証チェック一覧（`Test-ReleaseManifest`）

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
- **実機検証フラグ:** `service.verifiedOnRealMachine` は `true` にできない（未検証を主張しない）。

### 9.3 検証しないもの（→ ゲート）

実 MSI のビルド/インストール/アップグレード/アンインストール（G4 — WiX プロジェクト未存在）、
SCM でのサービス挙動・イベントログ・実パイプ ACL（G2）、コード署名（G1）、WFP（G3）、
Windows 実機での GUI 実行・実インストール体験。**CI の成功は「マニフェストとリポジトリ・
publish 成果物の静的整合」であり、Windows インストールの成功ではない。**

### 9.4 拡張方法

- 新しい設定既定値: `appsettings.json` と manifest を同時に更新（検証が不一致を失敗させる）。
- 新しいコンポーネント: manifest に追加（csproj の実在を検証）。
- IPC の破壊的変更: `IpcProtocol.Version` bump + パイプ名変更 + manifest 更新（CI が同期を強制）。
- MSI 実装時（G4）: ビルド済み MSI のファイルレイアウト検査を `-CheckPublishOutput` と同じ
  流儀（manifest 消費）で追加する。

## 10. 検証状況（誠実な報告 — 未検証を完成と書かない）

実施済み（2026-12-17、macOS / pwsh 7.7.1 / .NET SDK 11.0.101 で `net10.0` をビルド）:

- 全 `scripts/*.ps1`（9 ファイル）の静的パース OK（CI `build.ps1` step 1 と同じ方法）。
- `scripts/tests/Test-VelocixReleaseManifest.ps1` → **107 項目すべて合格**
  （SemVer/定数抽出/パス安全/深比較/publish 照合の単体 + `Test-ReleaseManifest` の
  正常系・変異 35 種 + 実リポジトリ統合スモーク。**期待値はすべて合成データ由来**）。
- `scripts/verify-release-manifest.ps1`（静的）→ PASS（error 0 / warning 0）。
- `scripts/verify-release-manifest.ps1 -CheckPublishOutput` → PASS:
  3 コンポーネントを **win-x64 framework-dependent** で publish し、`requiredFiles`
  （Desktop 6 / Service 6 / CLI 5）と `runtimeconfig.json` のランタイム宣言
  （Windows Desktop / .NET Runtime）を実物確認。**publish 成果物の形状検証であり、
  Windows インストールの成功ではない。**
- 既存 .NET テスト: `dotnet build` / `dotnet test MultiLAN.sln -c Release` →
  全パス（詳細は `DEVELOPMENT_STATUS.md` の VELO-9 検証ログ）。本変更は
  スクリプト・ドキュメント・manifest のみで製品コード（`src/`・`tests/`）には影響なし。

未実施（この環境では成功扱いにしない）:

- **manifest `product.version = 0.1.0` ↔ 実アセンブリバージョン（既定 1.0.0）の同期**
  （csproj `<Version>` 未設定・未束縛 — セクション 2.6 の現状不一致。G4 で同期検証を追加）。
- **実 MSI のビルド・インストール・アップグレード・アンインストール**（G4 未実装 —
  WiX プロジェクトは存在しない。manifest は設計契約）。
- **SCM でのサービス登録・開始/停止/復旧、イベントログ、実パイプ ACL 強制**（G2 — 管理者 + 実機必須）。
- **コード署名**（G1）、**WFP ドライバー**（G3）。
- Windows 実機での GUI 実行、実インストール体験、`-CheckPublishOutput` の
  Windows CI runner 上での実行結果（PR の CI run で確認すること — macOS 実施結果のみで
  Windows 成功と報告しない）。

## 11. 参照

- `docs/adr/0001-target-framework.md` — .NET 10 LTS。
- `docs/adr/0004-service-host-and-ipc.md` — サービスホスト・IPC・エラー契約・セキュリティ。
- `docs/ARCHITECTURE.md` §4（セキュリティと権限）・§5（設定モデル — 正本 Service・アトミック永続化）。
- `docs/BUILD_GUIDE.md` §7（サービスの実行と登録）、§10（マニフェスト検証）。
- `DEVELOPMENT_STATUS.md` — 実機受入ゲート一覧（サービス登録・GUI・帯域合算）。
- `installer/release-manifest.json` — 本設計の機械可読 SSOT。
