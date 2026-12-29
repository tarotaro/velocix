# ADR 0017: G1 コード署名方針と CI 適用境界

- 状態: 採択（**方針 / CI 設計レベル** — VELO-94）。**実署名（G1-b）は未着手・BLOCKED** —
  所有者決定（決定 2）と証明書調達を前提とする
- 日付: 2026-12-24
- 対応 issue: VELO-94
- 関連: ADR 0012（WFP 境界 — ドライバー署名は G3 の attestation/WHQL 経路）/
  `docs/RELEASE_AND_INSTALL.md` §7・§8・§8.1・§9 / `docs/SECURITY.md` §1・§8 /
  `installer/release-manifest.json` `signing`（機械可読 SSOT）

## 背景

G1（コード署名）は未達リリースゲート。現状:

- CI（`package-msi` ジョブ）がビルドする MSI は**未署名**で、成果物名も
  `velocix-msi-unsigned`（`docs/RELEASE_AND_INSTALL.md` §8・§10）。
- G1 の完了条件が「方針/CI の設計」と「署名済み成果物の実機検証」に分離されておらず、
  未署名成果物が署名済みと混同される経路・未実施が PASS 化する経路の防止が明示されていなかった。
- 証明書種別・保管先・CI 秘密情報の境界など、**所有者の意思決定を要する項目**が文書化されていなかった。

本タスク（VELO-94）は**実際の証明書発行・署名処理・外部サービス契約・管理者権限・外部公開を
一切行わない**。所有者の意思決定に使えるよう、署名方針・対象・CI ゲート・未決定事項・
実署名への引き継ぎ条件を確定する。G2（Windows 実機インストール）・G3（live WFP）・
M1 残存条件の状態は変更しない。

## 決定

### 決定 1: G1 の署名対象（含む / 含まない）

公開ベータはテスト用の未署名 MSI として配布する。この方針は今後のベータ版にも適用する。GitHub Releases ではベータタグを付け、Pre-release を選択し、説明の冒頭に未署名であることと Windows の発行元警告について日英で明記する。正式版への昇格には、同梱バイナリと MSI の署名・検証が必要となる。

**対象（Authenticode 署名 — 正式版の公開前に必須）:**

| 対象 | 理由 |
|---|---|
| マージ publish ペイロード内の**すべての PE バイナリ**（`*.exe` / `*.dll`） | プロセス内実行されるアセンブリと apphost の改変検出・出所証明。SmartScreen / WDAC / AppLocker 系の評価対象。例外なしの均一ルールにすることで機械検証可能にする |
| **MSI**（`VELOCIX-*-x64.msi`） | インストーラーの trust anchor。未署名 MSI は SmartScreen / UAC の警告対象になる主要項目 |
| ペイロード/MSI に同梱される**ベンダー由来バイナリ**（WiX Netfx 拡張の `netfxca.dll` / `NetCoreCheck.exe` 等） | 均一ルール（同梱 PE はすべて対象）の一部。再署名は標準運用だが、**G1-b 導入時に同梱ライセンス（MS-RL 等）との互換レビューを行う**（未決定事項ではないが実施項目として記録） |

**含まない（対象外 — 明示的に除外）:**

- **将来のカーネルドライバー `*.sys`**: G1 の Authenticode 経路は**適用しない**。カーネルモードは
  Microsoft attestation / WHQL 署名（Partner Center 経路・テスト署名は開発 VM まで）が必要であり、
  これは **G3** の範囲（`docs/DRIVER_DESIGN.md`・ADR 0012）。manifest `signing.scope.exclude` が
  `*.sys` を pin し、CI は include への `*.sys` 混入を拒否する（`inspect-msi.ps1` は既に File テーブルの
  `*.sys` 禁止を検査済み — `docs/RELEASE_AND_INSTALL.md` §9.2）。
- **非 PE ファイル**（`*.json` / `*.ps1` / `*.md` 等）: Authenticode 署名の意义的な対象外。
- **開発ビルド**（ローカル `dotnet build`・CI `build-test` の成果物）: **永遠に署名しない**（決定 4）。
- **自己署名 / テスト証明書**: 配布物に使用しない。信頼されないため SmartScreen 効果がない上に、
  本番署名と混同されるリスクがある（テスト署名は開発 VM のドライバー検証 — G3 の話）。

### 決定 2: 署名方式の選択肢（記録 — 決定は所有者に委ねる・本タスクでは契約しない）

以下は**選択肢の記録**であり、いずれも選択・契約・調達していない。G1-b の起点はこの表の所有者決定
（manifest `signing.openDecisions` にも同じ項目を機械可読で保持）。

| 項目 | 選択肢 | 備考 |
|---|---|---|
| 証明書種別 | **OV**（Organization Validation）/ **EV**（Extended Validation） | **2023-06-01 以降、OV を含むすべての公開コード署名証明書でハードウェア暗号モジュール（HSM / FIPS トークン等）での鍵保管が必須**（CA/B Forum 要件 — [requirements](https://cabforum.org/working-groups/code-signing/requirements/)・[DigiCert](https://digicert.com/blog/improved-requirements-for-code-signing-key-protection)）。EV は**SmartScreen の優遇がない**: 現行の Microsoft の説明では OV と**同じ手順**でレピュテーションを積む（[SmartScreen reputation](https://learn.microsoft.com/windows/apps/package-and-deploy/smartscreen-reputation)・[Code signing options](https://learn.microsoft.com/windows/apps/package-and-deploy/code-signing-options)）。EV を選ぶ主な理由は発行時の厳しい身元検証等に変化（「レピュテーションが速い」は旧情報 — 独立レビュー M2 で修正） |
| 発行主体 / 署名サービス | (a) 従来 CA（HSM / トークン保管・クラウド署名サービス経由が実質形） (b) クラウド署名サービス（Azure **Artifact Signing**（旧 Trusted Signing・改称済み）/ SSL.com eSigner / DigiCert KeyLocker 等） (c) 自社 HSM + 社内 TSA 運用 | **いずれも未選択**。外部サービス契約は本タスクの範囲外。**Azure Artifact Signing の利用可能な国は Microsoft 文書間で食い違う**（[quickstart](https://learn.microsoft.com/azure/artifact-signing/quickstart) は日本の組織を含むが、[code-signing options](https://learn.microsoft.com/windows/apps/package-and-deploy/code-signing-options) は米・加・EU・英のみ）→ **契約前に要確認**（独立レビュー M2） |
| 鍵保管と CI 統合 | (a) GitHub Actions Encrypted secrets（PFX） — **新規の公開証明書では実質的に選べない**: 上記 CA/B Forum 要件（2023-06-01 以降・OV 含む）により鍵は HSM 内である必要があり、エクスポート不可（※「PFX 不可」は非エクスポート要件からの推論 — CA 文書に PFX の言及はない・独立レビュー M2） (b) クラウド KMS/HSM + **GitHub OIDC 連合** — 長期秘密情報なし・鍵が HSM を出ない（**現行要件下での推奨構成**） (c) self-hosted runner + USB トークン — 運用負荷高 | 境界: **秘密鍵は開発マシン・エージェントワークスペースに置かない**。G1-b の CI 署名は所有者承認の隔離ジョブでのみ実行。本タスクの CI は**一切署名しない** |
| タイムスタンプ | RFC 3161 TSA — **必須**（`signing.timestampRequired = true` を CI が pin） | タイムスタンプなし署名は証明書**有効期限切れ**と同時に検証不能になる（「失効」は不正確 — 独立レビュー軽微指摘）。TSA の選定は署名サービスに従属 |
| 署名頻度 | 全リリースビルド / タグトリガーのみ | コスト・運用判断（所有者） |

### 決定 3: CI の適用境界（静的検査 — 本タスクで実装）

**SSOT**: `installer/release-manifest.json` の `signing` セクション
（対象パターン / status / `timestampRequired` / `verifiedSignedArtifacts` pin / `ciArtifacts` 宣言 /
`openDecisions`）。既存の `safety` / `futureGates` と同じ「宣言 + CI が反転を検出して失敗する」
パターン（`docs/RELEASE_AND_INSTALL.md` §7・§9）。

**検査 1 — `Test-SigningPolicy`（任意 OS・読み取り専用・CI 組み込み済み）:**
`scripts/lib/VelocixReleaseManifest.ps1` の純粋関数。`scripts/verify-release-manifest.ps1`
（CI `build-test` / `package-msi` の両ジョブ）と `scripts/build-release.ps1` フェーズ [1/4]
が実行するため、**CI への追加ステップなしで全 PR に適用される**。検査内容:

- `signing` セクションの構造・`policyDocument` の実在・`status` の許可値
  （`policy-defined` / `implemented` / `verified` — 大文字小文字を区別する完全一致。
  `'Verified'` 等の大文字違いは拒否・独立レビュー M3）。
- **`verifiedSignedArtifacts` は `false` に pin**（`true` にできない — 実署名 + 署名検証 +
  実機検証の証跡と独立レビューが必要。`verifiedOnRealMachine` pin と同じ契約）。
- `timestampRequired = true` 必須。
- **対象網羅（集合 pin）**: `scope.include` / `scope.exclude` は方針宣言値の集合
  （include = `*.exe` / `*.dll` / `*.msi`、exclude = `*.sys` のみ — ドライバーは G3 の
  attestation/WHQL 経路）と**大文字小文字を区別する集合完全一致**でなければならない。
  パターンの列挙変異（`*.ms?` / `*.s?s` 等）・追加・削除・重複・ワイルドカードは全て
  失敗 — 方針変更にはコード + manifest の同時更新と独立レビューが必要（独立レビュー M3 +
  再レビューの任意指摘として採用: 列挙に基づく遮断は本質的に網羅不完全だった）。
  網羅検査（`requiredFiles` の PE / MSI が `scope.include` にカバーされること）は
  pin 緩和時の防御として残す。
- **未署名成果物の公開防止ゲート（静的部分）**: `ciArtifacts.msi` は `unsigned` を含む名称が
  必須（`verifiedSignedArtifacts = false` の間）。`ciArtifacts.workflow` の実在に加え、
  **`.github/workflows/` 以下の全 `*.yml` / `*.yaml` を走査**し（別ファイルによる迂回の
  遮断・独立レビュー M1）、全 `upload-artifact` ステップについて:
  (a) 成果物名が静的に解決可能なこと（`name:` 欠落 / 式 / 非標準フォーマットは**失敗** —
  解決できない upload を黙って通過させない）、(b) `ciArtifacts` 宣言と一致すること
  （未宣言の追加 = 失敗）、(c) `path` が `ciArtifacts.paths` の宣言と**完全一致**すること
  （成果物ごとの許可 path を manifest が SSOT として宣言する — 再レビュー R1:
  `.msi` 文字列検索では MSI 出力ディレクトリ（`installer/wix/bin` 等）への持ち込みが
  素通りしたため。式 path・path 欠落（upload-artifact のデフォルト = ワークスペース全体）
  も遮断。宣言済み成果物の path 宣言欠落・未宣言エントリも失敗）、(d) **件数照合**
  （再レビュー R2: コメント行を除く `actions/upload-artifact` 出現行数 = 解析済み
  ステップ数 — 引用符付き `uses:` / `"uses":` キー / フロー記法 `- { uses: ... }` 等、
  解析できない書き方があっても fail-closed）を検査する。MSI 成果物
  （`velocix-msi-unsigned`）が全ワークフローのいずれかに実在すること
  （**fail-closed** — 名称変更・削除・解決不能は全て失敗し、manifest の同時更新を強制する）。
- `futureGates` の G1 が存在し `requiresApproval = true`。`verifiedSignedArtifacts = false`
  の間、G1 の `status` は**許可値方式**（`not-started` / `in-progress` / `blocked*` のみ
  通す — `done` / `signed` / `approved` / `closed` / `released` 等の完了・完了示唆値は
  全て拒否。禁止語方式では別の完了値が通るため不可・独立レビュー M3）。

**検査 2 — `inspect-msi.ps1` の署名状態検査（Windows 専用・Windows CI の `package-msi`）:**
ビルド済み MSI の Authenticode 状態（`Get-AuthenticodeSignature`）を manifest と突合する。
`verifiedSignedArtifacts = false` の間、**CI がビルドした MSI は `NotSigned` でなければならない** —
これにより (a) 未署名 MSI が「署名済み成果物」として振る舞う経路と (b) 意図せず署名/改変された MSI が
CI 成果物に混入する経路の**両方**を静的に遮断する。判定ロジック（純粋関数
`Test-MSISignatureState`）は任意 OS のユニットテスト対象。

**検査 3（設計 — G1-b 導入時に実装・本タスクでは実装しない）:**
正式版の公開ゲート — 署名対象ファイル**すべて**の署名検証
（`Get-AuthenticodeSignature` = `Valid` + タイムスタンプ存在）が PASS するまで
公開成果物を発行しない。CI 成果物名は `*-unsigned` のまま維持。
**本タスクは公開パイプラインを実装しない**（外部公開は範囲外）。

**検査の限界（誠実な報告 — 独立レビュー M1 + 再レビュー R1/R2 で改訂）:**
ワークフロー YAML の解析はキー順・引用符・末尾コメント・`- uses:` 同行・`if:` 挟み・
ブロックスカラ `path` を扱い（回帰テスト済み）、解析できない書き方は**件数照合**
（`actions/upload-artifact` 出現行数 ≠ 解析済みステップ数 → 失敗）と
**path 完全一致**（`ciArtifacts.paths` 宣言以外 = 失敗）で塞ぐ。それでも静的に
解決できない名前・path・書き方の upload は全て**失敗する側**（fail-closed）に倒れる —
読めない upload を黙って通過させることはない。**対象外（明示）:**
`upload-artifact` 以外の公開手段（`gh release` / `action-gh-release` 等の GitHub
Release 公開・ローカル composite action 内の upload）と**フォーク版 action**
（`someone/upload-artifact` 等 — `actions/upload-artifact` 以外のリポジトリ名は
件数照合にも掛からない）は検出しない — 正式版の公開ゲートは検査 3（G1-b で実装）が
全署名対象の署名検証と一起で担う。これは検査の合格を「署名済み」の証明と誤読しては
ならない点でも同様であり、`Test-SigningPolicy` の PASS は**方針宣言の静的整合**であって
実署名の検証ではない。

### 決定 4: 開発ビルドとリリースビルドの分離

- **開発ビルド**（ローカル・CI `build-test`）は**永遠に署名しない**。開発マシン・エージェント
  ワークスペース・CI に署名鍵は存在しない（G1-b まで）。
- **リリースビルド**（将来の `scripts/sign-release.ps1` — 設計のみ・未実装）が唯一の署名経路:
  所有者承認の証明書 + 隔離 CI ジョブ + **証明書不在時は明示的に失敗**（黙って未署名で
  継続しない）+ 署名後の検証ステップ（決定 3 検査 3）。
- CI の `package-msi` 成果物（`velocix-msi-unsigned` / `velocix-publish-payload`）は未署名のまま。
  検査 1 は **MSI 成果物名**に `unsigned` を含め・ワークフローと manifest の突合を強制する
  （`velocix-publish-payload` には `unsigned` 命名は不要・署名状態の検査もしない —
  独立レビュー軽微指摘で明確化）。検査 2 は **MSI 成果物**の実際の署名状態（`NotSigned`）を
  検査する。ペイロード全ファイルの署名検証は検査 3（G1-b）の範囲。

### 決定 5: G1 完了条件の分離（未実施を PASS にしない）

| 区分 | 内容 | 状態 |
|---|---|---|
| **G1-a: 方針 / CI 設計** | 本 ADR + manifest `signing` + `Test-SigningPolicy` + `inspect-msi.ps1` 署名状態検査 + 文書（`docs/RELEASE_AND_INSTALL.md` §8.1・`docs/SECURITY.md` §8） | 本タスクの納品物。**独立レビュー通過で完了**。「署名が完了した」ではない — 静的検査の PASS は方針宣言の整合のみ |
| **G1-b: 署名済み成果物の実機検証** | 実署名 + 検証 + 実機確認 | **未着手・BLOCKED**。以下が揃うまで実施しない |

**G1-b の引き継ぎ条件（すべて満たしてから着手）:**

1. 所有者決定（決定 2 の表 / manifest `signing.openDecisions`）: 証明書種別・発行主体/署名サービス・
   鍵保管と CI 統合（secrets / OIDC 連合 / トークン）・TSA・署名頻度。
2. 証明書調達（外部契約 — 本リポジトリの作業範囲外・所有者実施）。
3. 署名パイプライン実装（`sign-release.ps1` + 検証ステップ + 公開ゲート — 決定 3 検査 3）と
   manifest の移行: `signing.status` → `implemented`、`verifiedSignedArtifacts = true` は
   **実署名 + 署名検証 + 実機検証の証跡と独立レビュー**を伴ってのみ可能
   （pin 解除はコード変更 + レビューを必須とする — 静的検査が不全な移行を拒否する）。
   CI 成果物名・ワークフロー・文書も**同時に**更新する（検査 1 が fail-closed で強制）。
4. 実機検証: 署名済み MSI のインストール（G2 と統合）・プロパティ ダイアログの署名情報と
   タイムスタンプ確認・SmartScreen 挙動の観察（**新規証明書はレピュテーションなしで、
   初回警告が出得ることは所有者が受容する** — 決定 2）。

## 結果

- **Plus**: 未決定事項が明示され所有者の意思決定に使える。未署名 MSI が署名済みと混同される
  経路が三層の静的検査（成果物名 ↔ ワークフロー ↔ 実ファイルの署名状態）で遮断される。
  G1-a / G1-b の分離により「未実施が PASS 化」する経路を manifest pin と検査で塞いだ。
- **Minus / コスト**: G1-b には所有者決定 + 証明書コスト + 実機検証が必要（即座には完了しない）。
  新規証明書の SmartScreen レピュテーションは初期に低い。CI ワークフローのフォーマット変更は
  manifest の同時更新を強制される（fail-closed の意図的なコスト）。
- **維持される不変条件**: 証明書・秘密情報・管理者権限・外部公開・ネットワーク設定変更・
  ドライバー導入なし。G2 / G3 / M1 の状態は変更なし。CI は引き続き一切署名しない。

## 却下した代替案

- **自己署名 / テスト証明書での配布**: 信頼されない（SmartScreen 効果なし・本番と混同される）。
- **MSI のみ署名し EXE/DLL は署名しない**: ペイロード PE がプロセス内で実行されるため
  保護に穴が残り、均一ルールより検証が複雑になる。
- **`.sys` を G1 に含める**: カーネルモードは attestation/WHQL が必要で G1 の Authenticode
  経路では充足しない（G3 — ADR 0012・`docs/DRIVER_DESIGN.md`）。
- **本タスクで CI 署名を即時実装**: 証明書・所有者決定・秘密情報境界（決定 2）を要し、
  いずれも本タスクの明示的範囲外。
- **署名済み主張を文書のみで管理（機械検証なし）**: 既存の `safety` / `verifiedOnRealMachine`
  pin と同じ「宣言 + CI が反転を検出する」方針に反する。

## 検証状態（本タスク — 誠実な報告）

実施済み（2026-12-24・macOS / pwsh 7.7.1 — 詳細は `DEVELOPMENT_STATUS.md` VELO-94 節）:

- `scripts/tests/Test-VelocixReleaseManifest.ps1`: `Get-CiUploadArtifactSteps` /
  `Test-SigningPolicy` / `Test-MSISignatureState` のユニットテスト（合成フィクスチャ —
  正常系 + 変異 + **独立レビュー M1/M3・再レビュー R1/R2 の迂回パターン回帰**）と
  実リポジトリ統合スモークが全て合格（284 PASS / 0 FAIL）。
- `scripts/verify-release-manifest.ps1`（静的）: PASS（error 0）— 実 manifest の `signing`
  セクションが検査を全て通過。
- 独立レビュー（Claude-mac・PR #83）の指摘 M1〜M3 + 軽微 4 件を修正済み:
  upload-artifact 突合の fail-open（ディレクトリ全体走査 + 解決不能 = error +
  path 完全一致）、決定 2 の証明書情報の旧情報（HSM 要件・SmartScreen・
  Artifact Signing 改称 — 上記表を改訂）、`Test-SigningPolicy` のその他の素通り
  （exclude 均一ルール無効化・status 大文字・G1 status 許可値方式）、
  エラー文/記述の軽微修正（pin 値・`$p`・決定 4 の検査範囲・有効期限切れ）。
- 再レビュー（Claude-mac・PR #83）の指摘 R1・R2 を修正済み:
  **R1**（payload への MSI 出力ディレクトリ持ち込み — `path` に `.msi` 文字列が
  無いケースが素通り）→ `ciArtifacts.paths` 宣言との完全一致必須化、
  **R2**（引用符付き `uses:` / `"uses":` キー / フロー記法でステップ解析不能）→
  件数照合による fail-closed。任意指摘（scope パターンの集合 pin・フォーク版
  action の対象外明記・旧情報の表記）も反映。レビュアー実測の error 0 7 件を
  回帰テスト化し、実ワークフロー形状での再測定（7/7 検出・ベースライン error 0）で確認。

**未実施（成功扱いにしない）:**

- 実署名・証明書調達・署名パイプライン（G1-b — 未着手・BLOCKED）。
- `inspect-msi.ps1` の署名状態検査の **Windows 上での実行**（Windows CI の `package-msi`
  ジョブが正本 — macOS では「MSI 署名検査成功」と報告しない）。
- 署名済み MSI の実機インストール / SmartScreen 挙動（G1-b・G2）。