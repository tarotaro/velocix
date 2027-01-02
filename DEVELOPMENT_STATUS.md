# DEVELOPMENT_STATUS

VELO-317 — B6 の保存済み証跡の判定を関数と回帰テストにする（B6 の実機受入は未実施のまま）

runbook §6.2 に埋め込まれていた `Get-B6Verdict` を `scripts/lib/VelocixB6Verdict.ps1` へ移し、§6.2 はそれを読み込む形にした。
保存した証跡を判定し直す `Get-B6SavedVerdict` も追加した。`verdict` の種類、優先順位（FAIL → UNMET → OK）、結果の項目は変えていない。

- **欠測が `OK` になっていた**: 累積バイト、`uptimeSeconds`、`direct` / `fallbackToDirect` / `rejected` / `failed`、TCP の件数、NIC の開始値などが
  null でも合格していた。製品の IPC が必ず返す値と採取側の値がそろわなければ `UNMET` にする。
- **欠測や行の入れ替わりだけで `FAIL` になっていた**: null や逆順の行を「減少」や「停止」と数えていた。製品異常の証拠ではないので `UNMET` にする。
  値の比較には、記録の順序と時刻に矛盾がない行だけを使う（時刻が重複・逆転した行は両方除く）。使った NIC も、`FAIL` の根拠にするときは同じ行だけから決める。欠測をはさんだ実際の減少は `FAIL` のまま。
- **curl の出力**（レビュー指摘）: 受信バイトの列が欠けても `OK`、不正な値なら例外で判定が返らなかった。どちらも `UNMET` にする。
- **読めない値**（再レビュー指摘）: 型の違う値、送信元アドレスの欠測、`NaN` や 32 ビットを超える件数で、例外や誤った `OK` になる入力があった。読めない値は入口で欠測にそろえる。
  最後の記録だけ NIC の行が欠けた場合も「受信量が増えていない」とは扱わない。全記録がそろっていて一度も現れない NIC は `FAIL` のまま。

2027-01-02、Windows 11 ビルド 26300、非昇格、通信なしで確認した。`Test-VelocixB6Verdict.ps1` は PowerShell 7.6.11 と Windows PowerShell 5.1 の
両方で 239 件合格、失敗 0（VELO-301 の 43 件を含む）。レビュー前の 119 件を修正前の関数にかけると 41 件が失敗し、うち 20 件は誤った `OK` だった。
`Test-LongRunPs51Compat.ps1` も両方で 62 件合格。製品コードは変更しておらず、.NET のテストはローカルで実行していない。

VELO-334 — 成果物検査の T2b 証跡で IPv4 の形式・JSON 真偽値・数値を厳密に検証する（スクリプト + テスト）

保存済み証跡の M1 T2b PASS 検査（`scripts/lib/VelocixArtifactCheck.ps1`）で、不正な値が完全な証跡として通っていた。
main `6109b45` で 3 件を再現した: (1) 候補 NIC の IPv4 を一様に `bad-ipv4` へ変えても検出しなかった、
(2) MultiConn の `AllConnectionsCarried` が文字列 `"false"` でも真として扱った（PowerShell では `[bool]"false"` が `$true`）、
(3) `Acceptance.T2b.DurationSec` が文字列 `"bad"` のときキャストが例外を投げて指摘も出さなかった。
いずれも例外や通過ではなく ERROR INCONSISTENT_PASS の指摘を出すよう修正した。

- **IPv4 の形式**: 決定論的な厳密ドットクアド検査 `Test-ArtifactStrictIPv4` を追加した（4 分割・各 octet 0〜255・
  先頭ゼロ不可・空白不可・ロケール非依存 — `IPAddress.TryParse` は使わない）。`Get-T2bConnectionProblems` の
  候補 NIC の `IPv4`、PerNic の `IPv4`、接続の `BindIp` の 3 箇所に適用した。
- **厳密な真偽値**: MultiConn の `AllConnectionsCarried` と `ConnectionDistribution.AllPositive`、T2b の `Executed` は
  JSON の `true` のみ受け入れ、文字列や数値は拒否する。取得は `Get-ArtifactRawField`（単一要素配列をアンラップしない）を
  使いため、`[true]` も厳密検査を素通りできない。
- **数値**: T2b の `Runs`、`ConnectionsPerNic`、`DurationSec`、`NicCount`、`MinSentRatio` と MultiConn の
  `ConnectionErrors`、`DurationSec` は、例外を投げる `[int]` / `[double]` キャストを指摘を出す検証に置き換えた。
  解析不能な値は例外の代わりに ERROR INCONSISTENT_PASS になる。`DurationSec` は数値文字列を引き続き受け入れる
  （MinSentRatio の慣習に準拠）。`Runs` / `NicCount` の欠落時の従来動作（フォールバック）は維持した。
  固定基準（`DurationSec` >= 30 秒、`MinSentRatio` >= 0.9）に照らす値は `Get-ArtifactFiniteNumberOrNull` で
  有限数だけ受理する — 配列と `NaN` / `Infinity`（`[double]::TryParse` が受理する）は欠落・不正値と同じく検出する。
- **回帰**: `scripts/tests/Test-VelocixArtifactCheck.ps1` に上記 3 再現と近接する型・境界ケース（`Test-ArtifactStrictIPv4` の
  直接ユニット検査を含む）のテストを追加した。正常な 2 NIC × 4 接続 × 30 秒 × 3 回と既存の診断証跡の例は引き続き通る。
- **独立レビューの指摘への対応（P2・Codex-win）**: PR #267 の独立レビューで 2 件の素通り穴を指摘された。(1) 単一要素 JSON 配列
  `[true]` は `Get-ArtifactJsonField` のアンラップで厳密 bool 検査（`T2b.Executed`、MultiConn 行の `AllConnectionsCarried` /
  `ConnectionDistribution.AllPositive`）を素通りしていた → `Get-ArtifactRawField` に置き換えて塞いだ。
  (2) `DurationSec` / `MinSentRatio` に `NaN` / `Infinity` / 配列 `[30]` を入れると `[double]::TryParse` の受理と配列の文字列化で
  固定基準を素通りしていた → `Get-ArtifactFiniteNumberOrNull`（配列・NaN・Infinity を $null）で塞いだ。数値文字列 `"30"` /
  `"0.9"` は従来どおり受理する。指摘の message 文面は変更していない。
- **対象外（後続として記録）**: `Iterations` / `Gate.Evaluated` / T7 の真偽値の数値キャスト、T2b ブロックレベルの
  `AllNicsCarried` / `AllConnectionsCarried`、MultiConn の `Verified`、PerRun の `AllConnectionsCarried` は今回検証しない
  （独立レビューでも見送りで合意）。同レビューの P2 範囲外として `Parameters.MinSentRatio` と T7 の `Executed` の
  同一穴も後続として記録する。帯域計測、T7 の受入基準、CI、実機受入ゲートの判定は変更していない。
- **独立レビューと Windows CI**: 対象 SHA と結果は VELO-334 の issue と PR に記録する。

2027-01-02、macOS（pwsh 7.7.1）で main `6109b45` を基点に `a706c3b`（#266 取り込み済み）へリベースして確認した。

- **実装者**: `Test-VelocixArtifactCheck.ps1` 421 件合格（VELO-334 追加分と独立レビュー指摘への回帰 14 件を含む）、失敗 0（pwsh 7.7.1・macOS）。
  3 再現は修正前に (1)(2) が指摘 0 で通過し (3) が例外を投げ、修正後はそれぞれ 18 / 3 / 1 件の ERROR INCONSISTENT_PASS を出し、例外なし。
  レビュー指摘（P2）の回帰は TDD で確認した: 修正前のコードでは新規 14 件のうち 13 件が「指摘 0 件」で FAIL（408 合格 / 13 失敗、
  残りの 1 件は数値文字列 `"0.9"` 受理の阳性対照）、修正後は 421 件すべて合格。
- **未検証**: Windows PowerShell 5.1 と Windows CI での実行。T2b の実機受入ゲートは未実施のまま（VELO-91 で追跡）で、合否の基準は変更していない。

VELO-335 — T2b の接続分布証跡で JSON オブジェクトの形状を検証する（スクリプト + テスト）

保存済み証跡の M1 T2b PASS 検査で、MultiConn 行の `ConnectionDistribution` が単一要素配列 `[{…}]` や入れ子の配列 `[[{…}]]` でも、
指摘 0 件で通っていた。`Get-ArtifactJsonField` の戻り値で配列が展開されるためで、VELO-334 の独立レビューで後続として記録した不備。

- **修正**: `Get-ArtifactRawField` の値が JSON オブジェクトのときだけ返す `Get-ArtifactJsonObjectOrNull` を追加し、`AllPositive` と `Count` の
  照合に使う。配列、null、スカラーは例外や通過ではなく ERROR INCONSISTENT_PASS（`is not a JSON object`）になる。
- **維持したもの**: 正しいオブジェクトでの `AllPositive` と `Count` の照合、フィールド欠落時の指摘。他のフィールドと T7 は変更していない。
- **回帰**: 単一要素、8 要素、入れ子、空、null だけの各配列、null、文字列、数値、真偽値と、正常なオブジェクト、`AllPositive=false`、`Count` の
  不一致、空のオブジェクト。
- **記録の位置**: 未統合の PR #250 が先頭に記録を追加しているため、競合を避けて VELO-334 の直後に置いた。
- **独立レビューと Windows CI**: 対象 SHA と結果は VELO-335 と PR に記録する。

2027-01-02、Windows 11 ビルド 26300、非昇格で main `0f3c6b1` を基点に確認した（Windows PowerShell 5.1.26100.10248 と PowerShell 7.6.11）。

- **修正前**: 新しいテストを先に実行し、両シェルとも 448 件合格、14 件失敗、終了コード 1。
- **修正後**: 両シェルとも `Test-VelocixArtifactCheck.ps1` 462 件合格、失敗 0、終了コード 0。
- **同じライブラリを使うテスト**: 両シェルで `Test-VerifyBandwidthPorts.ps1` 147 件（呼び出す専用テストを含めて終了コード 0）、
  `Test-VerifyBandwidthRatio.ps1` 936 件、`Test-VerifyBandwidthTransport.ps1` 2253 件、`Test-LongRunPs51Compat.ps1` が合格し、失敗 0。
- **未検証**: 実機で保存した T2b の JSON。T2b の実機受入は未実施のままで、VELO-91 で追跡する。

VELO-333 — 保存済みの NIC 一覧と帯域計測から T7 の受入証跡を作る（スクリプト + テスト）

`scripts/new-t7-evidence.ps1` を追加した。復帰前後の `nic-inventory.ps1` の JSON、復帰時刻、復帰後の `verify-bandwidth.ps1 -Mode MultiConn` の
JSON を照合し、既存の `-T7EvidenceFile` 用の証跡（SchemaVersion 1）を書き出す。証跡の形式、`Get-T7EvidenceOutcome`、受入基準、計測は変えていない。

- **判定**: 既存の関数を、書き出す JSON そのものに適用する（`PASS` / `PARTIAL` / `FAIL`）。
- **失敗と証跡不足の区別**: 確認できた NIC の欠落、接続の失敗、送出 FAIL は `FAIL` の証跡になる。欠損、重複、矛盾、時刻の逆転、復帰前の計測は
  `INSUFFICIENT` とし、証跡を作らない。
- **値の出どころ**: 接続数、時間、転送量は接続ごとの記録から求める。NIC 別の値、合計、実行パラメーターは照合だけに使い、欠けた記録を補わない。
- **計測の開始時刻**: 結果 JSON には終了時刻しかないため、保存時のファイル名の時刻を使う。ファイル名を変えた結果は受け付けない。
- **共用化**: `compare-tailscale-evidence.ps1` の、時刻に見える文字列を両シェルで同じに読む関数を `lib/VelocixSampleReader.ps1` へ移した（内容は同じ）。
- **CI**: `Test-VerifyBandwidthPorts.ps1` から専用テストを呼び出し、PowerShell 7 と Windows PowerShell 5.1 の両方で実行する。
- **独立レビューの指摘への対応**: すべての記録で一致していても、不正な IPv4 アドレス、NIC 名や候補 NIC の IPv4 の重複、計測の開始より前の終了時刻は
  `INSUFFICIENT` にした。
- **利用方法と限界**: `docs/ACCEPTANCE_RUNBOOK.md` §4.2。

2027-01-02、Windows 11 ビルド 26300、非昇格で `df07ee2c78938c28c42440dbbe3dfcd46bb3561f` を確認した。

- **実装者**: 両シェルで専用テスト 461 件（`nic-inventory.ps1` と `verify-bandwidth.ps1` の本体を合成 NIC で実行し、保存された JSON から作った証跡を
  `-T7EvidenceFile` に添付して成果物検査まで通す確認を含む）、`Test-VerifyBandwidthPorts.ps1` 147 件、`Test-VerifyBandwidthRatio.ps1` 936 件、
  `Test-VerifyBandwidthTransport.ps1` 2253 件、`Test-VelocixAcceptance.ps1` 331 件、`Test-VelocixArtifactCheck.ps1` 379 件、
  `Test-CompareTailscaleEvidence.ps1` 617 件、`Test-LongRunPs51Compat.ps1` が合格し、失敗 0。
- **レビュー前の `3e5ecc45c6f99e159e7f6c43ba3a68dfc2a4dd80` で確認し、再実施していないもの**: JSON 検査を共用する長時間観測のテスト 3 本
  （失敗 0。以後 JSON 検査は変更なし）。
- **この PC の NIC 一覧**: 続けて 2 回採取した一覧を両シェルで読み、候補 NIC 2 本の対応付けを確認した（読み取りのみ）。
- **独立レビューと Windows CI**: 対象 SHA と結果は VELO-333 と PR に記録する。
- **未検証**: 実際のスリープ復帰と、実際の帯域計測で保存した JSON。T7 は未実施のままで、VELO-91 で追跡する。

VELO-330 — VELO-327 で同時失敗した 3 つの Service テストに失敗時タイムライン診断を追加する（テストのみ）

VELO-327 で同時失敗した 3 つの Service テスト（`AppRulesTests`、`MultiLANServiceHostTests`、`NicChangeSignalHostTests`）に、
失敗時タイムライン診断を追加した。`tests/MultiLAN.Service.Tests/FailureTimeline.cs`（経過時間揃えのイベントタイムライン、
上限 128 件 + 破棄カウント、失敗時の ThreadPool スナップショット）と `FailureTimelineTests.cs`（合成データの自己テスト +
回帰ガード）を新設。プロダクトコード、通信設定、タイムアウト、リトライ、並列度設定は一切変更していない。
目的は VELO-327 の再現ではなく、次回の実失敗の原因を捕まえることである。

- **記録する内容**: 固定された操作名、定義済みの状態／エラーコード、数値カウンタ、経過時間、例外の型名のみ。
  例外メッセージ、`Current.Detail`、リビジョン値、レスポンス `Error` 本文は一切記録しない（パイプ経由のリクエスト結果は
  `Success` / `ErrorCode` のメタデータのみ）。元例外は `throw;` でそのまま再スローし、`Assert.Fail` のメッセージは従来と同一。
- **レビュー対応**: 初回納品（`fafe8a7`）で独立レビューが指摘したフリーフォーム値の混入を除去した（`f3c1fbc`）。
  シークレットの例外メッセージがどの記録経路（void／generic `TrackAsync`、`Dump` の失敗行）を経てもダンプに到達せず
  型名のみが記録されることを証明するシネルテストと、計測対象 4 ファイルの記録トークン行および `catch (Exception)` 本体を走査し、
  禁止された `.Message` / `Current.Detail` / `.Error` / revision の補間を file:line で報告するソーススキャンの回帰ガードを追加した。
- **検証（macOS・実装者）**: Service 一式 262/262 件パス（Release、.NET SDK 11.0.101 + `DOTNET_ROLL_FORWARD=LatestMajor`）。
  ソーススキャンガードは negative test も実施し、一時挿入した violation を `AppRulesTests.cs:648` として報告させ、除去後に緑へ戻した。
- **検証（Windows・Codex-win の独立確認）**: `f3c1fbc` で焦点 10 件（対象 3 + 補助 7）全件成功。
  同じ head の Windows CI Run `53261771670` は必須の 2 ジョブ（restore/build/test、package + MSI 静的検査）とも成功。
- **制御付き失敗の検証範囲**: 制御付き失敗の検証は旧 SHA `fafe8a7` でのみ実施した（ローカルの隔離コピー、CI と同じ既定ロガー）。
  `f3c1fbc` では再実施していない。

2027-01-02、macOS（.NET SDK 11.0.101、Release）と Windows 11 CI で `f3c1fbcb11e748db7605964ed4db9b309d78897c` を確認した。

- **独立再レビュー**: 前回の統合ブロッカー（フリーフォーム値の混入）の解消を確認し、現行差分に新たな統合阻害の指摘はなし。
  ソースガードは `{revision}` の直接補間は検出するが別名変数を経由するものは検出しない — 既知の補間パターン向けの回帰ガードであり、
  現行の全呼び出しは差分から別途確認した。
- **イベントの読み方の注意点**: 並行記録では表示順と時刻順がずれ得て、上限到達後は終端行も欠け得る。NIC のハンドラ帰還行は
  同期エントリの完了のみ示す。`NicChangeSignalHostTests.cs:61–63` は購読者 0 件でも帰還行を出すため、その場合は直前の
  `subscribers=0` が呼び出しなしを示す。

**未確認**: VELO-327 の原因。旧 SHA `a525f593` の Run `53244203785` で 3 件がクライアント側の接続／待ちタイムアウトで失敗したままで、
再現時点で原因は特定できていない。本レコードの docs 追記コミットと main 取り込みマージを含む新 head の Windows CI と独立レビューは
統合条件として保留中（マージ前に他人が確認する）。製品コードと実機受入ゲートの状態は変更しない。

VELO-332 — 保存済み Tailscale 証跡の前後差分と判定不能を区別する（スクリプト + テスト）

`scripts/compare-tailscale-evidence.ps1` を追加した。`verify-bandwidth.ps1` の結果 JSON から `TailscaleEvidence.Before` / `After` を読み、
前後のアダプターとルートを比べる。採取、測定、ゲート判定、採取スキーマは変えていない。

- **Status**: 前後とも完全に採取された場合だけ `NO_DIFFERENCE` か `DIFFERENCE_FOUND`。採取失敗、部分取得、旧形式、項目の欠損、不正な値、
  壊れた JSON は `INSUFFICIENT` とし、`Differences` を空配列ではなく `null` にする。
- **置き換えたもの**: ランブック §4.3 の照合例。取得に失敗しても比較結果が空になり、差分なしと読み違えるおそれがあった。
- **共用関数の修正**: `lib/VelocixSampleReader.ps1` の JSON 検査は、`Count` というキーを含む正しい JSON を、キーの重複と誤判定することがあった。
  帯域計測の結果 JSON が該当する。
- **CI**: `Test-VerifyBandwidthPorts.ps1` から専用テストを呼び出し、PowerShell 7 と Windows PowerShell 5.1 の両方で実行する。
- **独立レビューの指摘への対応**: 不正な IP アドレスとプレフィックス長、GUID・説明・名前と保存された識別根拠の矛盾を `INSUFFICIENT` にした。
  識別根拠の条件は採取側と共用する（採取結果は変えていない）。採取時刻は JSON の自動変換を受けない文字列で検査し、両シェルの判定差をなくした。
- **利用方法と限界**: `docs/ACCEPTANCE_RUNBOOK.md` §4.3。

2027-01-02、Windows 11 ビルド 26300、非昇格で `696691befbc8621969d280fa9e64f93417666c97` を確認した。

- **実装者**: 両シェルで専用テスト 617 件、`Test-TailscaleEvidence.ps1` 112 件（`verify-bandwidth.ps1` 本体が保存した JSON の照合を含む）、
  `Test-VerifyBandwidthPorts.ps1` 146 件、`Test-VerifyBandwidthRatio.ps1` 936 件、`Test-VerifyBandwidthTransport.ps1` 2253 件、
  `Test-VelocixArtifactCheck.ps1` 379 件、`Test-VelocixDefaultRoute.ps1` 219 件、`Test-LongRunPs51Compat.ps1` が合格し、失敗 0。
- **レビュー前の `4913c2f5b635fa2bbf45f67281c0b37c75f41b17` で確認し、再実施していないもの**: JSON 検査を共用するテスト 5 本
  （351、386、486、624、351 件、失敗 0。以後 JSON 検査は変更なし）と、この PC の Tailscale を続けて 2 回採取した証跡の照合
  （`NO_DIFFERENCE`。保存と照合のシェルを入れ替えても同じ。読み取りのみ）。
- **独立レビューと Windows CI**: 対象 SHA と結果は VELO-332 と PR に記録する。
- **未検証**: 実際の帯域計測で保存した証跡。H3 / T5 と B4 の実機受入は未実施のままで、VELO-91 で追跡する。

VELO-331 — 帯域計測の前後に Tailscale のアダプターとルートの証跡を残す（スクリプト + テスト）

`verify-bandwidth.ps1` の結果 JSON に `TailscaleEvidence` を追加した。測定の直前と直後のアダプター（GUID、ifIndex、状態）と、そのインターフェイスの
ルート（宛先、ネクストホップ、メトリック）を記録する。既存の `TailscaleBefore` / `TailscaleAfter`、測定、ゲート判定は変えていない。

- **区別できるもの**: 未検出は空配列、取得失敗は `null` と `Failed`、一部の欠測は `Partial`。同数のルートの入れ替わりも差分で分かる。
- **対象の特定**: Tailscale の固定 GUID かアダプターの説明で特定する。接続名か Wintun という説明だけが一致したものは `Unconfirmed` とし、
  ルートは宛先の範囲ではなくインターフェイスごとに記録する。
- **共用**: 「該当なし」エラーの判別と数値の変換は `lib/VelocixDefaultRoute.ps1` を使う。
- **CI**: `Test-VerifyBandwidthPorts.ps1` から専用テストを呼び出し、PowerShell 7 と Windows PowerShell 5.1 の両方で実行する。
- **独立レビューの指摘への対応**: 測定後の採取を、集計と判定の前に移した。照合例の比較キーに識別結果と説明を加えた。
- **利用方法と限界**: `docs/ACCEPTANCE_RUNBOOK.md` §4.3。測定中の一時的な変化、Tailscale の通信、変化の原因は確認できない。

2027-01-02、Windows 11 ビルド 26300、非昇格で `829a1c882caf8daf047b9e3e5260ec0829f56f0c` を確認した。

- **実装者**: 両シェルで専用テスト 104 件、`Test-VerifyBandwidthPorts.ps1` 145 件、`Test-VerifyBandwidthRatio.ps1` 936 件、
  `Test-VerifyBandwidthTransport.ps1` 2253 件、`Test-VelocixArtifactCheck.ps1` 379 件、`Test-VelocixDefaultRoute.ps1` 219 件、失敗 0。
  ほかに、この PC の Tailscale アダプターとルートを採取関数で読み取れることを両シェルで確認した（読み取りのみ）。
- **独立レビューと Windows CI**: 対象 SHA と結果は VELO-331 と PR に記録する。
- **未検証**: 実際の帯域計測での証跡。H3 / T5 と B4 の実機受入は未実施のままで、VELO-91 で追跡する。

VELO-329 — B1 の保存済み長時間観測と集計結果を照合する（スクリプト + テスト）

`scripts/confirm-longrun-summary.ps1` を追加した。保存済みの samples JSONL から、有効サンプル数、観測時間、IPC 可用性、Error 状態、再起動を
採取時と同じ関数で再集計し、同じ回の summary JSON と照合する。B1 の合否は判定しない。

- **既存機能との違い**: `validate-artifacts.ps1` は各ファイルを単独で検査し、samples と summary を突き合わせない。
  `confirm-restart-evidence.ps1` は再集計と照合を行うが、B3 の条件（600 秒、再起動を予期、復帰レポートが必要）に固定されている。
- **Status**: 証跡の不足、破損、summary との不一致があれば `INSUFFICIENT`。なければ、条件に反する事象を観測した場合は
  `FAILURE_OBSERVED`、観測しなかった場合は `CONDITIONS_MET`。`INSUFFICIENT` でも、読めた範囲の事象は `ObservedFailures` に残す。
- **B1 の採取条件**: 5 時間以上、可用性の下限 99% 以上、再起動を予期しない、attach モード、ServicePid あり。違えば `INSUFFICIENT`。
- **採取側より厳しい点**: 行の欠番や重複、採取の空白、予定した最後のサンプルの欠落、サービスプロセスの消失は、採取側の Verdict が PASS でも指摘する。
- **独立レビューの指摘への対応**: 末尾の欠落の検査を追加した。採取側が出力できない PID と終了コード（範囲外、文字列など）は証跡不足とする。
- **メモリ傾向**: 参考値として出力し、Status に影響しない。
- **共用**: 観測時間の下限の式を `Get-LongRunMinObservedSec`、連続性の検査を `lib/VelocixSampleReader.ps1` にまとめた。判定は変えていない。
- **CI**: `Test-VelocixLongRun.ps1` から専用テストを呼び出し、PowerShell 7 と Windows PowerShell 5.1 の両方で実行する。

2027-01-02、Windows 11 ビルド 26300、非昇格で `e8a70cec5436f9462b96371c2db722da36ee58d1` を確認した。

- **実装者**: 両シェルで専用テスト 486 件、`Test-VelocixLongRun.ps1` 351 件、`Test-VelocixArtifactCheck.ps1` 379 件、残りの長時間観測テスト 4 本が
  合格し、失敗 0。24 時間分（8,640 行）の合成データも、作成と照合のシェルを入れ替えて同じ結果になった。すべて合成データ。
- **独立レビューと Windows CI**: 対象 SHA と結果は VELO-329 と PR に記録する。
- **限界**: 実機の Windows Service を観測したこと、サービスログの保存、ファイルが変更されていないことは確認できない。
- **未検証**: 実サービスから採取した証跡。B1 の実機受入は未実施のままで、実施条件を待っている。

VELO-328 — B4 の保存済み観測から物理 NIC の健康状態遷移と欠測を確認する（スクリプト + テスト）

`scripts/summarize-nic-health.ps1` を追加した。長時間観測の samples JSONL から、指定した NIC ごとに、確認できた件数、時刻付きの状態遷移、
欠測箇所を出力する。B4 の合否、候補からの除外（VELO-320）、B2 の再参加（VELO-322）、帯域への非干渉は判定しない。

- **Status**: `ALL_AVAILABLE` は、サンプルが 2 件以上あり、欠測がなく、すべて Available の場合だけ。欠測がなく他の状態を観測すれば
  `NOT_ALL_AVAILABLE`、欠測が 1 か所でもあれば `INSUFFICIENT`。
- **遷移と欠測の区別**: 隣り合う 2 つのサンプルで確認できた変化だけを `Transitions` に入れる。欠測をまたぐ変化は `Gaps` に前後の状態と時刻を残す。
- **欠測とするもの**: 破損行、`seq` の欠番や重複、IPC 失敗、プロセスの消失、対象行の欠落や重複、不明な健康状態、採取の空白、時刻の逆行、サービスの再起動。
- **共用**: 行の厳密な検査を `confirm-nic-exclusion.ps1` から `scripts/lib/VelocixSampleReader.ps1` に移した。判定は変えていない。
- **CI**: `Test-VelocixLongRun.ps1` から専用テストを呼び出し、PowerShell 7 と Windows PowerShell 5.1 の両方で実行する。

2027-01-02、Windows 11 ビルド 26300、非昇格で `30f741695190ff80b0d864ae6d8d68912611da38` を確認した。

- **実装者**: 両シェルで専用テスト 386 件、`Test-ConfirmNicExclusion.ps1` 351 件（変更なし）、`Test-VelocixLongRun.ps1` 350 件、失敗 0。
  残りの長時間観測テスト 4 本も合格。すべて合成データ。
- **独立レビューと Windows CI**: 対象 SHA と結果は VELO-328 と PR に記録する。
- **限界**: JSONL には物理 NIC かどうかも Tailscale の動作状況も残らない。末尾の行の欠落は、summary JSON の件数と比べなければ分からない。
- **未検証**: 実サービス、実 NIC、Tailscale から採取した証跡。B4 の実機受入は未実施のままで、VELO-91 で追跡する。

VELO-326 — B8 の保存済みサービスログから電源通知後の NIC 再検出を集計する（スクリプト + テスト）

`scripts/summarize-power-redetection.ps1` を追加した。保存済みのコンソールログから VELO-323 の完了行を抽出し、行番号、最初の通知時刻（UTC）、
通知件数、通知受信から完了までのミリ秒、構成変更の有無を出力する。B8 の合否は判定しない。

- **Status**: `COMPLETED` は、有効な完了行があり、検出失敗も壊れた行もない場合だけ。検出失敗の行があれば `DETECTION_FAILED`、それ以外は
  `INSUFFICIENT`。完了行、検出失敗、証拠不足の理由は別々に出力する。
- **完了の証拠にしないもの**: 空のログ、旧版や周期・登録成功の行、途中で切れた行、範囲外の数値、形式や暦が無効な時刻、NUL を含む行。
  PC の時計が正しかったかどうかは判定しない。
- **時刻の区切り**: 採取した PC の地域設定で `:` 以外（`.` など）になったログも読む。
- **対応する入力**: UTF-8、BOM 付き UTF-16、CP932 のコンソールログ。ファイルログ（`service-*.jsonl`）とイベントログは対象外。
- **CI**: `Test-VelocixLongRun.ps1` から専用テストを呼び出し、PowerShell 7 と Windows PowerShell 5.1 の両方で実行する。

2027-01-02、Windows 11 ビルド 26300、非昇格で `790e302e8a95018ef0ed63b2ede62db410f4963b` を確認した。

- **実装者**: 専用テストは PowerShell 7 で 753 件、5.1 で 783 件（地域設定の区切りの種類が異なる）。両シェルで `Test-VelocixLongRun.ps1` 349 件、`Test-LongRunPs51Compat.ps1` 65 件、失敗 0。すべて合成ログ。
  専用テストは完了行と検出失敗の文言を製品ソースから読み取る。.NET の実際のコンソール出力を両シェルの `Tee-Object` で保存した
  合成ログも読めた（この確認用のプログラムはコミットしていない）。
- **初回レビュー**: `a36d4f8` で、区切りの欠けた行の受理、正常なログの誤検出、固定日付の足切り、製品にない trigger の受理を指摘され、修正した。
- **2 回目のレビュー**: `051e779` で、本文の先頭が欠けた行の見逃しと、非 ASCII の区切りを含むログ時刻の文字化けを指摘され、修正した。
- **3 回目のレビュー**: `a525f59` で、BOM が示す文字コードとして不正な時刻の受理を指摘され、修正した。
- **再レビューと Windows CI**: 対象 SHA と結果は VELO-326 と PR に記録する。
- **この集計では分からないこと**: スリープからの復帰かどうか（画面の ON/OFF でも同じ行が出る）、PC の復帰からの遅延、周期フォールバックの動作。
- **未検証**: 実機のスリープ復帰で採取したログ。B8 の実機受入は未実施のままで、VELO-91 で追跡する。

VELO-320 — B4 の保存済み証跡から NIC の候補除外を確認する（スクリプト + テスト）

`scripts/confirm-nic-exclusion.ps1` を追加した。長時間観測の samples JSONL から、指定した 1 つのアダプターの `isCandidate` を集計する。
B4 のうち候補からの除外だけを扱い、健康状態、帯域への非干渉、B4 全体の合否は判定しない。

- **判定**: `EXCLUDED` は、採取元を確認でき、全サンプルに対象の行が 1 つずつあり、すべて Boolean の `false` の場合だけ。採取元を確認でき、
  `true` が 1 つ以上あれば `CANDIDATE`。それ以外は `INSUFFICIENT` とし、理由と行数を出力する。
- **範囲**: 空行を除く全行。アダプター名は大文字・小文字も含めた完全一致。
- **除外の根拠にしないもの**: 対象行の欠落や重複、`seq` の欠番や重複、採取失敗、空の入力、Boolean 以外の値、VELO-319 の修正を含まない採取元や不明な採取元の値。
- **破損行**: 不正な UTF-8 や JSON、重複キー、採取形式と違う項目・型・時刻は、値の変換前の検査も使って `CorruptLine` にする。
- **CI**: `Test-VelocixLongRun.ps1` から専用テストを呼び出し、PowerShell 7 と Windows PowerShell 5.1 の両方で実行する。

2027-01-02、Windows 11 ビルド 26300、非昇格で、レビュー済みの `a70d114a475597c63636dc0af33d67714057c094` を確認した。[PR #252](https://github.com/tarotaro/velocix/pull/252) で
main に統合済み（`3eede9d3816fa2edbd9f297b43a55b5714053676`）。

- **実装者**: 両シェルで専用テスト 351 件、`Test-VelocixLongRun.ps1` 347 件、失敗 0。残りの長時間観測テストも合格。すべて合成データ。
- **独立再レビュー**: 同じ SHA に追加の指摘はなく、両シェルで同じ件数の合格を再現した。初回と 2 回目のレビューで見つかった誤った `EXCLUDED`
  （重複キー、採取形式の違い、不正な UTF-8、入れ子の時刻）は修正済み。
- **Windows CI**: 同じ SHA で 2 ジョブとも成功（[run 53208103081](https://github.com/tarotaro/velocix/actions/runs/53208103081)）。両シェルで専用テスト 342 件、
  `Test-VelocixLongRun.ps1` 347 件が合格した。CI の履歴には VELO-319 の修正コミットがないため、実際の git 履歴を使う 9 件は省略された。
- **限界**: JSONL に採取元は残らない。指定した SHA が修正を含むことと時刻の矛盾は調べるが、その SHA で採取した事実は採取時の記録に依存する。
  記録の手順はスクリプトのヘルプにある。
- **未検証**: 実サービス、実 NIC、Tailscale から採取した証跡。B4 の実機受入は未評価のままで、VELO-91 で追跡する。

VELO-322 — B2 の保存済み証跡から NIC の再参加を照合する（スクリプト + テスト）

`scripts/confirm-nic-rejoin.ps1` を追加した。1 回分の summary JSON、events CSV、samples JSONL から、指定した NIC ごとに
Available → Stopped → Revalidating → Available の遷移列を数え、観測した時刻を出力する。B2 の合否は判定しない。

- **証跡の確認**: ファイル名の記録、samples から再計算したイベントと CSV の全行、summary の件数と時刻が一致しなければ、回数を数えない。
- **数えない遷移列**: 途中に IPC 失敗、行の欠落や重複、不明な健康状態、プロセスの消失、再起動を挟むもの。理由を出力に残す。
- **リセット**: `uptime-reset` は `INCONCLUSIVE` にする。`stats-reset` は判定を変えず、ランブック §9.3 の追加照合として示す。
- **CI**: `Test-VelocixLongRun.ps1` から専用テストを呼び出し、PowerShell 7 と Windows PowerShell 5.1 の両方で実行する。

2027-01-02、Windows 11 ビルド 26300、非昇格で、main `0656683` を取り込んだ `545ce59bce35d054b4ea52791993053c8eaa271e` を確認した。

- **実装者**: 両シェルで専用テスト 624 件、`Test-VelocixLongRun.ps1` 348 件、失敗 0。残りの長時間観測テスト 4 本も合格。すべて合成データ。
- **独立再レビュー**: main を取り込む前の `bf7bc39e9f055f7661e58244042dc715089e27ec` に追加の指摘はなく、両シェルで同じ件数の合格を再現した。
  照合スクリプトと専用テストは、その後変更していない。
- **Windows CI**: `bf7bc39` で必須の 2 ジョブとも成功し、ログで両シェルの 624 件と 348 件の合格を確認した
  （[run 53217155864](https://github.com/tarotaro/velocix/actions/runs/53217155864)）。
- **限界**: 時刻と回数はサンプルで観測した遷移のもので、物理操作の記録ではない。採取間隔が長いと Revalidating を見落としやすく、
  その回は数えない。
- **未検証**: 実際の抜き差しを含む証跡。B2 の実機受入は未実施のままで、VELO-91 で追跡する。

VELO-325 — アップロード測定と期限終了のループバック試験を、全接続の送信後に終了させる（テストのみ）

`LoopbackBenchmarkTests` の `Benchmark_RunsAndReportsPerConnectionTransfer_OverLoopback` と `Benchmark_DurationElapsed_ReturnsNormalPartialResult` は、
接続時間を含む実時間 1 秒の期限内に 1 接続以上の確立を要求していた。接続を 1.5 秒遅らせると、どちらも確立 0 件・エラー 0 件で失敗する。
過去の CI 失敗がこの競合によるものかは確認していない。製品側の問題は見つかっていない。

- **期限**: 仮想時計を使い、全接続が送信してから発火する。期限終了の試験は、1 ミリ秒前には止まらず、期限で止まり、呼び出し元は
  未キャンセルであることも確認する。実時間の下限（0.9 秒）の確認は `ProcessResourceUsageTests` に残る。
- **監視**: 実時間 60 秒のハング防止専用。呼び出し元のトークンを取り消し、テストを失敗で終わらせる。
- **転送方向**: VELO-324 のダウンロード試験と共用する補助クラスに、期待する方向を渡す。逆方向の呼び出しは転送も計上もせず、試験を失敗させる。
- **検証内容**: エラーなし、全接続の確立、ソケットが返したバイト数と集計値の一致。1.5 秒の接続遅延ケースを常設した。

2027-01-02、Windows 11、非昇格、Release、ループバックのみで `73208206b497da7dea921cdc1f7b0ce87b9ac374` を確認した。

- **実装者**: アップロード、期限終了、ダウンロード、呼び出し元キャンセルの 7 件を 20 回反復して全回合格。Core 635 件合格、失敗 0。
  一時コピーでは、受信を送信に差し替えるとダウンロードの 2 件が、送信を受信に差し替えるとアップロードと期限終了の 4 件が失敗した。
  期限の伝播を外し監視を 3 秒にすると 6 件とも約 3 秒で失敗し、期限を半分にすると期限終了の 2 件が失敗した。
- **独立再レビュー**: 初回レビューの指摘（ダウンロード試験が送信を受信として数える）の解消を確認し、追加の指摘はなかった。関連 7 件合格。
  転送方向を差し替えた一時コピーで、上と同じ 2 件と 4 件の失敗を確認した。Core 全体は再実行していない。
- **main の取り込み後**: main `3472970` を取り込んだ状態で、実装者が関連 7 件を 1 回実行して合格。

**未確認**: main の取り込み後の SHA の Windows CI と独立確認。`73208206` では main との競合のため CI が起動しなかった（その前の `34eeec6` では
必須の 2 ジョブとも成功）。製品コードと実機受入ゲートの状態は変更しない。

VELO-318 — B5 の復元確認に使うネットワーク証跡を比較する（スクリプト + 合成テスト + 文書）

`nic-inventory.ps1` が保存した JSON 2 件を、`scripts/compare-nic-inventory.ps1`（判定は `scripts/lib/VelocixB5Evidence.ps1`）で
オフライン比較する。ネットワーク取得も設定変更もせず、管理者権限は不要。`nic-inventory.ps1` の出力契約と H4 の判定は変更していない。

- **比較対象**: 既定経路（InterfaceIndex で照合）、アダプターの構成項目（IfIndex で照合）、DNS サーバーとその順序。
  行順、トラフィックカウンター、`GeneratedAt`、アダプター表示名の差は数えない。判定は項目ごとに `Unchanged` / `Changed` / `Indeterminate`。
- **一致として数えないもの**: 取得失敗、空の既定経路一覧、同じ識別子の重複に加え、両側に同じ欠落・型の不正・矛盾がある場合
  （合計メトリック、DNS の状態とサーバー配列、NIC の既定経路・ゲートウェイと経路一覧の食い違いなど）。採取側が書く正当な「なし」は値として比較する。
- **採取条件**: `ComputerName`、`IncludeWifi`、`SampleIntervalSec` が異なるか不正なら、比較せず `Integrity` の `Indeterminate` だけを返す。
- **終了コード**: 0 = 全項目 `Unchanged`、1 = `Changed` または `Indeterminate` あり、2 = 入力エラー。B5 全体の合否は出力しない。
- **B5 の手順と判定**（`docs/ACCEPTANCE_RUNBOOK.md` §6.3）: **製品起動前の基準と停止後**を照合して決める。停止直前との比較では、製品が加えて
  停止後も残った変更が「差なし」に見えるため、原因の切り分けだけに使う。JSON に含まれない経路は、IPv4 / IPv6 の全経路を別に保存して照合する。
  採取に失敗した段階や、空・欠落のある経路 CSV では比較が止まる。
- **CI**: `windows-ci.yml` に PowerShell 7 と Windows PowerShell 5.1 の 2 ステップを追加し、互換性の静的検査に新スクリプト 3 件を加えた。

2027-01-02、Windows 11、非昇格で、main `e4115d4` を取り込んだ状態を確認した。

- **実装者**: PowerShell 7 と Windows PowerShell 5.1 の両方で、`Test-VelocixB5Evidence.ps1` **441/441**、`Test-LongRunPs51Compat.ps1` **65/65** 合格。
  Runbook の採取・比較関数は、取り込み前の `91ab7105d57c1ee94ffc8476731b2ac1f9ec1128` で、合成の経路データ（残留、正常な消滅、採取失敗、空の CSV）を使い両版で確認した。
- **独立再レビュー**: `91ab7105d57c1ee94ffc8476731b2ac1f9ec1128` に追加の指摘はなかった。PowerShell 7 で 441/441 と 65/65 を再現した。
  Windows PowerShell 5.1 は `AuthorizationManager check failed` で起動できず、独立には未確認。

**未確認**: Windows CI は承認・結果待ち。B5 の実機受入は未実施で、ゲートは **BLOCKED** のまま（サービス停止・削除は管理者操作）。

VELO-324 — ダウンロード測定テストを、全接続の受信後に終了させる（テストのみ）

`LoopbackBenchmarkTests.Benchmark_Download_RunsAndReportsPerConnectionReceive_OverLoopback` が Windows CI で 1 回、確立 0 件（期待 1～4 件）で
失敗した（[run 53212284843 の 1 回目](https://github.com/tarotaro/velocix/actions/runs/53212284843/attempts/1)。同じ SHA の再実行は成功）。
締切は接続時間を含む実時間 1 秒で、接続を 1.5 秒遅らせるかスレッドプールを占有すると、確立 0 件・エラー 0 件で失敗する。
**CI ログに接続時刻とエラー一覧がないため、CI の根本原因は未確定。** 製品側の問題は見つかっていない。

- **締切**: 仮想時計を使い、4 接続すべてが受信してから発火する。
- **監視**: 実時間 60 秒のハング防止専用。呼び出し元のトークンを取り消すため、測定タイマーの伝播が壊れてもテストは失敗で終わる。
  このときの診断はキャンセル例外だけで、確立数や接続エラーは表示されない。
- **検証内容**: エラーなし、全接続の確立、各接続の受信、ソケットが返したバイト数と集計値の一致。1.5 秒の接続遅延ケースを常設した。

2027-01-02、Windows 11、非昇格、Release、ループバックのみで `af2c44f6198f8934cbdad047f87dfed5273fa5e3` を確認した。

- **実装者**: 通常・遅延とも 21 回中 21 回合格。Core 633 件合格、失敗 0。測定タイマーの伝播を外した一時コピーでは、2 ケースとも約 1 分で
  失敗した（監視を 3 秒に短縮すると約 3 秒）。
- **独立再レビュー**: 初回レビューの指摘（監視が測定タイマーと同じ経路に依存し、伝播が壊れるとテストホストが止まる）の解消を確認し、
  追加の指摘はなかった。`LoopbackBenchmarkTests` 24 件合格。伝播を外し監視を 3 秒にした一時コピーでは、通常 3.01 秒、遅延 3.14 秒で失敗した。
- **Windows CI**: 必須の 2 ジョブとも初回で成功（[run 53218895144](https://github.com/tarotaro/velocix/actions/runs/53218895144)）。

スレッドプールを占有した試験は監視の修正前の `d90667cb275215f18b68a847c44712da65af129a` で行い（通常・遅延とも 4 回中 4 回合格）、再実行して
いない。製品コードと実機受入ゲートの状態は変更しない。

VELO-315 — 検出した物理有線 LAN 数に Windows のハードウェア判定を反映する

名前から仮想と判別できない仮想 NIC も、種別が Ethernet なら検出数に入っていた。VELO-314 の `HardwareInterface` が `false` の NIC を除く。

- **判定**: `false` だけが除外に働く。`true` でも、仮想と判定された NIC や Ethernet 以外の種別は数えない。`null`（取得不能）は従来どおり。
- **変更していないもの**: 候補数、仮想判定、NIC 選択、経路設定、IPC、CLI、表示の更新時期。Core の変更はコメントだけ。

2027-01-02、Windows 11 ビルド 26300、非昇格、Release で `a91cecf3b34b3339d191ebaadfc0a0f528f262a1`（main `5c74316` が起点）を確認した。

- **テスト**: Core 632、CLI 473、Presentation 411（新規 10）、Service 248 合格 + スキップ 1、WFP 52、失敗 0。
- **実機 NIC（読み取りのみ）**: 製品の `DashboardViewModel` に実機の NIC 一覧 66 件を与えた。Killer E3100G と USB Ethernet は `true` で、
  どちらも数える。`false` の 7 件は、どれも従来の判定で除外済みだった。
- **残る制限**: 物理有線 LAN 2 本に対し、検出数は変更前後とも 13。余分な 11 件はすべて `null` で、内訳は上記 2 本に付く
  Windows のフィルター項目 6 件と、`NotPresent` の 5 件（カーネルデバッガー、Thunderbolt、Marvell AQtion 2 件、Apple Mobile Device）。
  インターフェース番号がなく、`HardwareInterface` を読めない。この PC では今回の変更で表示は変わらない。
- **未検証**: GUI ウィンドウでの表示、実機での抜き差し、実在する未識別の仮想 NIC。実機受入ゲートの状態は変更しない。

VELO-313 — ダッシュボードに検出した物理有線 LAN 数を表示する

要求仕様の「物理 LAN 数」に対し、ダッシュボードは通信候補の数しか表示していなかった。候補から外れたものも含む検出数のタイルを追加した。

- **数え方**: Core が仮想と判定せず、種別が Ethernet 系のアダプター。切断中やアドレス未割当も含む。Wi-Fi、仮想アダプター、トンネル、
  ループバック、種別が不明なものは含まない。GUI の NIC 一覧から、起動時と「更新」を押したときに数える。
  候補数はサービスからの状態更新も反映するため、起動後に NIC を増減すると、「更新」を押すまで検出数だけが古い値になる。
- **変更していないもの**: 候補数、NIC 選択、経路設定、IPC、アダプターの列挙。Core のフィルタは Ethernet 以外の種別も候補にするため、
  候補数が検出数を上回ることはあり得る。
- **配置**: 6 個のタイルを 1 行に並べるとラベルが切れたため、3 列 × 2 行にした。

2027-01-02、Windows 11 ビルド 26300、非昇格、Release で `e43cf9fa2ce0c73530450757e7a7d6d92baa2172`（main `c65c2ae` を取り込み済み）を確認した。

- **テスト**: Core 622、CLI 473、Presentation 400（新規 19）、Service 248 合格 + スキップ 1、WFP 52、失敗 0。
- **表示**: 製品の `MainWindow` に合成 NIC 5 件とモックのサービスを与え、日本語と英語、幅 1080 と 820 で描画した。検出数 3、候補数 1 と表示され、
  タイルの文字は切れない。有線を 1 件減らして更新すると検出数は 2 になる。描画用のハーネスはコミットしていない。
- **レビュー後**: `a390b65eb42a37cb9680fc6c33089fe8646309b9` で件数の更新時期の説明を直し、テストを 1 件追加した。全テストを
  再実行し、Presentation は 401、ほかは上と同じ件数で失敗 0。製品コードの変更はコメントだけで、描画はやり直していない。
- **未検証**: 実機 NIC での表示と抜き差し。実機受入ゲートの状態は変更しない。

VELO-323 — 電源通知に応えた NIC 再検出の完了を、構成不変でもログに残す

これまで成功時のログは NIC 構成が変わったときだけで、通常の復帰では即時再検出と周期フォールバックを区別できなかった。

- **出力**: 電源通知に応えた再検出が成功すると、`NIC re-detection completed (power resume or display state notification)` を Information で
  1 行出す。通知の件数、最初の通知を受け取った時刻（UTC）、そこから完了までの時間、構成変更の有無を含む。
- **出さない場合**: 検出失敗、登録成功、起動時、周期、手動、NIC 変更通知だけの再検出。失敗した通知を後の成功として記録することもない。
- **変更していないもの**: 再検出の排他、通知の集約、周期フォールバック、既存のログ文言。
- **この行だけでは分からないこと**: 復帰の種別。`IPowerResumeSignal` は通知の種類を渡さず、自動復帰、ユーザー操作による復帰、
  ディスプレイの ON/OFF が同じ行になるため、**スリープ復帰の証拠にはならない。** 時刻もサービスが通知を受け取った時刻で、PC が
  復帰した時刻ではない。実機では、観測者が記録したスリープと復帰の時刻と照合する（手順は PR #256）。

2027-01-02、Windows 11、非昇格、Release で `7572d3796f55d3e68727679e8093b3a9ef3d5a1d` を確認した。

- **実装者**: Service 254 件合格、スキップ 1、失敗 0（新規 6 件）。Core 632、CLI 473、Presentation 401、WFP 52 も失敗 0。
- **独立レビュー**: 修正必須の指摘なし。関連する Service テスト 58 件合格。
- **Windows CI**: [1 回目](https://github.com/tarotaro/velocix/actions/runs/53212284843/attempts/1)は Core の
  `LoopbackBenchmarkTests.Benchmark_Download_RunsAndReportsPerConnectionReceive_OverLoopback` が確立 0 件（期待 1～4 件）で失敗し、同じ SHA の
  [再実行](https://github.com/tarotaro/velocix/actions/runs/53212284843/attempts/2)で必須の 2 ジョブとも成功した。この変更は Core に触れて
  いない。失敗の根本原因は未確定で、VELO-324 で扱う。
- **未検証**: 実機のスリープ復帰での通知の発火と、周期フォールバック。B8 の実機受入は未実施のままで、VELO-91 で追跡する。

VELO-310 — 締切時の `ConnectionReset` を検証するベンチマークテストから、接続遅延との競合を除く（テストのみ）

`BenchmarkCancellationAbortTests.NonAbortSocketError_AtTheDeadline_IsStillReportedAsAnError` の締切は、接続時間を含む実時間 1 秒だった。
接続を 1.5 秒遅らせると、送信が始まる前に締切が来てエラーが注入されず、`AbortCount` が期待 1 に対して 0 で失敗する。VELO-307 の調査で
見つけた弱点で、**自然な失敗も Windows CI での発生も確認されていない。** 製品側の問題は見つかっていない。

- **締切**: 仮想時計を使い、送信の開始（`TransferStarted`）を確認してから進める。接続の制限時間は 60 秒に延ばした。実時間 60 秒の監視は
  ハング防止専用で、発火するとテストは失敗する。
- **検証内容**: 接続が 1 件確立したことと、記録されたエラーが `ConnectionReset` のものであることの確認を加えた。製品コードは変更していない。

2027-01-01、Windows 11 ビルド 26300、非昇格、ループバックのみ、Release で確認した。下表は `4f2daaedc78fa21c3c38c867db63148e19fbf596`
（PR #240）に同じ差分を当てた隔離試作の結果で、件数は対象テストの失敗数。

| 確認 | 変更前 | 変更後 |
|---|---|---|
| 遅延なし | 3 回中 0 回 | 10 回中 0 回 |
| 接続を 1.5 秒遅延 | 3 回中 3 回 | 10 回中 0 回 |
| 接続を 7 秒遅延 | 未実施 | 3 回中 0 回 |
| 締切時のソケットエラーをすべて無視するよう壊した製品コード | 未実施 | 3 回中 3 回（検出力の確認） |

遅延の注入と製品コードの変更は一時的なもので、コミットしていない（遅延注入の差分は VELO-310 に添付）。

main `904a4b1` を起点とする `4ee73a19ae0ccf555ac742da0ab3da4ff220486c` の Release テスト: Core 619、CLI 473、Presentation 381、
Service 248 合格 + スキップ 1、WFP 52、失敗 0。実機受入ゲートの状態は変更しない。

VELO-309 — ネイティブ TCP RTT の CLI テストで、接続待ちと計測期限を分ける（テストのみ）

`NativeBenchmarkRttTests.NativeRttReachesBenchmarkOutput` が Windows CI で断続的に失敗した
（[download](https://github.com/tarotaro/velocix/actions/runs/53108213242/job/164456064842)、
[upload](https://github.com/tarotaro/velocix/actions/runs/53111121730/job/164465083583)）。upload は確立 0・0 バイト、download は確立数の
記録がない。テストの期限は接続タスクの開始待ちを含む実時間 3 秒で、開始を 4 秒遅らせると 3 方向とも確立 0・0 バイトで失敗する。
**自然な失敗は再現できず、CI ログに内部時刻もないため、CI の根本原因は未確定。**

- **期限**: 仮想時計を使い、全接続の確立と正の転送、方向ごとの RTT サンプルを確認してから発火する。満たさなければ実時間 60 秒の上限で
  失敗する（取消に応じない場合は 65 秒）。接続の制限時間も 60 秒にした。期限が発火する前に計測が終わった場合も失敗とする。
- **診断**: 各接続の開始・確立・初回転送・RTT 取得の時刻を出力し、上限到達時は予定・開始・確立・転送の件数を失敗メッセージに含める。
- **検証内容**: VELO-303 の診断と既存のアサーションは変更していない。実ソケットと Windows の RTT 取得も同じ。
- **構成**: Core の `InternalsVisibleTo` に CLI テストを加え、CLI テストに Core テストと同じ時計パッケージを追加した。製品コード、CLI の
  既定値、期限の契約、CI 設定は変更していない。

2027-01-01、Windows 11 ビルド 26300、非昇格、ループバックのみ、Release で確認した。下表は main `192fa99` に PR #236 の差分を当てた
隔離試作の結果で、遅延の注入とハーネスはコミットしていない（VELO-309 に添付）。

| 確認（upload / download / both の各方向） | 変更前の方式 | 変更後の方式 |
|---|---|---|
| 遅延なし | 合格 | 合格（各 300 回の反復も失敗 0） |
| 接続タスクの開始を 4 秒遅延 | 失敗 | 合格 |
| 接続タスクの開始を 7 秒遅延 | 未実施 | 合格 |
| 接続が完了しない、1 本だけ完了しない、RTT なし、接続拒否 | 未実施 | 失敗（検出力の確認） |
| 接続後に受信がない（download / both のみ） | 未実施 | 失敗（検出力の確認） |

main `9a8ba6e` を起点とする `c687c4d8902f0396583fe466a39f6955e2373682` の CLI は 473 件合格。プロジェクトファイルのコメントだけが異なる版の Release テスト:
Core 619、CLI 473、Presentation 381、Service 248 合格 + スキップ 1、WFP 52、失敗 0。上限を 3 秒に縮め、満たせない接続数を期待させた
一時コピーでは、3 方向とも接続段階の記録を残して失敗した。

独立レビューで、download は送信側が閉じると正常終了するため、1 接続が何も受信しなくても合格できると指摘された。`118b0ba` で期限の発火を
確認するアサーションを加えた。送信側を、1 接続は送信せず、もう 1 接続は 64 KiB を送って閉じるように変えた一時コピーでは、追加前は合格、
追加後は失敗する。追加後の対象 3 件と CLI 473 件は合格（ほかのプロジェクトは再実行していない）。

**残存リスク**: 計測が通常数ミリ秒で終わるため、このテストは 3 秒間の継続転送を確認しなくなる。スレッドプールが完全に塞がると、上限の
処理も空くまで遅れる。実機受入ゲートの状態は変更しない。

VELO-307 — 取消前の `OperationAborted` を検証するベンチマークテストから、締切との競合を除く（テストのみ）

VELO-306 の高負荷試験で `BenchmarkCancellationAbortTests.RawAbort_BeforeAnyCancellation_IsStillReportedAsAnError` が 1 回失敗した。
`FailureCount` が期待 1 に対して 0 で、エラーを注入する送信が始まる前に計測が終わっていた。テストの締切は接続時間を含む実時間 1 秒で、
接続を 1.5 秒遅らせると同じ検証が同じ値で失敗する。製品側の問題は見つかっていない。**自然な失敗は再現できず、元のログに時刻もないため、
当時も接続の遅れが原因だったという判断は推定。** Windows CI での発生は確認されていない。

- **締切**: 進まない仮想時計を使い、注入したエラーより先に発火しないようにした。接続の制限時間は 60 秒に延ばし、60 秒の監視タイマーで
  ハングを防ぐ。
- **検証内容**: 変更していない。製品コードも変更していない。

2027-01-01、`4f2daaedc78fa21c3c38c867db63148e19fbf596`（起点は main `192fa99`）の内容を Windows 11 ビルド 26300、非昇格、
ループバックのみ、Release で確認した。件数は対象テストの失敗数。

| 確認 | 変更前 | 変更後 |
|---|---|---|
| 接続を 1.5 秒遅延 | 失敗 | 合格 |
| 接続を 7 秒遅延 | 未実施 | 合格 |
| Core 全体を CPU 2 個ずつで 14 個同時 × 3 回 | 21 回中 0 回 | 21 回中 0 回 |
| キャンセル・ループバックのテストを CPU 1 個ずつで 14 個同時、約 1 分 | 19 回中 0 回 | 19 回中 0 回 |
| `OperationAborted` を常に無視するよう壊した製品コード | 未実施 | 失敗（検出力の確認） |

遅延の注入、時刻の計測、製品コードの変更は一時的なもので、コミットしていない。

同じ SHA の Core 全体は 619 件合格、失敗 0。Windows CI は 2 ジョブとも成功した
（[run 53122589193](https://github.com/tarotaro/velocix/actions/runs/53122589193)）。main `9f1abf4` を取り込んだ `6399726` の Release テスト:
Core 619、CLI 473、Presentation 381、Service 248 合格 + スキップ 1、WFP 52、失敗 0。

**残存リスク**: 同じファイルの `NonAbortSocketError_AtTheDeadline_IsStillReportedAsAnError` も、接続を 1.5 秒遅らせると失敗する
（VELO-310 で対応）。実機受入ゲートの状態は変更しない。

VELO-302 — ダッシュボードのポーリングテストで、キューを一度だけ採取して検証する（テストのみ）

Windows CI で `EngineStrategyViewModelTests.SlowStrategyRead_HoldsUpNeitherTheDashboard_NorTheNextPolls` が期待 9・実際 10 で失敗した
（[失敗したジョブ](https://github.com/tarotaro/velocix/actions/runs/53108213242/job/164456064842)）。ポーリングが追加を続けるキューの
件数と重複なしの件数を別々に読んでいたため、その間に 1 件増えると一致しなかった。

- **採取**: 5 回目のポーリング後に `seen.ToArray()` で一度だけ採取し、接続状態・NIC・件数・重複を同じ配列で検証する。
- **検証内容**: 変更していない。検証中もポーリングは続く。製品コードも変更していない。

2027-01-01、`d43b2cc841911867a72a184777f7104065cdb174`（起点は main `192fa99`）を Windows 11 ビルド 26300、非昇格、Release で確認した。
1 回の実行は 1 プロセスで、両パラメーターを実行する。

| 確認 | 変更前 | 変更後 |
|---|---|---|
| 対象テストを 32 プロセス同時 × 3 回 | 96 回中 33 回失敗（すべて件数と重複の比較） | 96 回中 0 回失敗 |
| Presentation 全体 | 未実施 | 381 件合格 |

同じ SHA の Windows CI は 3 回とも、この変更と関係のない別々のテストで失敗した（VELO-304・305・306 で対応。Presentation 381 件と MSI
ジョブは 3 回とも成功）。その修正を含む main `55b5002` を取り込んだ `bd1526e` の Release テスト: Core 619、CLI 473、Presentation 381、
Service 248 合格 + スキップ 1、WFP 52、失敗 0。

**残存リスク**: 並列反復は取り込み後に再実行していない（対象テストと製品コードは同一）。実機受入ゲートの状態は変更しない。

VELO-311 — プロキシの無通信期限テストの完了直後 `Active` 読み取り競合をテスト側で直す（テストのみ）

Windows CI（PR #241、SHA `496ae0a`、[失敗したジョブ](https://github.com/tarotaro/velocix/actions/runs/53133494164/job/164535050359)）で
`LocalProxyIdleTimeoutTests.BothDirectionsSilent_IsClosedAtTheLimit_AndTheReasonIsRecorded(accelerated: True)` が失敗した。
最後の `Assert.Equal(0, t.Proxy.Snapshot().Active)` が期待 0 に対して 1 を読んだ。PR #241 は PowerShell の検査スクリプトだけの変更である。
**再現は実施しておらず、順序はコードからの判断。**

`LocalProxyServer` は `ConnectionCompleted` を `HandleAsync` の `finally` で通知し、`_active` の減算はその後の
`RunAsync` の `finally` で行う。テストは通知の直後にカウントを 1 回だけ読むため、減算より先に読むと 1 になる。

- **修正（テストのみ）**: 完了記録の受信後、`Active` が 0 になるまで 5 秒の上限でポーリングし（100 ms 間隔）、
   最後に 0 をアサートする。製品コードは変更していない。
- **同じ読み方の他のテスト**: 全テストを走査した。完了通知の直後に `Snapshot().Active` を 1 回だけ読むのは本テストのみ。
  relay 系のテストは既に上限付き待ちを使っており、対象外。
- **減算されない不具合の検出**: 複製コピーで `_active` の減算を削除し、修正後のテストを実行 — 両ケースとも
  `Expected: 0, Actual: 1` で失敗（5 秒の上限待ちの後に失敗）。コピーは破棄済み。

2027-01-01、macOS、.NET 10.0.405 SDK で `be9b6dd`（起点は main `434c345`）を確認した。

| 確認 | 結果 |
|---|---|
| `MultiLAN.Core` の Release ビルド | 成功（警告 0・エラー 0） |
| `LocalProxyIdleTimeoutTests` 全体（13 件） | 合格 13・失敗 0（49 秒） |
| `MultiLAN.Core.Tests` 全体（619 件） | 合格 619・失敗 0（59 秒） |

Windows CI（build-test・package-msi）は本環境では未実施 — PR の CI で確認する。

VELO-306 — 重み付き双方向ベンチマークのテストを、全接続の確立後に終了させる（テストのみ）

PR #235 の Windows CI（[試行 3](https://github.com/tarotaro/velocix/actions/runs/53110802131/attempts/3)）で
`LoopbackBenchmarkTests.WeightedBidirectionalRun_RecordsUploadRetransmissionsPerSelectedNic` が `[2, 6]` に対し `[2, 5]` で失敗した。
不足したのは再送件数ではなく、確立した接続の数（`ConnectionsEstablished`）だった。テストは上り 8 本・下り 8 本の全確立を前提とするが、
計測は接続時間を含む実時間 2 秒で終わる。ループバックの送受信はほぼ同期的に完了してスレッドプールを占有するため、CPU が少ないと
接続タスクの開始が締切より遅れることがある。計測を加えた再現では、8 本が約 2,028 ms に初めて動き、すぐ取り消された。製品は未確立の接続を
正しく数えており、集計の誤りは見つからなかった。**CI ログに内部の時刻がないため、CI でも同じ原因だったという判断は推定。**

- **計測の終了**: 仮想時計を使い、16 本目の接続が確立した時点で締切を発火させる。60 秒の監視タイマーでハングを防ぐ。
- **期待値**: 変更していない。製品コードも変更していない。

2027-01-01、`2c6bf5c5e52996b7cf68f80cb724d3ca1f82cb35`（起点は main `192fa99`）の内容を Windows 11 ビルド 26300、非昇格、
ループバックのみ、Release で確認した。

| 確認 | 変更前 | 変更後 |
|---|---|---|
| Core 全体を CPU 2 個ずつで複数同時に実行 | 12 回中 5 回、対象テストが失敗（`[2, 5]` を含む） | 12 回中 0 回 |
| 接続タスク 1 本を 3 秒遅延 | 失敗 | 合格 |
| 対象テストのみ、CPU 2 個 | 12 回中 0 回失敗 | 12 回中 0 回失敗 |
| 同上 + CPU 負荷 2 プロセス | 8 回中 0 回失敗 | 8 回中 0 回失敗 |
| 再送バイトの合算、または確立数の加算を壊した製品コード | 未実施 | どちらも失敗（検出力の確認） |

遅延の注入と製品コードの変更は一時コピーで行い、コミットしていない。

同じ SHA の Release テスト: Core 619、CLI 473、Presentation 381、Service 248 合格 + スキップ 1、WFP 52、失敗 0。Windows CI は 2 ジョブとも
成功した（[run 53120008190](https://github.com/tarotaro/velocix/actions/runs/53120008190)）。

**残存リスク**: 同じ高負荷で `BenchmarkCancellationAbortTests.RawAbort_BeforeAnyCancellation_IsStillReportedAsAnError` が 1 回失敗した
（VELO-307 で対応）。実機受入ゲートの状態は変更しない。

VELO-305 — プロキシの無通信期限テストが、テスト側の停止で失敗しないようにする（テストのみ）

Windows CI で `HalfClose_ResponseLongerThanIdleLimit_ArrivesInFull(accelerated: False)` が失敗した
（[失敗したジョブ](https://github.com/tarotaro/velocix/actions/runs/53110802131/job/164464068636)）。応答は全部届いていたが、接続記録に
`idle timeout: no data in either direction` が残った。期限は 1.5 秒で、最後の送信から FIN までに 100 ms の待ちがあった。そこで
テストのプロセスが 1.5 秒以上止まると実際に無通信になり、プロキシは仕様どおり閉じる。プロキシの故障を示す結果はなかった。
**CI ログにテスト内部の時刻がないため、当時の停止は推定。**

- **切れないことを確認する 3 種類のテスト**: 期限を 5 秒、通信時間を 6.5 秒にし、最後の送信の直後に FIN を送る。
- **期限切れを確認するテスト**: 1.5 秒のまま。製品コードは変更していない。

2027-01-01、`10776ffccabc013f631e31de02f79ca249868bcf`（起点は main `192fa99`）を Windows 11 ビルド 26300、非昇格、
ループバックのみで確認した。

| 確認 | 変更前 | 変更後 |
|---|---|---|
| testhost を 3 秒ごとに 2 秒停止（対象 6 件 × 3 回） | 18 件すべて CI と同じメッセージで失敗 | 失敗 0 |
| CPU 4 個・負荷 8 プロセスで Core 全体を 4 並列 × 2 回 | 対象テストの失敗 0 / 8 回 | 対象テストの失敗 0 / 8 回 |
| 負荷なしの Core 全体 | 619 件合格、43 秒 | 619 件合格、59 秒 |
| 転送時刻の更新を無効にした製品コード | 未実施 | 対象 6 件がすべて失敗（検出力の確認） |

停止を加えない場合も、変更前の Core 全体を負荷下で 3 回実行したうち 1 回、`ReceiveOnly(accelerated: False)` が同じ期限切れで
失敗した。停止の注入、負荷、製品コードの変更は一時的なもので、コミットしていない。

同じ SHA の Release テスト: Core 619、CLI 473、Presentation 381、Service 248 合格 + スキップ 1、WFP 52、失敗 0。Windows CI は 2 ジョブとも
成功した（[run 53117945877](https://github.com/tarotaro/velocix/actions/runs/53117945877)）。

**残存リスク**: 約 5 秒の停止が起きれば、まだ失敗し得る。CPU 1 個に 100 トンネルを集中させた一時的な試験では、期限 5 秒でも 500 本中
5 本が期限切れになった。実機受入ゲートの状態は変更しない。

VELO-304 — NIC 統計テストの正常系とハング試験の期限を分ける（テストのみ）

Windows CI の Windows PowerShell 5.1 で、`scripts/tests/Test-NicInventoryStatistics.ps1` の正常系 `OkNic` が 2 秒の期限を超え、
4 件が失敗した（[失敗したジョブ](https://github.com/tarotaro/velocix/actions/runs/53108213242/job/164457275451)）。1 回の呼び出しの期限が
全モックに適用され、`OkNic` はプロセスで最初に起動するランスペースだった。**CI ランナーが遅くなった原因は未確定。**

- **ハングしないモック**: 先に実行し、期限を 30 秒にした。上限なので、通常の待ち時間は増えない。
- **ハング試験**: 別の呼び出しにし、期限を 5 秒にした。`HangNic` の `Timeout` に加え、後続の `BadNic` の `Error` と `OkNic` の
  正常取得を確認する。1 回の実行は約 3 秒長くなる。

2027-01-01、`31ace206ddd1bd68e0fb976d3c99bbb27b8f5db1`（起点は main `192fa99`）を Windows 11 ビルド 26300 の
Windows PowerShell 5.1.26100.10248 と pwsh 7.6.11 で実行した。結果は両方で同じ。

| 条件 | 各シェルの回数 | 結果 |
|---|---|---|
| 変更後 | 10 回 | 毎回 PASS 91 / FAIL 0 |
| 変更前 + 最初の `OkNic` に 3 秒の遅延 | 1 回 | CI と同じ 4 件が失敗 |
| 変更後 + 同じ遅延 | 1 回 | PASS 91 / FAIL 0 |
| 変更後 + モックのハングを除去 | 1 回 | `Timeout` の確認で失敗（検出力の確認） |
| 変更後 + タイムアウト後に処理を打ち切る製品コード | 1 回 | 後続アダプターの確認で失敗（検出力の確認） |

下の 4 条件は一時コピーで確認し、コミットしていない。同じ SHA の Windows CI は 2 ジョブとも成功した
（[run 53112225152](https://github.com/tarotaro/velocix/actions/runs/53112225152)）。

**残存リスク**: ハング試験の後続アダプターの処理が 5 秒を超えると、まだ失敗し得る。製品側の期限と測定条件は変更していない。合成データの
検証であり、実機受入ゲートの状態は変更しない。

VELO-300 — M1 T2b の成果物で NIC ごとの接続数を実レコードから検証する（検査スクリプトのみ）

`scripts/lib/VelocixArtifactCheck.ps1` は、T2b PASS を主張する成果物の MultiConn 行について、接続数の宣言値しか見ていなかった。
2 NIC × 4 接続と宣言しながら各 NIC 2 接続しかない合成フィクスチャが合格していた。T2b PASS の各行で、`Connections` の
レコードを `IfIndex` で候補 NIC に割り当てて数え直し、次のどれかに当たれば `INCONSISTENT_PASS` にする。

- **NIC ごとの実接続数**が、4 と宣言された `ConnectionsPerNic` の大きい方に満たない。合計が合っていても偏りは通さない。
- **レコード**の `Error` が `null` でない（空白文字列や空配列も含む）、`Error` 欄がない、転送量が正でない、NIC が未知、または `BindIp` が候補 NIC の IPv4 と違う。
- **`PerNic`** が候補 NIC と 1 対 1 でない（欠落・重複・未知）、または接続数が実レコードと違う。
- **件数の宣言**（`ExpectedConnections`、`ConnectionErrors`、`Streams`、`ConnectionDistribution.Count`、`NicCount`、`T2b.PerRun`、
  `Parameters.ConnectionsPerNic`）が実レコードや互いと矛盾する。
- **Run** が MultiConn 行と `T2b.PerRun` で重複なく 1 対 1 に対応しない。同じ Run を複数回に数えない。

T2b が FAIL / PARTIAL / 未実施の成果物は対象外で、従来どおり。測定条件、`verify-bandwidth.ps1`、実機ゲートは変更していない。
合格フィクスチャは実際の出力形式（各 NIC 4 接続、`PerNic` に `ifIndex` / `IPv4` / `Connections`）に直し、元の形は負例として残した。

2027-01-01、Windows 11 ビルド 26300、非昇格で実行した（起点は main `192fa99`）。

| 確認 | 結果 |
|---|---|
| `Test-VelocixArtifactCheck.ps1`（pwsh 7.6.11） | PASS 379 / FAIL 0 |
| 同（Windows PowerShell 5.1） | PASS 379 / FAIL 0 |
| 新しいテストを変更前の検査に適用 | 負例 50 件がすべて失敗（検出力の確認） |
| `verify-bandwidth.ps1` の MultiConn 行と T2b の生成部分を、ソケットと NIC カウンタだけ偽物に替えて実行し、出力を検査 | 2×4・3×4・2×8 の PASS、エラー・無転送の FAIL、接続数・反復不足の PARTIAL で、T2b の誤検出なし |

最後の確認は一時的なスクリプトで行い、コミットしていない。

独立レビューで、同じ Run の重複、空白だけの `Error`、`[]` / `[null]` の `Error` を通す穴が見つかり、上の検査に加えた。件数や
`BindIp` などが 1 要素の配列の場合も同様に弾く。修正前の `496ae0a` は macOS 26.5.2 の
pwsh 7.7.1 でも PASS 364 / FAIL 0 だった。

**未確認**: レビュー修正後の macOS pwsh での結果は、この記載の時点で未取得（Issue に記録する）。実機で生成した T2b PASS の
成果物はなく、検査していない。レコード自体が一貫して偽造された場合（Run 番号だけ変えた行の複製を含む）は検出できない。実機測定は行っておらず、
実機受入ゲートの状態は変更しない。

VELO-299 — WPF の分散方式取得が名前付きパイプでタイムアウトしたときの表示と回復を検証する（ハーネスのみ）

`tests/MultiLAN.Throughput.WpfSoak` に `--pipe-strategy-delay-seconds` を追加した。実際の `MainWindow` を製品の
`NamedPipeIpcTransport`（既定の要求タイムアウト 5 秒）経由で、現在のユーザー専用の一意なパイプのテスト応答側につなぎ、最初の
`engine.strategy` の応答だけを遅らせる。製品コードと IPC 契約は変更していない。手順と判定方法は同ディレクトリの `README.md`。

2027-01-01、ハーネス `f32b6c305453df2357f12c4ee36877fbe8099f00`（起点は PR #232 を含む main `9813e49`）の Release ビルド
（警告・エラー 0）を、Windows 11 ビルド 26300.10251、非昇格の対話セッション、.NET SDK 10.0.405 / ランタイム 10.0.16 で、
各 25 秒指定で実行した。「修正前」は `src` だけを VELO-297 の前の main `271dc33` に一時的に戻したもので、
判定を直す前のハーネス `f0cb7e8` で実行し、直した後は再実行していない。

| 製品コード | 最初の応答の遅延 | 実行 | グラフ更新（最大間隔） | 状態表示の更新（最大間隔） | 取得エラーの表示 | 分散方式の表示 | 判定（終了コード） |
|---|---|---|---|---|---|---|---|
| `9813e49` | なし | 1 回 | 24 回（1.13 秒） | 25 回（1.04 秒） | なし | 0.10 秒 | `completed`（0） |
| `9813e49` | 10 秒 | 3 回 | 各 24 回（1.12〜1.16 秒） | 各 25 回（1.03〜1.04 秒） | 5.10〜5.11 秒 | 5.18〜5.20 秒 | `completed`（0） |
| `9813e49` | 6 秒 | 1 回 | 24 回（1.15 秒） | 25 回（1.03 秒） | 5.12 秒 | 5.21 秒 | `completed`（0） |
| 修正前 | なし | 1 回 | 24 回（1.17 秒） | 25 回（1.03 秒） | なし | 0.14 秒 | `completed`（0） |
| 修正前 | 10 秒 | 1 回 | 0 回（5.08 秒で打ち切り） | 0 回 | なし | なし | `stalled`（3） |

- **待っている間**: 「取得しています」と表示し、選択欄は無効で選択肢は空。グラフと状態表示は更新を続け、接続済みのまま。
- **タイムアウト**: クライアントは約 5.0 秒で接続を閉じ、「分散方式を取得できない」という案内と `Timed out after 00:00:05 …` を表示した
  （英語表示で確認）。選択欄は無効のまま。
- **回復**: 次のポーリングの要求（2 回目）への応答で方式が表示され、選択欄が有効になり、選択肢 4 件と現在の方式の選択が戻った。遅らせた
  応答は 10.1 秒（6 秒遅延では 6.1 秒）に送ろうとしたが、接続が閉じていて届かず、表示にも影響しなかった。

既定の 1 秒間隔では、1 回だけのタイムアウトの取得エラーは 0.07〜0.09 秒で消える。タイムアウトの直後に次のポーリングが来るため。
利用者が読める長さではないが、方式はすぐ表示される。製品の変更は行っていない。

`f0cb7e8` の判定は、タイムアウト以外の取得エラーや、回復後に選択肢・選択値が失われた表示も `completed` にしていた。レビュー指摘を受け、
タイムアウト固有の文言、最初の要求からの経過時間と接続終了、後続応答どおりの方式・選択肢・選択値を確認するようにした。応答側に一時的に
異常を入れた 25 秒の実行では、最初の要求に 4.9 秒で別のエラーを返した場合と、応答の選択肢を 0 件にした場合がどちらも `unexpected`（4）に
なった。記録済みの観測値を1か所ずつ変えて終了判定に渡す確認も、21 件すべて期待どおり（選択値なしを含む）。どちらも一時的な確認用で、
コミットしていない。

従来の 12 秒の既定実行（0）、`--pause-ipc-after-seconds 4`（3）、`--delay-strategy-seconds 6`（0）の終了コードは変わらない。
どの実行も終了処理は成功し、例外はない。

結果は隔離した名前付きパイプの範囲に限る。タイムアウトが続く場合、ほかの更新間隔、日本語表示、カードが画面内に見えること、インストール
済みサービス（SCM・`LocalService`）、物理 NIC での通信中の表示は未検証。製品コードを変えていないため `scripts/build.ps1` の
全テストは手元で再実行していない。実機受入ゲートの状態は変更しない。

VELO-298 — WPF 観測ハーネスで分散方式の応答遅延を再現する（ハーネスのみ）

`tests/MultiLAN.Throughput.WpfSoak` に `--delay-strategy-seconds` を追加した。合成 IPC の `engine.strategy` の応答だけを
遅らせ、分散方式の文字列の反映と選択欄の有効化を観測した時刻と、それまでのグラフ更新数を `summary.json` に記録する。指定しなければ、遅延も
終了コードの判定も従来どおり。指定した場合は、要求時間までに反映されなければ `stalled`（3）とする。製品コードと IPC 契約は変更していない。手順と判定方法は同ディレクトリの `README.md`。

2027-01-01、ハーネス `b519bbb137dcc96688928cb0d1788d882ccee70e`（起点は PR #231 を含む main `7eabf44`）の Release ビルド（警告・
エラー 0）を、Windows 11 ビルド 26300.10251、非昇格の対話セッション、.NET SDK 10.0.405 / ランタイム 10.0.16 で、各条件
25 秒指定・1 回ずつ実行した。「修正前」は、`src` だけを VELO-297 の前の main `271dc33` に一時的に戻したもので、終了判定を直す前のハーネス `03d7af6` で実行し、
直した後は再実行していない。

| 製品コード | 分散方式の遅延 | グラフ更新 | 最大更新間隔 | 分散方式の反映 | 反映前の更新 | 判定（終了コード） |
|---|---|---|---|---|---|---|
| `7eabf44` | なし | 24 回 | 1.13 秒 | 0.10 秒 | 0 回 | `completed`（0） |
| `7eabf44` | 6 秒 | 24 回 | 1.11 秒 | 6.09 秒 | 5 回 | `completed`（0） |
| 修正前 | なし | 24 回 | 1.11 秒 | 0.08 秒 | 0 回 | `completed`（0） |
| 修正前 | 6 秒 | 0 回 | 5.04 秒で打ち切り | なし | 0 回 | `stalled`（3） |

遅延中もグラフは更新され、遅延後に分散方式の文字列が反映され、選択欄が有効になった（カードが画面内に見えることは未確認）。VELO-297 のレビュー指摘の修正後も、初回実装時の
比較と同じ結果になる。従来の `--pause-ipc-after-seconds 4` も `stalled`（3）のまま。どの実行も終了処理は成功し、例外はない。

終了の確認は約 100 ms 間隔なので、`03d7af6` は期限の直後に反映された場合も `completed` とし、判定と記録が別の時点の
データになることもあった。レビュー指摘を受け、判定した観測データをそのまま記録し、期限を要求時間ちょうどにした。遅延を
一時的にミリ秒単位で指定できるようにし、12 秒指定で期限の前後 3 回ずつを比べた。反映が 11.87〜11.99 秒の 3 回は終了コード 0、
期限後の 3 回（12.02 秒、12.03 秒、確定時に未反映）は 3。修正前のハーネスでは、12.00〜12.05 秒に反映された 3 回とも 0 だった。

結果は合成 IPC の範囲に限る。合成 IPC には名前付きパイプの要求タイムアウト（5 秒）がない。インストール済みサービス
（SCM・`LocalService`）での応答遅延、タイムアウト時の画面表示、物理 NIC での通信中の表示、24 時間の実走は未検証。
製品コードを変えていないため `scripts/build.ps1` の全テストは手元で再実行していない。実機受入ゲートの状態は変更しない。

VELO-297 — 分散方式の取得待ちで WPF の速度グラフと状態更新が止まる問題を修正する

WPF は `engine.strategy` の応答またはタイムアウトを待ってから、取得済みの状態・NIC・統計を公開していた。そのため応答が
遅いと、速度グラフと次のポーリングも止まっていた。分散方式の読み取りを通常の更新から切り離した。

- **公開**: 状態・NIC・統計は取得でき次第表示し、分散方式は応答が届いた時点で同じ表示に加える。計測時刻と統計は
  変えないため、グラフの計測点は増えない。接続と、プロキシ・NIC・アプリ別設定の操作も分散方式を待たない。
- **問い合わせ**: 進行中のものは同時に1件だけで、ポーリングは相乗りする。「再読み込み」と保存後の確認は、自分より前に
  始まった問い合わせの応答を使わず、読み直して待つ。旧サービスへの問い合わせは、従来どおり起動ごとに1回だけ。
- **古い応答**: サービスの再起動、切断・再接続、ポーリングの停止、破棄で問い合わせを取り消し、後から届いた応答も無視する。
  停止前に始まった手動の再読み込みも、停止後は問い合わせ直さずに終わる。
- **再起動の判定**: 稼働時間の減少は、前の `status` の応答後に要求した `status` でだけ再起動とみなす。取得が重なると
  応答の順序が入れ替わるため。画面も同じ判定（`ServiceSnapshot.ServiceRunNumber`）を使い、選択を誤って破棄しない。
- **保存可否**: 同じ起動中は取得済みの方式を表示し続け、保存もできる（古い `revision` はサービスが `Conflict` で拒否する）。
  接続・再起動・再接続の後は、応答が届くまで「取得しています」と表示して保存を無効にする。

サービスと IPC の契約は変更していない。PR #231、実装コミット `1dd8223830cab17789be38db8d7823e051f562ee` と、
レビュー指摘（稼働時間の逆転、停止後の再問い合わせ）の修正。

回帰テストは Presentation 16 件。ポーリングが応答を待つ、古い応答を受け入れる、再読み込みが以前の問い合わせに相乗りする、
稼働時間を取得の開始順で比べる、停止後も問い合わせる、の各変更を加えると、該当するものが失敗する。2027-01-01、main `271dc33` を起点とした Windows 11（非昇格）の
`scripts/build.ps1`（Release）: Core 619、CLI 473、Presentation 381、Service 248 合格 + スキップ 1、WFP 52、失敗 0。

実際の `MainWindow` を合成 IPC で動かす `MultiLAN.Throughput.WpfSoak`（25 秒）に、分散方式の応答だけを 6 秒遅らせる変更を
一時的に加えて比較した。修正前はグラフの更新が 0 回で停止と判定され、修正後は 24 回更新、最大間隔 1.15 秒だった
（実装コミットで実施。レビュー指摘の修正後は再実施していない）。

インストール済みサービス（SCM・`LocalService`）での応答遅延と、物理 NIC での通信中の表示は未検証。

VELO-296 — サービス再起動前の確認による分散方式の保存を防ぐ

保存済みの `revision` は再起動後も同じため、再起動から次のポーリングまでの間に WPF で「はい」を押すと、再起動前の
確認で保存できていた。サービスがこの要求を書き込み前に `Conflict` で拒否するようにした。

- **照合**: `engine.strategy` が返す `revision` を「サービス起動ごとの識別子 + `.` + ファイルの `revision`」にした。
  保存時は全体の一致を確認する。ファイルの形式と、ファイルの `revision` による競合判定は変えていない。拒否の理由が
  再起動か他の変更かは、サービスのログで区別できる。
- **IPC の契約**: 項目もエラーコードも追加していない。クライアントは `revision` をそのまま送り返すだけなので、
  更新前の GUI とスクリプトの要求にも同じ照合が働く。
- **GUI・スクリプト**: 競合の案内に「サービスが再起動した」場合を加えた（日英）。最新の状態を読み直し、再送はしない。
  保存には新たな選択と確認が必要。

保証の範囲（再起動前に読んだ `revision` での保存。両版のサービスをコンソールモードで実際に起動し直して確認）:

| 再起動前 → 再起動後のサービス | 結果 |
|---|---|
| 新 → 新 / 旧 → 新 / 新 → 旧 | `Conflict`。ファイルは変わらない |
| 旧 → 旧 | **保存される**（従来どおり）。GUI が再起動を検出した場合だけ防げる |

GUI はこの保証の有無を表示しない。旧サービスでの制限は `docs/USER_MANUAL.md` §5.9 に記載した。どの組み合わせでも、
読み直した後の保存と、新旧スクリプトでの保存は成功した。

回帰テストは Service 3 件（同じファイル `revision` での再起動、WPF の確認中に状態更新を挟まない再起動と再確認後の
保存、スクリプトの読み取りと保存の間の再起動）。照合を外すと 3 件とも失敗する。2027-01-01、main `774c6c6` を起点とした
Windows 11（非昇格）の `scripts/build.ps1`（Release）: Core 619、CLI 473、Presentation 365、Service 248 合格 +
スキップ 1、WFP 52、失敗 0。

更新前の GUI の実行、`MainWindow` の画面操作、インストール済みサービス（SCM・`LocalService`・ACL）での再起動は未検証。

VELO-295 — WPF でサービスの分散方式を表示・選択・保存する

ダッシュボードに「分散方式の設定」を追加した。VELO-294 の `engine.strategy` / `engine.strategy.set` を使い、
「現在の方式」と「次回のサービス起動時」の方式を分けて表示する。サービスと IPC の契約は変更していない。

- **保存**: 選択だけでは何も送らない。「保存」と確認ダイアログの後に、選んだ時点の `revision` と
  `userConsent: true` を1回だけ送る。選べるのはサービスが返した対応方式だけ。保存後も現在の方式の表示は
  変わらず、適用にサービスの再起動が必要なことを案内する。GUI からは再起動しない。
- **競合**: 保存せず、最新の値を表示して知らせる。自動では再試行しない。編集中にほかの操作で設定が変わった
  場合も、選択を破棄して知らせる。
- **結果不明**（応答なし、切断、`InternalError`、読めない応答）: 保存成功とは表示せず、「再読み込み」での
  確認を案内する。
- **保存できない状態**: 未接続・切断、`engine.strategy` のない旧サービス、設定ファイルのないサービス
  （コンソールモードなど）では理由を表示し、保存を無効にする。再接続して対応情報を取得すると有効に戻る。
  旧サービスは未知のメソッドごとに警告を記録するため、問い合わせは、取得が重なってもサービスの起動ごとに1回だけにした。
- **分散方式だけ取得できない**場合（サービスの保存処理が長引いたときなど）は、状態・NIC・統計の表示を続け、
  分散方式の欄にだけ理由を表示して保存を無効にする。
- **確認中に状態を失った、またはサービスが再起動した**場合は、「はい」を押しても送信しない。再起動したサービスは
  保存済みの `revision` を再び返すため、競合判定では防げない。停止中の状態を受け取らなかった再起動も、PID の変化か
  稼働時間の減少で判断し、選択を破棄して知らせる。次の取得より前に「はい」を押した場合、GUI は再起動を検出できない
  （VELO-296 でサービス側の照合を追加）。

回帰テストは Presentation 26 件。2027-01-01、main `b81e77e` を起点とした Windows 11（非昇格）の
`scripts/build.ps1`（Release）: Core 619、CLI 473、Presentation 365、Service 245 合格 + スキップ 1、WFP 52、失敗 0。

実際の `MainWindow` をコンソールモードのサービスに専用パイプで接続し、初期表示、選択、取り消し、保存、日英切り替え、
切断、再起動後の反映、設定ファイルなしの表示も確認した（確認ダイアログは自動応答、NIC 一覧はモック）。この画面確認は
レビュー修正前の `25dccf5` で行い、修正後は再実施していない。

インストール済みサービス（SCM・`LocalService`・ACL）と `App` 全体を通した手動操作、物理 NIC での方式ごとの効果は未検証。

VELO-294 — Windows Service の分散方式を明示的に保存し、再起動後に復元する

利用者が選んだ分散方式（RoundRobin / WeightedByLinkSpeed / LeastConnections / Adaptive）をサービスが
`%ProgramData%\VELOCIX\config\engine-strategy.json` に保存し、**次回のサービス起動から**使う。起動中の
エンジンは作り直さないため、保存しても接続は切れない。同じ起動中に NIC の変更でエンジンが再構築されても、
使用中の方式のまま変わらない。

- **IPC**（v1 への追加）: `engine.strategy` は使用中の方式・保存済みの方式・再起動待ちかどうかを返す。
  `engine.strategy.set` は `userConsent: true` と読み取り時の `revision` が必要で、古い `revision` は
  `Conflict`（保存ごとに新しい値を発行して設定と一緒に書くため、同じ方式に戻しても古い値は有効にならない）、未対応の名前は `InvalidParams` になる。GUI の「分散方式」は従来どおり使用中の方式を示す。
- **保存**: `AppRulesStore` の保存処理を `SettingsFile` に切り出して共用した。一時ファイルをディスクへ書き切って
  から置き換えるため、途中で失敗しても元のファイルとメモリ上の選択は変わらない。ディスクへの書き切りは
  アプリ別設定の保存にも加わった。
- **ファイルがない**場合は現行の既定（LeastConnections、または `appsettings.json` の値）。**破損・非対応の
  ファイル**でもサービスは既定の方式で起動し、ログと `detail` で知らせる。読み取れない
  ファイルも「設定なし」とは扱わない。次の保存時に元のファイルを `.bak` に残し、残せなければ保存を失敗させる。
- **コンソールモード**は `EngineStrategyFile` の指定がなければ読み込みも保存もせず、保存の要求は失敗を返す。
- **変更なし**: プロキシは再起動後に停止、NIC 選択は自動、Wi-Fi の除外、アプリ規則の意味。
- **操作**: `scripts/select-service-strategy.ps1`（`docs/USER_MANUAL.md` §5.9）。応答を受け取れず
  保存できたか分からない場合は、失敗（終了コード 1）と区別して 2 を返す。GUI は VELO-295 で追加。

回帰テストは Service 36 件（保存・再読み込み、既定との互換、破損データ、保存途中の失敗、競合、入力検証、名前付き
パイプ経由の保存とホスト再起動、スクリプトの Windows PowerShell 5.1 実行）と Core 1 件。

2027-01-01、main `8274d63` を起点とした Windows 11（非昇格）の Release テスト: Core 619、CLI 473、
Presentation 339、Service 245 合格 + スキップ 1、
WFP 52、失敗 0。コンソールモードのサービスを一時ディレクトリの設定ファイルで
起動し、スクリプトで `WeightedByLinkSpeed` を保存した後、プロセスを起動し直すとその方式が使われることも確認した。

インストール済みサービス（SCM・`LocalService`・`config` の ACL）での保存、電源断時の保全、物理 NIC での方式ごとの
効果は未検証。

VELO-292 — ローカルプロキシの無通信期限を送受信で共有し、片方向だけの長い通信を切らない

`LocalProxyServer` は無通信期限（サービスと CLI の既定は5分）を送信・受信の操作ごとに計っていた。
受信が続いていてもクライアントからの送信が5分なければ、送信側の待機が期限切れになり、通信全体を
閉じていた（逆方向も同じ）。切断の理由は接続記録に残らなかった。

期限をトンネルごとの `IdleWatchdog` に移した。どちらの方向の転送でも最終転送時刻を更新し、両方向とも
転送がない時間が期限に達したときだけ閉じる。このとき `ProxyConnectionRecord.Error` に
`idle timeout: no data in either direction` を記録する。サービスは宛先を含めずに Debug で出力する
（既定のログレベルでは出ない）。停止時の切断と半閉鎖の転送は従来どおりで、期限の長さも変えていない。

回帰テストは Core 13 件（受信のみ / 送信のみ / 両方向停止 / 半閉鎖後の応答 / 半閉鎖後の無通信 / 停止は
NIC 固定と直接の両経路、ほかに期限なし）と Service 1 件。修正前のコードでは Core の 8 件が失敗する。

2027-01-01、main `478dcfe` を起点に Windows 11（非昇格、ループバックのみ、外部通信なし）で、期限5分・
転送330秒を修正前後で同時に比較した。SOCKS5 と HTTP CONNECT の結果は同じだった。

| 通信 | 修正前 | 修正後 |
|---|---|---|
| 受信のみ継続 | 300秒で終了 | 330秒の最後まで到達 |
| 送信のみ継続 | 300秒で終了 | 330秒の最後まで到達 |
| 半閉鎖後の応答 | 330秒の最後まで到達 | 330秒の最後まで到達 |
| 両方向停止 | 300秒で終了（理由なし） | 300秒で終了（理由を記録） |

Release テスト: Core 616、CLI 473、Presentation 321、Service 209 合格 + スキップ 1。Service は4プロジェクトの
並列実行の初回に1件失敗し、その後の4回は全合格だった（失敗したテスト名は未取得）。

main `94a2548`（VELO-291 マージ済み）を取り込んだ後の Windows Release テスト: Core 618、CLI 473、
Presentation 339、Service 209 合格 + スキップ 1、失敗 0。5分期限の実時間比較は取り込み後に再実施していない。

通信全体が徐々に遅くなる症状は再現しておらず、本修正で解消したとは扱わない。実サイト、物理 NIC、
インストール済みサービスでは未検証。

VELO-291 — トレイ「高速化を停止」が stop-only 経路でサービス側ループバックプロキシも停止

トレイの「高速化を停止」は WinINET 復元（`ISystemProxyControl.Disable()`）のベストエフォート
のみで、サービス管理のループバックプロキシ（既定 127.0.0.1:18080）はリッスンしたままだった —
ブラウザのプロキシ設定は戻っても高速化そのものは停止していなかった。失敗も無通知だった
（VELO-57 レビュー L2「トレイ停止失敗の無通知」）。ダッシュボードのトグル
（`DashboardViewModel.ToggleProxyAsync`）は停止時に `IProxyControlConnection.StopProxyAsync`
を送るが、トレイにはその経路がなかった。

新しい `AccelerationStopCoordinator`（`MultiLAN.Presentation/Services`）がトレイメニュー項目の
背後にある stop-only コーディネーター:

- **構成上 stop-only**: 既存の stop-only IPC 経路 `IProxyControlConnection.StopProxyAsync` のみ
  を呼び、明示同意を要する `StartProxyAsync` を決して呼ばない — 古いスナップショットでも連続
  クリックでも停止が開始に転換しない。
- **ゲートはダッシュボードのトグル（`CanToggleProxy`）と同じ**: `Skipped`（失敗ではない）は
  `Availability == Connected && ProxyControlSupported: false` のときのみ。それ以外の状態は
  すべて停止を送る（レビュー指摘①: 停止は冪等で、スナップショットが古く実際にリッスンしている
  場合があるため、未知・切断中などの状態が非常停止を黙ってスキップしてはならない）。
- **WinINET 復元（`Disable()`）は IPC 結果に関わらず常に試行** — ブラウザを死んだエンドポイントを
 向けたままにしない。サービス未接続でも失敗時も同様。
- **成功はサービス側失敗なし かつ 復元が `Restored`/`NothingToRestore` のときのみ**。
  `Unavailable`/`VerifyFailed`/`Failed` を成功と見せない。
- **再入ガードは `Interlocked.CompareExchange`**: 実行中の 2 回目のクリックは `Duplicate()`
  （`AlreadyRunning = true`・決して「成功」ではない）を返す — 1 実行につき停止・復元はそれぞれ
  最大 1 回。

`VelocixTrayIcon` のコンストラクタは必須の `AccelerationStopCoordinator` を取る（既定なし —
トレイがサービスプロキシを残す WinINET 単独停止へ静かに後退できない）。`StopAcceleration()` は
fire-and-forget; 失敗時はダッシュボードと同じ `Proxy.CommandFailed` 文言でバルーンチップを
表示（VELO-57 L2 の無通知を解消）+ Debug ログ、成功時は UI なし、本体ウィンドウを開かない。
`App.xaml.cs` はコーディネーターを `service.Current` スナップショット、`IpcServiceConnection`
（プロキシ制御面）、`systemProxyControl` に結線。同一の `ProxyControlGate` インスタンスを
`DashboardViewModel` にも渡す（レビュー指摘 P2-2 / ③ — GUI のプロキシ制御は直列化）。

`scripts/tests/TrayLanguageSmoke.cs` を更新: 実コーディネーターを `() => null` スナップショット +
`UnusedProxyControl`（start メソッドは tripwire — stop-only 経路は何があってもプロキシを開始
しない。stop メソッドは完了済みの成功を返す — 未知の状態でも停止は試行される、レビュー指摘①）+
WinINET 用の `RecordingProxy` で構築。メニュークリック後の `StopCount == 1` をアサート —
未知状態の経路は最初の await までに同期なので決定論的。

`tests/MultiLAN.Presentation.Tests/AccelerationStopCoordinatorTests.cs` に 10 件:
Connected 時の stop-only/never-start、サービス失敗 → 成功扱いにしないが復元は試行、未知の状態
（null スナップショット）→ 停止はそれでも試行 + 復元試行（レビュー指摘①）、未知の状態での
停止失敗 → 「停止未確認」として報告 + 復元は試行、Connected だが非対応 → Skipped、復元失敗は
決して成功にならない、理由の優先順位（サービス理由 > 復元メッセージ）、連続 2 回目のクリック →
`Duplicate()` で停止・復元はちょうど 1 回（`TaskCompletionSource` でゲート）、完了後は新しい
停止が再び実行、コンストラクタの null 拒否。

2026-12-31、main `478dcfe`（PR #223 マージ済み・VELO-290 含む）を起点に macOS（.NET SDK
11.0.101・11.0.1 ランタイムのみ → net10.0 のテストホストは `DOTNET_ROLL_FORWARD=Major` で
実行、非昇格）でローカル検証した。VELO-284 観測用の Windows 実機は不使用。

| Release 検証（mac ローカル） | 結果 |
|---|---|
| `dotnet test tests/MultiLAN.Core.Tests -c Release` | 全 603 合格 |
| `dotnet test tests/MultiLAN.Cli.Tests -c Release` | 全合格 — 470 合格 + スキップ 1（既存の環境依存 native RTT テスト） |
| `dotnet test tests/MultiLAN.Service.Tests -c Release` | 全 209 合格 |
| `dotnet test tests/MultiLAN.Presentation.Tests -c Release` | 全 330 合格（VELO-291 のコーディネーター新規 9 件含む） |

Windows 専用プロジェクト（`MultiLAN.Desktop`・`net10.0-windows`）は本地ではビルド・テストできず、
既存の CI（`.github/workflows/windows-ci.yml`・デスクトップビルド含む）に委譲する。
`scripts/tests/TrayLanguageSmoke.cs` は Windows でのみ `dotnet run --file` で実行する
ファイルベーステスト（CI ワークフローには含まれない）— Windows 実機での手動実行が必要。
ビルド/テストの PASS はコードレベル検証であり Windows 実機受入ではない。トレイの実挙動
（バルーン・メニュー・停止ラウンドトリップ）の実機受入は VELO-56/57 のランブック範囲に残る。
本変更はネットワーク設定・スループット・権限昇格に影響しない。

### 2027-01-01 — PR #224 レビュー修正（Codex-win レビューラウンド）

Codex-win の PR #224 レビューで指摘された P2 2 件と統合指摘 3 点を同一 PR 内で修正した:

- **P2-1（Restore の検証読み取り）**: `SystemProxyManager.Restore()` の検証用 `_store.Read()`
  が例外処理の外にあり、読み取り例外が `Disable()` の外へ伝播し得た。`SystemProxyStoreException`
  を捕捉して `VerifyFailed`（`Restored: original`・`Current: null`）として報告 — 退避設定は
  保持（`TryClearBackup` しない）・決してスローせず・再試行を促す文言。指摘②: トレイは
  ダッシュボードと同じ文言で失敗バルーンを出し、退避は再試行用に残る。
  `SystemProxyManagerTests.cs` に新規 2 件（検証読み取り失敗の経路 + その後の再試行成功）。
  `InMemorySystemProxyStore` に `FailReads` ノブを追加。
- **P2-2 / 指摘③（トレイ停止とダッシュボードの競合）**: 新規 `ProxyControlGate`
  （`SemaphoreSlim(1,1)`・`finally` で解放・待ちの取り消しなし — 非常停止はキューが
  ドレインされる間に捨てられない）。1 インスタンスを `DashboardViewModel.ToggleProxyAsync`
  と `AccelerationStopCoordinator.StopAsync` で共有（`App.xaml.cs` で結線）。コーディネーターは
  スナップショットをゲート内で読むため、start と stop はインターリーブしない — ダッシュボードの
  start 実行中の非常停止はその start 完了直後に適用される。新規テスト
  （`DashboardProxyToggleTests.cs`）は start の IPC 応答を `TaskCompletionSource` で保持した
  ままコーディネーターの停止を呼び、サービスが着信順に `["start", "stop"]` でしか到達しない
  ことをアサート（`ProxyControlGate` に結果なしオーバーロードを追加）。
- **指摘①（未知の状態）**: コーディネーターはスナップショットが未知 / null でも停止を
  スキップしなくなった — スキップするのは `Connected && ProxyControlSupported: false` のみ。
  それ以外の状態は冪等な停止を試行し、失敗は「停止未確認」として報告（決して成功を隠さない）。
  WinINET 復元は常に試行。`Skipped` のドキュメントとテストを更新（上記 10 件の内訳参照）。

mac ローカル（2026-12-31 と同じ環境・非昇格）で再検証:

| Release 検証（mac ローカル） | 結果 |
|---|---|
| `dotnet test tests/MultiLAN.Core.Tests -c Release` | 全 605 合格（P2-1 の新規 2 件を含む） |
| `dotnet test tests/MultiLAN.Presentation.Tests -c Release` | 全 332 合格（P2-2 ゲート 1 件 + 指摘①の失敗系 1 件を含む） |
| `dotnet test tests/MultiLAN.Cli.Tests -c Release` | 全合格 — 470 合格 + スキップ 1（既存の環境依存 native RTT テスト） |
| `dotnet test tests/MultiLAN.Service.Tests -c Release` | 全 209 合格 |

Windows 専用プロジェクト（`MultiLAN.Desktop` — `App.xaml.cs` の結線と `ProxyControlGate` を含む）
は本地ではビルドできず、従来どおり Windows CI に委譲。ビルド/テストの PASS はコードレベル検証
であり Windows 実機受入ではない — トレイの実挙動の実機受入は VELO-56/57 のランブック範囲に
残る。本修正もネットワーク設定・スループット・権限昇格に影響しない。

### 2027-01-01 — PR #224 レビュー修正ラウンド 2（Codex-win 2 回目のレビュー P2 2 件）

Codex-win の 2 回目のレビュー（起点 `480ecda`）で指摘された P2 2 件を同一 PR 内で修正した:

- **P2-A（ブラウザ高速化の適用とトレイ停止の競合）**: `BrowserAccelerationViewModel.EnableAsync`
  が共有ゲートを通さず適用していたため、適用待ちの間にトレイ停止が入ると停止済み
  リスナーへブラウザを設定し直しかねなかった。`ProxyControlGate` に停止マーク
  （`StopGeneration` プロパティ + `BeginStop()` — ブロックしない `Interlocked.Increment`）を
  追加。トレイコーディネーターはゲート取得前に `BeginStop()` を呼ぶ。enable はキューに入る
  前にマークを取り、ゲート内待機中にマークが進んでいれば適用をスキップして
  `BrowserAccel.GateBlocked`（既存キーを再利用 — 新規ロケールキーなし）を報告。
  `_gate` が無い構築（既存の呼び出し箇所）では従来どおり直接適用。
- **P2-B（ゲート待ち中のダッシュボード多重クリック）**: `DashboardViewModel.ToggleProxyAsync`
  の `IsProxyBusy` がゲート取得後に設定されており、ゲート待ち中 `CanToggleProxy` が true の
  ままで、連続クリックが同一方向の IPC を重複キューイングし得た。busy フラグの設定をゲート取得の
  前へ移動（エントリガード `CanToggleProxy` は busy を含む）し、外側の `finally` で解放 —
  ゲート内の早期 return 経路が busy を張り付かせない。

新規テスト 3 件:

- `BrowserAccelerationViewModelTests.SharedGate_StopAnnouncedWhileApplyWaits_ApplySkips`:
  ゲートを `TaskCompletionSource` で保持したまま enable をキューに入れた後に `BeginStop()` →
  適用スキップ（`store.WriteCount == 0`・未管理・`GateBlocked` 文言・busy 解放）をアサート。
- `BrowserAccelerationViewModelTests.SharedGate_NoStopAnnounced_ApplyProceeds`（対照）:
  同じゲート保持で停止なし → 適用が進行しちょうど 1 回書き込むことをアサート。
- `DashboardProxyToggleTests.ToggleProxyAsync_RepeatedClicksWhileGateHeld_SingleIpc`:
  start の IPC 応答を `FakeProxyService.StartGate` で保持したまま `ToggleProxyAsync()` を
  2 回さらに呼ぶ → ガードが拒否（確認ダイアログ 1 回・`"start"` IPC ちょうど 1 回・
  解放後に busy 解除）をアサート。

**残る狭い窓（文書化・今ラウンドのスコープ外）**: 停止クリックが enable クリックより先で、
停止が enable のゲート取得完了前に完全に終わり、かつ enable 側の `IsLocalProxyRunning`
スナップショットが古い場合、古いスナップショットが適用を通し得る。既存の
`IsLocalProxyRunning` ガードが部分的にカバーする。完全に塞ぐにはゲート内の状態再読みの
設計が必要で、後続 issue に残す。

mac ローカル（2026-12-31 と同じ環境・非昇格）で再検証:

| Release 検証（mac ローカル） | 結果 |
|---|---|
| `dotnet test tests/MultiLAN.Core.Tests -c Release` | 全 605 合格 |
| `dotnet test tests/MultiLAN.Presentation.Tests -c Release` | 全 335 合格（ラウンド 2 の新規 3 件を含む） |
| `dotnet test tests/MultiLAN.Cli.Tests -c Release` | 全合格 — 470 合格 + スキップ 1（既存の環境依存 native RTT テスト） |
| `dotnet test tests/MultiLAN.Service.Tests -c Release` | 全 209 合格 |

Windows 専用プロジェクト（`MultiLAN.Desktop` — `App.xaml.cs` の結線を含む）は本地ではビルド
できず、従来どおり Windows CI に委譲。ビルド/テストの PASS はコードレベル検証であり Windows
実機受入ではない — トレイの実挙動の実機受入は VELO-56/57 のランブック範囲に残る。本修正も
ネットワーク設定・スループット・権限昇格に影響しない。

### 2027-01-01 — PR #224 レビュー修正ラウンド 3（Codex-win 3 回目のレビュー — P2 1 件とテスト不足 2 件）

Codex-win の 3 回目のレビュー（起点 `1f78fd8`）で指摘された P2 1 件と、ラウンド 2 の
リグレッションテストとして不十分とされた 2 件を同一 PR 内で修正した。ラウンド 2 の節が
「残る狭い窓」として文書化していた窓（停止マークだけでは見えない停止順序）を、この
ラウンドで本修正として閉じる:

- **P2（ブラウザ高速化の適用が停止済みリスナーを指し続け得る）**: ラウンド 2 の停止マーク
  （`StopGeneration`）はすべての停止を見えない — enable クリックがマーク取得より先に停止が
  宣告されている場合（その停止 IPC の応答がまだインフライト）と、同意ダイアログの待機中に
  停止が完了した場合のいずれもマークに残り続けず、適用は「停止待ちなし」と信じてゲートに
  到達する。主防御として、適用書き込み直前の**実行状態のライブ再チェック**
  （`ApplyIfStillListeningAsync`）を追加: `IsLocalProxyRunning` が false なら適用をスキップ
  し `BrowserAccel.GateBlocked`（既存キーを再利用 — 新規ロケールキーなし）を報告。ラウンド 2
  の停止マークは二次防御としてそのまま維持。再チェックは同意ダイアログの待ちの後・ゲート内
  に置いため、停止待ちの間に開かれたダイアログで停止完了後に「はい」と答えた場合も停止済み
  の高速化を復活させない。
- **P2-B リグレッションテストの強化**: ラウンド 2 の `ToggleProxyAsync_RepeatedClicksWhileGateHeld_SingleIpc`
  はトグル自身の IPC（start 応答）でゲートを保持していたため、修正前コードでも busy が
  ゲート体内で設定され、回帰を検出できなかった。`ToggleProxyAsync_GateHeldByAnotherOperation_RepeatedClicks_SingleIpc`
  として再構成: ゲートを**別の進行中オペレーション**で保持（IPC 0 件の状態）→ 最初のトグルを
  呼ぶ → 連続クリック 5 回。修正前コード（busy はゲート取得後）では全クリックがガードを
  通過し、確認ダイアログを再実行して重複 start をキューイングする。修正後コードは busy を
  ゲート待ちの前に同期設定するため、連続クリックはすべてガードで同期拒否される。
  アサート: 保持中 busy true・連続クリックは同期完了（ゲートに積まれていない）・確認 1 回・
  保持中は IPC 0 件・解放後ちょうど `"start"` 1 回。

新規テスト 2 件 + 再構成 1 件:

- `BrowserAccelerationViewModelTests.EnableWhileTrayStopIsInFlight_ServiceReportsStoppedWhenApplyRuns_NothingWritten`:
  実際の `AccelerationStopCoordinator.StopAsync()` の応答を保持したまま（トレイ停止開始済み・
  サービス停止応答インフライト）enable をクリック — マークは停止宣告後に取得されるためマーク
  チェックは通過する。停止完了後にキューされていた適用がライブ再チェックで停止済みリスナーを
  検知し、何も書き込まないことをアサート（`store.WriteCount == 0`・未管理・`GateBlocked` 文言・
  busy 解放）。
- `BrowserAccelerationViewModelTests.EnableConfirmDialogAnsweredAfterStopCompleted_NothingWritten`:
  停止待ちの間に開かれた同意ダイアログを、停止完了後に「はい」で答えた場合でも適用は
  何も書き込まないことをアサート（再チェックがダイアログの待ちの後にあるため）。
- `DashboardProxyToggleTests.ToggleProxyAsync_GateHeldByAnotherOperation_RepeatedClicks_SingleIpc`
  （ラウンド 2 テストの再構成 — 上記）。

3 件いずれも修正前のコードに対しては失敗する（各修正を一時的に戻して検証済み —
P2-A 2 件はライブ再チェックを外すと、P2-B は busy をゲート体内に戻すと失敗）—
本物のリグレッションカバー。

mac ローカル（2026-12-31 と同じ環境・非昇格）で再検証:

| Release 検証（mac ローカル） | 結果 |
|---|---|
| `dotnet test tests/MultiLAN.Core.Tests -c Release` | 全 605 合格 |
| `dotnet test tests/MultiLAN.Presentation.Tests -c Release` | 全 337 合格（ラウンド 3 の新規 2 件を含む） |
| `dotnet test tests/MultiLAN.Cli.Tests -c Release` | 全合格 — 470 合格 + スキップ 1（既存の環境依存 native RTT テスト） |
| `dotnet test tests/MultiLAN.Service.Tests -c Release` | 全 209 合格 |

Windows 専用プロジェクト（`MultiLAN.Desktop`）は本地ではビルドできず、従来どおり Windows CI
に委譲。ビルド/テストの PASS はコードレベル検証であり Windows 実機受入ではない — トレイの
実挙動の実機受入は VELO-56/57 のランブック範囲に残る（`TrayLanguageSmoke` も未実施のまま）。
本修正もネットワーク設定・スループット・権限昇格に影響しない。

### 2027-01-01 — PR #224 レビュー修正ラウンド 4（Codex-win 4 回目のレビュー — P2: stale 観測が停止の公開を上書きし得る）

Codex-win の 4 回目のレビュー（起点 `6a2ecaf`）で指摘された P2: ラウンド 3 のライブ再チェック
は公開された状態を正しく読むが、**状態そのものを stale な観測が上書きし得る**。定期ポーリング
が proxy.status で "Running" を読み、その後のアプリルール応答待ちで保留中 — その間に停止側の
リフレッシュが完了し "Disabled" を公開 — その後で stale なポーリングが完了し、古い "Running"
スナップショットを停止の公開の上に再公開する。停止宣告の後にキューされた適用は停止マークにも
一致するため（マークは停止宣告より前に取得される）、この上書きの後ライブ再チェックは
"Running" を見て既に停止済みのリスナーへ WinINET を向ける。

修正は `IpcServiceConnection` の**観測公開ガード**: 各観測（connect / refresh）は開始時に単調
増加のシーケンスを刻印し（`Interlocked.Increment`）、`Push` は観測が既に公開済みの最新より
古くない場合のみ状態を置き換える（`_publishLock` 下の `TryPublish`、厳密 `<` 比較なので
同一観測の再公開 — Connect の Connecting→Connected — は従来どおり機能する）。stale 観測は
丸ごと破棄され、状態も `SnapshotChanged` イベントも発行しない。サービス NIC リストも
スナップショットと原子的に公開されるよう変更（以前は push 前に代入されており、新しい状態が
公開された後も更新され得た）。停止自身のコマンド後リフレッシュは新しいシーケンスを取得して
従来どおり公開する。ラウンド 3 の防御（適用時ライブ再チェック＋停止マーク）はそのまま維持 —
ガードは再チェックが依拠するキャッシュの上書きレースを閉じる。

新規の共有フェイクトランスポート `StaleObservationTransport`（apps.rules の 2 回目取得を TCS で
保留 — テストが保留入力を停止発行前に待機するため、sleep・スケジューリング依存なしに
Codex-win の順序を決定論的に再現）によるリグレッションテスト 2 件:

- `IpcServiceConnectionTests.StaleRefresh_CompletingAfterProxyStop_DoesNotRepublishRunning`:
  接続が Running を読む → リフレッシュ #2 が Running を読んで apps.rules 取得で保留 →
  `StopProxyAsync` が Disabled を公開 → stale リフレッシュを解放 → スナップショットがなお
  Disabled であり `SnapshotChanged` が 0 回発行されることをアサート。
- `BrowserAccelerationViewModelTests.StaleRefreshRepublishingRunningAfterStop_EnableWritesNothing`:
  同じ順序を実スタック経由でエンドツーエンドに（実際の `IpcServiceConnection` ＋実際の
  `AccelerationStopCoordinator` ＋実際の `ProxyControlGate` ＋実際のビューモデル）。停止完了と
  stale リフレッシュの解放後、enable クリックは入口で停止済み状態を見る — 同意ダイアログも
  ゲート実行も発生せず、`store.WriteCount == 0`・未管理・busy 解放・トランスポートの
  プロキシコマンドはちょうど `proxy.stop` 1 件のみ。

2 件いずれも修正前のコードに対しては失敗する（ガードを一時的に戻して検証済み — Test A は
Expected: Disabled / Actual: Running、Test B は stale 上書き後に VM が Running を見るため
`Assert.False(vm.IsLocalProxyRunning)` で失敗）— 本物のリグレッションカバー。

mac ローカル（ラウンド 2/3 と同じ環境・非昇格）で再検証:

| Release 検証（mac ローカル） | 結果 |
|---|---|
| `dotnet test tests/MultiLAN.Core.Tests -c Release` | 全 605 合格 |
| `dotnet test tests/MultiLAN.Presentation.Tests -c Release` | 全 339 合格（ラウンド 4 の新規 2 件を含む） |
| `dotnet test tests/MultiLAN.Cli.Tests -c Release` | 全合格 — 470 合格 + スキップ 1（既存の環境依存 native RTT テスト） |
| `dotnet test tests/MultiLAN.Service.Tests -c Release` | 全 209 合格 |

Windows 専用プロジェクト（`MultiLAN.Desktop`）は本地ではビルドできず、従来どおり Windows CI
に委譲。ビルド/テストの PASS はコードレベル検証であり Windows 実機受入ではない — トレイの
実挙動の実機受入は VELO-56/57 のランブック範囲に残る（`TrayLanguageSmoke` も未実施のまま）。
本修正もネットワーク設定・スループット・権限昇格に影響しない。

VELO-290 — benchmark --duration の .NET タイマー表現不能値を検出・接続・メモリ確保の前に拒否

`--duration` は int としてパースされるため 4294968〜Int32.MaxValue が CLI から到達可能で、
負値は直接呼び出しから到達可能だった。実行期限の CancellationTokenSource(TimeSpan, ...) は
遅延を uint.MaxValue ミリ秒上限として扱うため、上限を超える値（および負値）は
ArgumentOutOfRangeException を投げる — ただし期限は計画・DNS 解決・バッファ確保のすべてを
通過した後に構築されるため、その例外は準備処理のすべてが終わってから表面化していた。
上限は floor(uint.MaxValue / 1000) = 4294967 秒。

共有定数 BenchmarkOptions.MaxDurationSeconds = 4294967（Core）を追加し、CLI と Core の両方が
これを参照する。CmdBenchmark では既存の下限スキャン（`--duration must be >= 1.`、VELO-289 の
まま変更なし）の直後に上限スキャンを置き、`--duration must be <= 4294967.` のオプション名を
挙げる終了コード 2 の診断で拒否する。VELO-289 と同じく全出現を検査するため、無効値は有効な
重複指定の後ろにも前にいても隠せない。MultiNicBenchmark.RunDirectionsAsync では家族チェックの
直後・ConnectionPlanner の前で 0 未満または MaxDurationSeconds 超を ArgumentOutOfRangeException
（ParamName "DurationSeconds"）で拒否する — 最初の await より前の同期ガードなので、呼び出しが
返る時点でタスクは既に faulted になっており、準備処理は一度も実行されない。0 は従来どおり有効
（TimeSpan.Zero は表現可能；CLI 側では下限が引き続き 0 を拒否）。既存の下限メッセージと
チェック順序は不変で、`benchmark` 以外のコマンドの契約も不変。`benchmark --help` に上限と
事前拒否の説明を追加。

回帰テスト 21 件を追加（CLI 14 + Core 7）。CLI 側は GetAdapters 呼び出し数をカウントする
フェイクアダプターソースと接続を記録するフェイクコネクタを使い、上限 + 1 秒 / Int32.MaxValue /
無効値が有効重複の後ろ・前に隠れる両方向の計 5 ケースで、終了 2・オプション名診断の完全一致・
検出呼び出し 0・通信試行 0 をホストの NIC に依存せず証明する（直接呼び出し 5 + エントリレベル
5 — 後者はビルド済み multilan.dll を起動し、常に不一致になる `--nic-exact` マーカーで検証
通過後の失敗をどのホストでも決定的かつ無通信にする）。保全: 低値の無効では下限が優先
（`--duration 0 --duration 4294968` は下限診断）、上限ちょうど 4294967 は検証を通過して
検出・通信へ進行する（直接 1 + エントリレベル 1）。加えて `--duration` 省略時は CLI 既定の
10 秒が上限スキャンを無変更で通過して接続試行まで到達することを証明する（開始診断の
`10s`・GetAdapters 1 回・接続試行の記録 — スクリプトコネクタが全接続を即失敗させるため
実時間・実ネットワークはかからない）。Core 側は 4294968 / Int32.MaxValue / -1 /
Int32.MinValue でタスクが RunAsync 返却時に既に faulted（ParamName "DurationSeconds"・接続
試行 0）ことを証明し（4 + 双方向エントリ 1）、境界 0 と 4294967 はガードを通過して
即座に失敗するスクリプトコネクタで通常の（接続失敗）結果として完了すること — 実時間の経過も
ネットワークもなし — を証明する（2）。無効値テストは読み取り回数を記録する LinkSpeeds
辞書の読み取り 0 も同時に証明する — ConnectionPlanner のコンストラクタはこれを即時に読む
ため計画が一度も実行されなかったことが示せる（ホストは IP リテラルで DNS 解決は同期完了
するため、already-faulted 単独ではガードが計画の後へ移っても検出できない）。境界テストは
同じ辞書の読み取り > 0 をアサートし、読み取り 0 アサーションが空振りにならない正向の
対照とする。

2026-12-31、main `c450251`（VELO-289 マージ済み）を起点に macOS（.NET SDK 11.0.101・
11.0.1 ランタイムのみ → net10.0 のテストホストは `DOTNET_ROLL_FORWARD=Major` で実行、
非昇格）でローカル検証した。VELO-284/288 観測用の Windows 実機は不使用。

| Release 検証（mac ローカル） | 結果 |
|---|---|
| `dotnet test tests/MultiLAN.Cli.Tests -c Release` | 全合格 — 470 合格 + スキップ 1（既存の環境依存 native RTT テスト） |
| `dotnet test tests/MultiLAN.Core.Tests -c Release` | 全 603 合格 |

Windows 専用プロジェクト（`net10.0-windows`）は本地ではビルド・テストできず、既存の CI
（`.github/workflows/windows-ci.yml`）に委譲する。本変更は CLI の入力検証と Core の
ガードのみでスループットや実機 NIC 動作に影響しないため、実機受入ゲートは本 issue の
スコープ外（未実施のまま）。

VELO-289 — benchmark の数値オプションの範囲外値をNIC検出・DNS・通信の前に拒否

`multilan benchmark --connections 0` / `--duration 0` / `--buffer 0` のような範囲外値は、
NIC 検出・DNS・接続試行をすべて通過した後に（または NIC が 1 台もないホストでは
「No candidate NICs」や意味の不明確なバインド失敗として）表面化していた。`--port` の
範囲外値（0 / 負 / 65536 以上）も同様で、エラーにどのオプションが原因か示らない。
加えて値は重複指定で隠せた（`--port 0 --port 5201` は最後の有効値で進行し、無効な
`--port 0` は検査されなかった）。

`CmdBenchmark` 内で（NIC 検出より前、`--host` → `--strategy`（adaptive 拒否 VELO-286）→
`--direction both` の 2 ポート規則 → `--direction` 解析の後ろ）`--connections` /
`--duration` / `--buffer` は正の値、`--port` は 1〜65535 をオプション名を挙げる
終了コード 2 の診断で拒否する。全出現を検査するため、無効値は後続の有効な重複の
後ろにも前にいても捕捉される（VELO-286 の `--strategy` スキャンと同じパターン）。
`--source-port` は既存の規則を維持 — `--direction both` の検査のみが所有する（both なし
の範囲外 `--source-port` は従来どおり無視され進行する）。ArgMap は構築時に非整数値と
空白を拒否するため、TryParse ガードは到達しない値をスキップするだけ。
チェックを `CmdBenchmark` 内に置く理由: 順序の証明（GetAdapters 呼び出しをカウントする
フェイクアダプターソース）はこのレベルが必要で、直接呼び出し元にも同じ契約が与えられる。
`benchmark` 以外のコマンドは各自の規則を維持。`--help` の優先順位は不変。

回帰テスト 57 件を追加（`tests/MultiLAN.Cli.Tests/BenchmarkRangeValidationTests.cs`）。
直接呼び出しテストは GetAdapters 呼び出し数をカウントするフェイクソースと接続を記録する
フェイクコネクタを使い、無効値で終了 2・オプション名診断の完全一致・検出呼び出し 0・
通信試行 0 をホストの NIC に依存せず証明する（18 件: 0 / 負 / Int32 最小、ポート境界
65536 / 99999、キーの大文字小文字、無効値が有効重複の後ろ・前に隠れる重複、both 形式の
隠れ重複）。既存検査の順序（host / adaptive / both 2 ポート / direction 解析）の保全 5 件。
有効値の保全（ポート 1 / 65535 / 既定 5201 が期待リモートポートへ到達、both の両端が
`--port` と `--source-port` へ接続、マーカー未一致で検出 1 回・通信 0 の終了 2、
both 外の `--source-port 0` は従来どおり進行）7 件。エントリレベルテストはビルド済み
multilan.dll を起動し、常に不一致になる `--nic-exact` マーカーで検証通過後の失敗を
どのホストでも決定的かつ無通信にする（無効範囲 18 件 = 診断の完全一致 + マーカー断片の
不在、有効範囲 4 件 = マーカー不一致まで進行し範囲外診断の不在、既存検査の順序 5 件、
`--help` は終了 0 のまま 1 件）。ミューテーション検証: 4 つの範囲スキャンを一時的に
コメントアウトすると 57 件のうち 36 件（直接 18 + エントリ 18）が失敗し、復元すると
57 件すべて合格。

2026-12-31、main `6cf9120`（VELO-288 マージ済み）を起点に macOS（.NET SDK 11.0.101・
11.0.1 ランタイムのみ → net10.0 のテストホストは `DOTNET_ROLL_FORWARD=Major` で実行、
非昇格）でローカル検証した。VELO-288 が使用中の Windows 実機は不使用。

| Release 検証（mac ローカル） | 結果 |
|---|---|
| `dotnet test tests/MultiLAN.Cli.Tests -c Release` | 全合格 — 456 合格 + スキップ 1（既存の環境依存 native RTT テスト） |
| `dotnet test tests/MultiLAN.Core.Tests -c Release` | 全 596 合格 |
| `dotnet test tests/MultiLAN.Presentation.Tests -c Release` | 全 321 合格 |
| `dotnet test tests/MultiLAN.Service.Tests -c Release` | 全 209 合格 |

Windows 専用プロジェクト（`net10.0-windows`）は本地ではビルド・テストできず、既存の CI
（`.github/workflows/windows-ci.yml`）に委譲する。本変更は CLI の入力検証のみでスループット
や実機 NIC 動作に影響しないため、実機受入ゲートは本 issue のスコープ外（未実施のまま）。

VELO-288 — sink / source の `=` 形 `--bind` を拒否し、`--bind` の値なし・空白をエントリで拒否

`multilan sink --bind=127.0.0.1`（`source` も同様）の `=` 形指定は、ArgMap が
`--bind=127.0.0.1` トークン全体を別のキーとして保存し、`Value("bind")` に値が入らなかった。
リスンは要求されたアドレスではなく IPAddress.Any（0.0.0.0）へサイレントにバインドしていた。
加えて値なし・空・空白のみの `--bind` も IPAddress.Any へ流れる（または汎用パースエラーになる）
ままであり、後続の有効な重複指定が空白を隠せた（`--bind --bind <valid>` は重複の値でそのまま
進行）。

ArgMap の構築中（ポート／バインド処理・リスンより前）で、sink / source の `--bind` の `=` 形を
既存の診断（"requires a separate value argument."）と終了コード 2 で拒否する。オプション名は
元の綴りのままエコーする（VELO-285 の `--strategy` / `--direction`、VELO-287 の
`--nic` / `--nic-exact` と同じパターン）。CLI エントリ（既存の `--nic-exact` 空白チェックの隣、
`--strategy` / `--direction` 検証やコマンド処理より前）では `--bind` の値なし・空・空白のみ・
値スロットに後続オプションが入る指定を拒否する。全出現を検査しキーは大文字小文字を問わない
ため、空白は後続の有効な重複指定で隠れない（`--BIND <blank> --bind <valid>` も拒否）。
解析不能な非空白値は既存の IPAddress.Parse の挙動（終了コード 2・汎用診断）を維持する —
専用パース診断は本 issue のスコープ外。`--help` の優先順位は不変（`--bind=... --help` は
終了 0 のまま）。

回帰テスト 44 件を追加（`tests/MultiLAN.Cli.Tests/CliExitCodeTests.cs`）。2 コマンド × `=` 形の
3 バリアント（有効値・空値・両オプションの大文字小文字）、separate 形との混在時の位置非依存
（前・後・値スロット）、マスキングケースを含む空白値 7 形（値なし・空・空白のみ・`--port` が
値スロットを占有・空白が有効重複の後ろに隠れる順序／大文字小文字 3 形）、ヘルプの優先順位
（`=` 形・値なし + `--help` は終了 0 のまま）、保存テスト（有効な `--bind` は既存の `--buffer`
検証まで進む、解析不能な `--bind` は IPAddress.Parse まで進む）に加え、プロセス内 ArgMap
ユニットチェック（解決と空白追跡、`=` 形拒否時の元の綴りのエコー、sink / source 限定の
スコープ）を含む。ミューテーション検証: ArgMap の拒否を一時的に戻すと `=` 形ユニットテスト
4 件のうち 3 件が失敗（残り 1 件は他コマンドへの非影響のみを検証するスコープテストで、
期待どおり通過）、かつ変更後バイナリは `sink/source --bind=127.0.0.1` で終了 2 にならず
0.0.0.0:5201 でリスンした（ウォッチドッグプローブで確認 — 対応するプロセスレベルテストは
リスンでハングし RunCli の 60 秒タイムアウトで失敗する）。エントリチェックを一時的に除去すと
空白値テスト 14 件すべてが失敗した（値なし・マスキングケースはリスンのまま RunCli の 60 秒
タイムアウトまでハング、空・空白ケースは汎用パースエラー）。

2026-12-31、main `2ec995b190e087cd6157549c71698f40fb4b03d1` を起点に macOS（.NET SDK
11.0.101・11.0.1 ランタイムのみ → net10.0 のテストホストは `DOTNET_ROLL_FORWARD=LatestMajor`
で実行、非昇格）でローカル検証した。VELO-284 が使用中の Windows 実機は不使用。

| Release 検証（mac ローカル） | 結果 |
|---|---|
| `dotnet test tests/MultiLAN.Cli.Tests -c Release` | 全合格 — 399 合格 + スキップ 1（既存の環境依存 native RTT テスト） |
| `dotnet test tests/MultiLAN.Core.Tests -c Release` | 全 596 合格 |
| `dotnet test tests/MultiLAN.Presentation.Tests -c Release` | 全 321 合格 |
| `dotnet test tests/MultiLAN.Service.Tests -c Release` | 全 209 合格 |

Windows 専用プロジェクト（`net10.0-windows`）は本地ではビルド・テストできず、既存の CI
（`.github/workflows/windows-ci.yml`）に委譲する。Windows 実機での最終 diff の検証は本地では
未実施。

VELO-287 — `=` 形の `--nic` / `--nic-exact` を拒否し、`--nic-exact` の値なしをエントリで拒否

`multilan transfer --nic=Ethernet`（`--nic-exact=Ethernet` も同様）の `=` 形指定は、ArgMap が
`--nic=Ethernet` トークン全体を別のキーとして保存し、`Value("nic")` に値が入らなかった。NIC
選択はサイレントにスキップされ、未選択の NIC で通信が始まる可能性があった。加えて値なしの
`--nic-exact` は NIC 選択内のコマンド側でのみ拒否されており、後続の有効な重複指定が空白を隠せた
（`--nic-exact --nic-exact <valid>` はそのまま選択へ進行）。

ArgMap の構築中（必須引数検証・NIC 列挙・DNS 解決・接続・リスンより前）で、benchmark /
transfer / relay / relay-udp / proxy の `--nic` / `--nic-exact` の `=` 形を既存の診断
（"requires a separate value argument."）と終了コード 2 で拒否する。オプション名は元の綴りの
ままエコーする（VELO-285 の `--strategy` / `--direction` と同じパターン）。CLI エントリ
（NIC 列挙より前）では `--nic` と同じエントリポイントで `--nic-exact` の値なし・空・空白のみ・
値スロットに後続オプションが入る指定を拒否する。全出現を検査しキーは大文字小文字を問わない
ため、空白は後続の有効な重複指定で隠れない（`--NIC-EXACT <blank> --nic-exact <valid>` も拒否）。
NIC 選択コマンド側の空白チェックは defense-in-depth として維持する。

回帰テスト 93 件を追加（`tests/MultiLAN.Cli.Tests/CliExitCodeTests.cs`）。5 コマンド × `=` 形の
6 バリアント（有効値・空値・両オプションの大文字小文字）、separate 形との混在時の位置非依存
（前・後・値スロット）、マスキングケースを含む空白値 5 形（どのアダプターにも一致しない
`--nic-exact` マーカーで NIC 解決より前の拒否を検証）、ヘルプの優先順位（`=` 形 + `--help` は
終了 0 のまま）をカバーする。保存テストとして、空白を含む有効な NIC 名が exact 解決まで進むこと
（"did not match any adapter"）、従来 `--nic` 部分一致経路が既存の "No candidate NICs" エラーを
維持すること、空白含む名前がエントリ検証を通過してコマンド側の必須チェックに到達することを確認
する。ミューテーション検証: ArgMap の拒否を一時的に戻すと `=` 形拒否テスト 50 件すべてが失敗（ヘルプ優先の
10 件は期待どおり通過）、エントリチェックを一時的に除去すると空白値テスト 25 件のうち 23 件が
失敗（残り 2 件は proxy の素の空白ケースで、コマンド側の防御チェックが同一メッセージで引き続き
発火）。

2026-12-31、main `3dd3d648c4d9b1ea1ffc8f57b2eee845b3832deb` を起点に macOS（.NET SDK
11.0.101・11.0.1 ランタイムのみ → net10.0 のテストホストは `DOTNET_ROLL_FORWARD=Major` で実行、
非昇格）でローカル検証した。VELO-284 が使用中の Windows 実機は不使用。

| Release 検証（mac ローカル） | 結果 |
|---|---|
| `dotnet test tests/MultiLAN.Cli.Tests -c Release` | 全合格 — 355 合格 + スキップ 1（既存の環境依存 native RTT テスト） |
| `dotnet test tests/MultiLAN.Core.Tests -c Release` | 596 合格 |
| `dotnet test tests/MultiLAN.Presentation.Tests -c Release` | 321 合格 |
| `dotnet test tests/MultiLAN.Service.Tests -c Release` | 209 合格 |

Windows 専用プロジェクト（`net10.0-windows`）は本地ではビルド・テストできず、既存の CI
（`.github/workflows/windows-ci.yml`）に委譲する。Windows 実機での最終 diff の検証は本地では
未実施。

VELO-286 — benchmark の `--strategy` Adaptive 拒否を全出現に適用

`multilan benchmark --strategy adaptive --strategy rr` は、Adaptive の指定が後続の有効指定に
隠れており、last-wins の `rr` でそのまま測定が始まっていた。原因は CmdBenchmark が最後の出現
（`ArgMap.Value`）だけを見ていたことと、CLI エントリ検証が解析可能性しか確認していなかったこと
（Adaptive は transfer/relay では解析可能な有効値）。

CLI エントリ（NIC 列挙・DNS 解決・接続より前）で、benchmark の全 `--strategy` 出現について
`adaptive` / `ad`（大文字小文字を問わない）を指定順に関係なく、既存の診断と終了コード 2 で
拒否する。CmdBenchmark の内部チェックも全出現にスキャンするため、テストからの直接呼び出しでも
同じ挙動になる。`--strategy` 省略時の既定値、有効な複数指定の last-wins 優先順位、`--help` の
優先順位、transfer / relay / relay-udp / proxy の Adaptive 受け入れは従来どおり維持する。

回帰テスト 25 件を追加（`tests/MultiLAN.Cli.Tests/CliExitCodeTests.cs`）。両綴りの任意の大文字
小文字、オプションキー自体の大文字小文字、Adaptive が有効指定の後・前・間に隠れる順序、重複
指定を確認する。どのアダプターにも一致しない `--nic-exact` マーカーで NIC 解決より前の拒否
であることを検証する。保存テストとして、有効値と別名は引き続き NIC 解決まで進むこと、有効な
重複指定は last-wins のまま進むこと、transfer が adaptive/ad を受け入れ続けることを確認する。
両拒否を一時的に元の挙動（エントリ無検証 + CmdBenchmark の last-wins）に戻すと順序依存の
14 件のうち 3 件が失敗し（CLI が NIC 解決エラーまで進行）、テストが有効であることを確認した。

2026-12-31、main `7e69a4c7fd993424ff6c779cf981be06b5896bf7`（PR #218 統合済み・VELO-285 含む）
を起点に macOS（.NET SDK 11.0.101・11.0.1 ランタイムのみ → net10.0 のテストホストは
`DOTNET_ROLL_FORWARD=Major` で実行、非昇格）でローカル検証した。VELO-284 が使用中の
Windows 実機は不使用。

| Release 検証（mac ローカル） | 結果 |
|---|---|
| `dotnet test tests/MultiLAN.Cli.Tests -c Release` | 全合格 — 262 合格 + スキップ 1 |
| `dotnet test tests/MultiLAN.Core.Tests -c Release` | 596 合格 |
| `dotnet test tests/MultiLAN.Presentation.Tests -c Release` | 321 合格 |
| `dotnet test tests/MultiLAN.Service.Tests -c Release` | 209 合格 |
| `git diff --check` | 警告なし |

Windows 専用プロジェクト（MultiLAN.Wfp.Windows・MultiLAN.Desktop・WPF smoke/soak の
`net10.0-windows`）は本地ではビルド・テストできず、既存の CI
（`.github/workflows/windows-ci.yml`）に委譲する。Windows 実機での最終 diff の検証は
本地では未実施。

VELO-285 — CLI の `--strategy` / `--direction` 値なし指定をエントリで拒否

`multilan benchmark --direction`（値なし）は既定の upload で、`--strategy`（値なし）は既定の
RoundRobin でサイレントに実行されていた。`ArgMap.Value` は「未指定」と「フラグはあるが値なし」を
どちらも null で返すため区別できなかった。

CLI エントリ（NIC 列挙・DNS・接続・リスンより前）で検証する。対象は benchmark / transfer /
relay / relay-udp / proxy の `--strategy` と benchmark の `--direction`。値なし、空文字、
空白のみ、値スロットに後続の独立オプションが入る指定は、問題のオプション名を stderr に
出して終了コード 2 で拒否する。`--option=value` 形は整数オプションと同じく
「requires a separate value argument.」で拒否し、既定値へのサイレントな落下を防ぐ。
全出現を検証するため、誤った指定が有効値の重複指定で隠れない
（`--strategy bogus --strategy rr` も `--strategy rr --strategy bogus` も拒否）。
`both` と benchmark の Adaptive 拒否は CmdBenchmark の所有のまま、省略時の既定値と
ヘルプフラグの優先順位（`--strategy --help` は終了 0）も従来どおり。

回帰テスト 91 件を追加（`tests/MultiLAN.Cli.Tests/CliExitCodeTests.cs`）。どのアダプターにも
一致しない `--nic-exact` マーカーを使い、NIC 解決エラーではなくオプションエラーが返ることで
検証順序を確認する。エントリ検証を一時的に除去すると 56 件が失敗し、テストが有効であることを確認した。

2026-12-31、main `290a0d3a882031cbcc7d6f1e017d0ba01eca3c7b` を起点に macOS
（.NET SDK 10.0.405 / ランタイム 10.0.16、非昇格）でローカル検証した。
24 時間観測用の Windows ホストは不使用。

| Release 検証（mac ローカル） | 結果 |
|---|---|
| `dotnet build MultiLAN.sln -c Release` | 警告・エラー 0 |
| `dotnet test MultiLAN.sln -c Release` | 全合格 — Cli 237 + スキップ 1、Core 596、Presentation 321、Service 209、Wfp.Windows 52 |

Windows 実機での最終 diff の検証は本地では未実施で、既存の CI（`.github/workflows/windows-ci.yml`）に委譲する。

VELO-262 — CLI TCP ベンチマークの IPv6 対応

`multilan benchmark --ipv6 --host <IPv6 リテラル|名前>` は、候補 NIC の使用可能な IPv6 アドレスと
`IPv6InterfaceIndex` を使用する。自動選択、`--nic` の部分一致、`--nic-exact` の名前・ID・IPv6 インデックス指定で
同じ候補ポリシーを適用する。IPv4 が既定。DNS の結果は選択したファミリに絞り、双方向の両レッグで同じ宛先アドレスを使う。
該当する候補や宛先がなければ接続前にエラーを報告する。表は IPv6 アドレスに合わせて表示幅を広げ、CSV と JSON は既存の列・キーを使用する。

2026-12-30、PR #193 統合済みの main `7fb124cac2d44ae88abc3560ef1ac81ae2f83e53` を起点とし、
実装 SHA `94efd978914c5d6c013d43dc34978054edafc70e` を Windows 11 Home x64 (10.0.26300)、
.NET SDK 10.0.405 / ランタイム 10.0.16、非昇格で検証した。

| Release 検証 | 結果 |
|---|---|
| `dotnet build MultiLAN.sln -c Release --no-restore` | 警告・エラー 0 |
| `dotnet test tests/MultiLAN.Cli.Tests -c Release --no-build --filter FullyQualifiedName~BenchmarkIPv6Tests` | 20 件合格（IPv6 ループバック 4 件、スキップ 0） |
| `dotnet test tests/MultiLAN.Core.Tests -c Release --no-build` | 596 件合格 |
| `dotnet test tests/MultiLAN.Cli.Tests -c Release --no-build` | 149 件合格 |

模擬 NIC で IPv6 専用・デュアルスタック・IPv4 専用・リンクローカル・IPv4 射影アドレス・VPN 除外を検証した。
`localhost` が `::1` と `127.0.0.1` の両方に解決される環境で IPv6 接続を確認した。
実 TCP ソケットを `::1` にバインドし、upload・download・both の転送と表・CSV・JSON の方向別出力を確認した。
IPv6 ソケットまたはループバックが無効な環境ではループバック試験に理由付きスキップを設定する。
物理 NIC の IPv6 送出、`IPV6_UNICAST_IF` の物理 NIC での実効性、帯域合算は未検証。

VELO-268 — NIC 統計のサービス未接続と欠測の区別

NIC 一覧の送信・受信・TCP RTT は、統計がない行をすべて「サービス未接続」と表示していた。
接続中にその NIC の統計がない場合（除外 NIC と候補 NIC の両方）は「—（統計未取得）」/
「— (no statistics)」と表示し、「サービス未接続」は接続していないときに限る。
測定値 0（`0 B`）と、統計はあるが RTT がない場合の「未実測」/「Not measured」は従来どおり。
IPC と NIC の選択・除外に変更はない。

モックの IPC トランスポートで、接続、統計の後着、切断（到達不能・アクセス拒否）、再接続、
手動更新、実行中の言語切替を確認する回帰テスト 6 件を追加した。旧表示に戻すと 5 件が失敗する。
Windows 11（ビルド 26300）、.NET SDK 10.0.405 の `scripts/build.ps1`（Release）が合格
（Presentation 321 件）。NIC 表示の WPF 回帰スモークは、接続中と未接続の両方の文言が日英で
列内に収まることを確認する。実サービスと物理 NIC での表示は未検証。

VELO-264 — WPF ダッシュボードのウルトラワイド表示

Windows 11（ビルド 26300）の非昇格セッションで、`MockServiceConnection` と
`MockNicInventory` を使い、日本語と英語のダッシュボードを比較した。
96 DPI のオフスクリーン描画は 1280×720 DIP（16:9）と 1680×720 DIP（21:9）。
英語で NIC 選択列の見出しと除外 NIC の送信・受信・RTT の状態文が切れていたため、
選択列を広げ、3 個の状態セルで折り返すようにした。修正後は 21:9 で全 9 列を一度に表示でき、
16:9 では NIC 一覧内の横スクロールで末尾列に到達できる。両言語で送受信グラフ、凡例、
縦スクロール、主要操作を確認した。

接続された 3440×1440 px のディスプレイに最大化した場合も、96 DPI、
クライアント領域 3440×1417 DIP で両言語のグラフ・凡例・NIC 一覧と
表示範囲および NIC 選択操作を確認した。転送カウンターには合成値を使った。
Windows Release ビルド、Presentation 315 件、NIC 表示の WPF 回帰スモークが合格。
手順・比較画像・実行ログは VELO-264 を参照。

VELO-303 — ネイティブ TCP RTT テストの失敗診断

- アサーション前に方向別の転送量、NIC エラー、RTT 標本数と確立済み接続数を出力する。
  単方向の表・CSV・JSON 出力が失敗した場合は終了コードと標準エラーも記録する。
- 非昇格 Windows のループバックで upload・download・both が各3回、CLI Release 全473件が
  2回成功した。合成した download のゼロバイト結果で失敗時の出力を確認した。
- PR #236 の診断実装コミット `8d13fe1` は独立レビュー済み。Windows CI 初回の upload 失敗時に
  0バイト、確立済み接続0件、終了コード1、標準エラーを確認した。同じコミットの再実行では
  Windows ビルド・テストと MSI 検査が成功した。元の download と初回の upload が
  ゼロバイトになった根本原因は未確定。詳細は [PR #236](https://github.com/tarotaro/velocix/pull/236)。

VELO-261 — Windows ループバックのネイティブ TCP RTT

2026-12-30 に PR #189 取り込み後の main
`c21fa71a7b9c268d377317a0dd0cb16658cb7a37` に検証テストを追加して実行した。
Windows 11 Home x64 (10.0.26300)、.NET SDK 10.0.405、.NET ランタイム 10.0.16。
通常のツール起動は provisioning service unavailable で失敗したため、自動承認経由で起動し、
`whoami /groups` で Medium Integrity (`S-1-16-8192`) を確認した。

CLI の OS アダプター選択はループバックを除外する。このため、Core の
`MultiNicBenchmark.RunAsync` / `RunBidirectionalAsync` に `127.0.0.1` のバインディングを渡し、
`TcpSink` / `TcpSource` の一時ポートに接続した。実ソケットと既定の `TcpInfoRttSampler` を使用し、
単方向は CLI の `WriteSingleDirectionResult`、双方向は CLI と同じ表・CSV・JSON のフォーマッターで、
NIC 行と合計行の RTT・標本数を照合した。無標本の表「not measured」・CSV 空欄・JSON null は
既存の決定論的なテストで確認した。ネイティブ検証は各方向の正の RTT と 1 以上かつ確立接続数以下の
標本数を要求し、RTT の絶対値を合否基準にしない。

| モード | 方向 | 転送バイト | RTT 標本 / 確立接続 | 平均 RTT (ms) | 表 / CSV / JSON |
|---|---|---:|---:|---:|---|
| upload | upload | 10,813,571,072 | 2 / 2 | 0.019 | 合格 |
| download | download | 13,068,730,368 | 2 / 2 | 0.174 | 合格 |
| both | upload | 10,821,632,000 | 2 / 2 | 0.028 | 合格 |
| both | download | 10,866,393,088 | 2 / 2 | 0.213 | 合格 |

```powershell
dotnet test tests/MultiLAN.Cli.Tests -c Release --filter 'FullyQualifiedName~NativeBenchmarkRttTests|FullyQualifiedName~RttReachesAllThreeFormats_WithCoverageAndNotMeasured' --logger 'console;verbosity=detailed'
dotnet test tests/MultiLAN.Core.Tests -c Release
dotnet test tests/MultiLAN.Cli.Tests -c Release
```

対象 4 件、Core 596 件、CLI 129 件が合格。通常の CLI の OS アダプター選択からの実行、
物理 NIC 上の RTT 値の妥当性、および帯域受入は今回未実施。

VELO-260 の Windows Service 保存テストは、失敗時の例外型・HResult、一時ディレクトリ・保存先・バックアップの属性、
保存先とバックアップに対する排他的読み取りオープンの結果をテスト出力に記録する。
診断はテスト専用のパスで保存処理の後始末後に行うため、記録した共有状態はその時点のもので、ハンドルの所有者は取得しない。
非昇格 Windows 11 の Release で、保存先の読み取りハンドルを保持すると `File.Move` が `0x80070005` を返し、
診断用のオープンは共有違反 `0x80070020` を返した。既存ファイル・ルール・リビジョンの保持、失敗通知、
バックアップと一時ファイルの後始末、およびハンドル解放後の保存を確認した。Service の保存処理に差分はない。
`DOTNET_PROCESSOR_COUNT=2` の Service スイート第 4 回で `File.Move` の `0x80070005` が自然再発した。
後始末後、保存先・バックアップはいずれも Archive 属性で、排他的な読み取りオープンに成功した。
移動時点のハンドル状態は観測できておらず、断続的な失敗の原因は未確定。

VELO-258: 「表示設定」から現在の Windows ユーザーのサインイン時 GUI 起動を登録・解除できる。
初期状態は未登録で、表示は実際の Run 値を読み取る。対象は引用符付きの `MultiLAN.Desktop.exe` の絶対パス。
通常の GUI 起動、トレイと終了時の処理、WinINET プロキシ復元、および高速化に明示操作を要することをコードで確認した。
Windows Release ビルドは警告・エラー 0 件。初回の全件試験で既存 Service 試験が 1 件失敗し、
再実行は 1,280 件合格、1 件スキップ（Presentation は新規 6 件を含む 315 件合格）。
実ユーザーのスタートアップ・ネットワーク設定を変更する試験、再サインイン、MSI 修復・更新・削除は未実施。

VELO-256: CLI ベンチマークが NIC 別・方向別の TCP RTT を報告する。エンジン統計と同じ
`TcpInfoRttSampler`（`TCP_INFO` の `tcpi_rtt`）を再利用し、転送完了後・ソケット破棄前に
接続ごとに 1 回サンプリングする。表の末尾に `TCP RTT (ms, samples/established)` 列、CSV の末尾に
`AvgTcpRttMs` と `TcpRttSamples`、JSON は `Totals` と `PerNic` の両方に `AverageTcpRttMs` と
`TcpRttSamples`。TOTAL 行は接続数加重平均、未サンプリングは 0 ms ではなく「not measured」/空欄/null、
upload・download 各方向が自分の RTT を報告する。macOS の Release テストは 1,283 件合格。
物理 NIC の RTT 値は未検証で、実機受入基準は変わらない。

VELO-248: `multilan list --csv` は既存の22列に続けて `IPv4Prefixes` と `IPv6Prefixes` を出力する。
各 NIC のユニキャストアドレスを `アドレス/プレフィックス長` で記録し、IPv6 のスコープ ID（`%番号`）を保持する。
同じ系統に複数ある場合は取得順に `|` で連結し、対象アドレスがなければ空欄とする。
Windows の Release テストは Core 589 件、CLI 125 件が合格。非昇格 Windows で通常一覧 2 件、
`--all` 60 件のアドレス・プレフィックス長・空欄を JSON と照合した。
スコープ ID 付き IPv6 は合成テストで確認し、実機の一覧では該当アドレスがなかった。

VELO-159: NIC 統計診断は、累積カウンターが減少した方向の増分を欠測として扱う。反対方向の増分と実測ゼロは保持する。
欠測理由は画面と JSON の `ShippedPath.Deltas[].DeltaReason` に記録する。比較前後の取得失敗、記録欠落、取得元変更も欠測理由に含む。
Windows PowerShell 5.1 と PowerShell 7 の合成スナップショット試験で各 136 項目合格。実機カウンターは未検証。
リセット後にカウンターが前値以上まで戻った場合は、前後 2 点の比較では検出できない。

最終更新: 2026-12-31 / Claude-win（VELO-91: M1 正本 iperf3 経路の 30秒×5回を両方向で実施し定量中核 PASS。
T2b / T7 は未実施で **M1 は PARTIAL のまま**。下記 VELO-91 節と runbook 付録H.6 参照。）

前回更新: 2026-12-30 / Qwen4-mac（VELO-256。検証結果は各節参照。）

前回更新: 2026-12-29 / Codex-win（VELO-161・184。検証結果は各節参照。）

前回更新: 2026-12-29 / Codex-win（VELO-135）。別アプリの設定保存で一時除外中の NIC 指定が消える不具合を修正（下記 VELO-103 節）。

前回更新: 2026-12-29 / Codex-win（VELO-153・136）。測定対象が空の区間の欠測処理と、速度グラフの NIC 名・色の解放を統合。
Windows の Release テストは 1,162 件合格、1 件スキップ。実機での表示と長時間運転は未検証。

VELO-150: アプリ別設定の実行ファイル選択ダイアログは、開くたびに現在の表示言語でタイトルとファイル種類名を取得する。
Windows の Release ビルドは警告・エラーともに 0 件で、テストは 1,218 件合格、1 件スキップ。
独立レビュー済みの差分で、Windows のダイアログを日本語→英語→日本語の順に開き、各回の表示とキャンセル後の既存ルール保持を確認した。
実画面の言語は専用プロセスの共有ローカライザーで切り替えた。ツールバーのクリック操作と Windows CI は未確認。

前回更新: 2026-12-29 / Codex-win（VELO-229）。成果物検査 CLI は入力とレポート保存先の一致を終了コード 1 で通知する。
既存出力は Windows でボリューム番号とファイル ID、Unix でデバイス番号と inode を照合する。
Windows の CLI 回帰試験で相対・絶対パス、再帰列挙、大文字小文字差、ジャンクション、ハードリンクの各衝突で入力 SHA-256 が一致。
既定の artifacts 配下への保存と同一コマンドでの更新はともに終了コード 0。既存の検査ロジック試験は 262 件合格。
v2 の独立レビューは macOS で合格。PR #117 のリベース後の CI と統合は確認待ち。

VELO-129: H4 は IPv6 既定経路とメトリックの変化・取得失敗を記録する。Windows PowerShell 5.1 の H4 テストは 219 件合格。実機での停止後復元は未検証。

VELO-128: NIC 診断で IPv6 アドレスとプレフィックス長を ifIndex ごとに記録。JSON は CIDR 配列、CSV はカンマ区切り。IPv6Status は未割当てと取得失敗を区別する。

前回更新: 2026-12-29 / VELO-192・155。B3 の復帰観測で JSON 数値の元の表記を検査し、同じ秒の保存で既存の JSON を保護。
合成 IPC 試験では Windows PowerShell 5.1 と pwsh 7.6 の両方で、数値・文字列の
`-1e-400` を棄却し、第3応答の `0` で初めて復帰を認定した。B3 の実機受入は未実施。
前回更新: 2026-12-29 / Codex-win（VELO-199: 通知領域メニューの全6項目が、開くたびに現在の表示言語を参照する。）
Windows の Desktop Release ビルドと日本語→英語→日本語の回帰試験が通過。試験は項目順、区切り、チェック状態、全6操作を確認し、高速化停止には模擬プロキシを使用した。
前回更新: 2026-12-28 / Codex-mac（VELO-182: 受入前診断の書き込み検査で一時ファイルを排他作成。macOS の合成データで既存ファイルの保持・後始末・スキップを確認。）
前回更新: 2026-12-28 / Qwen4-mac（VELO-183: GUI の TCP RTT 表示で負の平均値を未測定として扱う —
Presentation + Tests。**実機ゲートの状態は不変**。下記 VELO-183 節参照。）
前回更新: 2026-12-29 / Codex-win（VELO-128・165・166: NIC 診断の IPv6・DNS 出力と Windows PowerShell 5.1 互換性を統合。下記 VELO-165 節参照。）
前回更新: 2026-12-29 / Codex-win（VELO-200: GUI の初期未接続・理由未指定時の詳細を現在の表示言語で表示。Windows Release ビルド成功、Presentation テスト 219 件合格。）
前回更新: 2026-12-29 / Codex-win（VELO-178: NIC 選択のある CLI 5 コマンドで、重複指定を含む値なしの `--nic` を通信前に拒否。Windows Release CLI テスト 107 件合格。）
前回更新: 2026-12-29 / Codex-win（VELO-205: NIC 行のリンク速度と IP をサービス情報に追従。下記 VELO-205 節参照。）
前回更新: 2026-12-29 / Codex-win（VELO-189: NIC の再試行倍率が 1 のとき連続障害で待ち時間の計算量が増える問題を修正 —
コード + テスト + 文書。**実機ゲートの状態は不変**。下記 VELO-189 節参照。）
前回更新: 2026-12-29 / Codex-win（VELO-197: NIC 候補と送信元の選択で IPv4・IPv6 の未指定アドレスを除外。
スコープ ID 付き IPv6 を含む模擬列挙で検証。）
前回更新: 2026-12-28 / Codex-win（VELO-179: GUI 設定保存時の一時ファイルを保存ごとに排他作成。
既存の一時ファイルの保持と置換失敗時の後始末を含め、Windows で Presentation の Release 試験 210 件合格。）
前回更新: 2026-12-27 / Claude-mac（VELO-143: 送出検証の下限を丸め前の比で判定 —
スクリプト + テスト + 文書。**実機ゲートの状態は不変**。下記 VELO-143 節参照。）
前回更新: 2026-12-27 / Claude-mac（VELO-141: 物理 NIC 受入の合算比を未丸めの観測値で判定 —
スクリプト + テスト + CI + 文書。**実機ゲートの状態は不変**。下記 VELO-141 節参照。）
前回更新: 2026-12-27 / Claude-mac（VELO-140: M1 の最速単独 NIC 比を未丸めの観測値で判定 —
スクリプト + テスト + 文書。**実機ゲートの状態は不変**。下記 VELO-140 節参照。）
前回更新: 2026-12-27 / Claude-mac（VELO-142: 長時間観測の可用性と観測時間を丸め前の値で判定 —
スクリプト + テスト + 文書。**実機ゲートの状態は不変**。下記 VELO-142 節参照。）
前回更新: 2026-12-27 / Claude-mac（VELO-160: 保存済み iperf3 測定からストリーム別 RTT を出力 —
スクリプト + テスト + 文書。**実機ゲートの状態は不変**。下記 VELO-160 節参照。）
前回更新: 2026-12-27 / Claude-mac（VELO-158: 同一ホストの送受信スモーク試験に NIC 指定の適用結果を表示 —
スクリプト + テスト。**Windows では未実行・実機ゲートの状態は不変**。下記 VELO-158 節参照。）
前回更新: 2026-12-27 / Codex-mac（VELO-162: NIC 再交渉後のリンク速度を既存エンジンへ反映。速度の連続変動でも配分位置を保持し、一時欠測時は同じ binding の直近の既知速度を使用。モック NIC とループバックで検証、実機スループットは別管理。）
前回更新: 2026-12-27 / Claude-mac（VELO-154: B3 の復帰観測で不正な IPC 稼働時間を復帰の根拠から除外 —
スクリプト + テスト。**B3 は未実施のまま・実機ゲートの状態は不変**。下記 VELO-154 節参照。）
前回更新: 2026-12-27 / Claude-mac（VELO-139: ベンチマークの NIC 指定フラグが一部接続の未適用を隠す不具合を修正 —
コード + テスト + 文書。**実機ゲートの状態は不変**。下記 VELO-139 節参照。）
前回更新: 2026-12-27 / Claude-mac（VELO-116: 帯域検証の再送回数・損失率の欠測を 0 と区別し CSV に出力 —
スクリプト + テスト + 文書。**実機ゲートの状態は不変**。下記 VELO-116 節参照。）
前回更新: 2026-12-27 / Claude-mac（VELO-121: CLI ベンチマークの出力にプロセス CPU・メモリを追加 —
コード + テスト + 文書。**実機ゲートの状態は不変**。下記 VELO-121 節参照。）
前回更新: 2026-12-26 / Claude-mac（VELO-115: 本体画面を 2 台のモニターの境界で離すと片方に収まらない問題の修正 —
コード + テスト + 文書。**修正後の Windows 実機確認は §12 の手順 1〜9 が PASS、手順 10・11 は未実施**。下記 VELO-114 節参照。）
前回更新: 2026-12-25 / Claude-mac（VELO-114: DPI の異なるモニターへ移した本体画面が最小サイズを下回る問題の修正 —
コード + テスト + 文書。**Windows 実機での確認は未実施・実機ゲートの状態は不変**。下記 VELO-114 節参照。）
前回更新: 2026-12-25 / Claude-mac（VELO-103: DPI の異なるモニターでミニモニターが欠ける不具合を修正 —
コード + テスト + 文書。Windows 実機での再確認は合格（`ed287ec`）。下記 VELO-103 節参照。）
前回更新: 2026-12-24 / Claude-mac（VELO-103: 24 時間グラフ・更新間隔・サービスの CPU/メモリ・
アプリ別設定・ミニモニター — コード + テスト + 文書。**アプリ別設定は保存のみで通信には未適用。
WPF の描画と Windows での動作は未検証・実機ゲートの状態は不変**。下記 VELO-103 節参照。）
前回更新: 2026-12-24 / Claude-mac（VELO-101: B3 の再起動中サンプルの扱いと可用性下限を実施前に固定 —
文書 + テスト。**B3 は未実施のまま・実機ゲートの状態は不変**。下記 VELO-101 節参照。）
前回更新: 2026-12-24 / Qwen4-mac（VELO-97: 長時間観測の偽 PASS 防止 —
`-ExpectRestart` 時に再起動観測 0 件を FAIL 化 / IPC 成功 0 件時に証拠依存チェックを
「未観測」を充足と扱わない化 / `MinObservedDurationSec` 観測時間下限の追加 +
`Test-LongRunSummaryArtifact` の PASS 主張突き合わせ。レビュー修正（Claude-mac 独立レビュー）:
EarlyServiceExit → FAIL / 短時間要求の下限 / 欠落フィールド MISSING_FIELD。
再レビュー修正: OkSampleCount・Summary・Parameters 自体・ExpectRestart・
EarlyServiceExit の Null・欠落も MISSING_FIELD。文書: runbook §6 /
BUILD_GUIDE §11.3 のサービス pid を `Get-CimInstance Win32_Service` へ
（`Get-Service` には PID プロパティなし）、B1 8h = 28800 秒に訂正（旧 18000 は 5h）。
**スクリプト + テスト + 文書のみ・製品コード変更なし・実機ゲート状態は変更なし
（B1〜B8 は未実施のまま）**。下記 VELO-97 節参照。）
前回更新: 2026-12-24 / Claude-mac（VELO-98: サービスの受入証跡をファイルログに保存 —
コード + テスト + MSI 定義 + 文書。**実機ゲートの状態は不変**。下記 VELO-98 節参照。）
前回更新: 2026-12-24 / Claude-mac（VELO-99: NIC 別・合計の実測速度とリアルタイムグラフ —
コード + テスト + 文書。**実機ゲートの状態は不変・WPF の描画は未検証**。下記 VELO-99 節参照。）
前回更新: 2026-12-24 / Qwen4-mac（VELO-94: G1 コード署名の方針と CI 適用境界の確定 —
ADR 0017（`docs/adr/0017-code-signing-policy-g1.md`）+ manifest `signing` セクション +
`Test-SigningPolicy` / `Test-MSISignatureState` 静的検査 + `inspect-msi.ps1` の署名状態検査 —
**tooling + テスト + 文書のみ・実署名なし・証明書なし・G2/G3/M1 のゲート状態は変更なし・
`docs/ACCEPTANCE_RUNBOOK.md` は不変**。実署名 + 署名済み成果物の実機検証は G1-b として
未着手・BLOCKED — 所有者決定 + 証明書調達が必要。独立レビュー（Claude-mac・PR #83）の
**要修正指摘 M1（upload-artifact 突合の fail-open）/ M2（ADR 決定 2 の証明書情報が旧情報 —
CA/B Forum の HSM 要件・SmartScreen の EV 優遇なし・Artifact Signing 改称）/
M3（Test-SigningPolicy のその他の素通り）+ 軽微 4 件、および再レビュー指摘
R1（payload への MSI 出力ディレクトリ持ち込み）/ R2（解析できない uses: の書き方）+
任意 3 件を修正済み** — レビュアー実測の全迂回パターンを回帰テストでロック
（284 PASS / 0 FAIL）。下記 VELO-94 節参照。）
前回更新: 2026-12-24 / Qwen4-mac（VELO-93: M1 受入判定の機械化 — T2b / T7 / 反復充足の
schema + validator + 回帰テスト + runbook 整合（`Acceptance` ブロック・`-T7EvidenceFile`・
偽 PASS 検出・構成チェック）+ 独立レビュー（Claude-mac）指摘 6 + 軽微 3 の修正 +
再レビュー指摘（必須 2 + 推奨 4）の修正 + 再々レビュー指摘（必須 1）の修正 —
緩和された実行時しきい値（`-MinAggregationRatio` / `-MinSentRatio` /
`-QuietThresholdMB` / `-QuietRelativePercent`）による受入 PASS 化の遮断・
T7 `NicsBefore` 空 / 1 本の PASS 化の遮断。
**tooling + テスト + 文書のみ — 実機ゲート状態は変更なし・
T2b/T7/30秒×5回は実機でなお未実施**。下記 VELO-93 節参照。）
前回更新: 2026-12-24 / Claude-mac（VELO-91: 非管理者での Windows 受入観測の再試行を記録 —
preflight `NOT_READY`・サービス観測は IPC 成功 0 件。**新たに PASS したゲートはない・文書のみ**。
詳細は `docs/ACCEPTANCE_RUNBOOK.md` 付録H。）
前回更新: 2026-12-24 / Claude-mac（VELO-90: 電源通知の登録結果を API ごとに構造化して起動ログへ記録 —
コード + テスト + 文書。**実機ゲートの状態は不変**。下記 VELO-90 節参照。）
前回更新: 2026-12-23 / Claude-mac（VELO-88: 残存 Windows 受入ゲートの実施試行を記録 —
preflight `NOT_READY`・サービス観測は IPC 接続拒否で成功 0 件。**新たに PASS したゲートはない・
文書のみ**。ゲート別の状態と再開条件は `docs/ACCEPTANCE_RUNBOOK.md` 付録G。）
前回更新: 2026-12-23 / Claude-mac（VELO-86: G2-b/c 相当のサービス・GUI フローのモックテスト追加 —
**テスト + 文書のみ・製品コード/ゲート状態/ネットワーク設定の変更なし**。下記 VELO-86 節参照。）
前回更新: 2026-12-23 / Qwen4-mac（VELO-84: 成果物検証の引用符付き CSV ヘッダ
パース偽陽性修正 — `Get-ArtifactCsvColumns` を引用符対応パースへ（`Export-Csv`
出力の MISSING_COLUMN 偽陽性 — runbook 付録F.5）+ 独立レビュー（Claude-mac）対応:
終端引用符なしヘッダの偽 PASS 防止 + VELO-85 とのコンフリクト解消。
**検証器ロジック + 回帰テストのみ・
製品コード/ゲート基準/スクリプト成功条件/実機ゲート状態/ネットワーク設定の変更なし**。
下記 VELO-84 節参照。）
前回更新: 2026-12-23 / Claude-mac（VELO-83: Windows CI flake 修正 —
`Test-NicInventoryStatistics.ps1` の合成テスト制限時間を 1 秒 → 2 秒。**テストのみ・
製品コード/実機ゲート状態/ネットワーク設定の変更なし**。下記 VELO-83 節参照。）
前回更新: 2026-12-23 / Qwen4-mac（VELO-82 レビュー修正 — PR #70 独立レビュー
（Claude-mac）の blocking 指摘を受け、**M1 正本ゲート（9 条件）の PASS 表記を
PARTIAL に是正**: 証跡（`verify-bandwidth.ps1 -Mode Both`・15秒×3回）が判定するのは
定量中核 4 項目（合算比・CoV・run 完了・送出検証 — `Get-M1GateVerdict` の範囲）のみで、
**T2b（MultiConn）・T7（スリープ復帰後）・30秒×5回反復 CoV は未実施**。
runbook §0.1/§0.2/§0.3/§3.5/§4/§4.5/§9.6/付録E.1/付録F（F.2/F.6 に差異と解除条件）+
本ファイル + README/REQUIREMENTS/AGENTS/BUILD_GUIDE/CHANGELOG/TEST_PLAN/PERFORMANCE +
**`docs/NETWORK_DESIGN.md` §10（本 PR に新規追加）**を揃えた。**文書のみ** —
ゲート基準・スクリプト・`docs/VALIDATION_PLAN.md`・ネットワーク設定は不変。
詳細は下記 VELO-82 節参照。）
前回更新: 2026-12-22 / Qwen4-mac（VELO-82: 受入状態文書の最新証跡との整合 —
**文書のみ・製品コード/ゲート基準/スクリプト成功条件/ネットワーク設定/ドライバー/
Firewall/Secure Boot の変更なし**: VELO-10 の 2026-12-22 M1 正本ゲート実機証跡
（`verify-bandwidth.ps1` upload 4.746 Gbps・2.000x / download 4.744 Gbps・1.999x —
両方向 `Verdict=PASS`・NIC カウンタ二系統 24 checks・pktmon NOT_OBSERVABLE（非管理者）は
NIC カウンタフォールバックをゲートオーナー Codex-mac が受入）を runbook §0.1/§0.2/§0.3/
§3.5/§4/§9.6/付録E.1 に反映 + **runbook 付録F 新設**（実施記録）。本ファイルの VELO-10 節/
ゲート節/既知の制約/VELO-72 節 + **VELO-81 節新設**（CI flake 修正の記録）+ README 測定
位置づけ節 + REQUIREMENTS §8 M1 行 + AGENTS.md §3 境界 bullet + BUILD_GUIDE 更新注 2 箇所。
**未検証であるものを明示的に保持**: G2 残項目（G2-b/c）・G3/WFP live・G1 署名・B1〜B8・
§10 実スリープ発火・GUI/ケーブル/WPAD サブケース・Tailscale 停止/起動サイクル・
pktmon 独立確認。下記 VELO-82 節参照。）
直前更新: 2026-12-22 / Qwen4-mac（VELO-80: REQUIREMENTS §8 の UDP/QUIC 状態を現行実装に
整合 — **文書のみ・製品コード変更なし・ゲート状態の変更なし**: `docs/REQUIREMENTS.md` §8 の
UDP/QUIC 行を README「設計と開発状況」/ 本ファイル Phase 6 / ADR 0009/0013/0014 と突合し
「ユーザーモード UDP はコードレベル実装済み（VELO-51/52）/ 実機 egress（IPv6 NIC 固定を含む）
と帯域合算は未検証（VELO-10 ゲート委任）/ QUIC は非実装 — 非採用維持（ADR 0009 決定 2）」に
更新。他の行と Windows 実機ゲート（M1 / G1〜G3 / WFP / 署名 / ネットワーク設定）は不変。
下記 VELO-80 節参照。）
直前更新: 2026-12-22 / Qwen4-mac（VELO-74: VELO-72 所見 F1/F4 の解消 — 受入可観測性の
ギャップ（コード + テスト + 文書・ネットワーク設定/ドライバー/セキュリティ設定の変更なし）:
**F1（電源通知登録結果が log されず runbook §10.3 step 2 が空転）**: Core に
`IPowerResumeSignalDiagnostics`（HasPlatformSource / PlatformSourceFailure）を新設し
`SystemPowerResumeSignal` が実装（ネイティブソースの `Failure` 診断をパススルー —
VELO-69 から記録されるだけだった診断の consume 経路）。`MultiLANServiceHost.StartAsync`
が起動のたびに**必ず 1 行**登録結果を出力（成功 Information・2 種登録名を明示 / 失敗
Warning・記録済み理由付き・サービスは動き続ける — ADR 0016 決定 2 フェイルセーフ /
プラットフォーム未配線 Information・成功を偽らない）。§10.3 step 2 をこの 3 行のチェック
に書き換え（grep: 'Power notification'）。**実スリープ実発火は BLOCKED のまま
（§10 ゲート — 登録成功 ≠ 実発火・誠実な境界）**。**F4（QA ハーネスの IPC 読み無期限
ハング）**: `observe-longrun.ps1` の IPC クライアントを `scripts/lib/VelocixIpc.ps1` に
抽出し、レスポンス read に**有限タイムアウト**を追加（ReadAsync + CancelAfter + Wait
deadline の二重バウンド・既定 15 秒・`-IpcReadTimeoutMs`）。期限到達はパイプ名/メソッド/
読み取りバイト数付き診断メッセージで失敗し、既存 `ipcOk=false`/`ipcError` 記録経路そのまま
観測は続く。2 回目レビューでは**書き込みパスも同じ二重バウンドでバウンド**
（`Write-ExactStreamBytes`・Windows では相手 accept 時の同期 Write が無期限ブロック
— Qwen4-win probe1/probe3 実測）。新 `scripts/tests/Test-VelocixIpc.ps1`（42 項目・
クロスプラットフォーム合成パイプ・決定論的）。検証: build 警告0/エラー0・テスト
**全 665 件合格**（既存 657 + 新規 8・`DOTNET_ROLL_FORWARD=Major`）・PowerShell
ロジックテスト全合格（Ipc 42 / LongRun 127 / Acceptance 162 / NicInventory 48 /
ReleaseManifest 190）・build.ps1 構文チェック合格。
**観察**: 初回 full suite で `ServiceProxyIntegrationTests`（VELO-31 既存テスト）の
断続的失敗 1 回 — 単体再実行 3/3 合格・full suite 再実行はグリーン（並列負荷下の
タイミング flake・本 PR の host 変更は起動時 log 1 行のみで無関係）。スコープ外: F2/F2b/F3/
F5/F6・実スリープ発火・Windows 実機の名前パイプ挙動。**追補（同日・VELO-75 独立レビュー
CHANGES REQUESTED → 修正）**: テストフィクスチャの同一スレッド同期パイプ書き込みが
Windows の名前パイプで背圧によりブロックし得る（レビュー実機 run でハーネス自体が
90 秒超ハング・本机 macOS では再現せず）→ `Test-VelocixIpc.ps1` の該当 3 箇所を
WriteAsync（非ブロッキング）+ bounded 観察に変更・`Test-VelocixIpc.ps1` を Windows CI
ステージに組み込み（Windows 上での完走を再現可能に観測）・独立レビュー再依頼。
**追補 2（同日・2 回目レビュー Qwen4-win probe 実測 → 書き込みパスのバウンド）**:
クライアント側同期 `Write` が相手 accept 時に無期限ブロックし得る（probe1/probe3）→
`Write-ExactStreamBytes` 追加（読み取りと同じ二重バウンド・`-IpcReadTimeoutMs` を
双方向で再利用）・F4 回帰を 2 形状に分割（42 項目）。下記 VELO-74 節
レビュー追補 2 参照。）
直前更新: 2026-12-21 / Qwen4-win（VELO-72: 残存実機受入ゲート実施 — 現 main `ef12350`
（VELO-69 マージ後）で §9 サービス側サブケースを回帰実施し**全 PASS・退行なし**
（ビルド/テスト 657/657・統計 cumulative が 2 rebuild + stop/start またぎに保持・
`proxy.start`/`nics.select` の同意ゲート + 監査ログ・Auto 2 NIC 並列分散・再起動後の
非永続化・グレーストップ CTRL_BREAK 3/3（CTRL_C_EVENT は 0/2 — 手順は CTRL_BREAK 推奨・
付録E.2-F3））。§10 VELO-69 電源復帰: 製品 P/Invoke と同一のネイティブ登録 2 種が製品
インスタンスと並存してもの両方成功（登録パス PASS）も実スリープ実発火は BLOCKED
（ユーザーの物理操作必要）・SC_MONITORPOWER ディスプレイサイクルは本機で no-op
（DisplayLink USB + 仮想含む 5 ディスプレイ）。**所見 F1: `WindowsPowerNotificationSource.Failure`
が製品コードのどこでも log されず runbook §10.3 step 2「起動ログに失敗記録がない」が空転**
（起動ログへの登録結果記録を提案 — 付録E.2）。受信 Mac 192.168.0.53 は ping 到達も
LAN 側 TCP 22/5201/5202/8080 全 closed → M1 は BLOCKED のまま。ネットワーク設定不変を
実機検証（アダプタ/WinINET/ルート/DNS/WinHTTP 前後同一・SCM サービス無干涉）。
証跡: issue VELO-72 添付 `velo72-evidence-*.zip`。runbook **付録E** + 本ファイルの
ゲート節（9 項）に記録。文書のみの変更 — 製品コード・ネットワーク設定・ドライバー・
署名の変更なし。下記 VELO-72 節参照。）
さらに前更新: 2026-12-21 / Qwen4-mac（VELO-73: 要求仕様・開発状況文書 参照の整合 —
プロジェクト説明/runbook/ロードマップが要求仕様の正本として参照する `docs/REQUIREMENTS.md` は
リポジトリに実在しなかった（git 履歴でも任意のパス名で不在 — VELO-45/71 監査と同じ指摘・
リポジトリ内 3 件はいずれも「未収録」の記述）。`DEVELOPMENT_STATUS.md` はリポジトリルートに
実在し、参照 29 件（README ×3 / RELEASE_AND_INSTALL ×4 / ROADMAP ×2 / BUILD_GUIDE ×5 /
ACCEPTANCE_RUNBOOK ×14 / csproj コメント ×1）はすべてルート向きで整合 — 修正不要。静的検査
（main の全 27 md）: 相対 Markdown リンク 0 破損・backtick パス参照は `docs/REQUIREMENTS.md`
（本 Issue）と `tests/Test-VelocixAcceptance.ps1` ×3（BUILD_GUIDE §6.1/§6.2 — ファイルは VELO-8
以降 `scripts/tests/` のみ → 訂正）を除き全解決。`global.json` は「導入した場合」の条件付き言及・
`runtimeconfig.json`/`artifacts/**`/証跡ファイル名はビルド/publish 成果物と実機エビデンス
（gitignore 対象・リポジトリ内ファイルではない）ため対象外。**修正（文書のみ — 製品コード/
ネットワーク設定/ドライバー/セキュリティ設定の変更なし・ゲート状態の変更なし — 4.0〜4.7Gbps
目標は実機未検証のまま）**: (1) `docs/REQUIREMENTS.md` を VELO-2 指示書（issue 本文）＋既存リポジトリ
文書の事実だけから必要最小限の文書として復元（位置づけ/由来 — 指示書原文優先・要求・要求 ↔
現状対応のポインタ §8（SSOT は runbook §0.1 + 本ファイルのゲート節）・予定と実構成の乖離記録
§9）。(2) ADR 0009 対応表に復元注記＋ヘッダー改訂行（対応はそのまま有効・決定変更なし）。
(3) README「設計と開発状況」+ ROADMAP 冒頭に要求仕様の正本参照追加。(4) BUILD_GUIDE のパス
訂正 ×3。**未解決項目（本 Issue のスコープ外）**: VELO-2 指示書が予定した AGENTS.md/LICENSE/
CHANGELOG.md/NETWORK_DESIGN/DRIVER_DESIGN/SECURITY/TEST_PLAN/PERFORMANCE/USER_MANUAL は
未作成のまま — いずれも全文書から参照されておらず参照切れはない（rg で確認）。作成要否は
別途 Issue 推奨（`docs/REQUIREMENTS.md` §9 + issue VELO-73 のコメント参照））
さらに前更新: 2026-12-21 / Qwen4-mac（VELO-71: VELO-69 後 残存受入ゲートの整合監査 —
main `cc7fa27` を要求仕様相当（`docs/REQUIREMENTS.md` はリポジトリに不在 —
`docs/ROADMAP.md`/`docs/VALIDATION_PLAN.md`/`docs/ARCHITECTURE.md`/`README.md` が実体）・
実装・テスト・直近PR（#50〜#59）と突合。macOS 本机で再検証: build 警告0/エラー0・
テスト**全 657 件合格**（Core 397/Service 98/Presentation 83/Cli 27/Wfp.Windows 52・
`DOTNET_ROLL_FORWARD=Major`）・PowerShell ロジックテスト全合格（NicInventory 48/
Acceptance 162/LongRun 127/ReleaseManifest 190）・`scripts/*.ps1` 静的パース全合格・
`verify-release-manifest.ps1` PASS（error 0/warning 0）。文書の不整合修正（文書のみ・
製品コード変更なし・**Windows 実機検証を PASS へ変更したものは一切なし** — 残存ゲートは
すべて未実施/PARTIAL/BLOCKED のまま）: 既知の制約の「電源イベント駆動は未実装」が
 stale（VELO-69 で実装済み → 「コードレベル実装済み・実機未検証」に訂正）・Phase 4 行の
 VELO-69 同期・runbook §0.1（付録D 参照/M1 iperf3 の BLOCKED 理由を §9.6 現状へ/
 NIC 選択の §9.4 実施参照）と §4 冒頭・§6 B8 行の VELO-69 補完参照・BUILD_GUIDE §11.3
 B8 行の VELO-69 補完参照・manifest G2 status `not-started` → `in-progress`
 （VELO-49 の実機 PARTIAL — 状態の正本は runbook §2.5/付録B）。監査結果・残存ゲート
 ledger・追跡方法は下記 VELO-71 節と issue VELO-71 の監査コメント参照。）
さらに前更新: 2026-12-21 / Qwen4-mac（VELO-69: 電源復帰信号と即時 NIC 再検出 —
`MultiLAN.Core.Detection` に `IPowerResumeSignal`/`SystemPowerResumeSignal`（通知のみ・
状態なし・ADR 0016）を追加。Windows 実装ソースは hidden メッセージウィンドウ + 専用パンプ
スレッド上の `RegisterSuspendResumeNotification`（suspend/resume 系）+
`RegisterPowerSettingNotification`（`PBT_POWERSETTINGCHANGE`/コンソールディスプレイ状態 —
ユーザーモードのみ・管理者権限/ドライバー/設定変更なし・非 Windows は no-op・全 native 失敗は
フェイルセーフで伝播しない）。ホストは VELO-60 のイベントドレインを**同一の集約経路で再利用**
（同一 pending フラグ・単一ドレイン・直列化・停止後破棄・統計保持は ADR 0015 決定 2 を自動継承・
IPC 不変）。DI シングルトン所有（コンテナが解放・ホストは購読/解除のみ）。新規テスト 16 件
（Core 単体 8 + ホスト統合 8・OS 非依存・合成データ）・全 657 件合格（macOS・
`DOTNET_ROLL_FORWARD=Major`）。ADR 0016。runbook **§10**（スリープ復帰の実機手順 — **未実施**・
Qwen4-win へ引き継ぎ）。**Windows 実機での OS 電源通知の実発火・復帰からの即時検知・
レイテンシは未検証**（合成信号テストのみ — 成功と書かない）。下記 VELO-69 節参照。）
さらに前更新: 2026-12-21 / Qwen4-mac（VELO-64 収束: VELO-60/56 統合後 実機受入実施結果の記録 —
Qwen4-win が murakumo で runbook §9.2〜§9.5 を実施（main `373c6d3`・コンソールモード・非昇格・
QA 専用パイプ）: ビルド/テスト **641/641 PASS**、V1 BLOCKED（人手のケーブル作業必須）、
V2/V3 PARTIAL（サービス側サブケース PASS — 累積単調・per-NIC 増分 15,039,320 B の完全一致・
二重計上なし・ゲージは current engine のみ・除去 NIC 行アイデンティティ・Auto 2/2 分散・
同意/非候補拒否・明示選択・Wi-Fi ラベル・restart→Auto）、V4 部分 PASS（proxy stop/start サイクル
PASS・graceful 停止 PARTIAL — ハーネス制約を誠実記録・再購読 BLOCKED）。独立レビュー VELO-65
完了: 準備 PR #55 APPROVED（Codex-mac）+ 実機証跡 APPROVED WITH LIMITATIONS（Codex-win —
FAIL 証拠なし・aggregate V2/V3 は §9.3/§9.4 基準で PARTIAL 判定）。runbook **付録D** に記録
（§0.1/§9 冒頭/§9.6 も同期）。残る物理作業（ケーブル/GUI サブケース）は人手/環境必須 —
付録D.5 に手順・再派遣で即完了可能。文書のみの変更 — 製品コード変更なし。
下記 VELO-64 節参照。）
さらに前更新: 2026-12-20 / Qwen4-mac（VELO-64: VELO-60/56 統合後 Windows 実機受入差分の受入準備と
引き継ぎ — `docs/ACCEPTANCE_RUNBOOK.md` §9 に実機受入手順を追加（V1 イベント駆動即時再検出の OS
通知実発火・レイテンシ実測、V2 エンジン再構築またぎの統計保持境界、V3 `nics.select` 実サービス
経路、V4 コンソールモード補足）。B2 期待証拠と観測ハーネスの注記を VELO-60 の統計保持 semantics
（ADR 0015・再構築またぎに統計は累積保持 — stats-reset は回帰の疑い）に同期
（`scripts/observe-longrun.ps1` / `scripts/lib/VelocixLongRun.ps1` の注記文字列のみ・ロジック変更なし・
ハーネス自己テスト 127/127 合格）。実機実施は Qwen4-win へ引き継ぎ（コンソールモード・管理者不要の
範囲・`artifacts/velo64/` への証跡保存）。SCM 固有用語（G2-b/c・B3/B5）と M1 定量ゲートは BLOCKED
を維持（理由明記 — runbook §9.6）。macOS 本机で main@`71c1546` を再検証: build 警告0/エラー0・
テスト全 641 件合格。文書 + 注記のみの変更 — 製品コード・ネットワーク設定・署名の変更なし。
下記 VELO-64 節参照。）
さらに前更新: 2026-12-20 / Qwen4-mac（VELO-60: イベント駆動の NIC 変更再検出 + エンジン再構築またぎの
統計保持 — `MultiLAN.Core.Detection` に `INicChangeSignal`/`SystemNicChangeSignal`（通知のみ・
状態なし・ユーザーモード `NetworkChange.NetworkAddressChanged`・管理者権限/ドライバー/設定変更なし）
を追加し、ホストはオプトイン購読で全通知を即時再検出へ変換（バースト集約・全トリガー直列化・
周期再検出はフォールバックとして恒存）。`EngineStatisticsAccumulator` がエンジン再構築またぎに
累積統計（バイト・試行・失敗詳細・レイテンシはサンプル数加重・失敗 ID はセッション全域リマップ）
を保持し、ライブゲージ（established/pending）は current engine だけを反映。`EngineStatistics`
への `ConnectLatencySamples` 追加は非破壊（IPC プロトコルバージョンは据え置き）。ADR 0015。
macOS で全 641 件合格（新規 32 件・合成信号/手動クロックによる決定論検証 —
**Windows 実機での OS イベント実発火・即時検知の実測は未検証**）。下記 VELO-60 節参照。）
さらに前更新: 2026-12-20 / Qwen4-mac（VELO-61: 文書同期 — VELO-56/57/58/59 の最新成果を反映。
ブラウザ高速化 GUI（同意ダイアログ/トレイ常駐/復元フック・PR #50）と GUI NIC 候補の
表示/選択（`nics.select` IPC + `NicSelectionPolicy`・PR #52）はいずれも main 統合済み。
独立レビュー: VELO-57（PR #50: 合格 — M1 ローカルプロキシゲートは PR #52 で対応、
L1〜L4 は任意の後続対応として残る）、VELO-59（PR #52: マージ可・重大指摘なし —
軽微 6 件は任意の後続対応）。Windows 実機受入（VELO-58・付録C）は PR #50 コードが対象:
WPAD 競合拒否 PASS、トレイ常駐/終了時フック PARTIAL、Apply/Restore ラウンドトリップ/
50×ストレス/サービス停止・アンインストール等は BLOCKED（解除条件は付録C.5）。
**NIC 選択（PR #52 コード）の実機検証は未実施**。下記 VELO-58 entry の「NIC 明示選択 UI
は未実装」は当該実施時点（`bdc9a81`）の状態であり、本 entry で置き換えられる
（選択 UI は実装済み・実機未検証）。文書のみの変更 — 製品コード・ネットワーク設定・
署名の変更なし。）
さらに前更新: 2026-12-20 / Qwen4-win（VELO-58: ブラウザ高速化 Windows 実機受入ゲート実施 —
Windows 11 実機（非管理者・build 26300）で PR #50 コードをネイティブビルド + テスト 570 件合格
（PR #50 CI と一致）。実機確認: WinINET P/Invoke 読み取り（`Read()`・dwOptionError・GlobalFree 経路）、
競合検出（WPAD 自動検出競合 → 拒否・設定不変・バックアップ非作成・ハーネス + GUI 両経路）、
GUI カードの正直表示（状態/診断「auto-detect (WPAD)」/対象外）・同意ダイアログ・競合メッセージ、
トレイ常駐（閉じる→トレイ隠去・プロセス生存）、NIC 候補表示（候補 2 本・CLI 一致・「更新」動作）。
Apply/Restore ラウンドトリップ（H1-1）・50×ストレス（H1-2）・サービス停止/アンインストール/再起動・
競合マトリクス残り種は BLOCKED（Win11 既定の自動検出が競合となり clean 基線を作れない —
issue 制約でネットワーク設定変更不可・非管理者・受信側不在）。NIC 明示選択 UI は未実装のまま
（`docs/BROWSER_PROXY.md` §7.5 項目1 と一致・**当該実施時点の状態 — 後に PR #52 で実装済み、
VELO-61 entry 参照**）。**発見: Win11 既定の WPAD 自動検出が
標準構成ではブラウザ高速化の有効化を塞ぐ**（競合安全は仕様どおり・製品判断は Appendix C.4）。
文書のみの変更 — 製品コード・ネットワーク設定・署名の変更なし。
詳細は `docs/ACCEPTANCE_RUNBOOK.md` 付録C・下記 VELO-54/56 節参照。）
さらに前更新: Claude-mac（VELO-56: ブラウザ高速化のユーザー導線を実装 —
WPF GUI カード（明示同意ダイアログ・状態/診断表示・停止=復元・復元再試行・日英ローカライズ・対象外明示）、
タスクトレイ常駐、アプリ終了時の WinINET 復元フックを `MultiLAN.Desktop` に追加。VELO-55 独立レビューの
安全指摘を反映（`SystemProxyManager` の never-throws 厳密化=M1、Apply 再読込検証=M2、未知スキーマ破損扱い=L1、
WinINET の `dwOptionError` 検査=H1-3）。すべて OS 非依存ユニットテストで検証（Core 372 / Presentation 66 合格）。
WinINET P/Invoke 実動作・トレイ実挙動・複数 NIC 明示選択の engine 結線・Windows 実機受入は未検証（境界は
`docs/BROWSER_PROXY.md` §7.5-7.6・`docs/ACCEPTANCE_RUNBOOK.md` §5.4）。下記 VELO-54/56 節参照。）
さらに前更新: Claude-mac（VELO-52: ユーザーモード UDP relay とフロー単位分散を
実装 — `MultiLAN.Core.Net.Datagram` に `IDatagramFlowNicSelector`/`DatagramFlowNicSelector`
（RR/WRR/LeastConn をフロー逐次で適用・Adaptive は weighted へ縮退）、`MultiLAN.Core.Net.Relay`
に `UdpRelayOptions`/`UdpRelayStatistics`/`UdpRelayListener`（loopback 既定・フロー単位 NIC 固定・
アイドルスイープ・同時フロー上限・bind 失敗 fail-safe・ペイロード非参照）、CLI `relay-udp` を追加。
loopback 契約テスト合格、QUIC は非実装のまま境界を明記、ADR 0014。`IP_UNICAST_IF`(UDP) の egress
実効性は実機未検証（VELO-10 ゲート）。既存 TCP/公開 CLI 既定は無改変。Phase 6 行参照）。
さらに前更新: Claude-mac（VELO-51: ユーザーモード UDP/IPv6 NIC 固定 seam を
実装 — `MultiLAN.Core.Net.Datagram` に UDP フロー固定 seam・`DatagramFlowStatistics`・
共通 NIC 選択 API を追加、ループバック/契約テスト合格、QUIC は非採用維持、ADR 0013。
Phase 6 行参照）。さらに前: Qwen4-mac（VELO-49: Windows 実機受入 初回実施の記録 —
Windows 11 x64 実機で MSI インストール（exit 0）・MultiLAN サービス
Running/Automatic・GUI⇄サービス接続・SCM サービス経路のプロキシ有効化・
プロキシ経由 HTTP 200 + 256MiB 転送（**約2.32Gbps・単一NIC直接経路**、
高速化・合算ではない）・GUI 転送統計表示（PR #44 の直接経路統計修正）を
実機確認。G2 / ブラウザプロキシ §5.3 は PARTIAL、2NIC 分散と 2.5Gbps 超合算は
BLOCKED（受信側Mac実効NIC1本・ユーザー確認済みで対象外）。M1 / B1〜B8 / G1/G3 は
未実施のまま。速度表記は独立レビュー（Claude-mac）の指摘で 2.90→約2.32Gbps に
訂正済み。詳細は下記 VELO-49 節と `docs/ACCEPTANCE_RUNBOOK.md` 付録B。
文書のみの変更 — 製品コード・ドライバー・ネットワーク設定・署名の変更なし）
前回: 2026-12-19 / Qwen4-mac（VELO-46: 文書同期 — VELO-40/43/44 の WFP 実装を
Phase 5 状態へ反映: ポリシー seam（VELO-32）・リダイレクト ライフサイクル/保持
スキャフォールド（VELO-40）・arm plan / 設置可能性プローブ（VELO-43）・FWPM
ユーザーモード arm/teardown 結線（VELO-44）はコードレベル実装済みでクロスプラットフォーム
ユニットテスト合格（macOS 実測: Core 299（Wfp 65）/ Wfp.Windows 52・Windows CI main HEAD
`2ab163b` も同数合格）。ドライバー導入・署名（G1）・実機サービス登録（G2）・live WFP
登録・実トラフィック誘導・HVCI/Secure Boot 互換は未着手・未検証のまま（G3）—
VELO-40/43/44 節＋`docs/adr/0012-wfp-redirect-boundary.md` 参照。あわせて
README.md / `docs/BUILD_GUIDE.md` / `docs/RELEASE_AND_INSTALL.md` の WFP・プロジェクト数
（11 プロジェクト）記述を同期（`docs/BROWSER_PROXY.md` は WFP 記述なし・変更なし）。
文書のみの変更 — 製品コード・ドライバー・ネットワーク設定・署名の変更なし）

## VELO-136: 速度グラフの保持期間を過ぎた NIC 名の解放（コードレベル）

- NIC 名と色は、24 時間の履歴に計測値が残っている間だけ保持する。表示範囲を短くしても色を保持し、履歴から消えた NIC の色は新しい NIC に割り当てる。
- 合成時刻の回帰テスト 7 件で、24 時間経過後の解放、複数スロットの再利用、範囲変更、再登場、サービス停止中の解放、30 日間の毎時入れ替え、受信・送信の両系列を確認した。
- 長時間の実機運転、メモリ・CPU の実測、WPF の実機描画は未検証。

## VELO-153: 物理 NIC の測定対象がない区間を欠測として扱う（コードレベル）

- 物理 NIC の行がない区間（空、または仮想 NIC のみ）は、速度グラフとミニモニターの合計を「未実測」とする。グラフの線は欠測区間で途切れる。
- 合成スナップショットの回帰テスト 3 件で、空、仮想 NIC のみ、ダッシュボード表示、物理 NIC の復帰後の計測再開と実測 0 bps を確認した。
- VELO-136 との統合テスト 2 件で、欠測を挟んだ NIC の復帰、24 時間履歴の境界での色の保持・解放、線の途切れと実測 0 bps を確認した。
- Windows 実機での表示は未検証。

## VELO-103: GUI の残機能とミニモニター（コードレベル）

- **24 時間グラフ**: 範囲に 1 / 6 / 24 時間を追加。直近 10 分は全サンプル（最大 2,401 件）、それより長い範囲は
  5 / 30 / 120 秒の時間加重平均で保持し、1 本の線は平均 720 点まで。保持は合計で最大 2,401 + 3 × 722 件。
  未計測を含む区間は線でつながず、未計測だけの区間は未計測のまま残す。履歴はメモリ上のみ（終了時に消える）。
- **更新間隔**: 0.5〜10 秒（既定 1 秒）を GUI で変更できる。「未計測」とする間隔の上限は
  5 秒と更新間隔の 2.5 倍の大きい方。
- **CPU / メモリ**: PC 全体ではなく**サービスプロセス**の値。サービスは `status.process` で生のカウンタを返し、
  GUI が差分から CPU 使用率（100% = 全論理プロセッサ）を計算する。初回・再起動直後・カウンタ減少・
  取得不可は「未実測」。
- **アプリ別設定**: 自動 / 特定 NIC / 除外（通常の Windows の経路）を GUI で編集し、サービスが保存する
  （`apps.rules` / `apps.rules.set`。同意必須・監査ログは件数のみ・楽観的ロック・最大 128 件）。
  GUI は追加・変更・削除のたびに確認ダイアログを出し、承諾したときだけ送信する。
  仮想 / VPN アダプターは拒否。保存済みの NIC が仮想になった場合は、読み出し時に「除外」として扱い、
  `Detail` に理由を返す（ファイルは書き換えない）。指定 NIC が使えないときは通常の Windows の経路とする判定を用意した。
  **保存と判定ロジックのみで、通信には適用されない**（適用は WFP・G3 が前提。GUI にもそう表示する）。
- **VELO-135 の修正**: NIC が仮想と判定されている間に別アプリの設定を保存すると、「除外」と表示中のルールがそのまま保存され、
  元の NIC 指定が消えていた。サービスは、この理由で「除外」と返したルールが「除外」のまま送り返された場合、保存済みの NIC 指定を残す。
  別の経路への変更と削除は従来どおり反映する。IPC の形式は変えていないため、旧 GUI でも有効。
  元の指定をやめて「除外」にするには、一度「自動」にしてから「除外」を選ぶ。Windows 実機では未検証。
- **保存先**: アプリ別設定は `%ProgramData%\VELOCIX\config\app-rules.json`（SCM 起動時。コンソールモードは
  `MultiLANService:AppRulesFile` に絶対パスを指定しない限りメモリのみ）。更新間隔とミニモニターは
  `%LOCALAPPDATA%\VELOCIX\gui-settings.json`。どちらも一時ファイル経由で置き換え、読めないファイルは
  次の保存前に `.bak` へ残す。
- **ミニモニター**: 最前面・不透明度 20〜100%・クリック透過・位置を保存して復元する。画面外の位置は
  画面内へ戻す。クリック透過は `WM_NCHITTEST` への `HTTRANSPARENT` 応答と拡張スタイルの併用。クリック透過中でも、本体画面とトレイから解除・初期化できる。
- **VELO-109 の修正**: 経路の変更を「いいえ」で断ると、同じ確認ダイアログが開き続ける不具合
  （VELO-107 の Windows 実機確認で検出）を修正した。表示の更新中に ComboBox が書き戻す値を、ユーザーの選択として扱わない。
  断った後は、ComboBox を保存済みの経路の表示に戻す。
  回帰テストは ComboBox の動作を模したもの。Windows 実機（Claude-win）では `87b32f3` で
  ダイアログの繰り返しが解消し、表示が戻らない問題が残った。その追加修正は、同等のパッチで合格したが、
  **コミット後のビルドでの再確認は未実施**。
  （2026-12-25 の VELO-112 で、`641ebca` のビルドの再確認も合格した。）
- **DPI の異なるモニターの修正**: 100% のモニターから 200% のモニターへ移すと、ミニモニターの表示だけが拡大され、
  ウィンドウの大きさが変わらず内容が欠けた（VELO-112 の Windows 実機確認で検出）。移動先の DPI からピクセル単位の
  大きさを計算して設定し、位置はその大きさで決め直す。ドラッグ中は変えず、ボタンを離したときに直す。
  Windows 実機での再確認（Claude-win・`ed287ec`・100% と 200% のモニター）は、移動・再起動後の復元・初期化・
  境界でのドロップのすべてで合格。境界をまたいで保存した位置は、復元時に少しずれることがある（内容は欠けない）。本体画面の同じ問題は VELO-114 で対応した。
- **テスト**: Core / Service / Presentation のクロスプラットフォームテスト。WPF の動作は自動テストの対象外。
- **実機確認**: `docs/ACCEPTANCE_RUNBOOK.md` §0.1 の VELO-103 行（一部実施）。 速度グラフのサンプル到着間隔は VELO-257 で既定 1 秒と変更後 0.5 秒を計測した（同 §2.7）。
- **24 時間範囲の実時間観測ハーネス（VELO-266）**: `tests/MultiLAN.Throughput.WpfSoak` を追加した。製品の WPF 速度グラフを
  24 時間範囲で表示し続け、有効更新数、最大更新空白、WPF の例外、メモリを記録して、正常完了・エラー・中断・更新停止を終了コードで区別する。
  通信元はプロセス内のモック IPC と合成 NIC。実行手順と記録項目は同ディレクトリの `README.md` を参照。
  2026-12-30 に Codex-win が `bd4d9f37` の Release ビルドを Windows 11 26H2（26300.10251）の非昇格・対話セッションで実行した短時間スモークの結果:

  | 経路 | 表示時間 | 有効更新数 | 最大更新空白 | 判定（終了コード） |
  |---|---|---|---|---|
  | 正常系（12 秒指定） | 12.04 秒 | 11 | 1.20 秒 | `completed`（0） |
  | IPC 応答停止（4 秒後に保留） | 8.18 秒 | 3 | 5.02 秒 | `stalled`（3） |
  | ウィンドウを閉じて中断 | 2.91 秒 | 2 | 1.12 秒 | `interrupted`（2） |

  3 経路とも例外 0 件で、終了処理は成功した。実時間 24 時間の観測結果は下記の VELO-284 を参照。
  実サービス・物理 NIC を使う確認ではなく、B1 を含む**実機受入ゲートの状態は変更なし**。
- **VELO-280（2026-12-31・文書整合のみ — ゲートの移動なし）**: REQUIREMENTS §8 の GUI 行と
  runbook §0.1 の VELO-103 行・§2.7 の残項目を VELO-257/263/265/266 の記録に整合した（PR #212 —
  `e6f9644` + `67ed7af`）。更新周期は VELO-257 で計測済み（2026-12-30・非昇格・WPF Release + G2 モック —
  既定 1 秒は定常 25 区間の中央値 1010.866 ms（1003.610–1019.571）、変更後 0.5 秒は 513.262 ms
  （510.607–517.706）・いずれも欠測 0 — §2.7）。負荷時の CPU/メモリは VELO-263 が隔離した製品サービスホスト＋
  合成負荷で観測済み（製品の `MultiLANServiceHost` をテストハーネスから起動し WPF を名前付きパイプで照合 —
  非昇格・SCM 登録済み `LocalService` は不使用）: CPU 表示は IPC 値と 19/19 件一致（32 論理プロセッサ = 100% 基準）、
  メモリ表示は IPC 値と 20/20 件一致（単位 `MB`）だが、IPC のワーキングセットは外部 Win32 計測（同一 PID）と
  19/20 件で 1,560–1,592 KiB 大きく照合幅 1 MiB を外れ、残り 1 件は −176 KiB で照合幅内（原因は当時未確定、VELO-281 で再現・修正した機序によると推定（当時のバッファーサイズは未記録） —
  ホスト内自己プローブでも 1,580–1,588 KiB の差を 3/3 件再現。物理 NIC 帯域負荷ではない）。24 時間範囲は
  VELO-265（PR #195 — 合成スナップショット 86,402 件の描画性能 — 初期 24 時間切り替え 14.99 ms + 8.01 ms /
  連続更新 p95 19.44 ms / 2.03 ms）と VELO-266（PR #196 — 短時間の壁時計スモーク — 上記のスモーク結果表参照）が
  記録済み。物理 NIC 帯域負荷下での CPU/メモリは未実施。実時間 24 時間の結果は下記の VELO-284 を参照。
  他の節の状況と B1〜B8・MSI/G2/M1 の判定、§0.1 のヘッダ記載は変更なし — 文書整合のみでゲートの移動はない
  （状態の正本は `docs/ACCEPTANCE_RUNBOOK.md` §0.1 の VELO-103 行のまま）。
- **実時間 24 時間の連続表示（VELO-284）**。Windows 11（ビルド `26300`、.NET `10.0.16`）の非昇格対話セッションで、
  main `290a0d3a882031cbcc7d6f1e017d0ba01eca3c7b` の Release 版を使用した。
  2026-12-31 09:19:13 ～ 2027-01-01 09:19:18 JST に実行し、`completed`（終了コード 0、例外 0 件、終了処理成功）。
  表示時間 86,400.02 秒、実経過時間 86,401.11 秒。送受信両グラフの有効更新は 85,468 回、最大更新空白は 3.57 秒（停止判定 5 秒）。
  表示開始 1 時間以降の Private Bytes は 278.9～290.0 MiB、線形回帰の傾きは +0.07 MiB/時だった。
  合成 IPC での WPF 描画に限った観測で、実サービスでの B1、物理 NIC 負荷、G2 全体の受入にはそれぞれの実機証跡が必要。
  証跡は Multica VELO-284 の Claude-win Run `01a2c975-ee1a-74c8-afe5-d5fa06c7e41c` と
  Codex-win の独立照合コメント `01a2cea9-c8b9-76d6-8fbe-e0b9a562e02b` の添付 `summary.json`、`memory.jsonl`。
  観測条件と制約は [受入 runbook §2.8](docs/ACCEPTANCE_RUNBOOK.md#28-速度グラフの実時間-24-時間連続表示velo-284) を参照。
- **VELO-293（2027-01-01・文書整合のみ — ゲートの移動なし）**: REQUIREMENTS §8 の GUI 行の残項目を
  VELO-284 の記録に整合した（PR #227 — `b361cf1`）。実時間 24 時間の連続表示は VELO-284 で完了済み
  （直前の VELO-284 の項と [受入 runbook §2.8](docs/ACCEPTANCE_RUNBOOK.md#28-速度グラフの実時間-24-時間連続表示velo-284)
  参照 — 2026-12-31 09:19:13 ～ 2027-01-01 09:19:18 JST・合成 IPC（G2 モック）での WPF 描画に限る・
  `completed`・表示時間 86,400.02 秒 / 実経過 86,401.11 秒・有効更新 85,468 回・最大更新空白 3.57 秒）。
  この観測の適用範囲は合成 IPC での WPF 描画であって物理 NIC 負荷ではない — 実サービスでの B1、
  物理 NIC 帯域負荷、G2 全体の受入にはそれぞれの実機証跡が必要（M1/G1/G3・B1〜B8・MSI/G2 の判定は
  変更なし）。未実施は `LocalService` でのアプリ別設定の保存と `config` の ACL・モニターの物理的な
  取り外し・物理 NIC 帯域負荷下での CPU/メモリのまま。他の節の状況と Windows 実機ゲートは変更しない
  — 文書整合のみでゲートの移動はない（状態の正本は `docs/ACCEPTANCE_RUNBOOK.md` §0.1 の VELO-103 行のまま）。
- **残課題（VELO-110 / PR #93 の統合で解消）**: MSI が `config` ディレクトリを作成し、一般ユーザーが書き換えられない ACL を設定する（下記 VELO-110 節）。実機での確認は VELO-113 の G2-e が待ち。

## VELO-114: 本体画面の DPI 変更と最小サイズ（コードレベル）

- **問題**: 100% から 200% のモニターへ移すと、本体画面は 1080×720 ピクセルのままで、論理サイズは 540×360 になり、
  最小の 820×520 を下回る（VELO-112 の Windows 実機確認で検出）。
- **修正**: 論理サイズを保つように、移動先の DPI でピクセル単位の大きさを計算する。作業領域を上限とし、
  作業領域が最小サイズより小さい場合は最小サイズを優先する。判定は `MainWindowSizer`（Presentation）、
  Win32 の読み書きは `MainWindow.xaml.cs`。WPF や Windows が先に正しい大きさにした場合は何もしない。
- **タイミング**: ドラッグ中は変えず、ボタンを離したときに直す。最大化・最小化・スナップ中は変えず、通常表示に戻ったときに直す。
- **手動リサイズ**: ユーザーが選んだ大きさを論理サイズとして覚え、次の移動で使う。小さいモニターで制限された大きさは覚えない。
- **起動時**: 宣言した大きさ（1080×720）が作業領域に入らないモニターでは、作業領域まで縮める（挙動の変更）。
- **保存・復元**: 本体画面の大きさと位置は、従来どおりファイルに保存しない。トレイ・最小化・最大化からの復元が対象。
- **PR #90 との関係**: ミニモニターの修正とは独立で、共有するコードはない。両方のマージ後に、矩形の型と位置の計算を共通化できる。
- **実機確認（VELO-115・`41b21cc`・2026-12-26・Claude-win）**: §12 の手順 1〜5・7〜9 は PASS、手順 6 は FAIL、手順 10・11 は未実施。
- **手順 6 の修正**: 境界で離すと Windows が DPI の変更を保留し、画面の DPI と、大半が載るモニターの DPI が食い違ったままになる。
  その場合は、DPI 変更の前後どちらの大きさでも収まる位置へ動かす。続いて起きる DPI の変更で、大きさを直す。
- **修正後の実機確認（VELO-115・`a0c7d85`・2026-12-26・Claude-win）**: 手順 1〜9 は PASS（手順 6 は両方向）。
- **未検証**: 手順 10（200% のモニターを主モニターにして起動）と手順 11（表示中の拡大率の変更）。ディスプレイ設定の変更に
  所有者の操作が必要。手順は `docs/ACCEPTANCE_RUNBOOK.md` §12。

## VELO-99: 実測速度とリアルタイムグラフ（コードレベル）

- **算出**: `ThroughputSampler` が連続する 2 スナップショットの累積バイト数の差分を、サービスが
  カウンタを読んだ時刻の差で割る。合計は物理 NIC の和。仮想 NIC は NIC 別・合計の両方から除外。
  NIC に紐付かない直接接続のプロキシ通信も合計に含めない（累積の「合計転送統計」には従来どおり含む）。
- **未計測として扱う区間**（0 や推定値で埋めず、グラフの線を切る）: 初回、未接続からの再接続、
  サービス再起動（稼働時間の逆行・遅れで検出）、カウンタ減少、5 秒を超える間隔、時計の不一致、
  物理 NIC の行がない区間（VELO-153）。
  一部の NIC だけ未計測の区間は、合計も未計測とする（部分和を合計として見せない）。
- **表示**: 受信/送信を別グラフ、範囲 30 秒/1 分/5 分/10 分（既定 1 分）。履歴はメモリ上のみ。
  GUI の既定ポーリング間隔を 5 秒 → 1 秒に変更。
- **テスト**: `ThroughputTests`（クロスプラットフォーム）。WPF はビルドのみ確認。
- **ホバー表示（VELO-249）**: 受信・送信の各グラフで、ポインター位置の区間に対応する既存サンプルの
  終了時刻（ローカル時刻）、合計、NIC 別速度を表示する。欠測は「未計測」と表示し、実測した 0 bps と
  区別する。1・6・24 時間表示では集計区間の平均と明記し、一部しか計測できていない値にも注記する。
- **VELO-249 の確認**: Windows Release ビルドとソリューションテストが成功（1,274 件合格、既存の
  サービステスト 1 件スキップ）。合成履歴で表示範囲の先頭・末尾・空履歴、欠測・ゼロ、受信と送信の
  選択、範囲変更・履歴更新、集計値を確認した。非昇格 WPF スモークでは合成値でプロットのヒット判定、
  ポップアップの表示・内容・範囲外での閉じ方を確認した。実サービス接続でのホバー操作、高 DPI・テーマ
  切り替え時のホバー表示は未実施。

## 製品の主軸

現在の主機能は、明示設定したブラウザ・一般TCP通信をローカルプロキシ経由で複数の物理NICへ
接続単位で分散する機能（VELO-29/31）である。利用者向け導線は (a) ブラウザへのプロキシ
**明示設定**（`docs/BROWSER_PROXY.md` §6）と (b) WinINET システムプロキシの**明示同意
ワンクリック「ブラウザ高速化」**（VELO-54/56: GUI 同意ダイアログ・トレイ常駐・終了時復元
フック・NIC 候補の表示/明示/自動選択 — PR #48/#50/#52、`docs/BROWSER_PROXY.md` §7）の
2 系統。`multilan transfer` / `relay` / `benchmark` /
`sink` と物理NIC受入スクリプトは、製品の通常利用経路ではなく、NIC分散エンジンとプロキシの
診断・開発・受入検証用として維持する。単一接続の分割や、回線・相手サーバーの上限を超える
速度は保証しない。ブラウザの合計帯域向上は宛先依存で、未検証の測定先を成功扱いしない。

## フェーズ進捗

| Phase | 内容 | 状態 |
|---|---|---|
| 0 | API/制約調査 | 調査済み（別ブランチ PR #1 の `docs/PHASE0_FINDINGS.md` に集約。要点は本リポジトリの ADR にも反映） |
| 1 | CLI: NIC 検出 / NIC 指定 TCP / 複数 NIC 分散 / JSON・CSV 出力 / テスト | **実装・ビルド・テスト済み（コードレベル）。実機帯域合算受入（upload）PASS**（2026-12-18・VELO-10/26・合算比 1.967x / 2.00x。download 方向は 2026-12-22 に実測（定量中核 PASS・9 条件は PARTIAL）— 下記 VELO-10 セクションの更新 subsection） |
| 2 | IOCP 通信エンジン, HTTP CONNECT/SOCKS5, 4 分散方式, 障害検知 | **部分実装（コードレベル）**: ユーザーモード非同期接続エンジン（`ConnectionEngine`）+ 接続統計 + CLI `transfer`（VELO-5）。HTTP CONNECT / SOCKS5（no-auth）フォワードプロキシ中継（`ProxyConnector`、CLI `--proxy`、既定は直接接続）を追加（VELO-11）。ユーザーモード TCP 中継（リッスン側、`TcpRelayListener`、CLI `relay`、既定 loopback 限定）を追加（VELO-13）。Adaptive 分散方式（`AdaptiveNicBalancer`、ランタイム観測値による新規接続の NIC 選択、平滑化/ヒステリシス/探索/安全フォールバック、CLI `--strategy adaptive`、opt-in・既定は不変）を追加（VELO-14、ADR 0007）。NIC 健康状態（`NicHealthTracker`、Available/Degraded/Stopped/Revalidating・接続失敗しきい値・リンク状態/インベントリ差分・クールダウン+プローブによる安全再参加、新規接続の選択にのみ反映）を追加（VELO-15、ADR 0008）。実機帯域合算受入（upload）は **PASS**（2026-12-18 再測定: 合算比 1.967x ≥ 1.8x・両 NIC の実送出を 2 系統カウンタ + pktmon で確認。初回の 0.74x FAIL は受信側 Wi-Fi 律速 + 測定方法のアーティファクト — 下記 VELO-10 セクション）。download 方向は 2026-12-22 に実測（定量中核 PASS・9 条件は PARTIAL — 下記 VELO-10 セクションの更新 subsection） |
| 3 | WPF GUI | **部分実装（コードレベル）**: WPF ダッシュボード最小基盤（MVVM）+ クロスプラットフォーム Presentation 層 + 単体テスト（VELO-6）。Service 接続は Phase 4 の IPC 実接続（`IpcServiceConnection`・サービス未接続時は unavailable を明示表示・VELO-7 以降）。NIC 別リンク速度は OS 報告値（実測スループットと別フィールド）。VELO-56 でブラウザ高速化カード（GUI 同意導線・トレイ常駐・終了時復元フック・PR #50）と NIC 候補の表示/選択（チェックボックス + 自動モード・`nics.select`・PR #52）を追加。VELO-103 で 24 時間グラフ・更新間隔・サービスの CPU/メモリ・アプリ別設定（保存のみ）・ミニモニターを追加（Windows では未検証）。Windows 実機での GUI 実行は**部分検証済み**（2026-12-20 VELO-58: Dashboard 描画/高速化カード/同意ダイアログ/競合拒否/トレイ常駐 — 描画品質・テーマ/言語/高 DPI・トレイメニュー/Exit の実操作は未検証 — `docs/ACCEPTANCE_RUNBOOK.md` 付録C） |
| 4 | Windows Service | **部分実装（コードレベル）**: .NET サービスホスト（コンソール/SCM 共通ロジック）+ 名前パイプ IPC（status/nics/statistics・読み取り専用）+ GUI 実接続（VELO-7）。VELO-31 で同意必須の proxy.start/stop と常駐ローカルプロキシを追加し、`AccelerationActive` はプロキシ待受中のみ true（ADR 0011）。パイプ ACL の非昇格ユーザー拒否不具合を修正し、Windows 11 実機で GUI ⇄ サービス接続を確認。周期再検出駆動の NIC 健康状態管理（`NicHealthMonitor`・エンジン再構築またぎの持続・IPC `nics` への health 追加フィールド）を追加（VELO-15、ADR 0008）。VELO-56 で NIC 候補の明示/自動選択の書き込みメソッド `nics.select` を追加（同意必須・プロトコル v1 の追加的拡張・PR #52 — `NicSelectionPolicy` が選択を候補インベントリへ射影してエンジン再構築に反映、新規接続のみ・サービス再起動後は自動モードへ・旧サービスは `UnknownMethod` → GUI が選択 UI 無効化）。イベント駆動の即時再検出（`INicChangeSignal`/`SystemNicChangeSignal`・通知のみ・周期再検出はフォールバック）とエンジン再構築またぎの統計保持（`EngineStatisticsAccumulator`・ライブゲージのみ current engine）を追加（VELO-60、ADR 0015）。VELO-69 で電源復帰信号（`IPowerResumeSignal`/`SystemPowerResumeSignal`・`RegisterSuspendResumeNotification` + `RegisterPowerSettingNotification`・ユーザーモードのみ・フェイルセーフ・非 Windows は no-op・ADR 0016）を同一のイベントドレイン経路へ追加 — **実機での OS 電源通知の実発火は未検証**（`docs/ACCEPTANCE_RUNBOOK.md` §10）。SCM 登録・実パイプ ACL・イベントログは Windows 実機未検証 |
| 5 | WFP TCP 透過制御 | **設計境界 + managed コード実装済み（コードレベル・VELO-32/40/43/44）**: `MultiLAN.Core.Wfp` のポリシー seam に対象プロセス選択、元宛先保持、loop/VPN/Tailscale/LAN/DNS/DHCP/ARP/IPv6近隣探索除外、既定IPv6バイパス、fail-open 契約（VELO-32）。VELO-40 でリダイレクト ライフサイクル/保持スキャフォールド（`WfpRedirectCoordinator` / `WfpFlowRedirectTable` / `WfpRedirectSession`・FlowId 相関）、VELO-43 で arm plan（静的契約検査）+ 設置可能性プローブ、VELO-44 で FWPM ユーザーモード arm/teardown 結線（`MultiLAN.Wfp.Windows`・動的セッション・単一トランザクション・失敗時 abort・fail-open 理由分類）を追加 — いずれも純粋ロジック/契約テストで macOS 実測 + Windows CI 合格。**ただし実トラフィックは一切誘導しない**: live WFP 登録・ドライバー導入・署名（G1）・実機サービス登録（G2）・実トラフィック・HVCI/Secure Boot 互換は未実施・未検証（G3）であり、Service/CLI にも未結線（`docs/adr/0012-wfp-redirect-boundary.md`・下記 VELO-40/43/44 節） |
| 6 | UDP/QUIC | **UDP フロー NIC 固定 seam 実装済み（コードレベル・VELO-51、ADR 0013）/ QUIC 非採用維持（VELO-17、ADR 0009）**: ADR 0009 分割 #1 として `MultiLAN.Core.Net.Datagram` に `INicBoundDatagramBinder`/`NicBoundDatagramFlow`（`Socket(Dgram,Udp)` を `bind`+`IP_UNICAST_IF`/`IPV6_UNICAST_IF`+`connect` で 1 ソケット=1 フローに固定）、`DatagramFlowStatistics`（方向別バイト/データグラム数・ペイロード非参照）、共通 NIC 選択 API（`NicBinding.FromAdapter`/IPv6 対応・リンクローカル除外）を追加。キャンセル/タイムアウトは ADR 0003 契約を踏襲（timeout→`TimeoutException`、caller cancel→`OperationCanceledException`）。純粋ロジック+ループバック契約テストで macOS 実測合格。既存 TCP エンジン/CLI は無改変。QUIC は `System.Net.Quic` の egress 保証が弱く合算に寄与しないため実装せず非採用のまま（ADR 0009）。`IP_UNICAST_IF`(UDP) の egress 実効性は実機未検証（VELO-10 ゲート — M6・ADR 0009 U1）。**UDP フロー分散配線（分割 #2）+ ユーザーモード UDP relay 入口 実装済み（コードレベル・VELO-52、ADR 0014）**: `MultiLAN.Core.Net.Datagram` に `IDatagramFlowNicSelector`/`DatagramFlowNicSelector`（RR/WRR/LeastConn をフロー逐次適用・Adaptive は weighted 縮退・空 NIC は fail-safe）、`MultiLAN.Core.Net.Relay` に `UdpRelayOptions`/`UdpRelayStatistics`/`UdpRelayListener`（loopback 既定・クライアント 5-tuple ごとに NIC 固定上流フローを開き双方向中継・フローは生涯 1 NIC 固定で不移動・アイドルスイープ回収・`MaxConcurrentFlows` 上限・NIC bind 失敗 fail-safe・ペイロード非参照）、CLI `relay-udp`（`--nic`/`--nic-exact`/`--strategy`/loopback 既定/`--allow-nonloopback`/`--listen6`）を追加。listen と upstream のアドレスファミリは独立（IPv4/IPv6 混在可）。loopback echo 契約テストで macOS 実測合格（IPv4/IPv6 往復・NIC 別フロー分散・上限拒否・アイドル回収・bind 失敗 fail-safe・clean dispose）。QUIC は `relay-udp` 対象外・非実装のまま（ADR 0009 決定 2 維持、起動時に明記）。QUIC spike（分割 #3）/WFP 由来 UDP relay（分割 #4 本来版・U4）は後続 |
| 7 | プロファイリング/長時間/復旧/Tailscale/Speedtest | **計画中（VELO-16）**: 検証計画 + 観測仕様 + 長時間観測ハーネス（`docs/BUILD_GUIDE.md` セクション 11、`scripts/observe-longrun.ps1`）。解析ロジックは macOS 上で合成データ検証済み・ハーネスは macOS 実行走査済み。**Windows 実機ゲート（5〜24 時間長時間運転 / NIC フラップ / 再起動 / Tailscale 併存 / Speedtest 形式）は未実施**（セクション 11.3 の B1〜B8） |
| 8 | Release/MSI/マニュアル | **設計済み（VELO-9）+ MSI パッケージング実装（VELO-22）+ リリース publish パイプライン実装（VELO-41）+ インストール時 .NET ランタイム検出実装（VELO-48）+ フレームワーク単位検出への改修（VELO-68・レビュー P1/P2）**: `docs/RELEASE_AND_INSTALL.md` + `installer/release-manifest.json` + CI 静的検証に加え、WiX v5 MSI 定義（`installer/wix/`・`ServiceInstall`/`ServiceControl`・メジャーアップグレード/ロールバック・Start Menu）、マージ publish（`scripts/publish-components.ps1`）、ビルド済み MSI の静的レイアウト/サービス登録表検査（`scripts/inspect-msi.ps1`、Windows CI）、バージョン同期（`Directory.Build.props`）を実装。VELO-41 で再現可能な共通入口 `scripts/build-release.ps1` と成果物前提検査を追加。インストール時 .NET 10 x64 ランタイム存在検出は VELO-48 で `RegistrySearch` + `Launch` により実装し、VELO-68 で公式 Netfx 拡張の `netfx:DotNetCompatibilityCheck` によるフレームワーク単位検出（hostfxr ベース NetCoreCheck.exe・private ゲートプロパティによる msiexec 外部偽装遮断）へ改修。manifest SSOT、`Test-InstallerRuntimeCheck` / MSI テーブル検査（`Wix4NetFxDotNetCheck` / CustomAction / Binary / シーケンス / LaunchCondition）、P1/P2 回帰ロック付き静的変異テスト。**静的検査は実機インストール済み証明ではない（G2）。CI がビルドする MSI は未署名・未インストール。コード署名（G1）・実機サービス登録/インストールとランタイム検出動作（G2）・WFP（G3）は未着手/未検証** |

## Phase 1 実装済み（検証済み＝コードレベル）

- 動的アダプター検出（`System.Net.NetworkInformation`）: 名前/IP/ifIndex をハードコードせず、
  状態・種別・リンク速度・MTU・MAC・ユニキャスト/ゲートウェイ/DNS を取得。
- 仮想/VPN/トンネル/無線の除外ポリシー（`AdapterFilter`、純粋関数・ユニットテスト可能）。
  Tailscale/wintun/TAP-Windows/WireGuard/Hyper-V/WSL/VMware/VirtualBox/Docker/Bluetooth/Loopback
  等を名前・種別で既定除外。無線は既定除外（オプトイン可）。USB NIC を誤除外しない。
- NIC 指定 TCP（`NicBoundConnector`）: ソース IP への `bind` に加え `IP_UNICAST_IF`
  （IPv4 はネットワークバイトオーダ）/`IPV6_UNICAST_IF`（IPv6 はホストバイトオーダ）を
  Connect 前に適用。非対応環境では例外を投げずフォールバック。
- 接続分散（`ConnectionPlanner`）: RoundRobin / WeightedByLinkSpeed / LeastConnections。
- ベンチマークエンジン（`MultiNicBenchmark`）+ 自己完結 TCP シンク。
- JSON/CSV 出力（`OutputFormatter`、RFC4180 クォート）。
- CLI `list` / `benchmark` / `sink`。

### 検証ログ（この環境 = macOS / .NET 7 SDK）

- `dotnet build MultiLAN.sln -c Release` → 成功（警告 0 / エラー 0）。
- `dotnet test MultiLAN.sln -c Release` → **34 件すべて合格**。
  - フィルタ分類、`IP_UNICAST_IF` バイトオーダ、分散プランナー、JSON/CSV、
    ループバック実データ転送＋集計を網羅。
- CLI 実行: `list`（実環境のアダプターを検出）、`sink` + `benchmark`（ループバック相当で
  実データ転送・per-NIC 集計を確認、JSON/CSV 出力）。

> macOS 上では `IP_UNICAST_IF` が拒否されフォールバック（`unicastIF=no`）する。これは想定動作。
> Windows 実機での送出 NIC 確定確認が受入条件（下記）。

## Phase 2 実装済み（VELO-5・検証済み＝コードレベル）

設計の根拠は `docs/adr/0003-async-connection-engine.md`。

- ユーザーモード非同期接続エンジン（`MultiLAN.Core.Engine`、.NET 非同期ソケット API = Windows 上で IOCP）:
  - `ConnectionEngine`: Phase 1 の `ConnectionPlanner`（RR/Weighted の決定論的スロット）と
    `NicBoundConnector`（bind + `IP_UNICAST_IF`、新設 `INicBoundConnector` Seam 経由）を再利用。
    Least Connections はアクティブ接続数に基づく動的選択。
  - キャンセル可能な open と接続失敗時のリトライ（`MaxConnectAttempts`、別 NIC 優先・全 NIC 試行後は
    サイクル・呼び出し側キャンセルは即終了）。確立済み接続の途中 NIC 移動は行わない。
  - `EngineConnection`: `SendAsync`/`ReceiveAsync`（キャンセル対応、任意の操作タイムアウト）。
    送受信中のキャンセル/タイムアウトで接続を終端（overlapped 操作後のソケット状態は信頼しない）。
  - 構造化統計 `ConnectionStatistics`（計画/確立 NIC、開始・終了、送受信バイト、失敗理由、試行回数、
    接続レイテンシ、`IP_UNICAST_IF` 適用可否）と `ConnectionEngine.Snapshot()` の NIC 単位・合計集計。
  - CLI `multilan transfer`（エンジン経由の NIC 分散送信 + 統計の表/JSON/CSV 出力）。
- 付随修正: `MultiNicBenchmark` で所要時間期限が送受信中に cancelled された場合、累積バイト数が
  破棄されていたバグを修正（finally で記録）。Phase 1 のループバックテストが負荷下で
  フレークしていた原因（全接続が期限際に中断され `TotalBytesSent=0` になる）。
- テスト（新規 28 件）: スクリプト化コネクタによる選択（RR/Weighted/LeastConn）・接続失敗時の別 NIC
  リトライ・タイムアウト・キャンセル（open 前/open 中/送受信中）・統計集計の単体テスト +
  ループバック実ソケットの転送・エコー往復・受信キャンセル/操作タイムアウトの結合テスト。
- 独立レビュー（Codex）指摘の修正:
  - `transfer --bytes N` が指定バイト数を超えて送信していたバグを修正（最終チャンクを残りサイズに
    制限する `EngineConnection.SendUpToAsync` を追加。1/65535/65536/65537 の境界テスト付き）。
  - `MultiNicBenchmark` が呼び出し側キャンセルと内部 duration 到達を区別するようにした:
    外部キャンセルは `OperationCanceledException` を伝播、duration 到達だけを正常な部分結果として扱う。
  - duration の期限が接続確立にも適用されるようにした（`ConnectAsync` に deadline token をリンク）。
    接続待ちにより実行時間が duration を超過しない。
  - `OpenManyAsync` はバッチがキャンセル/失敗した場合に確立済み接続を後始末してから例外を伝播する。
  - 回帰テスト: Close と送受信中のキャンセル/タイムアウトの競合（close との競合）、OpenManyAsync
    キャンセル後の後始末、ベンチマークの外部キャンセル伝播・duration 正常終了・ハング接続の期限打ち切り。

### 検証ログ（この環境 = macOS / .NET 10 SDK 10.0.405）

- `dotnet build MultiLAN.sln -c Release` → 成功（警告 0 / エラー 0）。
- `dotnet test MultiLAN.sln -c Release` → **62 件すべて合格**（Phase 1 の 34 件を含む。
  レビュー修正後の再検証でも 5 回連続実行で不安定性なし。修正前の
  `Benchmark_RunsAndReportsPerConnectionTransfer_OverLoopback` は origin/main でも
  5 回中 1 回失敗する既存のフレークだった）。
- CLI 実行: `list`（実環境のアダプターを検出）、`sink` + `transfer`（実 NIC バインディングで
  ループバック宛てに実データ転送 + per-NIC 統計・JSON 出力を確認。レビュー修正後は
  `transfer --bytes 65537` がちょうど 65537 バイト送信されることを JSON で再確認）。
- Windows CI（windows-latest）での restore/build/test は PR の CI run で確認すること。

> RTT サンプリング（TCP_INFO）は本フェーズでは未実装（VELO-102 で追加）。本フェーズの統計のレイテンシは接続レイテンシ
> （connect 開始〜確立）のみ。エンジンでの送出 NIC 実測・帯域合算は実機受入ゲート（ADR 0002）
> で検証 — upload 方向は 2026-12-18 に PASS（下記 VELO-10 セクション）、download 方向は
> 2026-12-22 に実測（定量中核 PASS・9 条件は PARTIAL — 同節の更新 subsection・runbook 付録F.2/F.6）。

## Phase 2 プロキシ中継（VELO-11・検証済み＝コードレベル）

設計の根拠は `docs/adr/0005-usermode-proxy-relay.md`。WFP・透過リダイレクト・管理者権限・
Windows ネットワーク設定変更は対象外。

- `MultiLAN.Core.Net.Proxy`:
  - `ProxyKind`（`Direct`/`HttpConnect`/`Socks5`）と検証付き `ProxySettings`（プロキシ
    エンドポイント・ポート範囲・ハンドシェイク応答サイズ上限を構築時に検証、既定は `Direct`）。
  - `ITcpProxyNegotiator` seam と実装: `HttpConnectProxyNegotiator`（RFC 7231 §4.3.6, no-auth）、
    `Socks5ProxyNegotiator`（RFC 1928, no-auth のみ、IPv4/IPv6 ターゲット、bound-address 応答を
    厳密に消費）。応答は上限バイトで打ち切り、HTTP はヘッダ終端でトンネルデータを食わない。
  - `ProxyConnector`: `INicBoundConnector` の装飾として *プロキシ* へ NIC 固定ソケットで接続し、
    ハンドシェイクでトンネルへ昇格。NIC 固定（bind + `IP_UNICAST_IF`）とエンジンのリトライ/
    キャンセル/タイムアウト契約（ADR 0003）を維持。connect + ハンドシェイクを単一デッドライン
    （`ConnectTimeout`）配下で実行し、タイムアウトを `NicBoundConnector` と同形に正規化。
  - `ProxyConnectorFactory`: `Direct` では内側コネクタをそのまま返し既存挙動を変えない。
  - 資格情報非漏えい: 認証は提供せず、407 の `Proxy-Authenticate` チャレンジや SOCKS5 の生応答
    バイトを例外に含めない。トンネルのペイロード/TLS 平文はハンドシェイク層を通らない。
- CLI: `multilan transfer --proxy http|socks5 --proxy-host <ip|name> --proxy-port N`
  （`--proxy-max-handshake` 任意）。フラグ未指定時は直接接続（後方互換、公開 API は追加のみ）。
- テスト（新規 39 件）: スクリプト化プロキシサーバーによるハンドシェイク単体テスト（正常系・
  IPv6・407 資格情報非漏えい・malformed/oversized/truncated 応答・SOCKS5 メソッド拒否/REP
  コード/domain bound-address/バージョン不整合・キャンセル）+ エンジン経由のトンネル往復・
  ハンドシェイク失敗時のリトライ/ソケット破棄・per-attempt タイムアウト/キャンセル・
  `ProxySettings` 検証・`Direct` ファクトリ。

### 検証ログ（この環境 = macOS / .NET 11 SDK 11.0.101, net10.0 ランタイム不在のため `DOTNET_ROLL_FORWARD=LatestMajor`）

- `dotnet build MultiLAN.sln -c Release` → 成功（警告 0 / エラー 0、`TreatWarningsAsErrors`）。
- `dotnet test tests/MultiLAN.Core.Tests` → **101 件すべて合格**（Phase 1/2 既存含む）。
  `MultiLAN.Presentation.Tests` も 41 件合格。`MultiLAN.Service.Tests` の 7 件は macOS の
  Unix ドメインソケットパス長上限による名前付きパイプテストの環境依存失敗で、本変更とは無関係。
- Windows CI（windows-latest）での restore/build/test は PR の CI run で確認すること。実データ
  往復はループバックのスクリプト化プロキシで検証。実機サービス登録・WFP・物理 NIC 帯域は未検証。

## Phase 3 実装済み（VELO-6・検証済み＝コードレベル）

Windows 11 向け WPF ダッシュボードの最小基盤。後続の Service 接続（Phase 4）と実測表示へ
拡張できる構造を用意する。WFP・透過リダイレクト・管理者権限・ネットワーク設定変更は対象外。

- プロジェクト構成（いずれも .NET 10）:
  - `src/MultiLAN.Presentation`（`net10.0`・**WPF 非依存のクロスプラットフォーム ライブラリ**）:
    MVVM のビューモデル・サービス接続抽象・NIC インベントリ・ローカライズ・表示整形を集約。
    `INotifyPropertyChanged`/`ICommand` は基本フレームワーク（System.ObjectModel）由来で WPF に
    依存しないため、ビューモデルと変換ロジックを **どの OS でもユニットテスト可能**。
  - `src/MultiLAN.Desktop`（`net10.0-windows`・`UseWPF`）: XAML ビュー・テーマ・コンバーター・
    起動時配線のみの薄い WPF シェル。`EnableWindowsTargeting=true` により非 Windows CI でも
    **ビルド（参照アセンブリのみ）は可能**だが、**実行は Windows のみ**。
  - `tests/MultiLAN.Presentation.Tests`（`net10.0`）: ビューモデル/変換の単体テスト（30 件）。
- ダッシュボード表示項目: サービス状態、高速化の有効状態、物理候補 NIC 数、NIC ごとの
  **OS 報告リンク速度（実測スループットとは別フィールドで明確に区別）**、接続数、分散方式、
  NIC 別・合計の転送統計。
- Core 再利用: NIC 検出/フィルタは `AdapterDiscovery`/`AdapterFilter` を、統計は
  `ConnectionEngine` の `EngineStatistics`/`NicStatistics` モデルをそのまま利用。GUI 側で
  NIC 判定や通信実装・統計モデルを複製しない。
- Service 未実装時の扱い: 既定の `UnavailableServiceConnection` が常に `Unavailable` を返し、
  GUI は明示的な unavailable 状態（「Windows サービスは未実装（Phase 4）」）を表示する。
  ライブ統計は「—（サービス未接続）」と表示し、**帯域実測成功とは表示しない**。
  `MockServiceConnection`/`MockNicInventory`/`DesignDashboardViewModel` によりデザイン時・
  手動デモ・テストで populated 表示を確認できる（合成サンプルデータであり実測ではない）。
- 日本語/英語リソース切替（`LocalizationManager`・ランタイム切替で全ラベル即時更新）、
  ダーク/ライトテーマ切替（`ThemeManager`・DynamicResource で再配色）、高 DPI（app.manifest
  PerMonitorV2）を用意。

### 検証ログ（この環境 = macOS / .NET 10 SDK 10.0.405）

- `dotnet build MultiLAN.sln -c Release` → 成功（警告 0 / エラー 0）。WPF（XAML マークアップ
  コンパイル含む）は `EnableWindowsTargeting` により macOS でもビルド成功（実行は不可）。
- `dotnet test MultiLAN.sln -c Release` → **92 件すべて合格**（Core 62 + Presentation 30）。
  Presentation テストは NIC インベントリの Core 再利用・候補数・リンク速度と実測の分離・
  Service unavailable 状態・モック接続のライブ統計反映・スナップショット更新・言語切替・
  表示整形を網羅。
- **未実施（この環境では成功扱いにしない）**: Windows 実機での WPF アプリ実行・描画確認、
  テーマ/言語/高 DPI の実表示確認、デザイナープレビュー。これらは Windows でのみ検証可能。

## Phase 4 実装済み（VELO-7・検証済み＝コードレベル）

設計の根拠は `docs/adr/0004-service-host-and-ipc.md`。WFP・ドライバ・管理者インストール・
ネットワーク設定変更は対象外（行っていない）。

- プロジェクト構成（いずれも .NET 10・クロスプラットフォーム）:
  - `src/MultiLAN.Service`（`net10.0`）: `Microsoft.Extensions.Hosting` ベースのサービスホスト。
    `Program.cs` の分岐は「Windows かつ SCM 起動かつ `--console` 未指定」のときのみサービス
    モードで、`MultiLANServiceHost` のライフサイクルロジックはコンソール/SCM 両モードで共通。
    `AddEventLog`/パイプ ACL は `OperatingSystem.IsWindows()` ガード付き。
  - `src/MultiLAN.Core/Ipc`: IPC 契約（プロトコル version 1・メソッド・メッセージ・
    4 バイト LittleEndian 長さ前置 + UTF-8 JSON フレーミング）。サイズ上限は前置部で**本文読み取り前に**判定。
  - `src/MultiLAN.Presentation/Services/Ipc`: `IpcServiceConnection`
    （Phase 3 の `IServiceConnection` 抽象そのもの。ビューモデル無変更）+ `IIpcTransport` Seam
    + `NamedPipeIpcTransport`（リクエストごとに短命接続）。
  - `tests/MultiLAN.Service.Tests`（`net10.0`）: ホスト/IPC の単体 + 実パイプ経由の結合テスト。
- ホストのライフサイクル: Starting→Running→Stopping→Stopped（+ IPC 回復予算超過時の Error）。
  NIC インベントリは Core の `AdapterDiscovery`/`AdapterFilter` を再利用（30 秒周期の再検出で
  スリープ復帰/NIC ホットプラグを拾う。候補集合変化時のみエンジンセッションを再構築し、
  **統計はリセット**※）。検出失敗は前回インベントリを維持。IPC accept ループは監視され、
  一過性障害はリトライ、連続 5 回で `Error` 遷移（無限スピンしない）。停止は
  「accept 停止 → 再検出ループ停止 → エンジン破棄」の順序。ネットワーク設定は一切変更しない。
   ※ VELO-60 以降: 再検出トリガーにイベント駆動（`INicChangeSignal`・即時）が追加され、
   再構築またぎの統計はリセットではなく累積保持（`EngineStatisticsAccumulator`・ADR 0015・
   下記 VELO-60 節）。
- IPC サーバ: 名前パイプ（Windows では ACL 付き: SYSTEM/Administrators FullControl +
  INTERACTIVE ReadWrite、それ以外は拒否）。同時接続セマフォ（既定 8・超過時バックプレッシャー）、
  リクエスト 64KB / レスポンス 1MB の上限、アイドル接続タイムアウト、読み取りタイムアウト。
  サーバ側予期例外は汎用メッセージのみ返却（詳細はログ・ペイロードはログしない）。
  Unix 上は .NET が同一 API を Unix ドメインソケットで実装するため、開発・テストでも
  プロセス間の実 IPC が動く（macOS で実測確認）。
- GUI エラー契約（`IpcServiceConnection` が全失敗を明示的な状態に写像）:
  サービス未接続→`Unavailable`、権限不足（ACL 拒否）→`Error`（「権限不足」）、
  不正リクエスト/プロトコル不一致/サービスエラー→`Error`（コード付き）。
  Desktop の配線は `IpcServiceConnection` + バックグラウンドポーリング（5 秒）に更新。
  サービス不在でも従来どおり unavailable 表示で動作し、クラッシュしない。
- **`AccelerationActive` は常に false**: エンジンセッションは存在するが、トラフィック誘導は
  Phase 5 のため活性化を報告しない（未検証の成功を完成と書かない）。統計はエンジンの実測
  スナップショットのみ（エンジン不在のときはゼロ充填の「データなし」）。
- テスト（新規 48 件 + 既存回帰）: フレーミング（上限前置判定・切り詰め・EOF・不正 JSON）、
  プロセッサの検証/ディスパッチ/エラー非漏洩、オプション検証、NIC インベントリの分類・変化検出、
  ホストのライフサイクル/エンジン再構築/検出失敗維持/pipeline 障害予算（Error 遷移）、
  **実パイプ経由の E2E**（status/nics/statistics + ループバック実転送の統計反映 + サービス停止後の
  Unavailable 遷移）、GUI エラー契約の全分岐（スクリプト化トランスポート）。

### 検証ログ（この環境 = macOS / .NET 10 SDK 10.0.405）

- `dotnet build MultiLAN.sln -c Release` → 成功（警告 0 / エラー 0・8 プロジェクト）。
- `dotnet test MultiLAN.sln -c Release` → **140 件すべて合格**
  （Core 74 + Presentation 41 + Service 25。Service 結合テストは 3 回連続実行で不安定性なし）。
- コンソールモード実走行: `MultiLAN.Service --console` で起動 → 実環境の NIC を検出
  （候補あり）→ エンジンセッション作成 → IPC リッスン → SIGTERM で正常停止
  （accept 停止 → エンジン破棄の順序をログで確認、終了コード 0）。
- プロセス間 IPC 実測: サービス（コンソール）と別プロセスの GUI クライアント
  （`IpcServiceConnection` 既定設定）で `status`/`nics`/`statistics` を往復し、
  実環境の 50 アダプター分類（候補/除外理由付き）とゼロ統計の受領を確認。
- **未実施（この環境では成功扱いにしない）**: SCM でのサービス登録・開始/停止/復旧、
  実 Windows 名前パイプの ACL 強制（非対話ユーザーの拒否）、イベントログ出力、
  電源イベント（スリープ復帰）時の挙動、Windows 実機での GUI⇄サービス実接続と
  ライブ統計表示。実機手順は `docs/BUILD_GUIDE.md` 参照。

## VELO-8: 物理 NIC 実機受入ツール（スクリプト・コード変更なし）

Windows 実機での受入ゲート（下記 1–6 項）を**第三者が再現可能な形で実行するための
PowerShell ツール**。製品コード（`src/`・`tests/`）の変更はなし。

- `scripts/nic-inventory.ps1` — 読み取り専用診断: 全アダプター（物理 + 仮想/VPN/Tailscale）の
  名前 / ifIndex / IP / リンク速度 / `Get-NetAdapterStatistics` カウンタ（`-SampleIntervalSec`
  で差分）/ 既定ルート / Tailscale 状態を JSON・CSV 出力。候補判定は
  `scripts/lib/VelocixAcceptance.ps1`（`verify-bandwidth.ps1` と同じ除外基準）。
- `scripts/accept-physical-nics.ps1` — CLI 受入測定: `multilan list` / `transfer` と
  LAN 内生 TCP 受信側（`multilan sink` 等）を組み合わせて、単独 NIC ベースライン
  （`--nic` 指定・対象外 NIC 静寂検証含む）と複数 NIC 同時（全 NIC 転送成立検証）を
  `-Runs` 反復し、NIC ごとのカウンタ増分 vs アプリ転送量（既定しきい値 0.9）で
  **実送出 NIC を確認**。平均・中央値・CoV・合算比を算出し、
  Tailscale 併存（H3）と停止後復元（H4）を前後比較、判定（PASS/PARTIAL/FAIL）と
  run/NIC 単位のデータを `artifacts\acceptance\` に JSON・CSV 永続化。
- `scripts/lib/VelocixAcceptance.ps1` — 両スクリプト共有の純粋関数（OS 中立）。
- `scripts/tests/Test-VelocixAcceptance.ps1` — 上記ロジックの合成データテスト
  （macOS / CI でも実行可）。
- 安全性: 管理者権限・ドライバー・ネットワーク設定変更なし。トラフィックは
  `-ServerIp`（必須・既定値なし）で指定した受信側へのみ送信。
- 既知の制限（VELO-12 で解消）: `multilan transfer --nic` の部分一致曖昧性
  （"Ethernet" vs "Ethernet 2"）は実行前に検出し該当 NIC を BLOCKED（判定 PARTIAL）
  として記録していた。恒久対策の `--nic-exact`（完全一致 NIC 指定）は VELO-12 で
  CLI に追加済み — 受入スクリプトはサポートを自動判定し、対応 CLI では
  `--nic-exact` で単独 NIC を一意に指定する（旧 CLI では従来どおり --nic + BLOCKED
  フォールバック）。詳細は `docs/BUILD_GUIDE.md` セクション 9 および下記 VELO-12。
- 受信側の注意: **`iperf3 -s` は `multilan transfer` と非互換**（独自制御プロトコル）。
  生 TCP シンク（`multilan sink` / `verify-bandwidth.ps1 -Sink`）が必要。

### 検証ログ（この環境 = macOS / pwsh 7.7.1 / .NET 10 SDK 10.0.405）

- 全 `scripts/*.ps1`（6 ファイル）の静的パース OK（CI `build.ps1` step 1 と同じ方法）。
- `scripts/tests/Test-VelocixAcceptance.ps1` → **81 項目すべて合格**（統計 / NIC フィルター /
  `--nic` 曖昧性検出 / JSON パースの正常系・異常系。**合成データ**であり実測ではない）。
- JSON パーサーの実 CLI クロスチェック: `MultiLAN.Cli` を .NET 10 でビルドし、macOS 上で
  `list --json`・`sink` + `transfer --json`（loopback）を実行、実出力を
  `ConvertFrom-AdapterListJson` / `ConvertFrom-TransferStats` で全フィールドの読み取り確認。
  完了後スナップショットの形状（`Established=0 / Closed=N / Failed=0` — 接続は正常完了で
  Closed へ遷移）を実出力で確認し、判定ロジックもこの形状で実装（時点値の
  `Established` だけで成否判定しない）。
- `dotnet test MultiLAN.sln -c Release` → **141 件すべて合格**
  （Core 74 + Presentation 41 + Service 26。本 PR はスクリプト・ドキュメントのみで影響なし）。
- **未実施（この環境では成功扱いにしない）**: 両スクリプトの Windows 実機実行全体
  （`Get-NetAdapter` 等 Windows 固有情報の取得と物理 NIC を用いた実測）。
  手順は `docs/BUILD_GUIDE.md` セクション 9。
  （その後の実機実行状況は下記参照 — `nic-inventory.ps1` は VELO-18 で Windows 実機
  完走済み、`accept-physical-nics.ps1` は 2026-12-18 に初回実行（総合判定 FAIL）→
  VELO-20 修正 → 同日再測定で総合判定 PASS（upload 方向・下記 VELO-10 セクション）。）

## VELO-9: リリース パッケージング & インストーラー設計（ドキュメント + manifest + 静的検証・製品コード変更なし）

既存の Core / Desktop / Service / CLI 成果物を、将来の Windows 11 x64 配布へつなげる
リリース・インストーラー設計。製品コード（`src/`・`tests/`）の変更はなし。
物理 NIC 実機受入、WFP ドライバー実装、実 MSI ビルド、サービス登録、署名はいずれも実行していない。

- `docs/RELEASE_AND_INSTALL.md` — 設計文書: 配布構成（framework-dependent、
  `%ProgramFiles%\VELOCIX` レイアウト、配布対象ファイル一覧）、バージョニング方針
  （SemVer 2.0.0 + IPC プロトコルバージョン + 設定既定値の manifest ピン止め）、
  サービス登録設計（サービス名 `MultiLAN` / LocalService / automatic-delayed /
  復旧 restart / 登録機構は MSI ServiceInstall 予定・暫定 sc.exe）、GUI とサービス
  の起動順序（ハード依存なし・明示的な unavailable/error 契約）、設定・ログの保存場所
  （ProgramData/LOCALAPPDATA は予定・現状はファイル書き込みなし）、アンインストールの
  保持／削除範囲（削除は installRoot のみ・ユーザーデータは保持）、アップグレード/
  ロールバック（統計リセットの明示・バージョン乖離は ProtocolMismatch で明示的失敗）、
  セキュリティ不変条件、将来ゲート G1–G4（署名 / 実機サービス登録 / WFP / MSI）。
- `installer/release-manifest.json` — 機械可読 SSOT（配布対象ファイル一覧・設定の初期値・
  パス・安全フラグ・ゲート）。**データのみ — 実行されるものではない**。
- `scripts/verify-release-manifest.ps1` + `scripts/lib/VelocixReleaseManifest.ps1` +
  `scripts/tests/Test-VelocixReleaseManifest.ps1` — 静的検証（読み取り専用）とその
  ロジックテスト。`-CheckPublishOutput` は win-x64 framework-dependent で publish し、
  requiredFiles（Desktop 6 / Service 6 / CLI 5）と runtimeconfig のランタイム宣言を実物検証。
- CI（`windows-ci.yml`）がロジックテスト + 静的検証 + publish 構成検査を実行
  （`docs/BUILD_GUIDE.md` セクション 10）。

安全性要件は全て充足し、機械検証可能にしてある: ネットワーク設定変更なし・
セキュリティ機能（Defender/Firewall/Secure Boot/HVCI）無効化なし・ドライバー導入なし・
インバウンドポートなし（`safety` フラグ + `uninstall.neverTouch` を CI が強制し、
反転を検出して失敗する）。サービス登録・管理者権限操作・実機ネットワーク変更は未実行。

独立レビュー（Claude / PR #8 HEAD `43fe576`）はブロッカーなしで合格。minor 指摘
2 件を反映（2026-12-16・再作業コミット）:
(1) `safety.consoleModeRequiresElevation` を型チェックから設計既定値 `false` への
pin へ変更（`true` は権限境界の誤宣言として error。変異テスト追加）。
(2) manifest `product.version = 0.1.0` ↔ 実アセンブリ既定 `1.0.0` の現状不一致を
`docs/RELEASE_AND_INSTALL.md` §2.6 に明記（CI は SemVer 構文のみ検証で実アセンブリに
未束縛 — 同期は G4。「0.1.0」は設計上の意思決定値であり実測宣言ではない）。

### 検証ログ（この環境 = macOS / pwsh 7.7.1 / .NET SDK 11.0.101）

- 全 `scripts/*.ps1`（9 ファイル）の静的パース OK（CI `build.ps1` step 1 と同じ方法）。
- `scripts/tests/Test-VelocixReleaseManifest.ps1` → **107 項目すべて合格**
  （検証ロジックの単体 + `Test-ReleaseManifest` の正常系・変異 35 種 +
  実リポジトリ統合スモーク。**期待値はすべて合成データ由来** — 実測ではない）。
- `scripts/verify-release-manifest.ps1`（静的）→ PASS（error 0 / warning 0）。
- `scripts/verify-release-manifest.ps1 -CheckPublishOutput` → PASS: 3 コンポーネントを
  win-x64 framework-dependent で publish し、requiredFiles とランタイム宣言を確認。
  **publish 成果物の形状検証であり、Windows インストールの成功ではない。**
- `dotnet build MultiLAN.sln -c Release` → 成功（警告 0 / エラー 0・8 プロジェクト）。
- `dotnet test MultiLAN.sln -c Release` → **141 件すべて合格**
  （Core 74 + Presentation 41 + Service 26。本変更はスクリプト・ドキュメント・
  manifest のみで影響なし）。注: この Mac には .NET 11 ランタイムのみ存在するため
  `DOTNET_ROLL_FORWARD=Major` 付きで実行した（CI は .NET 10 SDK のため無関係）。
- **未実施（この環境では成功扱いにしない）**: manifest `product.version = 0.1.0` ↔
  実アセンブリ既定 `1.0.0` の同期（csproj `<Version>` 未設定 — G4、§2.6 の現状不一致）、
  実 MSI のビルド/インストール/アップグレード/アンインストール（G4 — WiX プロジェクト
  未存在）、SCM サービス登録・イベントログ・実パイプ ACL 強制（G2）、コード署名（G1）、
  WFP（G3）、Windows 実機での GUI 実行、検証スクリプトの Windows CI runner 上での
  実行結果（PR の CI run で確認）。

## VELO-12: CLI 完全一致 NIC 指定（`--nic-exact`）+ 受入スクリプト統合

物理 NIC 実機受入（VELO-8 の既知の制限）で単独 NIC を一意に指定できない問題の恒久対策。
`--nic`（部分一致）は後方互換のためそのまま残す。

- CLI（`src/MultiLAN.Cli`）: `transfer` / `benchmark` に `--nic-exact <name|id|ifIndex>`
  を追加（`NicSelection.cs`、内部クラス + `InternalsVisibleTo` で単体テスト可能）。
  - 照合ルール（`--help` および `docs/BUILD_GUIDE.md` に記載）: アダプター名 /
    アダプター Id（Windows の GUID）/ IPv4 ifIndex（`list --json` の
    `IPv4InterfaceIndex`・10 進整数のみ・0 は不一致）に対し**完全一致**
    （部分一致なし・トリムなし・大文字小文字を区別しない OrdinalIgnoreCase）。
  - **送信前に検証**し、次のいずれも exit 2 で個別エラー終了（トラフィックなし）:
    不一致（NotFound）/ 複数一致（Ambiguous — 推測で実行しない）/ 候補外
    アダプター一致（Excluded — 除外理由を表示）/ 候補だが有効 IPv4 なし
    （NoUsableIPv4）。`--nic` と `--nic-exact` の同時指定も exit 2（排他）。
  - `--nic`（部分一致・候補名への Contains）は挙動 unchanged。
- 受入スクリプト（`scripts/accept-physical-nics.ps1`）: `multilan --help` の出力で
  `--nic-exact` サポートを判定（古い CLI は未知オプションを黙って無視し得るため
  仮定しない）。対応 CLI では単独 NIC ベースラインを `--nic-exact <name>` で実行し、
  曖昧性事前チェックも「完全一致する名前が全アダプター中複数個」のケースに
  切り替え（`list --all --json` の全件名を照合。Id / ifIndex は Windows 上で
  アダプターごとに一意なため、名前以外の曖昧性は CLI の exit 2 が受け皿）。
  非対応 CLI では従来どおり `--nic` + 部分一致曖昧性 BLOCKED（判定 PARTIAL）。
  報告 JSON に `Cli.NicSelectionMode` を追加。
- `scripts/lib/VelocixAcceptance.ps1`: `Test-NicExactNameAmbiguity` を追加
  （CLI と同じ `[string]::Equals(OrdinalIgnoreCase)` 判定の純粋関数）。
- テスト:
  - 新規 `tests/MultiLAN.Cli.Tests`（ソリューション 9 プロジェクト目）:
    `NicSelectionTests`（一意解決・名/Id/ifIndex 照合・大文字小文字・部分一致
    ではないこと・同名曖昧・クロスフィールド衝突・候補外/IPv4 なしの個別結果・
    `--nic` 後方互換・排他検証）+ `CliExitCodeTests`（ビルド済み `multilan.dll`
    を起動する終了コード契約: `--help` に `--nic-exact` が含まれること、
    不一致/排他/値なしの exit 2、旧 `--nic` の既存エラー形状の回帰。
    **失敗パスと --help のみ — トラフィックは開かない**）。
  - `scripts/tests/Test-VelocixAcceptance.ps1`: `Test-NicExactNameAmbiguity` の
    合成データテスト 11 項目追加（部分一致検出との対照を含む）。

### 検証ログ（この環境 = macOS / pwsh 7.7.1 / .NET SDK 11.0.101）

- `dotnet build MultiLAN.sln -c Release` → 成功（警告 0 / エラー 0・9 プロジェクト）。
- `dotnet test MultiLAN.sln -c Release` → **191 件すべて合格**
  （Core 101 + Presentation 41 + Service 26 + **Cli 23 新規**）。注: この Mac には
  .NET 11 ランタイムのみ存在するため `DOTNET_ROLL_FORWARD=Major` 付きで実行
  （CI は .NET 10 SDK のため無関係）。
- CLI 実行走査（macOS・ループバック・実アダプター名）: `--nic-exact 31`（ifIndex）/
  `en29`（名）/ `EN29`（大文字違い）は exit 0・対象 1 NIC のみ転送。
  `lo0`（候補外・loopback）/ 不一致名 / 両フラグ同時指定は送信前に exit 2・
  個別エラーメッセージを確認。**macOS のループバックであり Windows 実機での
  NIC バインド（IP_UNICAST_IF）検証ではない。**
- 全 `scripts/*.ps1`（9 ファイル）の静的パース OK。
  `scripts/tests/Test-VelocixAcceptance.ps1` → **92 項目すべて合格**（81 + 11 新規・合成データ）。
- **未実施（この環境では成功扱いにしない）**: Windows 11 実機での
  `accept-physical-nics.ps1` 全体実行（`--nic-exact` 経由の単独 NIC ベースラインと
  NIC カウンタ検証含む）、Windows 上の GUID（アダプター Id）照合の実データ検証。
  手順は `docs/BUILD_GUIDE.md` セクション 9。

## VELO-13: ユーザーモード TCP 中継（リッスン側）

Phase 5 の WFP 透過制御が前提とする「OS が誘導したトラフィックをローカルで受けてから
上流へ再発信する」リッスン側の中継境界を、WFP・透過リダイレクト・管理者権限・Windows
ネットワーク設定変更なしに先行整備する。発信側（VELO-5 エンジン / VELO-11 フォワード
プロキシ）とは独立したコンポーネント。設計の根拠は `docs/adr/0006-usermode-tcp-relay-listener.md`。

- `MultiLAN.Core.Net.Relay`:
  - `TcpRelayOptions`: 構築時検証の不変設定（listen/上流エンドポイント、最大同時接続数、
    バッファサイズ、接続/アイドルタイムアウト、backlog）。**listen は既定で loopback 限定**、
    非 loopback アドレスは `allowNonLoopbackListen` を明示しない限り拒否（外部公開を暗黙に
    有効化しない）。上流ポートは 1..65535、listen ポートは 0 許容（エフェメラル）。
  - `TcpRelayListener`: listen endpoint で accept し、接続ごとに注入された `ConnectionEngine.OpenAsync`
    で上流へ接続（NIC 固定 `bind`+`IP_UNICAST_IF`・接続単位分散・リトライ/キャンセル/タイムアウト
    契約を再利用、エンジン側変更なし・エンジンは中継が破棄しない）。双方向ポンプは**半クローズを
    尊重**し、片方向 EOF で相手側の送信方向のみ FIN 伝播（上流は新設 `EngineConnection.ShutdownSend()`、
    client は `Socket.Shutdown(Send)`）して残りを排出、エラー時は共有トークンで両方向中断。
    上流接続失敗時は受理済みインバウンドソケットを確実に破棄。同時接続数は `SemaphoreSlim` で
    バックプレッシャ上限管理。アイドルタイムアウトで沈黙接続を終端。`TcpRelayStatistics`
    （受理数・上流失敗数・アクティブ数・方向別バイト数のみ・ペイロード内容は非記録）。
- CLI（`src/MultiLAN.Cli`）: 新規サブコマンド `relay --listen-port --upstream-host --upstream-port
  [--listen-host --max-connections --buffer --connect-timeout --idle-timeout --attempts
  --strategy --nic/--nic-exact --allow-nonloopback]`。既存コマンドの既定動作は unchanged。
- テスト（`tests/MultiLAN.Core.Tests/TcpRelayListenerTests.cs`・合成ループバックサーバー）:
  双方向転送、client 半クローズの上流伝播と応答排出（request-response サーバー）、上流接続失敗時の
  インバウンドソケット破棄、アイドルタイムアウト終端（client 沈黙・**上流送信ブロック**の両方）、
  同時接続上限（settling 後 `== cap`）、**上流接続中の dispose で進行中中継タスクを drain**、
  dispose 時の中断、設定検証（非 loopback 拒否・範囲外値）。
- 独立レビュー（opencode-mac, PR #11）の指摘を反映:
  - P2-1: `DisposeAsync` がキャンセル後に進行中の中継タスクを drain（追跡 + `Task.WhenAll` +
    許容時間）してから `_cts`/`_slots` を破棄。スロット解放も `ObjectDisposedException` ガード。
    未観測 `ObjectDisposedException`（破棄済み `SemaphoreSlim`）を解消。
  - P2-2: アイドルタイムアウトを上流送信方向にも per-op 適用（全 4 方向）。ADR 0006 §4 と整合。
  - P3（非ブロッカー）: CLI 非 loopback 警告のデッドコード修正、`ListenEndPoint` を dispose 後も
    読めるようバインド済みエンドポイントを保持、`Start()` の bind 失敗時に `_started` を戻す、
    accept 一過性エラーに短いバックオフ、`DisposeAsync` の二重実行ガードを `Interlocked.Exchange` 化、
    `TcpRelayOptions.ConnectTimeout` の実際の消費箇所を docstring で明確化。

### 検証ログ（この環境 = macOS / .NET SDK 11.0.101）

- `dotnet build MultiLAN.sln -c Release` → 成功（警告 0 / エラー 0）。
- `dotnet test MultiLAN.sln -c Release`（`DOTNET_ROLL_FORWARD=LatestMajor` 付き・この Mac は
  .NET 11 ランタイムのみ）→ Core **114 件合格**（TcpRelayListener 新規・レビュー反映後の
  P2-1/P2-2 回帰テスト含む）・Cli 23・Presentation 41。Service Tests の 7 件は**この環境固有の失敗**
  （長い `TMPDIR` パスが Unix ドメインソケットの 104 文字上限を超過し名前付きパイプ生成が失敗。
  中継の変更とは無関係・既存現象。レビュー担当の短い TMPDIR 環境では Service 26 件も全合格と報告あり）。
- CLI 実行（macOS・ループバック）: `relay --listen-port … --upstream-host 127.0.0.1 --upstream-port …`
  を起動し、client → 中継 → 上流 echo の往復（半クローズ FIN 伝播含む）が正しく返ることを確認。
  既定で loopback 限定・候補 NIC 経由。**macOS のループバックであり Windows 実機の送出 NIC
  バインド（IP_UNICAST_IF）/ WFP / 物理 NIC 帯域合算は検証していない。**

## VELO-14: Adaptive 帯域分散（ユーザーモード・接続単位）

既存の決定論的 3 方式（RR / Weighted / LeastConnections）を壊さず、ランタイム観測値から
新規接続の NIC を動的に選ぶ Adaptive 分散方式を opt-in として追加。WFP・ドライバー・管理者権限・
Windows ネットワーク設定変更・物理 NIC 実機受入（VELO-10）はスコープ外。設計の根拠は
`docs/adr/0007-adaptive-bandwidth-balancing.md`。

- `MultiLAN.Core.Balancing`:
  - `LoadBalancingStrategy.Adaptive` を追加（既存 3 値は不変）。`ConnectionPlanner.Plan` は
    ランタイム観測を持たない静的バッチプランナーのため、Adaptive はリンク速度プライア
    （= WeightedByLinkSpeed、バランサのコールドスタート挙動）へ退行し例外を投げない。
  - `AdaptiveNicBalancer`（ステートフル・スレッドセーフ）: NIC ごとの正規化観測値
    （headroom=アクティブ/リンク速度重み、直近スループット EWMA、接続レイテンシ EWMA、
    接続成功率 EWMA）の加重和 [0,1] で新規接続の NIC を選択。振動抑制は EWMA 平滑化
    （サンプル数ベース・ウォールクロック非依存で決定論的）+ ヒステリシス余白（incumbent を
    マージン超過まで維持）+ 最小探索枠（一定間隔で最小サンプル NIC を選び回復中 NIC を飢餓させない）。
    未観測シグナルは中立/楽観プライアで新 NIC を探索。成功率が閾値を下回り十分なサンプルがある
    NIC は不健全として除外、**全候補不健全なら最小アクティブ（同点は最小インデックス）を
    決定論的に返し飢餓させない**。全試行済みは全 NIC 巡回。分散判断に資格情報/TLS 平文/ペイロードは
    不使用（集計メトリクスのみ）。`AdaptiveBalancerOptions` で平滑化係数/ヒステリシス/探索間隔/
    健全性閾値/重みを調整可、`Snapshot()` で観測値とスコアを診断公開。
  - `AdaptiveNicScore`: 診断用の per-NIC スナップショット型。
- `ConnectionEngine`: `Strategy == Adaptive` のとき `AdaptiveNicBalancer` を保持し、
  `SelectNicForAttempt` が `Select(active, tried)` を呼ぶ。接続確立/失敗・接続レイテンシを
  `RecordConnectResult`、クローズ時のスループット（総バイト / 存続秒・ペイロード非参照）を
  `RecordThroughput` でフィードバック。**確立済み接続は NIC 移動しない**（ADR 0003 継承）。
  `EngineOptions.Strategy` の既定は LeastConnections のまま（既定不変）。公開契約・プロキシ
  （VELO-11）・中継（VELO-13）は unchanged。
- CLI（`src/MultiLAN.Cli`）: `transfer` / `relay` に `--strategy adaptive`（別名 `ad`）とヘルプ・
  注記を追加。静的 `benchmark` コマンドはランタイム観測を持たないため `--strategy adaptive` を
  exit 2 で拒否（退行を誤ラベルで報告しない。ライブラリ `ConnectionPlanner.Plan` はリンク速度
  プライアへ退行・テスト済み）。独立レビュー（opencode-mac, PR #12）の non-blocking 指摘 2・4 を反映。
- テスト（新規 17 件）:
  - `AdaptiveNicBalancerTests`（単体・合成観測値）: 正規化、EWMA 平滑化（スループット/レイテンシ/
    成功率）、ヒステリシス（マージン未満は incumbent 維持・超過で切替）、探索（最小サンプル NIC を
    周期選択）、健全性ゲートと全不調フォールバック、単発失敗で除外しない、欠落値プライア、
    リンク速度比への収束、tried 除外と全試行時の巡回、決定性、不正引数・非有限/負スループット拒否。
  - `AdaptiveEngineTests`（結合）: Adaptive での確立と per-NIC 固定、不健全 NIC が新規接続を
    受けなくなる（故障注入）、ループバック実転送での per-NIC 統計更新。
  - `ConnectionPlannerTests`: Adaptive の静的プランナー退行（Weighted と同一バッチ）。

### 検証ログ（この環境 = macOS / .NET SDK 11.0.101, net10.0 ランタイム不在のため `DOTNET_ROLL_FORWARD=Major`）

- `dotnet build MultiLAN.sln -c Release` → 成功（警告 0 / エラー 0）。
- `dotnet test MultiLAN.sln -c Release`（`DOTNET_ROLL_FORWARD=Major`）→ Core **131 件合格**
  （Adaptive 新規 17 件含む）・Cli **24**（benchmark の adaptive 拒否テストを追加）・Presentation 41。
  Service Tests の 7 件は**この環境固有**（長い `TMPDIR` が Unix ドメインソケット 104 文字上限を
  超過・名前付きパイプ生成失敗）で Adaptive とは無関係・既存現象。短い `TMPDIR=/tmp/vtst` では
  Service 26 件も全合格を確認。
- CLI 実行（macOS・ループバック）: `transfer --host 127.0.0.1 --strategy adaptive --connections 6`
  が 6 接続を確立し統計を出力することを確認。未知の `--strategy` は exit 2 で拒否。
- **macOS のループバックであり、Windows 実機の送出 NIC バインド（IP_UNICAST_IF）/ WFP /
  物理 NIC 帯域合算、および Adaptive の有効性（4.0–4.7Gbps 合算）は検証していない。**

## VELO-15: NIC 健康状態と安全な再参加（ユーザーモード・Service 基盤）

NIC ごとの明示的な健康状態（Available / Degraded / Stopped / Revalidating）を Core の
ステートマシン `NicHealthTracker` に実装し、Service の周期再検出駆動で更新する。不健全 NIC は
**新規接続の選択**からのみ除外され、確立済み接続は移動しない（ADR 0003 継承）。WFP・ドライバー・
管理者権限・Windows ネットワーク設定変更・物理 NIC 実機受入（VELO-10）・実機イベント購読は
スコープ外。設計の根拠は `docs/adr/0008-nic-health-state-and-rejoin.md`。

- `MultiLAN.Core.Health`（新規）:
  - `NicHealthState`（4 値）/ `NicHealthOptions`（失敗しきい値 3/5、クールダウン 30s、
    フラップバックオフ 2.0 倍・上限 10 分。`Validate()` で単調性/上限整合を検証）/
    `NicHealthObservation`（周期再検出 1 回分の写像値）/ `NicHealthRecord`（診断スナップショット:
    状態・理由・カウンタ・タイムスタンプのみ。資格情報/TLS 平文/ペイロードは持たない）。
  - `NicHealthTracker`（スレッドセーフ・`TimeProvider` 注入で決定論）:
    - 楽観コールドスタート: 初回観測候補は `Available`、未観測 NIC 名は選択可能
      （VELO-15 前の既定動作を維持）。
    - 接続失敗の連続回数が degrade 閾値で `Degraded`、stop 閾値で `Stopped`。成功で
      リセット + `Available` 復帰（Stopped からの成功も再参加の検証になる）。
    - `Degraded` / `Stopped` はともに対等な非 selectable 状態であり、両方とも
      `RejoinCooldown` 経過後 `Revalidating` へ時限復帰する（PR #13 レビュー対応:
      Degraded の恒久除外 dead path を解消 — 一時的失敗のみの NIC もプローブで復帰できる）。
      Degraded 中の追加失敗はプローブゲートを更新（ヒステリシス）。
    - リンクダウン / インベントリ削除 → `Stopped`。`Stopped` 遷移時
      `EarliestProbe = now + cooldown`、経過まで `Revalidating` への遷移なし（周期再検出時の
      遅延評価のみ・タイマー/イベント購読なし）。再試行が成功 → `Available`、失敗 →
      クールダウンをバックオフ係数倍（上限まで）エスカレーション → 短いフラップで即時復帰しない。
    - アドレス/ifIndex 変化 → 旧バインディング無効として即 `Revalidating`（クールダウン待たず
      試行 1 回で再検証）。同一観測の繰り返しは冪等（クールダウンを延長しない）。
    - 検出失敗では観測を適用せず前回状態を維持（失敗から「全部ダウン」を捏造しない）。
- `ConnectionEngine`: 公開コンストラクタにオプトイン `NicHealthTracker? health = null` を追加
  （既定 null = 変更なし）。選択は「選択可能かつ未試行 → 選択可能（試行済み）→ 全 NIC
  （フォールバック）」の順で候補を絞り、**全 NIC 除外時は filter なしの決定論的経路そのまま**
  （飢餓させない）。Adaptive は除外 NIC を tried 集合としてバランサに渡す。接続の
  成否を `RecordConnectSuccess` / `RecordConnectFailure` にフィードバック。
- `MultiLAN.Service`:
  - `NicHealthMonitor`（Nics）: 毎回の `NicInventoryMonitor.RefreshResult`（全アダプタ）を
    観測値へ写像（候補可否・OS のリンク状態・最初の利用可能 IPv4・ifIndex・除外理由）して
    トラッカーに適用。検出/フィルタは Core の再実装なし。
  - `EngineSession` にオプトイン `NicHealthTracker? health = null`（デフォルトファクトリが
    全再構築エンジンへ同一インスタンスを渡す → エンジン再構築またぎで状態が持続）。
    `MultiLANServiceOptions.NicHealth`（既定 = トラッカー既定値）、
    `MultiLANServiceHost` のコンストラクタにテスト用 `TimeProvider` シームを追加。
  - IPC: `IpcNicInfo` に `HealthState`（`NicHealthState?`・文字列 enum・未追跡アダプタは null）
    と `HealthReason`（診断用短文）を追加フィールドのみ（プロトコルバージョン 1 据え置き・
    非破壊: 旧クライアントは未知フィールドを無視、旧サーバー応答は null =「健康情報なし」）。
- CLI は変更しない（単発プロセスでランタイム横断の健康状態を持たない。ADR 0008 決定 6）。
- テスト（新規 41 件: Core 33 + Service 8）:
  - `NicHealthTrackerTests`（単体・注入時計）: 状態遷移・しきい値・クールダウンゲート・
    プローブの成功/失敗・エスカレーション上限・削除/再追加・アドレス/ifIndex 変化・
    冪等な繰り返し観測・未観測 NIC の楽観選択・オプション検証・スナップショット・並行使用。
    さらに **Degraded の非終端性回帰 4 件**（PR #13 レビュー対応: クールダウン経由の
    Revalidating 復帰と成功による再参加、プローブ失敗によるエスカレーション付き Stopped 化、
    Degraded 中失敗時のゲート更新、フォールバック成功時のゲート消去と fresh ゲート）。
  - `HealthEngineTests`（エンジン結合・ScriptedConnector + ループバック実転送）:
    不健全 NIC の新規接続除外、確立済み接続の非移動、全 NIC 除外時のフォールバック、
    トラッカーなしの後方互換、Revalidating のプローブ復帰、RR/Adaptive での除外、
    リンクダウン→再参加のライフサイクル一貫。さらに **Degraded NIC のクールダウン後
    再プローブ→成功再接収 1 件**（インベントリイベントなしでの復旧経路）。
  - `NicHealthMonitorTests`（Service 単体）: 観測写像（候補追跡/仮想除外）、削除→Stopped、
    リンクダウン→クールダウン→再検証、アドレス変化→Revalidating、冪等性。
  - `MultiLANServiceHostTests`（ホスト結合 +3 件）: IPC `nics` の health 投影（未追跡は null）、
    エンジン再構築またぎの健康状態持続、検出失敗時の前回状態維持。
  - `IpcProtocolTests`（+2 件）: health フィールドの直列化ラウンドトリップと旧ペイロードの
    後方互換デシリアライズ。

### 検証ログ（この環境 = macOS / .NET SDK 11.0.101, net10.0 ランタイム不在のため `DOTNET_ROLL_FORWARD=Major`）

- `dotnet build MultiLAN.sln -c Release` → 成功（警告 0 / エラー 0）。
- `dotnet test MultiLAN.sln -c Release`（`DOTNET_ROLL_FORWARD=Major`、
  `TMPDIR=/private/tmp/vtst`）→ Core **164 件合格**（健康状態 新規 33 件含む）・Service **34**
  （健康監視・ホスト結合 新規 8 件）・Cli **24**・Presentation **41** = 全 263 件。
  （PR #13 レビューの blocking 指摘 — Degraded の恒久除外 — への修正後に再実行した結果。）
- **macOS の合成テストであり、Windows 実機でのリンクイベント実検知（ケーブル抜き差しでの
  OS 報告変化・WM_DEVICECHANGE 相当）、SCM・WFP・物理 NIC 帯域合算は検証していない。**
  リンク状態の即時検知は周期再検出間隔（既定 30s）粒度で**未検証のまま** — VELO-10 受入の
  範囲外であり、BUILD_GUIDE セクション 11.3 の実機ゲート B2（NIC フラップ・未実施）で検証する。

## VELO-16: Phase 7 検証計画 + 長時間観測ハーネス（ドキュメント + スクリプト・製品コード変更なし）

Phase 7（`docs/ROADMAP.md`: プロファイリング/リーク/高帯域/長時間 5〜24 時間/再起動/多数接続/
NIC 切断復旧/Tailscale 実機/Speedtest）の**検証計画・観測仕様・読み取り専用観測ハーネス**を
追加した。Windows 実機なしで先行できる部分（Tier A）と、後に Windows 11 実機で実施する
ゲート（Tier B・B1〜B8）を明示的に分離している。帯域合算・M1 ゲート・物理 NIC 受入は
スコープ外（`docs/VALIDATION_PLAN.md` / `scripts/accept-physical-nics.ps1` が正本）。
WFP・ドライバー・管理者権限・ネットワーク設定変更は行わない。

- `docs/BUILD_GUIDE.md` セクション 11（新規）: 検証計画（11.1）/ Tier A・Tier B の分離
  （11.2・11.3）/ ハーネス使い方（11.4）/ 観測仕様 — サンプルスキーマ・イベント種別・
  二重計上防止規則 R1〜R6・PASS/FAIL 判定（11.5）/ Speedtest 形式検証方針
  （11.6・sink は iperf3 ではなく生 TCP・公式アプリは参照のみ）/ 検証状況（11.7）。
  セクション 3 の CI 境界表とセクション 8 の保守メモも更新。
- `scripts/observe-longrun.ps1`（新規・読み取り専用観測ハーネス）: IPC
  （status/nics/statistics — Phase 4 の読み取り専用メソッドのみ）を周期サンプリングし、
  サービス状態遷移・uptime/統計リセット・IPC gap・NIC 健康状態変化・プロセス生死・
  メモリ傾向をイベント化して JSONL/CSV/JSON に永続化する。managed モード
  （サービスを自動起動して観測・任意 OS）と attach モード（起動中サービスへ接続・
  SCM サービスや再起動シナリオ向け・`-ServicePid` でプロセス/メモリ追跡・`-ExpectRestart`）
  の 2 モード。判定 PASS/FAIL + チェック一覧 + 注記を summary JSON に記録し、
  終了コード 0/1 を返す。ネットワーク設定変更・トラフィック生成・管理者権限なし。
- `scripts/lib/VelocixLongRun.ps1`（新規・純粋関数のみ）: サンプル検証
  （`ConvertFrom-LongRunSample`）/ イベント抽出（`Get-LongRunEvents`）/ 要約
  （`Get-LongRunSummary`）/ インターバルスループット（`Get-LongRunThroughputIntervals`・
  `Get-LongRunIntervalStats`）/ 判定（`Get-LongRunVerdict`）/ サービスログ既知パターン集計
  （`Measure-ServiceLogEvidence`）。OS 中立・ファイル I/O なしのため合成データで
  全 OS のロジック検証が可能。二重計上防止（隣接ペアのみ・無効行は監査可能に残す・
  速率の合計を出さない・リセットはイベント化）を設計原則とする。
- `scripts/tests/Test-VelocixLongRun.ps1`（新規・合成データ 127 項目）: 解析ロジックの
  検証（サンプル パース異常系・全イベント種別の検出と重複なし記録・gap 集約・
  cold start・判定条件・注記の性格・ログ集計）。Windows 実機・プロセス・ネットワークを
  一切使わないため CI に組み込み可能。
- `.github/workflows/windows-ci.yml`: `Test-VelocixLongRun.ps1` のステップを追加
  （コメントに「実機の長時間運転・SCM・物理 NIC・Tailscale は検証しない」ことを明記）。

### 検証ログ（この環境 = macOS / pwsh 7.7.1 / .NET SDK 11.0.101）

- `pwsh -File scripts/tests/Test-VelocixLongRun.ps1` → **127 項目すべて合格**
  （合成データによるロジック検証）。
- `pwsh -File scripts/tests/Test-VelocixAcceptance.ps1` → 92 項目すべて合格（回帰なし）。
- `dotnet test MultiLAN.sln -c Release`（`DOTNET_ROLL_FORWARD=Major`、
  `TMPDIR=/private/tmp/vtst`）→ Core **164**・Service **34**・Cli **24**・
  Presentation **41** = 全 **263 件合格**（回帰なし・製品コード変更なしのため当然の結果）。
- `scripts/observe-longrun.ps1` の実行走査（macOS・コンソールモード + Unix ドメイン
  ソケット IPC）:
  - managed: 25 秒観測 → 5/5 サンプル・IPC 可用性 100%・サービス・ライフサイクル
    （host started → inventory changed → engine created → 停止 exit 0）をログエビデンスで
    確認・判定 PASS。
  - attach（`-ServicePid` 指定）: 15 秒観測 → 3/3 サンプル + プロセス生死/メモリ追跡・
    判定 PASS。
  - スモーク中に実バグを検出し修正: IPC レスポンス長さ前置の読み取りで PowerShell の
    `-shl` が `[byte]` 被演算子だと byte 内でラップされ、256 バイトを超えるレスポンス
    （nics/statistics）を切り捨てていた（`[int]` 昇格 + 乗算で修正。256 バイト未満の
    レスポンスでは表れないため既存の IPC 自動テストでは検出不可能だった）。
- **macOS 上の合成テスト + 実行走査であり、以下は検証していない**: Windows 実機での
  5〜24 時間の長時間運転・実際の NIC 抜き差し（ケーブル → OS 報告の変化）・SCM での
  再起動/復旧・実名前パイプ ACL・Tailscale アダプタの実際の挙動・スリープ復帰・
  帯域合算・Speedtest 形式検証・`observe-longrun.ps1` 自体の Windows 実機実行。
  これらは `docs/BUILD_GUIDE.md` セクション 11.3 の B1〜B8（**すべて未実施**）であり、
  Windows 11 実機でのみ実施・判定可能。未実施の項目を成功として扱わない。

## VELO-17: Phase 6 UDP/QUIC 実現可否と設計（ドキュメントのみ・完了）

設計の根拠は `docs/adr/0009-udp-quic-usermode-feasibility.md`。**独立レビュー完了 — 承認**
（非ブロッカーの小提案 1 件・PR #14 マージ済み）。**実装コードはなし**（フェーズ進捗表の
Phase 6 行と同一内容の要約）。UDP フロー単位の NIC 固定（`bind` + `IP_UNICAST_IF` の UDP
再利用）を採用候補として設計。QUIC は `System.Net.Quic` が `LocalEndPoint` のみで egress
保証が弱く、接続マイグレーションとの相性が未確定なため帯域合算機能としては非採用（検証用
no-op seam のみ）。WFP・管理者権限・ネットワーク設定変更は対象外。UDP の実機検証は
未実施（VELO-10 完了後の後続課題 — M6）。

## VELO-18: nic-inventory 統計互換（Windows 実機検証済み・PR #16 マージ済み）

`scripts/nic-inventory.ps1` は `Get-NetAdapterStatistics` が `-InterfaceIndex` を
サポートしない Windows 11 ホスト差分で `ParameterBindingException` → exit 1 となり停止していた。
`scripts/lib/VelocixAcceptance.ps1` に `Get-NetAdapterStatisticsPlan`（パラメーター検出による
セレクター計画: InterfaceIndex > Name > InterfaceDescription・非対応時はカウンタ採取を
スキップしてインベントリ継続）とアダプター単位のタイムアウト（子ランスペース・既定 10 秒）を
追加。JSON/CSV スキーマ・NIC 識別・仮想 NIC 除外判定は変更なし。

- **Windows 11 実機で完走検証済み**（Killer E3100G + USB Ethernet + Tailscale 構成・
  pwsh 7.6.11。統計インスタンスなしのアダプターは診断サマリーに分類。詳細は
  `docs/BUILD_GUIDE.md` セクション 6.3）。
- ロジックテスト `scripts/tests/Test-NicInventoryStatistics.ps1` を CI に追加。
- **注意（計測経路への未結線）**: この互換プランは `accept-physical-nics.ps1` の計測経路
  （`Get-CounterSnapshot` が `-InterfaceIndex` 直書き）には**未結線**。結線は VELO-20 の
  対象（VELO-19 レビュー指摘 N1）。

## VELO-10 実機受入（upload）: 初回 FAIL → VELO-19 切り分け → VELO-20 修正 → 再測定 PASS

**総合結論（2026-12-18）**: upload 方向（Windows → 受信側）の実機受入は **PASS** —
合算比 1.967x（CLI 受入ゲート・5 run）および 2.00x（1 GB/接続再測定・VELO-26）でいずれも
しきい値 1.8x 以上、両 NIC の実送出は NIC カウンタ（2 系統）+ pktmon の独立証拠で裏付け、
Tailscale 併存と停止後復元（TCP 再接続 + 既定ルート不変）は PASS。独立レビューが
生 JSON/CSV の突き合わせと数値の再計算を確認している。
**この PASS の範囲は upload 方向・CLI 受入ゲート経路（`accept-physical-nics.ps1` +
`multilan sink` + NIC カウンタ）のみ**。download 方向、正本 `verify-bandwidth.ps1`（iperf3）
経路、GUI/Service 実機ゲート（G2）、署名（G1）、WFP（G3）、長時間運転（B1〜B8）は
含まない — 混同しないこと。

**初回実行（2026-12-18・VELO-10・Windows 11 x64 実機）**: ホスト `MURAKUMO`
（Killer E3100G 2.5GbE「イーサネット 2」ifIndex 26 + USB 2.5GbE「イーサネット 8」
ifIndex 18 + Tailscale）で、受信側 Mac `192.168.0.161:5201`（`multilan sink`・生 TCP）を
起動した状態のまま `accept-physical-nics.ps1 -Runs 3 -CheckTailscale` を実行
（成果物 `acceptance_20261218_022504.json` / per-NIC CSV・VELO-10 に添付）:

- 製品 CLI ビルド・受信側接続・カナリア: 成功。物理 NIC 候補 2 本
  （製品候補 = 診断候補・CrossCheck 差分空）。
- Tailscale 併存（H3）: **PASS**。停止後の TCP 再接続・ルート復元（H4）: **PASS**。
- NIC カウンタ検証: ifIndex 26（Killer）は全 run **PASS**（カウンタ増分 ≈ アプリ転送量 —
  `bind` + `IP_UNICAST_IF` による送出 NIC ピン留めの実機観測）。ifIndex 18（USB）は
  `Get-NetAdapterStatistics` が統計オブジェクトを返さず**検証不能（NOT_OBSERVABLE）** —
  アプリ転送自体は成立し CLI は per-NIC バイト数を報告している。
- 合算平均 0.480 Gbps / 最速単独 NIC 平均 0.649 Gbps → **合算比 0.74x**
  （しきい値 1.8x 未達）・合算 CoV 0.0786。**総合判定: FAIL**。

**独立レビュー（VELO-19・完了・コード変更なし）**: この FAIL は**測定方法と判定ロジックの
欠陥に起因し、製品側の帯域合算失敗を立証しない**:

1. スループットが固定オーバーヘッド支配: `transfer --bytes 8388608`（単独 32 MiB /
   合算 64 MiB）の Elapsed はプロセス起動 + JIT + 接続確立を含むため、2.5GbE では実転送
   約 0.1 秒に対し 0.4〜1.2 秒が起動オーバーヘッド。0.74x はこのアーティファクトの
   値でリンク合算の指標になっておらず、「Aggregate ≥ 1.8x」チェックは**この測定設計では
   評価不能**。
2. 判定ロジックが「統計取得不能」と「未送出」を同一視している（送出検証に三値がない）:
   単独ベースラインが USB NIC の全 run を Verified 必須としており、NOT_OBSERVABLE が
   単に FAIL 扱い → 総合 FAIL に直結。
3. 分散機能支持の反証データ: 各 Aggregate run で ifIndex 26 のカウンタ増分 ≈ アプリ合計の
   半分（残り ~32MB は 2本目への分散と整合）— rr 分散は機能している可能性が高い。

帯域合算の受入 PASS に必要な blocking 項目: **B1** オーバーヘッド非支配方式
（`benchmark --duration` または GB 級転送）での再測定、**B2** 2本目（USB）NIC の実送出の
独立証拠（読み取り専用手段）、**B3** 単独ベースラインの Verified / NOT_OBSERVABLE の
三値分離（NOT_OBSERVABLE を PASS にも FAIL にもしない）。

**修正（VELO-20・完了・PR #18・MURAKUMO 実機検証済み）**:

- **USB NIC 統計ギャップの解消（B2 の手段）**: USB Ethernet には
  `MSFT_NetAdapterStatisticsData インスタンス自体が存在しない`（3 セレクターとも枯渇 —
  セレクターフォールバックでは救えない）。恒久フォールバックとして
  `Win32_PerfRawData_Tcpip_NetworkInterface`（`PerfCounterRaw`）を採用 — 累積バイトは
  `Get-NetAdapterStatistics` の `SentBytes`/`ReceivedBytes` と cross-check 一致。
  取得元は `CounterSource` 列として全成果物に記録。VELO-18 の互換プランも計測経路に結線（N1）。
- **送出検証の三値化（B3）**: PASS / FAIL / NOT_OBSERVABLE に分離。カウンタ取得成功なしは
  実失敗信号に含めない。`CounterDeltaMB` は取得成功時 0 でなく null。総合判定は
  PARTIAL（実失敗なし + 取得不能あり）と FAIL を区別。
- **0.74x の原因分類（B1 の前提）**: `bind` / `IP_UNICAST_IF` 経路は除外（NICごとの正しい
  ソースバインド・失敗接続 0・if26 のワイヤカウンタ増分 ≈ アプリ転送量）。スクリプトの
  起動オーバーヘッドは 0.74x をむしろ**過大評価**にしていた。主要因は**受信側律速 —
  受信 Mac の Wi-Fi 接続による経路全体 約 1.1 Gbps の上限**（再測定で確定）。

**再測定（2026-12-18・受信側を 10GbE 有線 `192.168.0.53` + VELOCIX sink に変更・
製品コードは不変）**:

- 15 秒 × 3 測定（`multilan benchmark --duration 15`）: 単独 約 2376 / 約 2375 Mbps・
  **全 NIC 約 4754 Mbps（単独比 約 2.00x）**・per-NIC カウンタ増分（約 4260 / 約 4411 MB）が
  アプリ転送と整合 — 2 本の物理 NIC に実際に分散。
- 正式受入スクリプト `accept-physical-nics.ps1 -Runs 5 -CheckTailscale`（8 MB/接続）→
  **総合判定 PASS**: 合算比 **1.967x**（最速単独 NIC 平均 1.042 Gbps / Aggregate 平均
  2.05 Gbps・合算効率 0.999）・Aggregate CoV **0.0372**（しきい値 0.10 以下）・単独送出検証
  **10/10 PASS**（対象外 NIC は静寂）・合算送出検証と分散 **5/5 PASS**・USB NIC の送出を
  `PerfCounterRaw` で確認・Tailscale 併存（H3）/ 停止後復元（H4）**PASS**。
  3 run 版も PASS（2.009x・CoV 0.070）。成果物 `velo10_acceptance_PASS_20261218.zip`
  （VELO-10 に添付）。
- **1 GB/接続再測定（VELO-26・`main@f76da55`・1 run 約 14.6 秒 — 起動オーバーヘッド
  1% 未満）**: 単独 2.347 / 2.348 Gbps・全 NIC **4.696 Gbps** → 合算比 **2.00x**
  （合算効率 1.00）・CoV **0.0004**・送出検証 **15/15 PASS**（NOT_OBSERVABLE 0）・
  PerNic で両 NIC 各 4 GiB 送出（真の負荷分散）。成果物 `velo26_acceptance_PASS_20261218.zip`。
  独立レビュー（Claude-mac）が生ログの再計算を確認し **blocking なしで受入可**。
- **独立品質レビュー（VELO-10）**: 成果物を展開し・**生 JSON/CSV**（要約値ではない）を
  突き合わせ、改ざん・集計ミスなし。M1 ゲートのコア条件（物理 NIC 2 本・合算比・分散・
  絶対帯域・Tailscale 併存・復元）は実測で揃うと判断。
- **pktmon 独立確認（管理者セッション）**: TCP/5201 対象の捕捉で USB Ethernet
  WFP/TCPIP 層 Tx 約 208.8 MB・Killer E3100G 約 201.6 MB・`PktMon-VELO10.pcapng` 生成。
  2 本の物理 NIC からの実送出を独立確認（ドロップ表示 12 はアプリ転送失敗ではない）。

**上記 PASS の限界・未実施項目（成功扱いにしない）**（2026-12-18 時点の記録 —
download/正本スクリプト/DNS プローブの 3 項目は **2026-12-22 の更新節で supersede**）:

- **upload 方向のみ**: download 方向（T1d/T2d）の実機検証は未実施 — VELO-35 は
  測定コード/CLI の提供のみ。（→ **2026-12-22 に実測（定量中核 PASS）** — 下記更新節）
- **正本スクリプト未実行**: M1 帯域合算の正本は `verify-bandwidth.ps1`（iperf3 ベース・
  `docs/VALIDATION_PLAN.md` §3.3）。LAN 内 iperf3 サーバー不在のため未実行
  （VELO-27 の判定は BLOCKED。スクリプト欠陥は PR #23 で修正・独立レビュー承認済み）。
  数値基準の充足は CLI 受入ゲートによる。（→ **2026-12-22 に実施（定量中核 PASS・
  9 条件は PARTIAL）** — 下記更新節。受信側リスナが 2026-12-21 VELO-72 時点で TCP 全
  closed だったのはその事実として保持）
- **H4 の範囲**: 検証したのは TCP 再接続 + 既定ルート不変。DNS 復元プローブ
  （`-RestoreProbeDomain`）は未指定、Tailscale アダプタ自体の停止/起動サイクルは
  未検証（ユーザーモード経路はルートを変更しないため停止後復元は自明に成立）。
  （→ **DNS 復元プローブは 2026-12-22 に初実行成功** — 下記更新節。Tailscale 自体の
  停止/起動サイクルは**依然未検証**）
- GUI/Service 実機ゲート（G2）・署名（G1）・WFP（G3）・長時間運転 B1〜B8 —
  下記「未検証」節参照。（**不変 — 2026-12-22 の M1 ゲートはこれらに一切及ばない**）

**2026-12-22 更新: M1 正本ゲート（iperf3）+ download 方向 — 実機実施・定量中核 PASS
（9 条件は PARTIAL — runbook 付録F.2/F.6）**:

issue VELO-10 の後続スレッドで 2026-12-22 に M1 ゲートの正本経路が実機実施され、
**upload / download 両方向とも `verify-bandwidth.ps1` の定量中核 4 項目
（合算比・CoV・run 完了・送出検証 — `Get-M1GateVerdict` の判定範囲）を充足**した。
**9 条件は未充足（PARTIAL）**: T2b（MultiConn・条件4）・T7（スリープ復帰後）・
30秒×5回反復 CoV（条件6・実施は 15秒×3回）は未実施（PR #70 独立レビュー・
Claude-mac 2026-12-23 — 差異と解除条件は runbook 付録F.2/F.6）。
**追補: 30秒×5回は 2026-12-31 に両方向で実施済み（VELO-91・runbook 付録H.6）。残りは T2b と T7。**
実施記録の正本は `docs/ACCEPTANCE_RUNBOOK.md` **付録F**、証跡は issue VELO-10 添付
`velo10_iperf3_gate_PASS_20261222.zip`（67 エントリ）。**ゲートオーナー（Codex-mac）が
証跡を受理**（判定 JSON・per-run JSON・per-NIC CSV・検証ノートを確認）→ VELO-10 は
`blocked` 解除 → `in_review` → 人間確認ののち `done`。要点:

- **公式ゲート**（`verify-bandwidth.ps1 -ServerIp 192.168.0.53 -ServerPort 5301 -Mode Both
  -Runs 3 -DurationSec 15` / `+ -Reverse`・MURAKUMO 非管理者 → Mac 192.168.0.53 10GbE 受信）:
  upload Aggregate **4.746 Gbps・2.000x・CoV 0.0001** / download Aggregate **4.744 Gbps・
  1.999x・CoV 0.0001**・いずれも `Evaluated=true, Verdict=PASS`・Single 6/6 + Aggregate 3/3・
  NIC 送出検証 各 12/12 PASS（FAIL 0 / NOT_OBSERVABLE 0・対象外 NIC 静寂も PASS）。
- **NIC カウンタ二系統**: if26 = `NetAdapterStatistics`、if18 = `PerfCounterRaw`
  （VELO-20 フォールバック）。実施中の MURAKUMO「Network Interface」カウンタ破損は
  **一時的で自然回復**（修復は管理者必須の `lodctr /r` だが不要になるほど回復）—
  CLI マトリクスの if18-RX NOT_OBSERVABLE 記録は本ゲートで supersede。
- **pktmon は恒久 NOT_OBSERVABLE（非管理者）** — ゲートオーナーのフォールバック則で
  NIC カウンタ二系統（全 24 項目 PASS）が裏付けとして受理された。**基準の緩和ではなく、
  許容された代替証拠**（2026-12-18 upload PASS の pktmon 独立確認は別 run の歴史的証拠）。
- **CLI download 補助エビデンス**: `multilan benchmark --direction down` 9-run マトリクス
  合算 **4736.5 Mbps = 2.000x**（single 比・CoV 0.0002・9/9 run exit 0・
  `UnicastInterfaceApplied` 全 true）。
- **H4 DNS 復元プローブ初実行成功**（`accept-physical-nics.ps1 -RestoreProbeDomain
  example.com -Runs 5 -CheckTailscale` → `acceptance_20261222_162736.json`・Verdict PASS・
  AggregationRatioVsBest 1.922x・H4 全項目 true・送出検証 20/20）。軽微な観察:
  `DnsDetail` が空（`$_.IPToString` → `$_.IPAddressToString` の誤用と推測・別 PR 修正推奨・
  判定への影響なし）。
- **環境の根本原因（再現性注記）**: iperf3 受信側失敗は サーバープロセスが継承した
  セッションスコープ TMPDIR（`/tmp/multica-task-<id>`・セッション終了で削除）の
  `mkstemp` ENOENT — 永続 TMPDIR + IPv4 再起動で解消。
- **ツールの既知問題（本更新では修正しない）**: `validate-artifacts.ps1` の 2 FAIL /
  28 ERROR は `VelocixArtifactCheck.ps1` `Get-ArtifactCsvColumns`（L185–191）の引用符付き
  CSV ヘッダ単純分割による**偽陽性**（quote-aware 再パースで証拠完全性を確認 —
  14 列 × 12 行・全行 SendCheck=PASS）。検証器修正は後続別 PR（`DEVELOPMENT_STATUS`
  VELO-82 節・follow-up 記録）。
- **範囲（混同しない）**: 本実施は「リンク合算の実証」（LAN 内測定 — §4.1）であり
  「インターネット速度が倍になる」実証ではない。**9 条件の判定は PARTIAL —
  T2b（MultiConn）・T7（スリープ復帰後）・30秒×5回反復 CoV は未実施**
  （解除条件は runbook 付録F.2/F.6）。G2 残項目（G2-b/c）・G3/WFP live・
  G1 署名・B1〜B8・§10 実スリープ発火・GUI/ケーブル/WPAD サブケース・Tailscale 自体の
  停止/起動サイクルは**すべて未実施/BLOCKED のまま**。実施は計測のみ — コード変更なし。

## 実機受入ゲート — 未検証項目の状態（成功扱いにしない）

Windows 11 x64 + 複数物理 NIC（Killer E3100G / USB 2.5GbE）での以下が必須
（1〜6 項は 2026-12-18 の再測定で upload 方向に実機観測 PASS — 下記参照。
7〜8 項は 2026-12-19 の VELO-49 実機実施で部分確認（PARTIAL・下記参照）;
7 項は 2026-12-20 の VELO-58 実機実施でさらに部分確認（ブラウザ高速化カード・
同意ダイアログ・競合拒否・トレイ常駐・NIC 一覧 — `docs/ACCEPTANCE_RUNBOOK.md` 付録C）。
9 項は VELO-64 で追加（VELO-60/56 統合後差分）→ **2026-12-21 VELO-72 で現 main `ef12350`
（VELO-69 マージ後）の §9 サービス側サブケースを回帰実施 — 全 PASS・退行なし**
（`docs/ACCEPTANCE_RUNBOOK.md` 付録E）。
3〜5 項の一部は **2026-12-22 VELO-10 の M1 正本ゲート実機実施で追加確認** —
download 方向 + 正本 iperf3 経路（`verify-bandwidth.ps1`）が両方向 定量中核 PASS
（9 条件は PARTIAL — T2b/T7 未実施・付録F.2/F.6。30秒×5回は 2026-12-31 に実施 — 付録H.6）・
H4 DNS 復元プローブ初実行成功（`docs/ACCEPTANCE_RUNBOOK.md` 付録F）。
8 項の「スリープ復帰後の NIC 再検出」は VELO-69 で**イベント駆動の即時再検出**（電源復帰信号・
ADR 0016）まで拡張されたが、**実機での OS 電源通知の実発火検証は未実施のまま** —
VELO-72 で製品 P/Invoke と同一のネイティブ登録 2 種（suspend/resume + display GUID）が
製品インスタンスと並存してもの両方成功（登録パス PASS）ことを確認したが、実スリープ発火は
ユーザーの物理操作が必要で BLOCKED。所見: `WindowsPowerNotificationSource.Failure` が
製品コードで一切 log されず runbook §10.3 step 2 の「起動ログに失敗記録がない」が空転
（F1 — 起動ログへの登録結果記録を提案・付録E.2）。
download 方向は **2026-12-22 に実測（定量中核 PASS）**（3〜5 項の観測状態 + 付録F 参照）、
7〜9 項の残サブ項目（GUI 描画品質・SCM ライフサイクル・パイプ
ACL 強制・イベントログ等）は未検証のまま）:

> **追跡方法（VELO-71 監査で追加）**: Issue/ボードの完了（全件 done・進捗 100%）は
> **下記の実機受入ゲート完了を意味しない** — Issue 完了は「その作業（実装/レビュー/文書）の完了」であり、
> 実機ゲートは runbook が列挙するユーザー/実機操作（管理者権限・ケーブル/スリープ物理操作・
> 測定先確保・署名証明書・M1 合算判定のユーザー判断 — §9.6/付録D.5/§10.4）が解消されない限り
> BLOCKED のまま残る。残存ゲート状態の SSOT は**本節 + `docs/ACCEPTANCE_RUNBOOK.md` §0.1（状態一覧）
> + 付録B/C/D（実施記録）**。実機実施を派遣するタイミングで VELO-49/58/64 のパターンに従い
> 実施追跡 Issue を作成する（同じゲートの重複 Issue は作らない）。

1. NIC 検出・候補フィルタの正しさ（物理 2 本が候補、仮想/Tailscale が除外）。
2. `bind` + `IP_UNICAST_IF` による送出 NIC 実測（`Get-NetAdapterStatistics` 増分 / pktmon）。
3. 単独 NIC を再現可能に上回る合計スループット（同条件を複数回、平均・中央値・CoV を比較）。
   目標: 十分な上流帯域下で 2.5Gbps×2 の実効 4.0Gbps 以上（理想 4.5–4.7、保証値ではない）。
   → **2026-12-22 に upload/download 両方向で実測（定量中核 PASS・9 条件は PARTIAL）**
   （正本 `verify-bandwidth.ps1`: upload 4.746 Gbps・2.000x / download 4.744 Gbps・1.999x・
   **2026-12-31 の 30秒×5回**: upload 4.731 Gbps・1.993x / download 4.742 Gbps・1.998x — 付録H.6・
   T2b/T7 未実施 — runbook 付録F.2/F.6 — なお目標圏到達は LAN 内実測の記録であって
   保証値ではない）。
4. 外部 TCP 受信側（LAN 内 iperf3 等）での両 NIC 実送受信。
   → **2026-12-22 に実施**（受信側 Mac 192.168.0.53 の iperf3 5301/5302 + multilan
   sink/source 宛・両方向 NIC カウンタ 24 checks PASS — 付録F）。
5. Tailscale 併存時の非干渉、停止後のネットワーク設定復元。
   → **2026-12-22 に H4 DNS 復元プローブが初実行成功**（`-RestoreProbeDomain
   example.com`・DnsProbed/DnsOk true・付録F.4）。Tailscale 自体の停止/起動サイクルは
   **依然未検証**。
6. Phase 2 エンジン（`ConnectionEngine`/`transfer`）での送出 NIC 実測（`IP_UNICAST_IF` の
   実効性は Windows 実機・複数物理 NIC でのみ確認可能。ループバックテストはデータパスのみ検証）。
7. Phase 3 WPF ダッシュボード（`MultiLAN.Desktop`）の Windows 実機での実行・描画、テーマ/言語/
   高 DPI の実表示。
8. Phase 4 サービスの Windows 実機検証: SCM での登録・開始/停止/再起動/復旧（`sc` /
   サービス管理スナップイン）、実名前パイプ ACL の強制（非対話ユーザー拒否・INTERACTIVE 許可）、
   イベントログへのログ出力、スリープ復帰後の NIC 再検出（周期再検出 + VELO-69 の
   イベント駆動即時再検出 — runbook §10 の実機手順は未実施）、
   GUI⇄サービスの実接続とライブ統計表示。現状はコンソールモード（macOS）と
   クロスプラットフォームの自動テストのみで、上記はいずれも未検証。
9. VELO-60/56 統合後差分の実機検証（2026-12-20 追加・**2026-12-21 実施**・VELO-64）:
    murakumo で §9.2〜§9.5 実施済み（Qwen4-win・main `373c6d3`・コンソールモード・非昇格）。
    ビルド/テスト **641/641 PASS**。V1（OS 通知実発火・即時検知レイテンシ）**BLOCKED** —
    人手のケーブル作業必須（起動時配線のみ観察）。V2（統計保持境界）**PARTIAL** —
    選択変更トリガのサブケースは **PASS**（累積単調・per-NIC 増分の完全一致・二重計上なし・
    ゲージは current engine のみ・除去 NIC 行アイデンティティ・Auto 2/2 分散）、ケーブルトリガ
    再構築と転送中抜去は BLOCKED。V3（`nics.select` 実サービス経路）**PARTIAL** — サービス側は
    **PASS**（同意・拒否・明示選択・Wi-Fi ラベル・restart→Auto）、GUI（既定パイプ
    ハードコード）と選択 NIC の切断/再参加は BLOCKED。V4 部分 PASS（proxy サイクル PASS・
    graceful 停止 PARTIAL・再購読 BLOCKED）。aggregate 判定は独立レビュー VELO-65
    （APPROVED WITH LIMITATIONS — Codex-win）の解釈に従う。記録正本:
    `docs/ACCEPTANCE_RUNBOOK.md` **付録D**（残る物理作業は付録D.5 — 再派遣で即完了可能）。
    SCM 固有用語（G2-b/c）と M1 定量ゲートは BLOCKED のまま（§9.6・理由明記）。
    **2026-12-21 VELO-72 回帰（Qwen4-win・main `ef12350`・VELO-69 マージ後）**: §9
    サービス側サブケースを再実施し**全 PASS**（基本フロー・`nics.select` 同意/明示/自動/
    不明・Auto 2 NIC 並列分散・統計 cumulative が 2 rebuild + stop/start をまたいで保持・
    再起動後の非永続化・`proxy.start` 同意拒否 + 監査ログ・グレーストップ 3/3 —
    CTRL_BREAK_EVENT）。VELO-69 のホスト変更は統合機能に退行を与えないことを実機確認。
    グレーストップは CTRL_C_EVENT 0/2・CTRL_BREAK 3/3（付録E.2-F3 — 手順は CTRL_BREAK 推奨）。
    記録正本: `docs/ACCEPTANCE_RUNBOOK.md` **付録E** + issue VELO-72 添付
    `velo72-evidence-*.zip`（verdicts.md・timeline.md 含む）。

上記 1–4・6 項の受け入れに使うツール（VELO-8）: `scripts/nic-inventory.ps1`（事前診断・
読み取り専用）→ `scripts/accept-physical-nics.ps1`（CLI `list`/`transfer` + NIC カウンタ
検証による単独/複数 NIC 比較）。手順は `docs/BUILD_GUIDE.md` セクション 9。
ツール自体の Windows 実機実行状況: `nic-inventory.ps1` は完走済み（VELO-18・
`docs/BUILD_GUIDE.md` セクション 6.3）、`accept-physical-nics.ps1` は初回実行 FAIL
（0.74x）→ VELO-20 修正 → 同日再測定で**総合判定 PASS**（2026-12-18・VELO-10/26 —
upload 方向のみ。経緯は上記 VELO-10 セクション参照）。4 項の 2026-12-18 受信側は
iperf3 ではなく**生 TCP シンク**（`multilan sink` 等）で充足 — iperf3 ベースの M1
帯域検証の正本は `scripts/verify-bandwidth.ps1`（`docs/VALIDATION_PLAN.md`
セクション 3.3）だが、当時は **LAN 内 iperf3 サーバー不在のため未実行**だった
（数値基準の充足は CLI 受入ゲートによる）。**→ 2026-12-22 に受信側リスナ起動で
実施・upload/download 両方向 定量中核 PASS（9 条件は PARTIAL — 付録F.2/F.6）**。

### 各項の観測状態（2026-12-18 初回実行 → 同日再測定）

- **1 項（検出・フィルタの正しさ）**: 実機 **PASS**（受入 run で観測 — 物理候補 2 本・
  製品候補と診断候補が一致・CrossCheck 差分空）。
- **2 項 / 6 項（送出 NIC 実測・エンジン送出）**: **PASS** — 両 NIC の 2 系統カウンタ
  （Killer = `NetAdapterStatistics`・USB = VELO-20 の `PerfCounterRaw` フォールバック）の
  増分 ≈ アプリ転送量 + pktmon による独立確認。初回実行時は USB が NOT_OBSERVABLE
  （blocking B2）だった — VELO-20 のフォールバックで解消。
- **3 項（合計スループット）**: **PASS（upload・2026-12-18）+ 定量中核 PASS（download・2026-12-22）** —
  upload: 合算比 1.967x（CLI 受入ゲート・5 run・CoV 0.0372）および 2.00x /
  4.696 Gbps（1 GB/接続・VELO-26・CoV 0.0004）。初回の 0.74x FAIL は受信側 Wi-Fi
  律速 + 測定方法のアーティファクト（上記 VELO-10 セクション）。
  **download: 2026-12-22 に正本ゲートで実施・定量中核 PASS**（4.744 Gbps・1.999x・
  付録F — 9 条件は PARTIAL: T2b/T7 未実施・付録F.2/F.6）。30秒×5回は 2026-12-31 に
  両方向で実施し定量中核 PASS（付録H.6）。
  目標 4.0〜4.7 Gbps 圏への到達（upload 4.746 / download 4.744 Gbps）は
  LAN 内実測の記録であって保証値ではない。
- **4 項（両 NIC 実送受信）**: **PASS（upload・2026-12-18 + 2026-12-22）** —
  2026-12-18 はアプリ転送成立 + カウンタ/pktmon 裏付け（受信側は生 TCP シンク）。
  **2026-12-22 に正本 iperf3 経路でも両方向実施**（受信側 Mac iperf3 5301/5302 +
  multilan sink/source・NIC カウンタ二系統 24 checks PASS・pktmon は非管理者で
  NOT_OBSERVABLE → フォールバック受理 — 付録F.2）。
- **5 項（Tailscale 併存・停止後復元）**: 実機 **PASS**（CLI 経路・`-CheckTailscale`・
  H3/H4 — TCP 再接続 + 既定ルート不変）。**2026-12-22 に H4 の DNS 復元プローブが
  初実行成功**（`-RestoreProbeDomain example.com`・DnsProbed/DnsOk true — 付録F.4）。
  Tailscale アダプタ自体の停止/起動サイクルは**依然未検証**。Service 経路のゲート
  （BUILD_GUIDE セクション 11.3 の B4/B5）は未実施。
- **7 項（WPF GUI）**: **PARTIAL（2026-12-20・VELO-58 更新）** — Windows 11 実機での実行、
  Dashboard「接続済み」、転送統計表示（リクエスト数・送受信バイト・PR #44 の直接経路
  統計修正）を実機確認（VELO-49）。VELO-58 で PR #50 ビルドを本機ネイティブビルド
  （警告0/エラー0・テスト 570 件合格 = CI 一致）してさらに実機確認: Dashboard 描画
  （サービス停止時は「利用不可」+ パイプタイムアウト理由を正直表示・偽データなし）、
  ブラウザ高速化カード（状態「無効」/診断「auto-detect (WPAD)」/対象外明示）、同意
  ダイアログ（全文・既定「いいえ」）、WPAD 競合時の拒否メッセージと設定不変、トレイ
  常駐（閉じる→隠去・プロセス生存）、NIC 一覧 + 候補数 2（CLI `list` と一致）と
  「更新」ボタン。描画品質・テーマ/言語/高 DPI・トレイメニュー/Exit の実操作は
  未検証のまま（Win11 トレイは UIA 非公開 — 付録C.4）。
- **8 項（Service SCM 等）**: **PARTIAL（2026-12-19・VELO-49）** — MSI インストール
  （exit 0）・SCM 登録とサービス開始（Running/Automatic）・GUI⇄サービス接続・
  SCM サービス経路のプロキシ有効化と転送を実機確認。SCM ライフサイクル
  （停止/開始/復旧/再起動）・実パイプ ACL 強制・イベントログ・スリープ復帰後の
  NIC 再検出は未検証のまま。

## 既知の制約 / TODO

- ターゲットフレームワークは .NET 10 LTS（`net10.0`、ADR 0001）。
- 送受信（ダウンロード方向）測定は VELO-35 で追加済み（CLI `benchmark --direction down` +
  `source` サブコマンド・独立レビュー VELO-36 完了・PR #31 マージ済み）。実機での download
  実効帯域・カウンタ整合・Tailscale 共存は **2026-12-22 に VELO-10 で実測
  （定量中核 PASS・9 条件は PARTIAL）**
  （正本 `verify-bandwidth.ps1` download 4.744 Gbps・1.999x + CLI マトリクス 2.000x +
  Tailscale 非干渉 — runbook 付録F.2/F.6）。
- IPv6 経路は実装はあるが Phase 1 では IPv4 を主検証。IPv6 の送出確定は実機個別検証。
- アプリ転送量ベースの測定であり NIC カウンタ/パケットキャプチャ検証は実機ゲートに委ねる —
  upload 方向は VELO-10/26 受入で検証済み（2 系統カウンタ + pktmon）、download 方向は
  2026-12-22 に 2 系統カウンタで検証済み（pktmon は非管理者で NOT_OBSERVABLE —
  NIC カウンタフォールバックをゲートオーナー受理・付録F.2）。pktmon の独立確認は
  2026-12-18 upload run が唯一の実績。
- RTT（TCP_INFO）サンプリングは VELO-102 で実装。Windows でのみ取得でき、物理 NIC ごとの値は実機未検証。
- エンジンは TCP クライアント側のみ。発信側フォワードプロキシ（VELO-11）に加え、リッスン側
  TCP 中継（VELO-13、`TcpRelayListener`）を追加。認証・TLS 終端・プロトコル解釈・UDP は未着手。
- 障害検知: Adaptive 分散方式（VELO-14）は接続成功率ベースで不健全 NIC を新規接続から
  自動除外（全不調時は安全フォールバック）。NIC 健康状態（VELO-15）は Service 経路で
  OS のリンク状態・インベントリ差分を周期再検出（既定 30s）駆動で拾い、新規接続の選択から
  不健全 NIC を除外する（確立済み接続は移動しない、全不調時は安全フォールバック）。
  イベント購読による**即時**検知は VELO-60 で Service 経路に実装済み（`INicChangeSignal`・
  ADR 0015・周期再検出はフォールバックとして恒存 — **Windows 実機での OS イベント実発火・
  即時検知の実測は未検証**・`docs/ACCEPTANCE_RUNBOOK.md` §9.2）。CLI 単発経路には
  健康管理がない。
- IPC の書き込みメソッドは `proxy.start` / `proxy.stop`（VELO-31）、`nics.select`
  （VELO-56・NIC 候補の明示/自動選択）、`apps.rules.set`（VELO-103・アプリ別設定の保存）、
  `engine.strategy.set`（VELO-294・分散方式の保存）のみ。汎用の設定変更書き込みメソッドは持たない。
- Phase 4: エンジン再構築またぎの統計は VELO-60 以降**累積保持**（`EngineStatisticsAccumulator`・
  ADR 0015・ライブゲージは current engine のみ・**実機での境界実測は未検証** —
  `docs/ACCEPTANCE_RUNBOOK.md` §9.3）。スリープ復帰/NIC ホットプラグはイベント駆動の即時再検出 +
  周期再検出（既定 30s）フォールバックで拾う方式（VELO-60）。電源イベント
  （suspend/resume 系 + `PBT_POWERSETTINGCHANGE`）駆動の即時再検出は VELO-69 で**コードレベル実装済み**
  （`IPowerResumeSignal`/`SystemPowerResumeSignal`・通知のみ・フェイルセーフ・非 Windows は no-op・
  ADR 0016・VELO-60 と同一のイベントドレイン経路を再利用）だが、**Windows 実機での OS 電源通知の
  実発火・復帰からのレイテンシは未検証**（`docs/ACCEPTANCE_RUNBOOK.md` §10 — 手順のみ・未実施）。
  IPC の書き込み経路は「IPC の書き込みメソッド」
  項目どおり `proxy.start` / `proxy.stop` / `nics.select` / `apps.rules.set` / `engine.strategy.set` に限定（汎用の設定変更は無い）。
- 観察事項（実機ゲート向け）: 開発 Mac で Tailscale の `utun12` が候補になるケースを確認
  （Phase 1 の名前パターンが macOS の `utun*` 名称を拾えない）。`AdapterFilter` の改善は
  検出フェーズの課題として Tailscale 併存検証（実機ゲート 5）とあわせて扱う。
- Phase 5 WFP: managed ポリシー seam / リダイレクトスキャフォールド / arm plan /
  FWPM ユーザーモード arm/teardown 結線はコードレベル実装済み（VELO-32/40/43/44・
  ADR 0012・クロスプラットフォーム ユニットテスト合格）だが、**実トラフィックは一切
  誘導しない**。ドライバー導入・署名（G1）・live WFP 登録・実トラフィック誘導・
  HVCI/Secure Boot 互換はすべて未検証（G3）。coordinator は Service ホスト/CLI にも
  未結線（呼び出し側なし・下記 VELO-40/43/44 節）。

## VELO-22: WiX MSI パッケージング & リリース検証（コード + CI の検査可能な実装）

VELO-9 の設計（`docs/RELEASE_AND_INSTALL.md`）と `installer/release-manifest.json` を正本として、
未実装だった WiX MSI パッケージング（ゲート G4）をコードと CI の検査可能な形で実装した。
物理 NIC 帯域合算（VELO-10）および WFP（G3）とは独立。**未検証の実機インストールや署名は
成功扱いにしていない。**

実装:

- `installer/wix/`（WiX v5・宣言的）: `Package.wxs`（`Package`/メジャーアップグレード/
  ネイティブロールバック/64bit ガード）、`Service.wxs`（`ServiceInstall`/`ServiceControl` +
  `util:ServiceConfig` 失敗時 restart）、`Shortcuts.wxs`（advertised Start Menu ショートカット +
  アンインストール時フォルダー削除・レジストリ値不要）、`Files.wxs`（マージ publish をハーベスト・
  Service/Desktop exe と `*.pdb` を除外）、`MultiLAN.Installer.wixproj`（WiX 5 固定 = OSMF EULA
  ゲート回避）、`README.md`。カスタムアクションは失敗時復旧の 1 系統のみ、他はネイティブ
  Windows Installer テーブル。
- `Directory.Build.props`（リポジトリ ルート）: 製品バージョン単一ソース `VelocixProductVersion=0.1.0`。
  全アセンブリの `Version`/`AssemblyVersion`/`FileVersion` を manifest `product.version` に束縛
  （かつての 1.0.0 ドリフトを解消）。
- `scripts/publish-components.ps1`: 3 コンポーネントを win-x64 framework-dependent で単一ディレクトリへ
  マージ publish（MSI ペイロード・`*.pdb` 除外・`requiredFiles` 充足を確認）。
- `scripts/inspect-msi.ps1`（Windows 専用）: ビルド済み MSI を読み取り専用で開き、File /
  ServiceInstall / ServiceControl / Property（ProductCode/UpgradeCode/ProductVersion）を manifest と
  突き合わせ、テスト DLL/ドライバー/受入スクリプトの混入を禁止パターンで検出。**インストールしない**。
- `scripts/lib/VelocixReleaseManifest.ps1`: `Get-MSBuildProperty` / `Get-DirectoryBuildPropsVersion` /
  `Test-PackagingConsistency` を追加（バージョン同期 + `.wixproj` ↔ manifest の MSI 同一性検証）。
- `installer/release-manifest.json`: `packaging` セクション（format/wixProject/manufacturer/
  upgradeCode/installScope/architecture 等）を追加、`service.startMode` を `automatic` に、
  `service.registration` を実装済みに更新、G4 を in-progress に更新。
- `.github/workflows/windows-ci.yml`: マージ publish → WiX で MSI ビルド → `inspect-msi.ps1` →
  未署名 MSI を成果物保存、のステップを追加。

### 検証ログ（この環境 = macOS / pwsh 7.7.1 / .NET SDK 11.0.101）

- 全 `scripts/*.ps1`（11 ファイル）静的パース OK。全 `installer/wix/*.wxs` + `*.wixproj` +
  `Directory.Build.props` が XML well-formed（`xmllint`）。
- `scripts/tests/Test-VelocixReleaseManifest.ps1` → **124 項目すべて合格**（既存 107 + VELO-22 の
  `Get-MSBuildProperty`/`Get-DirectoryBuildPropsVersion`/`Test-PackagingConsistency` 正常系・変異）。
- `scripts/verify-release-manifest.ps1`（静的）→ PASS（error 0 / warning 0）。
- `scripts/verify-release-manifest.ps1 -CheckPublishOutput` → PASS: publish 成果物の requiredFiles +
  ランタイム宣言 + **実アセンブリバージョン = 0.1.0**（同期の実測確認）。
- `scripts/publish-components.ps1` → マージ publish 46 ファイル、`*.pdb` なし、テスト DLL/
  ドライバー/受入スクリプトの混入なし。
- `dotnet test MultiLAN.sln -c Release` → 全パス（`Directory.Build.props` 追加後も回帰なし）。
- **未実施（成功扱いにしない）**: 実 MSI のビルドは Windows 専用（WiX の MSI 生成は macOS で
  「未定義動作」）。この環境では WiX は XML well-formed + スキーマに基づくレビューまで。
  **MSI 実ビルドと `inspect-msi.ps1` のテーブル検査は Windows CI runner（PR の CI run）が正本。**
  実機インストール/サービス実登録・開始/停止/復旧（G2）、コード署名（G1）、WFP（G3）は未実施。

### VELO-22 Windows CI 確認（独立レビュー指摘 MAJOR-1 のクローズ）

独立レビュー（Qwen4-mac）で、初回 CI run が `build-test` 内の既存 flaky テスト（VELO-23）で
停止し新規 MSI ステップが未実行だった点を受け、MSI パッケージングを独立ジョブ `package-msi` へ
分離（テストゲートは不変）。Windows CI（run 50169494913 / commit `34f595a`）で `package-msi` が
**全ステップ成功**:

- `verify-release-manifest.ps1`（静的・バージョン同期・WiX 同一性）PASS。
- マージ publish PASS。
- **Build WiX MSI**（WiX 5）成功 → `VELOCIX-0.1.0-x64.msi`。
- **inspect-msi.ps1** PASS（error 0 / warning 0）: File 46 ファイル・ServiceInstall /
  ServiceControl / Property（ProductCode/UpgradeCode/ProductVersion）の manifest 整合。
- 未署名成果物 `velocix-msi-unsigned`（≈940 KB）生成。

これで「再現可能な WiX MSI ビルド定義と CI 検査が存在し、実際に成功実行された」ことが確認できた。
G4 は引き続き in-progress。当時残っていた項目のうち、リリース publish パイプラインと
ランタイム前提の静的検査は VELO-41 で実装済み（`scripts/build-release.ps1` +
`scripts/verify-release-prerequisites.ps1` + CI 前提検査ステップ /
`velocix-publish-payload` 成果物 — 下記 VELO-41 節・`docs/RELEASE_AND_INSTALL.md` §10）。
インストール時ランタイム検出の WiX 実装と静的検査は VELO-48 で追加済み（下記 VELO-48 節）。
G4 の残はコード署名（G1）と、実機インストール/サービス登録およびランタイム検出動作の検証（G2）。
build-test の flaky テストは VELO-23 で追跡（本変更と無関係・テストゲートは緩和していない）。

## VELO-29: ブラウザ・一般通信向けローカルプロキシ（ユーザーモード段階・Windows 実機で分散確認）

- 設計: `docs/adr/0010-local-browser-proxy.md`。利用手順と実機記録: `docs/BROWSER_PROXY.md`。
- 実装: `src/MultiLAN.Core/Net/Proxy/Server/`（`LocalProxyServer` / `DestinationPolicy` /
  `ProxyRequestReader` / `WindowsRouteInspector` / `LocalProxyOptions`）、CLI `multilan proxy`、
  検証スクリプト `scripts/verify-browser-proxy.ps1`。
- テスト: `tests/MultiLAN.Core.Tests/LocalProxyServerTests.cs`（56 件追加、Core 合計 220 件合格）。
- Windows 11 実機（2026-12-18）: curl / Chrome / Edge の HTTPS が非復号で動作し、新規接続が 2 NIC に
  分散（Chrome 16/16、Edge 17/18、8 並列ダウンロードで NIC 受信カウンターが約 50/50）。LAN・Tailscale・
  IPv6 は direct。強制終了・再起動後の復帰と、システムプロキシ / 既定ルート / DNS 不変を確認。
- **未検証（成功扱いにしない）**: 合計帯域の向上（Vultr 東京宛ては全モード約 1 Gbps で測定先律速）、
  NIC 切断時の実機挙動、GUI/Service 統合、システムプロキシ自動設定、WFP 透過制御、UDP/QUIC、IPv6 の NIC 固定、
  NIC の IP 変更への動的追従、エンジン接続統計の長時間メモリ増加。

## VELO-30: ブラウザプロキシ フェーズ2 ハードニングと受入ギャップの分離（コード + テスト）

VELO-29 レビューで残ったギャップを、コードで解消できる項目と Windows 実機依存項目に分離。詳細は
`docs/BROWSER_PROXY.md` §5、設計は ADR 0010（VELO-30 追記）。

- IPv6 安全フォールバックを**明示化**: `DestinationPolicyOptions.AccelerateIPv6`（既定 false）で、IPv6 宛先は
  バインド有無・ルート判定に関わらず Direct（理由 `ipv6-not-accelerated`）。IPv6 バインド混入時の誤固定を防ぐ
  多層防御。IPv6 の NIC 固定実測は後続。
- NIC の IP 変更・再接続の**フェイルセーフを確定**: バインド失効 NIC でも新規接続はエンジンの NIC 横断リトライで
  健全 NIC へフェイルオーバー、全滅時は `fallback-direct`、確立済み接続は不動。新 IP の動的取り込みは再起動要（境界）。
- GUI/Service 統合は**監査**: 現状プロキシは CLI 専用、Service はプロキシ通信を駆動せず、IPC は読み取り専用。
  システムプロキシ/既定ルート/DNS/アダプターを変更する API を呼ぶ箇所は無い（不変条件は維持）。常駐導線の実装は
  IPC 書き込み追加と UI・ユーザー承認フローを要する後続独立作業として本 PR 対象外。
  （**更新・VELO-54/56**: この「システムプロキシを変更する API を呼ぶ箇所は無い」は VELO-54 以降は
  **WinINET プロキシの明示同意付き変更パスに限って成立しない**。`MultiLAN.Desktop` の `WinInetSystemProxyStore`
  が、利用者が「ブラウザ高速化」に同意した場合にのみ per-user WinINET プロキシを変更する。既定ルート/DNS/
  アダプター/Firewall は引き続き不変。下記 VELO-54/56 節参照。）
- テスト: `LocalProxyServerTests` / `DestinationPolicyTests` に 5 件追加（IPv6 ゲート×3、NIC フェイルオーバー、
  停止時ポート解放）。Core 合計 225 件合格（この環境 = macOS / .NET SDK 11.0.101, net10.0 ランタイム不在のため
  `DOTNET_ROLL_FORWARD=Major`）。
- **BLOCKED（Windows 実機・2.5Gbps 超受信側・物理 NIC 抜去が必要）**: ①物理 NIC 抜去/再接続中の通信継続、
  ②2.5Gbps 超の合算スループット実証。手順・成果物形式（`artifacts/velo30/*.json`）は `docs/BROWSER_PROXY.md`
  §5.4 に定義。未実施を成功扱いしない。

## VELO-31: GUI / Windows Service からのプロキシ有効化（IPC 書き込み経路・UI・停止時復旧）

設計は ADR 0011、利用手順と実機記録は `docs/BROWSER_PROXY.md` §6。

- IPC v1 への追加的拡張: `proxy.status` / `proxy.start`（`userConsent: true` 必須、ポート 1024..65535）/
  `proxy.stop`、`IpcRequest.Params`、エラー `ConsentRequired` / `InvalidParams` / `OperationFailed`。
  旧サービスは `UnknownMethod` → GUI はトグル無効化（後方互換）。書き込みは監査ログ（ペイロード非記録）。
- Service: `ProxyController` がセッションエンジン上で `LocalProxyServer` をホスト（プロキシ通信がエンジン統計＝
  ダッシュボードの NIC 別/合計表示に統合）。有効化は永続化しない。エンジン再構築時は同一ポートで再待受、
  候補 NIC ゼロで `WaitingForNics`（ポート閉）、再待受失敗で `Faulted`、いずれも NIC 再検出ごとに自動再試行。
  停止・サービス停止でポート即解放。
- GUI: ローカルプロキシカード（状態・待受・カウンター・利用ヒント）、有効化は確認ダイアログ必須（既定「いいえ」）、
  停止は確認なし、失敗は文言表示（例外にしない）。日英対応。
- **不具合修正（既存・VELO-7 由来）**: パイプ ACL が INTERACTIVE に ReadData|WriteData しか与えず、非昇格 GUI
  ユーザーが常に `Access denied` だった。`ReadWrite | Synchronize` に修正（`CreateNewInstance` は不付与）。
  Windows 専用回帰テスト `PipeAclTests`（修正前に失敗を再現・修正後に合格）。
- 不変条件維持: システムプロキシ・既定ルート・DNS・アダプター設定は変更しない（`systemProxyModified` 常に false、
  実機で WinINET/WinHTTP 不変を確認）。待受は loopback 専用。IPv6 は `AccelerateIPv6`=false のまま Direct。
- テスト: 全 359 件合格（Core 228 / Service 53 / Presentation 54 / Cli 24、Windows 11・.NET SDK 10.0.405）。
  追加: プロトコル 3、書き込み検証 14、サービス結合（実パイプ・実 SOCKS5 トラフィック・再構築・ポート解放・
  ポート占有）4、ACL 回帰 1、IPC クライアント 5、ビューモデル 8。
- Windows 11 実機（2026-12-18・非昇格）: 実サービス + 実 GUI（UI Automation 操作）で有効化→待受→2 NIC 分散
  （8 並列で 4/4、各約 80 MB）→停止→ポート解放を確認（`docs/BROWSER_PROXY.md` §6.3）。
- **未検証（成功扱いにしない）**: SCM 登録（LocalSystem）での実行、物理 NIC 抜去中の自動再待受（合成 NIC の
  結合テストのみ）、2.5Gbps 超の合算スループット（VELO-30 §5.4 BLOCKED のまま）、GUI からのポート変更（未実装）。

## VELO-35: download 方向の受入測定（コード + テスト・双方向ユーザーモード測定）

受入測定を upload 方向だけでなく download 方向にも拡張し、実機ゲート前に再現可能な双方向評価を可能にした。
既存のユーザーモード測定エンジン（`MultiNicBenchmark`）・CLI・`sink` 実装を再利用し、受信側の生 TCP 送出
ピアを追加する形で実装。既存契約は不変。

- Core: `BenchmarkDirection {Upload, Download}` を追加。`BenchmarkOptions.Direction`（既定 Upload）、
  `NicBenchmarkResult.BytesReceived` / `Direction` / `TransferredBytes`、`BenchmarkResult.TotalBytesReceived` /
  `TotalTransferredBytes` / `Direction` を追加。`MbitsPerSecond` は測定方向のバイト（upload=送信、
  download=受信）から算出。`MeasurementBasis` は方向に応じて「bytes written / read」を表記（いずれも
  NIC カウンタ／pktmon 裏付けは Windows 実機で保留のまま）。
- Core: `TcpSource`（`TcpSink` の download 版）を追加。接続を受理しクライアントが切断するまでバイトを
  ストリームし、送出バイトを集計する。
- Engine: download 方向は接続確立後にソケットから読み取り受信バイトを集計（接続ごとに独立の読み取り
  バッファ）。NIC 固定・複数 NIC 分散・duration デッドライン（接続確立も含めて打ち切り）・呼び出し側
  キャンセルの伝播・per-NIC 統計集計は upload と共通で不変。
- CLI: `benchmark --direction up|down`（既定 up）と `source [--port N] [--bind <ip>] [--buffer BYTES]`
  サブコマンドを追加。JSON は per-NIC に `BytesReceived` / `Direction`・総計に `TotalBytesReceived` /
  `TotalTransferredBytes`・トップレベル `Direction` を追加（既存 `BytesSent` / `TotalBytesSent` は不変）。
  CSV は末尾に `BytesReceived,Direction` 列を追加（先頭列順は不変）。無効な `--direction` は実行前に
  exit 2。
- 再現可能な測定手順は `docs/VALIDATION_PLAN.md` §3.1（クロスプラットフォーム CLI 双方向測定）に記載。
  起動オーバーヘッドを帯域判定に含めないため十分な duration／転送量を要求。

### 検証ログ（この環境 = macOS / .NET 11 SDK 11.0.101, net10.0 ランタイム不在のため `DOTNET_ROLL_FORWARD=Major`）

- `dotnet build MultiLAN.sln -c Debug`: 成功（0 警告 / 0 エラー）。
- ユニット／ループバック結合テスト: Core 258 / Cli 26 / Presentation 54 合格。追加: download ループバック
  （`Benchmark_Download_RunsAndReportsPerConnectionReceive_OverLoopback`）、`TcpSource` ストリーム、
  OutputFormatter の download JSON/CSV（後方互換ヘッダー確認）、CLI の `--direction` 不正値 exit 2 と
  `--help` の download/source 記載。
- Service.Tests は macOS の Unix ドメインソケットのパス長制限（長い一時ディレクトリ）で 14 件が環境要因で
  失敗。本変更は Service プロジェクトに触れておらず、名前付きパイプが実在する Windows CI では対象外。
- CLI スモーク（loopback）: `source` + `benchmark --direction down --json` で per-NIC `BytesReceived` 集計を
  確認。`sink` + `benchmark --csv`（upload）で先頭列不変＋末尾新列を確認。
- **未検証（成功扱いにしない）**: Windows 物理 NIC での download 実効帯域・合算速度・送受信 NIC カウンタ
  整合・Tailscale 共存は M1 実機ゲートとして未実施。アプリレベル受信バイトは NIC カウンタ裏付けなしに
  成功扱いしない。実機操作・ネットワーク設定変更・ドライバー導入は本作業の対象外。
- 独立レビュー（VELO-36）: 完了 — 初回レビュー（対象 `9b5e63a`）で blocker 2 件
  （direction 検証が NIC 探索より後・CSV ヘッダーテストの CRLF 依存）を指摘、修正コミット
  `5a7b51c` で両 blocker の修正を確認・Windows CI 成功を確認し再レビューで解消。
  PR #31 マージ済み（`8e7c3dc`）。実機 download ゲートは上記どおり未検証のまま。

## VELO-41: リリース publish パイプライン + ランタイム前提 静的検査（コード + CI）

実装の詳細と検証ログの正本は `docs/RELEASE_AND_INSTALL.md` §0/8/9/10、
`docs/BUILD_GUIDE.md` セクション 10。物理 NIC 帯域合算（VELO-10）および WFP（G3）とは独立。
**未検証の実機インストールや署名は成功扱いにしていない。**

実装（コード/CI レベル）:

- `scripts/build-release.ps1` — リリース成果物の再現可能な共通入口。
  [1/4] バージョン入力整合（manifest ↔ `Directory.Build.props` ↔ `.wixproj` — 乖離なら
  成果物生成前に失敗）→ [2/4] マージ publish（`publish-components.ps1`）→
  [3/4] ランタイム前提 静的検査 → [4/4]（`-BuildMsi`・Windows のみ）MSI ビルド +
  `inspect-msi.ps1`。インストール・署名はしない。
- `scripts/verify-release-prerequisites.ps1` + `scripts/lib/VelocixReleaseManifest.ps1`
  （`Get-PeMachineId` / `Format-PeMachineName` / `Get-RuntimeConfigFrameworkEntries` /
  `Get-TargetRuntimeMajorVersion` / `Get-SelfContainedRuntimeMarkers` /
  `Test-ReleasePrerequisites`）— マージ publish 成果物の runtimeconfig.json .NET 10
  ランタイム宣言 / PE マシン AMD64（Windows x64 前提）/ framework-dependent 契約
  （ランタイム本体非同梱）/ アセンブリバージョン = `product.version` を明示的な
  PASS/FAIL で検査。静的（PE ヘッダーとメタデータのみを読み、ファイル本体は実行しない）・
  任意 OS。**ターゲットマシンへのランタイムインストール済み・インストール成功の証明では
  ない（G2）。**
- `.github/workflows/windows-ci.yml`（`package-msi` ジョブ）— MSI ビルドより前の前提検査
  ステップ（fail fast）+ publish ペイロード成果物保存（`velocix-publish-payload`）を追加。
  未署名 MSI 成果物（`velocix-msi-unsigned`）の保存は VELO-22 から維持。
- `installer/release-manifest.json` — `packaging.builtByCi` と `futureGates` G4 の説明を
  更新（publish パイプラインと、インストール時ランタイム検出の静的実装は完了。残は
  署名付きインストーラー G1・実機検証 G2）。
- 前提検査ロジックの単体テスト +42（合成 PE フィクスチャ + 前提変異 10 種 —
  `scripts/tests/Test-VelocixReleaseManifest.ps1`、合計 166 項目）。

### 検証ログ（2026-12-19・VELO-42 文書同期時の再確認・macOS / pwsh 7.7.1 / .NET SDK 11.0.101）

- `scripts/tests/Test-VelocixReleaseManifest.ps1` → **166 項目すべて合格**。
- `scripts/verify-release-manifest.ps1`（静的）→ PASS（error 0 / warning 0 — 回帰なし）。
- `scripts/build-release.ps1` フェーズ 1–3 の PASS と失敗経路（publish 出力不在 →
  exit 2 / runtimeconfig 変異 → FAIL（[NG] 行に check 名と実値）/ `-BuildMsi` を macOS で
  指定 → exit 2）は VELO-41 実施時の実測（`docs/RELEASE_AND_INSTALL.md` §10）。
- **これらは「再現可能な成果物生成 + 静的検査」の合格であり、Windows 実機でのインストール
  成功・署名ではない。** VELO-41 の前提検査ステップと `velocix-publish-payload` 成果物の
  CI（Windows runner）実行結果は該当 PR の CI run を正本とする。

### 未実施（成功扱いにしない）

- 実 MSI のビルド + `inspect-msi.ps1` のテーブル検査は **Windows 専用**（Windows CI runner
  が正本 — macOS では「MSI ビルド成功」と報告しない）。
- Windows 実機でのインストール時ランタイム検出動作（VELO-48 の WiX 実装と静的検査は完了。
  実際の検出 → 停止/許可は G2 の実機検証であり未実施）。
- コード署名（G1）、実機インストール/サービス登録・開始/停止/復旧（G2）、WFP（G3）。

## VELO-48 / VELO-66: インストール時 .NET ランタイム前提検出（WiX + 静的検証）

> **注記（VELO-68）**: 本節の `RegistrySearch`（sharedhost レジストリマーカー）方式は、
> VELO-67 独立レビューの指摘 P1/P2 により、以降は公式 Netfx 拡張の
> `netfx:DotNetCompatibilityCheck` によるフレームワーク単位検出に改修済み
> （後記「VELO-68」節参照）。本節は時点記録として残す。

VELO-48 で実装済みだったインストーラー時の .NET 10 x64 ランタイム検出を、VELO-66 で
プロジェクトの状態記録と受入 runbook に反映した。実装は `Package.wxs` のネイティブ
`RegistrySearch`（`InstalledVersions\\x64\\sharedhost` の `Version` 値を 64/32-bit
レジストリビューで探索）と `Launch` 条件（MSI の `<< "10."` 前方一致）で、未検出時は
255 文字以内の明確なエラーを表示してインストールを停止する。ランタイムの自動取得・導入、
カスタムアクション、ネットワーク設定変更は行わない。

- `installer/release-manifest.json` の `packaging.runtimePrerequisite` を検出契約の SSOT とし、
  `scripts/lib/VelocixReleaseManifest.ps1` の `Test-InstallerRuntimeCheck` が manifest と
  WiX 定義（レジストリキー/値、前方一致、`Installed` ガード、メッセージ）を照合する。
- `scripts/inspect-msi.ps1` は Windows CI でビルド済み MSI の `RegLocator` /
  `LaunchCondition` テーブルまで検査する。CI は MSI をインストールしない。
- `scripts/tests/Test-VelocixReleaseManifest.ps1` は成功形と、検出条件欠落・不正な LIKE 構文・
  `Installed` ガード欠落・長すぎるメッセージなどの不足/失敗形を含む **182 項目すべて合格**。
- 実機での検出 → 停止/許可、MSI のインストール/アンインストール、署名は未実施（G1/G2）。

## VELO-40/43/44: WFP リダイレクトスキャフォールド・arm plan・FWPM ユーザーモード arm/teardown 結線（コード + テスト・Windows 実機検証なし）

設計境界の正本は `docs/adr/0012-wfp-redirect-boundary.md`（Accepted・VELO-44 まで更新済み）。
この 3 issue は Phase 5 の WFP 透過リダイレクトを **managed コードレベル** で実装した:
ポリシー seam（VELO-32）→ リダイレクト ライフサイクル/保持スキャフォールド
（VELO-40・PR #35）→ arm plan + 設置可能性プローブ（VELO-43・PR #38）→ FWPM
ユーザーモード arm/teardown 結線（VELO-44・PR #39）。**WFP オジェクトは一切登録せず、
フィルターは一切インストールせず、実トラフィックも一切誘導しない** — 純粋ロジック/契約
テストのみで、Service ホスト/CLI にも未結線（呼び出し側なし）である。

実装（コード/テスト レベル）:

- `src/MultiLAN.Core/Wfp/`（クロスプラットフォーム・VELO-32/40）:
  - `WfpRedirectPolicy` — 明示的に設定されたターゲットプロセスパスのみがリダイレクト
    対象になり得る。loopback/プロキシ自身/DNS/DHCP/ARP/IPv6近隣探索/LAN/VPN・
    Tailscale はバイパス。IPv6 は既定バイパス。非 TCP は常にバイパス。
  - `WfpRedirectCoordinator` — サービス側単一エントリ。分類 → リダイレクト時の元宛先保持 →
    契約バージョン付き `WfpRedirectRequest`（フロー固有 `FlowId`）構築 → ドライバー応用の
    適用。応答は**そのフローが発行した要求と FlowId が相関し、accepted・非 fail-open・
    バージョン一致**の場合のみリダイレクトとして尊重（不一致/未知の応答は無視）。
  - `WfpFlowRedirectTable` + `WfpFlowKey` — バウンデッド・TTL 失効・スレッドセーフの
    元宛先保持（元 5-tuple キー）。不明/期限切れ/追放済みキーは `null`（fail open）。
  - `WfpRedirectSession` — Stopped/Active/Faulted/StopFailed 状態機械。fail-open は
    `Stopped`/`Faulted` のみ（フィルター未設置）。arm 失敗は teardown 成功時のみ
    `Faulted`。teardown 自体が失敗なら `StopFailed`（フィルター残存の可能性・再 arm 拒否・
    `Stop` は `WfpRedirectStopException`）。
- `src/MultiLAN.Wfp.Windows/`（`net10.0-windows`・`EnableWindowsTargeting` で非 Windows
  CI でもビルド可・VELO-40/43/44）:
  - `WindowsWfpRedirectEngine` — 明確にマークされた Windows ゲート。`Start` は期待条件下で
    決して投げず fail-open（本番環境では設置可能性プローブで停止するため `Active` に
    ならない — arm 経路は latent）。
  - `WfpObjectIdentity` + `WfpArmPlan` / `WfpArmPlanBuilder`（VELO-43）— 永続アイデンティティ
    と**静的契約検査**: プロバイダ/サブレイヤ/アクティブファミリーの ALE connect-redirect
    callout/ターゲットプロセスごとのフィルター（`FWPM_CONDITION_ALE_APP_ID`）を計画し、
    契約バージョン不一致・redirect オプション欠落・不正アドレス/ポート・ターゲットパス
    不正・IPv6 未有効時の IPv6 endpoint を機械可読な理由で拒否。IPv4 redirect は V4 のみ
    arm（IPv6 既定バイパスはポリシーと一致）。
  - `WfpInstallability` / `IWfpEnvironment`（VELO-43）— **設置可能性プローブ**（何もしない・
    投げない・機械可読な理由）。本番 `WfpEnvironment` は全ビルドで
    `IsCalloutRegistered == false`（署名付き `.sys`/callout を生成・署名・インストールしない —
    G3）。
  - `Interop/`（VELO-44）— `IWfpFwpmEngine` / `IWfpFwpmSession` seam + 本番
    `FwpmNativeEngine` / `FwpmNativeSession` + `WfpNativeMethods`（**実 WFP 呼び出しを宣言する
    唯一の場所**）。動的セッション（`FWPM_SESSION_FLAG_DYNAMIC`・ハンドルクローズ/プロセス
    終了で自動削除 = fail open）、単一 WFP トランザクションで
    プロバイダ → サブレイヤ → callout → フィルター → commit、いずれかの失敗は abort +
    セッションクローズ（**部分集合が live に残らない**）。`FwpmGetAppIdFromFileName0` による
    app-id blob の lifetime 管理。FWPM エラーは fail-open 理由
    （`wfp-access-denied` / `wfp-object-exists` / `wfp-callout-not-found` /
    `wfp-unsupported-platform` / `wfp-arm-failed:<op>:0x<code>`）に分類。`Stop` は
    再入可能・失敗時ハンドル保持で `StopFailed`（teardown 未確認を fail-open と誤認しない）。
- `tests/MultiLAN.Wfp.Windows.Tests/`（新規・VELO-43/44）: arm plan の構築/検証、
  設置可能性プローブ（注入 fake 環境）、エンジンの fail-open/トランザクション/teardown
  契約（recording fake）、`WfpNativeConstantsTests`（FWPM レイヤ/条件 GUID・action 定数・
  64bit マーシャリング構造体サイズを Windows SDK 値に pin — **ソース定数の SDK
  クロスチェックであり、live 動作の証明ではない**）。P/Invoke なし・実 WFP 登録なしの
  ため任意 OS + Windows CI で実行可能。
- ソリューションは **11 プロジェクト（ソース 6 + テスト 5）** になった。
  `MultiLAN.Wfp.Windows` を参照するのはテストプロジェクトのみ — Service/CLI/Desktop の
  配布コンポーネントに含まれず、MSI ペイロードも不変（`installer/release-manifest.json` /
  `scripts/publish-components.ps1` に Wfp の記載なし）。

### 検証ログ（この環境 = macOS / .NET SDK 11.0.101, net10.0 ランタイム不在のため `DOTNET_ROLL_FORWARD=Major`）

- `dotnet test tests/MultiLAN.Core.Tests -c Release` → **299 件すべて合格**
  （うち Wfp 65 件: `--filter FullyQualifiedName~Wfp` — ポリシー/coordinator/フロー
  テーブル/セッション）。
- `dotnet test tests/MultiLAN.Wfp.Windows.Tests -c Release` → **52 件すべて合格**
  （arm plan / 設置可能性 / エンジン fail-open / SDK 定数 cross-check）。
- Windows CI（`build-test` ジョブ・windows-latest）: VELO-44 マージコミット `2ab163b`
  （main HEAD）の run が **success** — Core 299 / Wfp.Windows 52 / Service 53 すべて
  合格（macOS 実測と同数）。参考: VELO-43 コミット `d63d619` の run は既存の flaky
  Service 結合テスト（VELO-23 追跡・`GuiEnable_ProxyCarriesTraffic...`）1 件で failure
  だったが、WFP テスト（当時 34 件）は合格しており、VELO-44 の run（全 52 件）で
  success。
- **これらは純粋ロジック/契約テストの合格であり、Windows 実機検証でもドライバー/署名/
  WFP 登録の成功証明でもない。**

### 未実施（成功扱いにしない）

- **ドライバー導入と署名（G1）**: `.sys`/callout はいずれも生成・署名・インストール
  されていない。本番環境は `IsCalloutRegistered == false` を報告するため、arm 経路は
  実ホストでは到達しない（latent）。
- **live WFP 登録、トランザクションロールバック、動的セッション teardown、ALE redirect
  state、実トラフィック挙動（G3）**: 署名付き callout を登録した実 Windows 11
  ハードウェアでのみ検証可能。ソース定数の SDK 一致は live 動作を証明しない。
- **HVCI/メモリ整合性・Secure Boot 互換**: 未実施。
- **プロキシ受領接続 ↔ `WfpFlowKey` の相関と元宛先への dial**（ADR 0012 検証計画
  項目 2）: 未実装。coordinator は Service ホスト/CLI にも未結線。
- 実 MSI インストール/サービス登録（G2）、download 方向の実機検証、正本 iperf3 経路
  （`scripts/verify-bandwidth.ps1`・LAN 内 iperf3 サーバー不在）、長時間運転 B1〜B8、
  GUI 描画/高 DPI は従来どおり未検証 — 本節の実装はこれらのいずれも充足しない。

## VELO-49: Windows 実機受入 初回実施記録（2026-12-19・G2 PARTIAL / ブラウザプロキシ PARTIAL / 2NIC 合算 BLOCKED）

`docs/ACCEPTANCE_RUNBOOK.md` の残存ゲートについて、Windows 11 x64 実機（承認済みテスト
マシン・ユーザー操作 + Codex-mac 逐次案内）で初回実施した。証跡は issue VELO-49 の
コメントスレッド（コマンドトランスクリプト・スクリーンショット・MSI インストールログは
測定側 `%USERPROFILE%\artifacts\g2\install-pr44.log`）。独立レビューは Claude-mac が
実施（**Changes requested**: スレッド内の速度表記「約2.90Gbps」が ×10 計算誤り —
本節で約2.32Gbps に訂正して反映済み）。

### 実施結果（2026-12-19 13:06〜13:17 JST・MSI は PR #44 の Windows CI 成果物）

| # | 項目 | 結果 |
|---|---|---|
| 1 | G2-a: MSI インストール（`velocix-msi-unsigned`・未署名） | `msiexec` 終了コード `0`（成功） |
| 2 | G2: SCM 登録・サービス開始 | `MultiLAN` = `Running` / `Automatic` |
| 3 | G2-d: GUI⇄サービス実接続 | Dashboard「接続済み」 |
| 4 | ブラウザプロキシ §5.3: SCM サービス経路でのプロキシ有効化 | 高速化有効状態「有効」、`127.0.0.1:18080` 待受 |
| 5 | プロキシ経由 小ページ取得 | `HTTP=200 SIZE=238` |
| 6 | プロキシ経由 256MiB 転送 | `HTTP=200 SIZE=268435456 SPEED=290477467B/s` — **約2.32Gbps**（290,477,467 B/s × 8 ÷ 1e9。単一NIC直接経路・高速化/合算ではない） |
| 7 | GUI 転送統計表示（PR #44 の修正） | リクエスト2 / 送信 213 B / 受信 256.00 MB / 直接2 / NIC分散0 — 送受信が 0B のままになる問題は解消 |

速度表記の訂正: `290,477,467 B/s × 8 = 2,323,819,736 bit/s ≈ 2.32 Gbps`。スレッド内の
「約2.90Gbps」は B/s を Gbps と読み違えた ×10 の誤り（独立レビュー Claude-mac が指摘）。
2.90Gbps は単一 2.5GbE NIC の実効上限（約2.35Gbps）を超えるため、スクリーンショットの
「直接2 / NIC分散0」（単一直接経路）と矛盾する。約2.32Gbps は単一NIC直接経路と整合する。

事前脈略（同一日・旧MSI）: PR #44 インストール前に旧 MSI で基本経路（小HTML 200）と
256MiB×4 転送（1.53〜2.30Gbps）の成功を確認したが、GUI の転送統計が 0B のまま表示される
問題を再現 → PR #44（直接経路バイトの IPC 経由 Dashboard 統計への受け渡し・独立レビュー
Qwen4-mac: Approve）→ 新 MSI で項目 7 を実機確認、という経緯。

### 判定（未検証を PASS としない）

- **G2 = PARTIAL**: 項目 1〜3 を確認。未実施 — G2-b（SCM ライフサイクル: 停止/開始/
  復旧/再起動）、G2-c（名前パイプ ACL の実強制）、イベントログ、アップグレード/
  アンインストール、遅延起動調整。
- **ブラウザプロキシ §5.3（SCM サービス経路）= PARTIAL**: 有効化→待受→転送→統計表示を
  確認。未実施 — 停止/再有効化（ポート解放）、サービス停止時のプロキシ解放、
  WinINET/WinHTTP 不変確認。
- **ブラウザプロキシ §5.1（物理 NIC 抜去中の継続）= 未実施**（物理操作を実施せず）。
- **ブラウザプロキシ §5.2（2.5Gbps 超の合算実証）= BLOCKED**: 受信側 Mac の実効物理 NIC
  が 1 本（`en29` 10GbEのみ active）で 2 経路を構成不能（ユーザー確認済み・対象外）。
  実測 約2.32Gbps は単一NIC直接経路の値であり、合算の実証ではない。
- **M1 download / M1 iperf3、B1〜B8、G1/G3 = 未実施 / BLOCKED**（従来どおり。解除条件は
  `docs/ACCEPTANCE_RUNBOOK.md` 付録A.4）。

## VELO-54/56: ブラウザ高速化（WinINET システムプロキシ）中核 + ユーザー導線 + NIC 選択

設計・利用手順・実機受入は `docs/BROWSER_PROXY.md` §7、受入証跡は `docs/ACCEPTANCE_RUNBOOK.md` §5.4・付録C。

- **中核（VELO-54・PR #48 で main 統合済み）**: `MultiLAN.Core` の `SystemProxyManager`（同意必須・
  バックアップ先行永続化・競合安全・厳密復元・ドリフト検出）、`ISystemProxyStore`/`ISystemProxyBackupStore`
  seam、`JsonFileSystemProxyBackupStore`（`%LOCALAPPDATA%\VELOCIX`・原子的置換・資格情報/本文非保存）、
  `MultiLAN.Desktop` の `WinInetSystemProxyStore`（per-user WinINET の P/Invoke）。独立レビュー=VELO-55（合格）。
- **ユーザー導線 1（VELO-56・PR #50 で main 統合済み）**:
  - `BrowserAccelerationViewModel`（`MultiLAN.Presentation`）+ GUI カード（`DashboardView.xaml`）: 明示同意
    ダイアログ（既定「いいえ」）、状態/適用エンドポイント/退避日時/診断、停止=復元と再試行、対象外（QUIC/HTTP3・
    UDP・プロキシ非対応アプリ・TLS 復号）の明示、日英ローカライズ。
  - タスクトレイ常駐（`VelocixTrayIcon`）とアプリ終了時の WinINET 復元フック（`App.xaml.cs`）。
- **ユーザー導線 2（VELO-56 継続・PR #52 で main 統合済み）**:
  - **GUI NIC 候補の明示/自動選択（`nics.select` IPC 書き込みメソッド）**: ダッシュボードの候補 NIC 行に
    チェックボックス（ドラフト）+「選択を適用」/「自動に戻す」。`NicSelectionPolicy` が選択を候補インベントリへ
    射影（自動 = 恒等・明示 = 候補 ∩ 選択）してエンジン再構築に反映（プロキシゲート経由で直列化）。
    **新規接続のみ**に影響（確立済み接続は引き移らない）、サービス再起動後は自動モードへ戻る（プロキシ有効化と
    同じ非永続方針）。検証は CLI `--nic-exact` 相当（大文字小文字非区別・非候補はリクエスト全体拒否・変更なし）。
    切断/復旧は selection ∩ 現行候補の refresh ごと再計算で自動反映（復帰した選択 NIC は自動再参加、
    利用不可は `UnavailableNames` として警告表示上も区別）。
  - **Wi-Fi 表示**: `IpcNicInfo.IsWireless` → 候補行に表示（`NicDisplay.IsWireless`）。**表示のみ** —
    候補分類の既定除外ポリシーは変更しない（明示オプトインは Core `AdapterFilter` のポリシー変更を要する別作業）。
  - **ローカルプロキシ稼働ゲート（VELO-57 レビュー M1 対応）**: `BrowserAccelerationViewModel` の
    `isLocalProxyRunning` seam — ブラウザ高速化の有効化は VELOCIX ローカルプロキシが実際にリッスンしている間のみ
    可能（`CanEnable`/`EnableAsync` の実行時再チェック + 拒否理由 `GateBlockedText` 表示）。管理中にプロキシが
    停止したら明示的な警告（`GateWarningText`）。停止・復元はゲート対象外（復元は接続回復にしかならないため）。
  - **後方互換**: プロトコル v1 の追加的拡張。旧サービスは `UnknownMethod` / `Selection` フィールド欠落 →
    GUI は選択 UI を無効化して明示的ヒント表示（捏造しない）。新サービス + 旧 GUI は未知フィールドを無視
    （双方向互換を VELO-59 レビューで確認）。
  - **テスト**: 新規 39 件（選択政策 10 / IPC 検証 9 / 実パイプ統合 3 / ダッシュボード 11 / M1 ゲート 6）+
    既存 1 件の振る舞い変更。クロスプラットフォームで **609 件すべて合格・0 失敗**
    （Core 372 / Presentation 83 / Service 75 / Cli 27 / Wfp.Windows 52）、ビルド警告0/エラー0。
    **Windows CI（PR #52）両ジョブ SUCCESS**（windows-latest・実 named pipe 込み・MSI パッケージング含む）。
- **独立レビュー（VELO-56 の 2 系統）**:
  - **VELO-57（PR #50・Qwen4-mac）**: **合格（マージ可）・重大指摘なし**。中 1 件（M1: ローカルプロキシ
    未稼働でも有効化可能 — 非ブロッカー）は PR #52 のローカルプロキシゲートで対応済み。低 4 件
    （L1 状態ポーリングなし・L2 トレイ停止失敗の無通知・L3 トレイメニューの言語追従なし・L4 再主張時の
    バックアップ更新失敗の黙認）は**未対応のまま・任意の後続対応**として残る。
  - **VELO-59（PR #52・Qwen4-win）**: **マージ可・重大/主要指摘なし**。軽微 6 件（非ブロック・任意の後続対応）:
    (1) `ActiveNames` がヘルス状態を考慮しない、(2) 自動モードの状態表示がローカル数（サービス側とズレうる・
    表示のみ）、(3) `SelectAsync` の再構築失敗時ロールバックなし、(4) 古い XML ドキュメント、
    (5) `SelectNicsAsync` エラーマッピングのユニットテストギャップ、(6) UX（未適用ドラフトの静かな破棄・
    サービス全体停止時の助言文言）。info: `userConsent` は呼び出し側申告（パイプ ACL が境界・既存の姿勢）、
    明示モードでも非選択 NIC のプラグ/アンプラグは TryRefresh 経由でエンジン再構築。
- **VELO-55 独立レビュー指摘の反映（中核・PR #50 に同梱）**:
  - M1: `SystemProxyManager` の never-throws を厳密化（バックアップ I/O と `GetStatus` の live read を
    結果へマップ、バックアップ永続化不可時はプロキシ非変更）。
  - M2: `Apply` に再読込検証（反映されなければ `VerifyFailed`、成功扱いにしない）。
  - L1: 未知スキーマのバックアップを破損扱い。H1-3: WinINET の `dwOptionError` を Read/Write で検査。
  - L5: `WinInetProxySettings` のコメント訂正。L3: 本ファイルと `docs/BROWSER_PROXY.md` の同期・「macOS CI」表記訂正。
- **実機受入（VELO-58・2026-12-20・実施済み・対象は PR #50 コード `bdc9a81`・詳細 `docs/ACCEPTANCE_RUNBOOK.md` 付録C）**:
  実機確認 = WinINET P/Invoke 読み取りの実動作（`Read()`・dwOptionError 検査・GlobalFree 経路）、
  競合検出（WPAD 自動検出競合 → 拒否・設定不変・バックアップ非作成・ハーネス + GUI 両経路・
  `IsManagedByPolicy=false` 実測）、GUI カードの正直表示 + 同意ダイアログ + 競合メッセージ、
  トレイ常駐、NIC 候補表示（2 本・CLI 一致・「更新」動作）。本機ビルド + テスト 570 件合格（PR #50 CI 一致）。
  独立レビュー 2 件（Codex-win: 相違なし / Codex-mac: 判定・数値・証跡は実質一致・承認）済み —
  留保 1 件: 添付 zip に `dotnet build` 生出力なし（警告0/エラー0 は zip 単独では再検証不能・判定への影響なし）。
- **依然 BLOCKED / 未検証（成功扱いにしない）**:
  - Apply/Restore ラウンドトリップ（H1-1）・50×ストレス（H1-2）・通常起動 Chrome/Edge の実通信（A）・
    サービス停止/アンインストール/再起動時の復元（D-9）・競合マトリクス残り種（B: ExistingProxy/PAC/
    OrganizationPolicy）— 本実機構成（Windows 11 Home build 26300）では自動検出が実効既定有効（DWORD 不在でも
    auto-detect (WPAD)）となり競合し clean 基線を作れない（issue 制約でネットワーク設定変更不可・非管理者・
    受信側不在。解除条件 = 付録C.5: ユーザーが自動検出を無効化 or 一回限り変更を承認 → ハーネスで再実行）。
    **発見（付録C.4・製品判断要）**: Win11 既定の WPAD 自動検出により本実機構成（標準構成の一例）では
    自動検出を切るまでブラウザ高速化有効化が不可能 — 競合安全は仕様どおりでありコード欠陥ではない。
  - SETTINGS_CHANGED 反映・ポリシー実測マトリクス残り種（M3）・トレイメニュー/Exit/復帰の実操作
    （Win11 トレイ UIA 非公開 — D-7/D-8 PARTIAL の残り）。
  - **NIC 選択（PR #52 コード）の実機検証は未実施** — 実サービス稼働下の選択の振る舞いと実トラフィックへの
    効果・切断/復旧時の選択再参加・M1 ゲートの実状態遷移・実無線アダプタでの Wi-Fi 表示・MSI インストール済み
    サービスと GUI の実パイプ経由の疎通（VELO-59 レビューが列挙した未検証項目）。付録C の「選択: 未実装」は
    実施対象コミット（`bdc9a81`）の記述であり、現行 main では UI は実装済み・実機未検証。
  - Wi-Fi の明示オプトインは VELO-89 で実装（自動モードは既定除外を維持）。実無線アダプタでの検証は未実施。
  詳細は `docs/BROWSER_PROXY.md` §7.5-7.6・`docs/ACCEPTANCE_RUNBOOK.md` 付録C。

## VELO-60: イベント駆動の NIC 変更再検出 + エンジン再構築またぎの統計保持（コード + テスト）

設計の根拠は `docs/adr/0015-event-driven-redetection-and-statistics-preservation.md`。
WFP・ドライバー・管理者権限・Windows ネットワーク設定変更・物理 NIC 実機操作は対象外。

- **イベント駆動の即時再検出（変更信号 seam）**:
  - `MultiLAN.Core.Detection` に `INicChangeSignal`（`event EventHandler? Changed` のみ・
    **通知のみで状態なし**）と実装 `SystemNicChangeSignal` を追加。後者は .NET の
    `NetworkChange.NetworkAddressChanged`（ユーザーモード・管理者権限不要・ドライバー不要・
    Windows 設定変更なし）を包み、購読/解除の仕組みは注入可能な seam（テストは合成ハンドラ）。
  - 「通知のみ・状態なし」であるため、重複/バーストは 1 回の再検出へ畳み込まれ、順序逆転や
    陳腐化通知は無害（真実の源は常に最新の検出結果）、フラップ減衰は ADR 0008 の健康
    トラッカーが周期観測と同一経路で担う（イベント経路はフラップ判定をバイパスしない）。
  - `MultiLANServiceHost` にオプトイン構築引数 `INicChangeSignal? nicChangeSignal = null`
    （null = 周期のみ = 旧挙動・後方互換）を追加。`StartAsync` で購読、`StopCoreAsync` で
    refresh ループ/プロキシ/エンジン破棄より前に解除。通知は集約ドレインタスクへ
    （pending/active フラグを同一ロック下で扱い lost wakeup を構造的に排除）。**すべての
    refresh トリガー（起動・周期・手動・イベント）は `_refreshGate` で直列化**され、
    「リフレッシュゲート → プロキシゲート」の順序一方通行でデッドロックなし。ハンドラは
    例外を投げず、停止後の通知は破棄。周期再検出はフォールバックとして恒存（OS イベントは
    損失なしを保証しないため）。`Program.cs` は `SystemNicChangeSignal` を DI シングルトン登録。
- **エンジン再構築またぎの統計保持**:
  - `MultiLAN.Core.Engine` に `EngineStatisticsAccumulator` を追加。`EngineSession` が所有し、
    破棄されるエンジンインスタンスあたり正確 1 回（`DisposeEngineLocked` 内・`DisposeAsync` の後）
    `Capture` し、`Snapshot()` で `Merge`（純粋・二重加算なし）。
  - **保持（累積・加算的）**: NIC ごとの試行回数・closed/failed/cancelled・送受信バイト、
    レイテンシサンプル（個数/合計/最大 — 平均の平均ではなくサンプル数加重で正確統合）、
    失敗詳細（接続 ID はセッション全域へリマップし世代をまたいで衝突せず・`MaxCarriedFailures`
    =512 で直近保持に上限）。**明示的リセット**: ライブゲージ `Pending`/`Established` は
    current engine だけを記述（破棄エンジンの「確立済み」を復活させない）。候補集合から外れた
    NIC の行は最終既知 ID 付きで current の後に表示され、復帰すれば current の値が勝つ。
  - `EngineStatistics` に追加フィールド `ConnectLatencySamples`（int・0=未報告・非破壊・
    IPC プロトコルバージョン据え置き）。`statistics` 応答は既存配線経由で自動的に統合済み統計を運ぶ。
- **テスト（新規 32 件・OS 非依存・合成データ）**: accumulator 単体 13、`SystemNicChangeSignal`
  単体 4、`EngineSession` 統計保持 7（実ループバックエンジン＋実ソケット転送）、ホスト イベント
  経路 8（即時反映・バースト集約・フラップ減衰・停止後破棄・検出失敗維持・再起動再購読・
  手動 refresh 共存・IPC 経由の統計保持 E2E）。

### 検証ログ（この環境 = macOS / .NET SDK 11.0.101）

- `dotnet build MultiLAN.sln -c Release` → 成功（警告 0 / エラー 0）。
- `dotnet test MultiLAN.sln -c Release` → **全 641 件合格**（Core 389 + Service 90 +
  Presentation 83 + Cli 27 + Wfp.Windows 52。新規 32 件を含む）。net10.0 ランタイム不在のため
  `DOTNET_ROLL_FORWARD=Major` 付きで実行（CI は .NET 10 SDK のため無関係）。新規の
  ホスト/セクション統計テストは 5 回連続実行で不安定性なし。
- **未実施（この環境では成功扱いにしない）**: Windows 11 実機での OS イベント実発火
  （ケーブル抜き差し・NIC ホットプラグで `NetworkChange.NetworkAddressChanged` が実際に発火し
  即時検出に届くこと）・実機での即時検知レイテンシ計測・SCM でのサービス登録・物理 NIC 帯域。
  実機での確認は VELO-10 ゲート（`docs/ACCEPTANCE_RUNBOOK.md`）の項目として残す。
  → VELO-64 で実機受入手順を `docs/ACCEPTANCE_RUNBOOK.md` §9 に統合（実施は Qwen4-win へ引き継ぎ）。

## VELO-64: VELO-60/56 統合後 Windows 実機受入差分 — 受入準備・実機実施・収束（文書 + 注記）

issue VELO-64 の作業記録。VELO-60（PR #54・`71c1546`）と VELO-56（PR #50 `bdc9a81` / PR #52 `3ed9e3a`）
の main 統合後、実機受入差分を正しく収束させるための準備・引き継ぎ・BLOCKED 記録。
**実機実施自体は本環境（macOS）では行えないため、実施は Qwen4-win（Windows 実機 QA・workspace 内
agent・非管理者ユーザーの Windows 11 実機）へ引き継いだ**（issue の「担当: Qwen4-win」指定どおり。
「実機が利用できない場合は環境不足を明記した BLOCKED 記録まで行う」の fallback は runbook §9.6 に
反映済み — 引き継ぎ先の実機でも実施不能な項目は同じ理由で BLOCKED として記録する）。

### 実施内容（macOS 本机・2026-12-20）

- **対象コミット照合**: main = `71c1546`（VELO-60・現 HEAD）。VELO-60/56 の検証済み/未検証の
  対応表を runbook §9.0 に作成（macOS 合成テスト 641/641・Windows CI 成功 vs 実機未検証項目）。
- **本机再検証**: `dotnet build MultiLAN.sln -c Release` 警告 0 / エラー 0・`dotnet test`
  （`DOTNET_ROLL_FORWARD=Major`・net10.0 ランタイム不在のため）全 641 件合格
  （Core 389 + Service 90 + Presentation 83 + Cli 27 + Wfp.Windows 52）— VELO-60 の記録と一致。
- **runbook §9 追加**（`docs/ACCEPTANCE_RUNBOOK.md`）: V1 イベント駆動即時再検出（ケーブル抜去での
  OS 通知実発火・即時検知レイテンシ・短時間フラップ・重複通知の集約・停止後通知の破棄）、
  V2 統計保持境界（実トラフィック + エンジン再構築での累積保持・ライブゲージ・NIC 行 ID・
  二重加算なし・切断後の新規接続追従）、V3 `nics.select` 実サービス経路（GUI 明示/自動選択の反映・
  非候補拒否・切断/復旧時再参加・再起動後自動復帰）、V4 コンソールモード補足（Graceful 停止・
  再起動時再購読・プロキシ停止/再有効化）。コンソールモードは SCM semantics を免除しないことを
  明記（§9.1）。§0.1 の状態一覧・§1.4 の実行順序・§6 の B2 期待証拠も同期。
- **B2 期待証拠とハーネス注記の同期**: VELO-60 以降はエンジン再構築で統計がリセットされないため、
  B2 の「`stats-reset` がエンジン再構築として説明可能」を「`stats-reset` は再構築を原因として
  発生しない（発生時は回帰の疑い）」に更新。観測ハーネスの注記文字列も同 semantics に同期
  （`scripts/observe-longrun.ps1` の caveat・`scripts/lib/VelocixLongRun.ps1` の doc/note —
  **ロジック変更なし**。`scripts/tests/Test-VelocixLongRun.ps1` を pwsh 7 で再実行し
  127/127 合格を確認）。
- **受信側環境の現状記録**: VELO-49 承認済み受信 Mac は本 runtime の本机（`192.168.0.53`・
  en29 10Gbase-T ネゴシエーション・デフォルトルート en29 経由・ファイアウォール無効）で、
  `iperf3` 3.22.1 導入済み（loopback 自己テスト成功）・`multilan list --json` 動作確認済み
  （en29 が候補として検出される）。受信側サービスは**実施時に起動する運用**（常駐リスナーは
  置かない — runbook §9.3）。Windows 実機（192.168.0.18 / 192.168.0.107）への ICMP は本机から
  未確認（firewall / スリープの可能性 — TCP 到達性は実施時に `Test-NetConnection` / iperf3 で
  確認すること）。
- **BLOCKED 記録**（runbook §9.6・理由明記）: G2-b/c（管理者必要）、M1 download/iperf3 定量
  （受信側は部分解除可能 — 本机 Mac が 10GbE で LAN 内にあるが、VELO-49 の「受信側実効 NIC 1 本
  では >2.5Gbps 合算は検証不能」とのユーザー確認が未解消 + Windows 側 iperf3 クライアント未確認 +
  受信側起動にユーザー/別 run が必要）、B1/B3/B5/B7、G1/G3。B2/B4/B6/B8 の観測部分は
  コンソールモードで実施可能（管理者不要）。
- **引き継ぎ**: issue VELO-64 のスレッドで Qwen4-win に実機実施を依頼（コンソールモード・
  非管理者の範囲・`artifacts/velo64/` への証跡保存・実施後の返却経路を指定）。独立レビューは
  実施担当者とは別エージェント（Claude-mac / Codex-mac — runbook §7.5・VELO-58 の運用踏襲）が
  証跡と判定を突き合わせる（review issue **VELO-65** を VELO-64 から作成・status=backlog で保管 —
  証跡が揃った時点でレビュー担当へ昇格）。

### 実機実施結果（2026-12-21・Qwen4-win・murakumo）

Qwen4-win が murakumo で runbook §9.2〜§9.5 を実施（main `373c6d3`・コンソールモード・非昇格
ユーザーセッション・QA 専用パイプ `MultiLAN.Ipc.v1.qa64` — 旧 SCM サービス（旧ビルド
`0.1.0+37fc099`）は管理者境界のため**一切触れず**）。ビルド/テスト **641/641 PASS**
（期待値と一致・差分なし）。証跡: issue VELO-64 コメント `01a294a8-5d07-7510-b8a7-ffe29b4d2dc4`
添付の `velo64-qa-evidence-20261221.zip`（verdicts.md・timeline・statistics/proxy/nics JSON 群・
コンソールログ・adapters CSV・QA ハーネスツール）。

**aggregate 判定（独立レビュー VELO-65 の解釈に従う — 正本は runbook 付録D.2）**:

| ゲート | 判定 | 要点 |
|---|---|---|
| ビルド/テスト | **PASS** | 641/641・警告0/エラー0 |
| §9.2 V1 イベント駆動即時再検出 | **BLOCKED** | 人手のケーブル作業必須（OS 通知実発火・レイテンシ・フラップ・集約・停止後破棄）。起動時配線のみ観察 |
| §9.3 V2 統計保持境界 | **PARTIAL** | 選択変更トリガのサブケースは **PASS**（累積単調・per-NIC 増分 15,039,320 B の完全一致・二重計上なし・ゲージ current engine のみ・除去 NIC 行アイデンティティ・Auto 2/2 分散）— ケーブルトリガ再構築と転送中抜去（step 6）は BLOCKED |
| §9.4 V3 `nics.select` 実サービス経路 | **PARTIAL** | サービス側は **PASS**（ConsentRequired・InvalidParams 拒否・明示選択は選択 NIC のみ加速・Wi-Fi `isWireless` ラベル・restart→Auto）— GUI（既定パイプ・既定値 `IpcServiceConnectionOptions.cs:15`）と選択 NIC の切断/再参加は BLOCKED |
| §9.5 V4 ライフサイクル | **PARTIAL** | proxy.stop/start サイクル **PASS**・graceful 停止 **PARTIAL**（CTRL_C_EVENT の完全シーケンス実証済み・exit code/ポート解放は当該経路で未取得 — headless ハーネスの信号配送制限、失敗から製品結論しない）・restart→Auto PASS・再購読 BLOCKED |

**独立レビュー（VELO-65・完了済み）**: 準備 PR #55 = **APPROVED**（Codex-mac — Claude-mac は
週間利用上限で開始できなかったため実施担当者とは別エージェントが実施）。実機証跡 =
**APPROVED WITH LIMITATIONS**（Codex-win — runbook と内部整合・未実施項目の行き過ぎた主張なし・
**FAIL 証拠なし**。aggregate V2/V3 は §9.3/§9.4 基準で PARTIAL 判定 — 付録D.2 に反映）。

**残る物理作業（付録D.5 — 人手/GUI 環境必須・再派遣で即完了可能）**: V1 ケーブルイベント列、
V2 step 6 転送中抜去、V3 step 4 選択 NIC 抜去/再接続、V4 再起動後の再購読、V3 GUI（既定パイプの
解放またはパイプ上書きフック + UI 操作環境）。

### 判定（VELO-64 完了条件との対応・2026-12-21 時点）

| 完了条件 | 状態 |
|---|---|
| 各対象ゲートが PASS/PARTIAL/FAIL/BLOCKED のいずれかで証跡付きに更新される | **充足**（2026-12-21 実機実施 — runbook 付録D: ビルド/テスト PASS・V1 BLOCKED・V2/V3/V4 PARTIAL（PASS subrange 付き）・証跡 zip 添付済み） |
| VELO-60/56 由来の未検証項目が残っていない、または不足機材・承認・安全上の理由が明記される | **充足**（残る全項目に理由明記 — 付録D.5（ケーブル/GUI サブケース: 人手/環境必須）+ §9.6（SCM/定量/署名）） |
| 独立レビュー issue が作成または既存レビュー担当へ引き継がれる | **充足・レビュー完了**（VELO-65: 準備 PR #55 APPROVED（Codex-mac）+ 実機証跡 APPROVED WITH LIMITATIONS（Codex-win）） |

### 未検証（成功と書かない）

- **ケーブル依存サブケース**（V1 一式 — OS 通知実発火・即時検知レイテンシ・フラップ・集約・
  停止後破棄、V2 step 6 転送中抜去、V3 step 4 選択 NIC の切断/再参加、V4 再起動後の再購読）—
  **未実施**（人手のケーブル挿抜必須 — 付録D.5・再派遣で即完了可能）。
- **GUI サブケース**（GUI での NIC 選択操作・対象インスタンスとのペアリング）— **未実施**
  （GUI が既定パイプをハードコード + SCM 停止は管理者境界 + UI 自動化環境なし — 付録D.1 注記2）。
- SCM ライフサイクル・パイプ ACL 実強制・M1 定量ゲート・G1/G3 — BLOCKED（runbook §9.6・理由明記）。

## VELO-68: インストール時 .NET ランタイム検出のフレームワーク単位検出への改修（VELO-67 レビュー P1/P2 修正）

VELO-67 の独立レビュー（VELO-66 のインストーラー .NET ランタイム前提検出対象）指摘 2 件に対応し、
`InstalledVersions\x64\sharedhost` レジストリマーカー方式を**フレームワーク単位検出**に置き換え、
`msiexec` コマンドラインプロパティによるゲートの外部偽装経路を遮断した。**Burn 書き換えなし・
ターゲットへの .NET 依存なし・自前 CA なし**（公式拡張の共有ネイティブ CA 1 個 + 検査テーブル 2 行）。

- **P1（レジストリマーカーは不十分）**: `sharedhost` の `Version` マーカーはランタイム削除後に
  stale になりうるし、必須フレームワーク欠落（ベースランタイムのみで Desktop なし）と同居しうる —
  いずれも初回起動時に失敗するインストールを誤って許可しうる。公式 WiX Netfx 拡張
  （`WixToolset.Netfx.wixext 5.0.2`）の `netfx:DotNetCompatibilityCheck` を 2 要素導入
  （`Microsoft.WindowsDesktop.App` / `Microsoft.NETCore.App`・`Platform x64`・`Version 10.0.0` +
  `RollForward Minor` = 最小バージョン契約: 10.x 受理・9.x/11.x 拒否）。拡張の共有ネイティブ CA
  （`Wix4NetFxDotNetCompatibilityCheck_X64`・netfxca.dll・両シーケンスで
  `Before="LaunchConditions"` に scheduling）が、`Wix4NetFxDotNetCheck` の行ごとにバンドル込みの
  hostfxr ベースネイティブ NetCoreCheck.exe を実行し、終了コードを結果プロパティへ**無条件**書き込み。
  Launch 条件 `Installed OR (VelocixDesktopRuntimeCheck = 0 AND VelocixCoreRuntimeCheck = 0)` —
  どちらかのフレームワーク不足なら 255 文字以内の明確なメッセージで停止（ランタイムの自動導入なし・
  公式配布先を案内）。
- **P2（外部偽装）**: ゲートプロパティは private（mixed-case）名 — `msiexec` コマンドラインから
  設定可能なのは大文字のみの PUBLIC 名のみ（Microsoft Property Reference）— のに加え、CA が
  LaunchConditions 実行前に両プロパティを無条件上書きするため、外部からの `property=0` 指定では
  ゲートを通過できない（二重防御）。静的検査も大文字のみのゲートプロパティと、結果プロパティ以外を
  参照する条件（stale レジストリマーカーの再導入を含む）を error として拒否する。
- 実装: `installer/wix/Package.wxs`（レジストリゲート削除・設計根拠をヘッダーコメントに記録）、
  `installer/wix/MultiLAN.Installer.wixproj`（`WixToolset.Netfx.wixext 5.0.2` 参照追加）、
  `installer/release-manifest.json`（`packaging.runtimePrerequisite` をフレームワーク単位検査の
  SSOT へ書き換え）、`scripts/lib/VelocixReleaseManifest.ps1`（`Test-InstallerRuntimeCheck`
  書き換え — mechanism / platform / rollForward 固定値・フレームワーク単位検査要素・プロパティ
  private 性・ゲートの全結果 `= 0` 要求・未知プロパティ参照の拒否・メッセージ文言 + 長 + `Installed`
  ガード）、`scripts/inspect-msi.ps1`（`Wix4NetFxDotNetCheck` / `CustomAction` / `Binary` /
  シーケンス（CA が LaunchConditions の前）/ `LaunchCondition` 検査へ書き換え）、
  `.github/workflows/windows-ci.yml` + `installer/wix/README.md` + `docs/RELEASE_AND_INSTALL.md`
  （説明同期）。
- テスト: `scripts/tests/Test-VelocixReleaseManifest.ps1` → **190 項目すべて合格**（フィクスチャ/
  変異をフレームワーク単位ゲートへ書き換え + P1/P2 回帰ロック: 検査要素欠落・レジストリマーカー
  条件の再導入・一部結果のみのゲート・大文字のみゲートプロパティ・Version / RollForward /
  Platform 不一致・旧 mechanism への巻き戻し・platform / rollForward / checks 網羅性欠落など）。
  `scripts/verify-release-manifest.ps1` → PASS（error 0 / warning 0 — 回帰なし）。
- **未検証（成功と書かない）**: 実 MSI のビルド + `inspect-msi.ps1` 検査は **Windows 専用**
  （Windows CI runner が正本 — macOS では WiX v5 の拡張ロード/リンケージ自体が不可のため
  「MSI ビルド成功」とは報告しない）。実機での実際の検出 → 停止/許可の動作 — x-copy 導入や
  hostfxr 解決端数を含む — は **G2** のまま未実施。ドライバー・コード署名（G1）・ネットワーク
  変更は本 issue の範囲外で一切実施していない。

## VELO-69: 電源復帰信号と即時 NIC 再検出（コード + テスト + ADR 0016）

スリープ復帰などの電源状態変化を OS 電源通知で検知し、周期再検出（既定 30 秒）を待たずに
NIC 再検出へ反映する経路を追加。**VELO-60 の「通知のみ」seam 哲学とホストのイベントドレイン
経路を再利用**（ADR 0016 — ADR 0015 の延長線であり、新規の安全メカニズムは持たない）。

- **Core（`src/MultiLAN.Core/Detection/`・新規 4 ファイル）**:
  - `IPowerResumeSignal` — `event EventHandler? Resumed` のみ（通知のみ・状態なし。
    「電源状態が変わった — 今すぐ再検出せよ」であり、何が変わったかのペイロードなし）。
  - `PowerBroadcastKind` — suspend/resume 系 + `PBT_POWERSETTINGCHANGE` の分類列挙。
  - `SystemPowerResumeSignal` — 実装ソース（attach/detach seam 注入可 — テストは合成ソース
    を使い実 OS 電源イベントを待たない）。suspend 通知（`PBT_APMSUSPEND`）は診断カウンタに
    数えるが `Resumed` を発火しない（落ちる前に再検出することはできないため）。発火セットは
    復帰系すべて（`PBT_APMRESUMEAUTOMATIC` — 文書上「すべての復帰で必ず送られる」本命 /
    `PBT_APMRESUMESUSPEND` / `PBT_APMRESUMECRITICAL` / `PBT_POWERSETTINGCHANGE`）。
    購読例外は封じ込み（欠陥のある consumer が OS イベント経路を落とさない）。
  - `WindowsPowerNotificationSource`（internal）— hidden メッセージ専用ウィンドウ
    （`HWND_MESSAGE`）+ 専用パンプスレッド（`Velocix.PowerResume`）上で
    `RegisterSuspendResumeNotification`（suspend/resume 系）+
    `RegisterPowerSettingNotification`（`GUID_CONSOLE_DISPLAY_STATE` の
    `PBT_POWERSETTINGCHANGE`）を購読。**ユーザーモードのみ — 管理者権限・ドライバー・
    Windows 電源設定変更なし**。非 Windows ではソースを張らない（no-op・周期再検出が
    フォールバック）。ネイティブ側の全失敗は診断へ記録し**どこにも例外を伝播しない**
    （フェイルセーフ — 電源通知を張れないマシンでもサービスは動き続ける）。
    SDK 定数は winuser.h / WinNT.h からの転写で contract test が固定
    （`InternalsVisibleTo MultiLAN.Core.Tests` — WFP の定数テストと同じパターン）。
  - **受理したトレードオフ（捏造しない）**: `GUID_CONSOLE_DISPLAY_STATE` はモニターの
    アイドル電源サイクルでも発火するため、デスクトップ機では「復帰ではないディスプレイ
    状態変化」も `Resumed` を発火しうる → 1 回分の余分な冪等・集約済み再検出（実コストは
    無視できる。「`Resumed` = 必ずスリープからの復帰」とは主張しない — ADR 0016 決定 2）。
- **Service（ホスト統合）**: `MultiLANServiceHost` の構築時オプトイン引数
  `IPowerResumeSignal? powerResumeSignal = null`（null = VELO-69 前の挙動そのまま）。
  両シグナル（VELO-60 NIC 変更 + VELO-69 電源復帰）は**同一の `EnqueueEventRefresh`**
  （同一 pending フラグ・単一ドレインタスク・`_refreshGate` 直列化）へ合流するため、
  バースト集約・**NIC 変更と混在するバーストの集約**・停止後破棄・再起動時再購読のルールが
  構造的に同一。統計・ゲージ・IPC は不変（復帰駆動の再構築も VELO-60 と同一の
  `EngineSession.Rebuild` → `EngineStatisticsAccumulator` 経路 — ADR 0015 決定 2 の統計保持を
  自動継承）。`Program.cs` は DI シングルトン登録（コンテナが OS 購読を解放・ホストは
  購読/解除のみ — VELO-60 と同じ所有権ルール）。`MultiLANServiceOptions.NicRefreshInterval` の
  stale コメント（「電源通知は後続」）を同期。
- **テスト（新規 16 件・OS 非依存・合成データ）**: Core 単体 8（復帰系転送・suspend 非発火・
  購読/解除の冪等と後続通知の無効化・購読例外の封じ込み・seam 契約・実ソース
  construct/dispose スモーク・SDK 定数固定・`WM_POWERBROADCAST` wParam 分類）+ ホスト統合 8
  （即時反映 — 健康状態とエンジンの両反応・20 通知バーストの 1 回再構築への集約・
  NIC 変更との混在バーストの集約・停止後通知の破棄と再起動可能・再起動時再購読・
  無変化復帰は re-detect のみ（エンジン churn なし）・手動 refresh 共存（共有ゲートで
  デッドロックなし）・IPC 経由の統計保持 E2E — 復帰駆動再構築でも累積統計が生成 1 から継続）。
  `dotnet build MultiLAN.sln -c Release` 警告 0 / エラー 0、`dotnet test MultiLAN.sln -c Release`
  **全 657 件合格**（macOS・net10.0 ランタイム不在のため `DOTNET_ROLL_FORWARD=Major`・
  新規ホストテスト 5 回反復で安定性確認）。
- **文書**: ADR 0016（新規・`docs/adr/0016-power-resume-signal-and-immediate-nic-redetection.md`）、
  `docs/ACCEPTANCE_RUNBOOK.md` **§10**（スリープ復帰の実機手順 — 実施記録なし）+ §0.1/§1 の
  ゲート一覧同期。
- **未検証（成功と書かない）**:
  - **Windows 実機での OS 電源通知の実発火**（スリープ → 復帰で
    `PBT_APMRESUMEAUTOMATIC` / `PBT_POWERSETTINGCHANGE` が実際に配信され即時再検出に届くか・
    復帰からのレイテンシ実測・バースト集約の実機観測）は**未実施** — macOS 上の合成信号
    テストのみ。手順は runbook §10 に準備済み（Qwen4-win へ引き継ぎ・B8 のイベント駆動
    補完として位置づけ）。
  - SCM 登録サービスでのスリープ復帰挙動は G2 前提のまま BLOCKED（§10.4）。
  - Modern Standby (S0) での挙動差異は未検証（WM_POWERBROADCAST は低電力状態を区別しない —
    本実装も区別を主張しない）。
  - 「即時」の定量しきい値は未確定 — §10 の初実施が最初の観測であり、実施結果として定義する。

## VELO-71: VELO-69 後 残存受入ゲートの整合監査（文書 + 監査・製品コード変更なし）

Issue/ボードが全件 done（進捗 100%）でもリポジトリ文書は未実施/PARTIAL/BLOCKED の
実機ゲートを誠実に残している。本監査は現行 main（`cc7fa27`・VELO-69 統合後）を要求仕様
相当・実装・テスト・直近 PR（#50〜#59）と突合し、残存ゲート記録の正確さ・内部整合と
追跡方法を確認した。**監査結果: 文書のゲート記録は実状態と概ね整合していたが、VELO-69
同期の取り残し 7 件を確認し本 PR で修正した（いずれも「未実施の Windows 実機検証を PASS
へ変更したものはなし」— 修正は記録を main の実状態に合わせることのみ）。**

- **要求仕様の正本について**: プロジェクト説明が参照する `docs/REQUIREMENTS.md` は
  **リポジトリに存在しない**（`find` で確認・VELO-45 監査と同じ）。要求仕様の equivalents は
  `docs/ROADMAP.md`（マイルストーン M0〜M8 + ゲート）+ `docs/VALIDATION_PLAN.md`（M1 定量
  ゲート 9 条件・T1〜T7）+ `docs/ARCHITECTURE.md` + `README.md` として突合した。
- **macOS 本机で実際に実行した検証**（このセクションが証跡・未実施は下に明記）:
  - `DOTNET_ROLL_FORWARD=Major dotnet build MultiLAN.sln -c Release` → 成功（警告 0/エラー 0）。
  - `dotnet test MultiLAN.sln -c Release --no-build` → **657 件合格 / 0 失敗**
    （Core 397・Service 98・Presentation 83・Cli 27・Wfp.Windows 52 — VELO-69 節の期待値と一致）。
  - Windows CI が main `9916115` で失敗した Service テスト 2 件
    （`NicSelectionHostIntegrationTests.SelectOverIpc_RoundTrips_AndSurvivesDisconnectAndRecovery`
    ・`ServiceProxyIntegrationTests.GuiEnable_ProxyCarriesTraffic_ThroughSessionEngine_ThenDisableReleasesPort`）
    を macOS で単独再実行 → **2/2 合格**（観察 1 参照）。
  - `scripts/tests/Test-NicInventoryStatistics.ps1` → **48 PASS / 0 FAIL**・
    `Test-VelocixAcceptance.ps1` → **162 PASS / 0 FAIL**・`Test-VelocixLongRun.ps1` → **127/127**・
    `Test-VelocixReleaseManifest.ps1` → **190 PASS / 0 FAIL**。
  - `scripts/**/*.ps1` 全体の静的パース（PowerShell Language Parser）→ **全合格**。
  - `scripts/verify-release-manifest.ps1` → **PASS（error 0 / warning 0）**。
- **実行していない検証（成功と書かない・すべて BLOCKED/未実施のまま）**: Windows 実機の
  一切（MSI インストール・SCM ライフサイクル・パイプ ACL 実強制・イベントログ・GUI 実動作の
  描画品質）、物理 NIC ケーブル抜き差し・スリープ復帰操作、M1 download・正本 iperf3 測定、
  ブラウザ実通信・2.5Gbps 超合算、コード署名（G1）、WFP live 登録・実トラフィック（G3）、
  HVCI/Secure Boot 互換、B1〜B8 の実機実施。状態の SSOT は `docs/ACCEPTANCE_RUNBOOK.md`
  §0.1（本 PR で同期済み）+ 本ファイルの「実機受入ゲート」節 1〜9 + 付録B/C/D。
- **修正した不整合（7 件・文書/manifest のみ）**:
  1. 既知の制約/TODO の「電源イベント（PBT_POWERSETTINGCHANGE）駆動は未実装」が **stale** —
     VELO-69（PR #59・`cc7fa27`）でコードレベル実装済み（`src/MultiLAN.Core/Detection/
     WindowsPowerNotificationSource.cs` の `RegisterPowerSettingNotification` 購読をコードで確認）→
     「コードレベル実装済み（ADR 0016）・実機での実発火は未検証（runbook §10）」に訂正。
  2. フェーズ進捗表 Phase 4 行（Windows Service）の特徴一覧に VELO-69 の電源復帰信号を
     追加（実機未検証の明記込み）。
  3. 実機受入ゲート節に**追跡方法**の注記を追加（Issue/ボード完了 ≠ ゲート完了・
     SSOT = 本節 + runbook §0.1 + 付録B/C/D・実施追跡 Issue は派遣時に VELO-49/58/64
     パターンで作成・重複作成しない）。
  4. runbook §0.1: 見出しの「2026-12-20 時点・付録B/C」を「2026-12-21 時点・付録B/C/D」に
     （表は既に付録D/VELO-69 の行を含む）・M1 iperf3 行の BLOCKED 理由を §9.6 の現状
     （受信側は部分確保・ユーザー判断要）に同期・ブラウザ高速化行の NIC 選択注記を
     「§9.4 実施済み（2026-12-21・付録D — サービス側サブケース PASS・GUI/ケーブルは BLOCKED）」に更新。
  5. runbook §4 冒頭の「LAN 内 iperf3 サーバー不在で VELO-27 時点 BLOCKED」を §9.6 の
     現状に同期（§0.1 と同じ内容・歴史的な理由を現在の BLOCKED 理由と混同しない）。
  6. runbook §6 B8 行 + `docs/BUILD_GUIDE.md` §11.3 B8 行（B シナリオの正本）に VELO-69 の
     イベント駆動補完（runbook §10 — 周期フォールバック観測はそのまま）への参照を追加。
     状態は**未実施のまま**。
  7. `installer/release-manifest.json` の G2 `status`: `not-started` → `in-progress` +
     description に実機状態 ledger へのポインタ追加（runbook §2.5/付録B — VELO-49 の
     PARTIAL。G4 の `in-progress`・G3 の `blocked-by-m1-gate` と同じ living status 語彙内。
     manifest 検証は status 値を固定しないことを `scripts/lib/VelocixReleaseManifest.ps1`
     と `Test-VelocixReleaseManifest.ps1` で確認済み・変更後に再実行して PASS）。
- **観察（判定ではない・トリアージ用）**:
  1. **main `9916115` の Windows CI は実態が failure**（commit メッセージは "Windows CI
     passed" と記載・build-test ジョブの Service テスト 2 件が失敗・package-msi は成功）。
     同一 2 件は macOS で合格（本監査）し、後続 main `cc7fa27` の Windows CI は success →
     IPC/タイミング系 flake（VELO-23/39 の歴史と同系統）と整合。**単一失敗から製品について
     結論しない**。再確認された場合は VELO-39 と同種の別調査 Issue を推奨（本監査では
     重複回避のため未作成）。
  2. main への直接 push（`9916115`・author tarotaro）は ROADMAP の横断ルール
     「main 直接編集禁止、作業単位ブランチ」的对象外か判断が分かれる運用指摘 —
     プロセス観察として記録のみ（本監査のスコープ外・修正しない）。
- **追跡方法 / Issue 分割案（全文は issue VELO-71 の監査コメント）**: 恒常的な「ゲート管理
  Issue」は現時点で作らない — 残存ゲートの解除はすべてユーザー/人の操作（管理者の時間帯・
  物理操作・測定先・署名証明書・M1 合算判定のユーザー判断）が前提で、今作成すると indefinite
  blocked 化する。代わりに (a) runbook §0.1 + 本ファイルのゲート節を状態 SSOT とする（本 PR で
  同期済み）、(b) 解除条件が揃ったタイミングで VELO-49/58/64 パターン（実機実施担当への
  派遣 + artifacts 証跡 + VELO-65 パターンの独立レビュー）で実施追跡 Issue を作成する、
  (c) 派遣時はゲート集群ごとに独立 Issue へ分割する: ①§9/§10 のケーブル+スリープ残
  （人手物理操作・Qwen4-win 実施可・数分規模・付録D.5）、②M1 正本（ユーザー判断が先・
  解除後は §4）、③G2 残（管理者の時間帯）、④G1（承認+調達）、⑤G3（G1+M1 前提）。
- **レビュー**: 実装担当（Qwen4-mac）以外の独立エージェント（Codex/Qwen4-win 以外 —
  候補: Claude-mac）によるレビューを issue VELO-71 で依頼する（完了条件）。

## VELO-73: 要求仕様・開発状況文書 参照の整合（文書のみ・製品コード変更なし）

Issue VELO-73: プロジェクト説明・runbook・ロードマップが参照する要求仕様/開発状況文書と、
リポジトリに実在する文書を一致させる。調査・QA文書担当（Qwen4-mac）→ 独立レビュー（Codex）。

### 監査結果の分類

- **`docs/REQUIREMENTS.md`（不在）**: git 履歴でも任意のパス名で追加されたことがない
  （`git log --all` で確認・VELO-45/71 監査と同じ指摘）。リポジトリ内の参照 3 件はすべて
  「未収録/不在」の記述で参照切れではない: 本ファイル VELO-71 節（冒頭サマリー + 正本について、
  ×2）+ `docs/adr/0009` 要件 ↔ 設計対応表の前置き（×1）。唯一の実質的な dangling 参照は
  Multica プロジェクト説明（「詳細な要求仕様は docs/REQUIREMENTS.md を参照すること」）であり、
  本 PR の復元で解消（プロジェクト説明自体は変更なし — 参照先が実在するようになった）。
- **`DEVELOPMENT_STATUS.md`（リポジトリルートに実在）**: 参照 29 件（README ×3 /
  RELEASE_AND_INSTALL ×4 / ROADMAP ×2 / BUILD_GUIDE ×5 / ACCEPTANCE_RUNBOOK ×14 /
  `MultiLAN.Desktop.csproj` コメント ×1）はすべてルートファイルを向いており**全件妥当**。
  `docs/DEVELOPMENT_STATUS.md` への参照は存在しない。修正不要。
- **静的検査**（main の全 27 md ファイル・スクリプトによる相対リンク + backtick パス参照の
  全件検査）: 相対 Markdown リンク 0 破損。backtick パス参照は以下以外全解決:
  - `docs/REQUIREMENTS.md` ×3（上記 — 本 Issue の対象）。
  - `tests/Test-VelocixAcceptance.ps1` ×3（BUILD_GUIDE §6.1/§6.2 の日付付き検証ログ —
    ファイルは VELO-8（`725cfa5`）追加以来 `scripts/tests/` のみに存在 → **パスを訂正**。
    検証記録・状態の変更なし）。
  - `global.json`（「導入した場合」の条件付き言及 — 参照切れではない）。
  - `runtimeconfig.json` / `artifacts/**` / `phase-*` / `adapters-*` / `acceptance_*.json` 等の
    エビデンスファイル名（ビルド/publish 成果物と実機実施時のエビデンス — `artifacts/` は
    gitignore 対象・issue 添付前提のためリポジトリ内ファイルではない設計。参照切れではない）。
  - ソースコードのパス参照（`MultiLAN.*/…`・`Detection/…`・`Engine/…`）はすべて `src/` 配下に
    実在を確認。
- **受入状態との整合**: 本 Issue でゲート状態の変更なし。実測済み/未実施/PARTIAL/BLOCKED の
  区別は runbook §0.1 + 本ファイル「実機受入ゲート」節 + 付録B/C/D のまま維持
  （復元した `docs/REQUIREMENTS.md` §8 もこの SSOT へのポインタスナップショットに留め、
  受入の主張をしていない）。

### 修正（文書のみ）

1. **`docs/REQUIREMENTS.md` を復元（新規）**: VELO-2 指示書（issue 本文）＋既存リポジトリ文書の
   事実だけから必要最小限の文書として作成。構成: §0 位置づけと由来（指示書原文が優先・状態の
   SSOT ポインタ・領域別正本一覧）/ §1 目的と制約（スループット目標は保証値でないこと・
   4.0〜4.7Gbps 目標は実機未検証であることの明記）/ §2 動的検出 / §3 経路制御と負荷分散
   （既定方式の調整経緯 — ROADMAP Rev 2・ADR 0007 決定 7）/ §4 機能要件（主機能の定義変化の
   記録込み）/ §5 VPN 共存・セキュリティ / §6 テストと成功条件 / §7 プロセス要件 /
   §8 要求 ↔ 現行状況の対応（2026-12-21 スナップショット・正本は runbook §0.1）/
   §9 予定リポジトリ構成と実構成の乖離記録。
2. **`docs/adr/0009`**: 対応表前置きを過去形に訂正 + 復元注記（本表の対応はそのまま有効）+
   ヘッダー改訂行（ADR 0001 の「（改訂: …）」先例に準拠・決定の変更なし）。
3. **`README.md`「設計と開発状況」+ `docs/ROADMAP.md` 冒頭**: 要求仕様
   （`docs/REQUIREMENTS.md`）への正本参照を追加。
4. **`docs/BUILD_GUIDE.md` §6.1/§6.2**: `tests/Test-VelocixAcceptance.ps1` →
   `scripts/tests/Test-VelocixAcceptance.ps1` ×3（純粋なパス訂正）。

### 検証（macOS 本机・文書のみ変更のためビルド/テストは対象外）

- 変更後に静的検査を再実行: 相対 Markdown リンク 0 破損。backtick パス参照は次の分類以外
  すべて実在ファイルを向く: (a) 条件付き言及（`global.json`「導入した場合」）・(b)
  リポジトリ外成果物（`runtimeconfig.json`/`artifacts/**`/エビデンスファイル名 — gitignore 対象）・
  (c) **計画上の未作成文数名**（`docs/REQUIREMENTS.md` §9 と本節の「未解決項目」— VELO-2 指示書が
  予定したが未作成の文書を「未作成」と明記して記録しているものであり、参照切れではない）。
  `docs/REQUIREMENTS.md` への未解決参照 0。
- `rg` 全件確認: `DEVELOPMENT_STATUS.md` の参照はすべて実在ルートファイルを向く。
  `docs/REQUIREMENTS.md` は実在し、参照はすべて整合。

### 独立レビュー（Codex-mac）と軽微修正

- レビュー結果: **重大な不整合なし（承認相当）** — VELO-2 の数値（§1）・既定方式の調整（§3・
  ROADMAP Rev 2/ADR 0007 整合）・§8 と runbook §0.1 の整合（PASS への不適切な格上げなし）・
  ADR 0009 の注記のみで決定変更がないことを確認。
- 軽微な修正依頼 2 点を反映（`docs/REQUIREMENTS.md` §0 のみ・文書のみ）:
  (1) 由来の記述を復元前の実態に一致 — dangling 参照はプロジェクト説明のみ、runbook/ROADMAP は
  本ファイルを参照しておらず他文書を正本として列挙、リポジトリ内言及 3 件は不在の記録。
  (2) §0 と §8 の関係を明確化 — 本文書は独自判定を行わず、§8 は既存 SSOT（runbook §0.1 +
  本ファイルのゲート節 + 付録B/C/D）のスナップショットである旨を明記。
  未実施/PARTIAL/BLOCKED の扱い・ADR 0009 の決定内容・コード変更なしの方針は不変。

### 未解決項目（本 Issue の完了条件を塞がない・別 Issue 推奨）

- VELO-2 指示書が予定したが未作成の文書: `AGENTS.md` / `LICENSE` / `CHANGELOG.md` /
  `docs/NETWORK_DESIGN.md` / `docs/DRIVER_DESIGN.md` / `docs/SECURITY.md` /
  `docs/TEST_PLAN.md` / `docs/PERFORMANCE.md` / `docs/USER_MANUAL.md`。
  **いずれもいかなる文書からも参照されておらず参照切れはない**（`rg` で確認）。
  作成が必要になるのはリリース要件（USER_MANUAL/LICENSE 等）を確定するタイミング —
  その際は別途 Issue 化を推奨。対応関係は `docs/REQUIREMENTS.md` §9 に記録済み。

## VELO-72: 残存実機受入ゲート 実施（Windows 11 実機・Qwen4-win・文書のみ）

issue VELO-72 の依頼どおり、残存ゲート（G2・M1・ブラウザプロキシ残項目・
VELO-60/56 統合後差分 §9・VELO-69 電源復帰 §10・B1〜B8）を Windows 11 Home 実機
（murakumo・非管理者 `MURAKUMO\tarot`・main `ef12350`・VELO-69 マージ後）で実施した。
**判定の正本は `docs/ACCEPTANCE_RUNBOOK.md` 付録E + issue 添付
`velo72-evidence-*.zip`（verdicts.md・timeline.md 含む）**。要点:

- **QA 構成**: 別パイプ `MultiLAN.Ipc.v1.qa72` のコンソールモード QA インスタンス 3 起
  （`MultiLANService__PipeName` 環境変数）。旧 SCM サービス（PID 7716・旧ビルド
  `0.1.0+37fc099`）は管理者境界のため**一切触れず**実施中ずっと Running。
  ビルド警告 0/エラー 0・テスト **657/657 合格**（VELO-64 の 641 + VELO-69 の 16）。
- **§9 サービス側サブケース（VEL-64 範囲の現 main 回帰）: 全 PASS・退行なし** —
  基本フロー（proxy.start → Running・systemProxyModified:false・3×10MB HTTP 200）・
  `nics.select` の同意拒否（ConsentRequired + 監査ログ）/ 明示選択（Explicit + engine
  rebuild + 同一ポート）/ 不明 NIC（InvalidParams）/ Auto 2 NIC 並列分散
  （Killer 10 conn/65.1MB + USB 3 conn/15.0MB・localAddress で USB 側を確認）・
  統計 cumulative が 2 rebuild + stop/start をまたいで保持
  （0→30,060,681→50,113,051→80,191,845→82,200,871 B・14 connections・perNic 合計==総計）・
  `proxy.start` 同意拒否（exit 2 + 監査ログ「rejected: no user consent」）・
  再起動後の非永続化（proxy Disabled・selection Auto — 設計通り）・
  グレーストップ **CTRL_BREAK_EVENT 3/3**（完全な正常終了シーケンスを 3 instance 分で取得）。
  VELO-69 のホスト変更は VELO-60/56 統合機能に退行を与えないことを実機で確認。
- **§10 VELO-69 電源復帰: 登録パス PASS・実発火 BLOCKED** — 製品 P/Invoke と完全一致の
  ネイティブ登録 2 種（`RegisterSuspendResumeNotification` +
  `RegisterPowerSettingNotification(GUID_CONSOLE_DISPLAY_STATE)`）が製品インスタンスと
  並存してもの両方成功（プローブ実測）。一方 **実スリープ（S3）→復帰での OS 通知実発火は
  ユーザーの物理操作が必要で BLOCKED**（S3 は利用可能・手順は runbook §10 に準備済み）。
  SC_MONITORPOWER によるディスプレイサイクルは本機で no-op（アクティブディスプレイ 5 種 —
  RTX 5090 7680x2160 + RTX 5060 Ti + DisplayLink USB + 仮想・WM_POWERBROADCAST ゼロイベント）。
- **所見（付録E.2・Codex レビュー向け）**: **F1** `WindowsPowerNotificationSource.Failure`
  が製品コードのどこでも consume/log されず → runbook §10.3 step 2「起動ログに失敗記録が
  ない」が空転（提案: 起動ログに登録結果を必ず 1 行出力）。**F2/F2b** ディスプレイサイクル
  no-op + 電源イベントがサービスログに一切現れない（可観測性ギャップ）。**F3**
  headless CTRL_C_EVENT 0/2・CTRL_BREAK 3/3（コンソールモード停止手順は CTRL_BREAK 推奨）。
  **F4** VELO-64 QA ハーネスのレスポンス読み无タイムアウト（無期限ハングを 1 回観測）。
  **F5** accept ループ `UnauthorizedAccessException` 1/5 は VELO-64 と同じ期待動作。
- **BLOCKED（理由と解除条件は付録E.1/§9.6）**: G2-b/c・B3/B5・§5.3 サービス停止 = 管理者。
  §5.1・B2・V2 step 6・V3 step 4・V4 再購読 = 物理ケーブル操作。§10 実発火・B8 =
  ユーザーのスリープ操作。M1 download/iperf3・§5.2・B4/B6 転送 = 受信側サーバ不在
  （**受信 Mac 192.168.0.53 は ping 到達も LAN 側 TCP 22/5201/5202/8080 全 closed** —
  Tailscale 経由もリスナなし・`verify-bandwidth.ps1 -ListOnly` は exit 0 で候補 2 本検出）。
  合算 ≥1.8× 判定 = VELO-49 のユーザー確認未解消。§5.4 C/E = WPAD 自動検出の競合
  （自動検出無効化 or 一回限り変更のユーザー承認要）。B1 = 長時間 + SCM 前提。
- **境界順守**: ネットワーク設定不変を実機検証（アダプタ 6 種・WinINET・既定ルート・DNS・
  WinHTTP すべて実施前と同一 — `network-config-comparison.md`）。管理者操作・ケーブル操作・
  ドライバー操作・スリープ操作・WinINET 設定変更は**一切不実施**。実施後 QA インスタンス
  3 つとも停止・ポート 18080 解放・QA パイプ削除済み（SCM のみ残留 — 実施前と同一）。
- **未検証（成功と書かない）**: M1 の帯域数値は**一度も未取得**。download 方向・
  GUI サブケース（既定パイプの既定値 `IpcServiceConnectionOptions.cs:15`）・SCM ライフサイクル・パイプ ACL
  実強制・イベントログ・実スリープ発火・ケーブル依存サブケースは未検証のまま。
- **追補（2026-12-22・VELO-82 整合・2026-12-23 レビュー後是正）**: 上記の BLOCKED/未検証のうち
  **M1 download/iperf3 のみ翌日に VELO-10 で実施（定量中核 PASS・9 条件は PARTIAL —
  T2b/T7/30秒×5回未実施）**（受信側リスナ起動 — 正本 `verify-bandwidth.ps1`
  両方向 `Verdict=PASS`・runbook **付録F.2/F.6**）。§5.2・B4/B6 転送・G2-b/c・B3/B5・§5.3・
  §5.1/B2/V2 step6/V3 step4/V4 再購読・§10 実発火/B8・§5.4 C/E・B1/B7 はすべて
  BLOCKED/未実施のまま。**当該日の記録（受信側 TCP 全 closed・帯域数値未取得）は
  歴史的記録としてそのまま保持** — 書き換えではない。
- 文書のみの変更 — 製品コード・ネットワーク設定・ドライバー・署名の変更なし。
  独立レビューは実施担当者以外のエージェント（VELO-65 パターン — issue VELO-72 で依頼）。

## VELO-74: VELO-72 所見 F1/F4 の解消 — 受入可観測性ギャップ（コード + テスト + 文書）

Issue VELO-74: VELO-72 の残存実機受入ゲート実施記録（付録E）が挙げた製品/ハーネス側の
可観測性ギャップ 2 件（F1/F4）を解消する。実装・テスト（Qwen4-mac）→ 独立レビュー依頼。
ネットワーク設定・ドライバー・セキュリティ設定の変更なし。

### 背景（VELO-72 所見 — runbook 付録E.2）

- **F1（可観測性）**: `WindowsPowerNotificationSource.Failure` は製品コードのどこでも
  consume/log されず → runbook §10.3 step 2「起動ログに失敗記録がない」が**空転**
  （「登録成功」と「誰も見ていない」を区別できない）。
- **F4（QA ハーネス）**: `observe-longrun.ps1` のレスポンス読み
  （`NamedPipeClientStream.Read`）にタイムアウトなし → 稀なパイプ再生成ウィンドウで
  ハーネス自体が**無期限ハング**（VELO-72 実機 run で 1 回観測）。

### F1: 電源通知登録結果の起動ログ記録（製品コード）

- **`IPowerResumeSignalDiagnostics` 新設**（`src/MultiLAN.Core/Detection/`）:
  `HasPlatformSource` + `PlatformSourceFailure`。通知シームの「notification-only・
  no state」方針（ADR 0016 決定 1）は不変 — このインターフェースは電源状態を運ばず
  通知経路の一部でもない（登録結果の報告専用）。
- **`SystemPowerResumeSignal` が実装**: `_nativeSource?.Failure` のパススルー。
  Windows ソースは VELO-69 からウィンドウ生成/2 種登録/ポンプの失敗を `Failure` に
  記録して「ソースなし」へフェイルセーフしていた（ADR 0016 決定 2.4）— その診断を
  consume するのが本変更。
- **`MultiLANServiceHost.StartAsync` が必ず exactly 1 行**（"host started" の直後）:

  | 条件 | レベル | 行（grep マーカー） |
  |---|---|---|
  | 登録失敗 | Warning | `Power notification registration FAILED: <記録済み理由>` |
  | 登録成功 | Information | `Power notification registration succeeded (…)`（2 種登録を明示） |
  | プラットフォームソースなし（非 Windows/合成） | Information | `Power notification source not wired …`（成功を偽らない） |
  | シグナル無し / 診断インターフェース無しのシグナル（カスタム埋め込み） | Debug | （claim しない） |

- **runbook §10.3 step 2 を書き換え**: 空転チェックを上記 3 行のチェックに置換
  （`Select-String -Pattern 'Power notification'`）。失敗時の扱い（理由を証跡に記録 +
  実発火検証は不可として PARTIAL/BLOCKED）も明記。付録E.2 の F1/F4 項目に解消
  マーカーを追加（所見本文の書き換えなし — 歴史記録の維持）。
- **誠実な境界**: この行が報告するのは**登録結果のみ**。OS が実際にメッセージを
  届けるかは §10 の実スリープ検証が正本（登録成功 ≠ 実発火 — ADR 0016）。ネイティブ
  失敗経路自体は Windows でのみ実行されるため、失敗分岐は macOS/Linux のテストで
  合成診断により決定論的に検証（実機での native 失敗再現は未検証）。

### F4: ハーネス IPC 読みの有限タイムアウト（スクリプト）

- **`scripts/lib/VelocixIpc.ps1` に抽出**（`observe-longrun.ps1` のインライン実装から）:
  `Read-ExactStreamBytes` + `Invoke-VelocixIpcMethods`（旧 `Invoke-LongRunIpc` —
  参照は observe-longrun.ps1 のみだったためリネーム）。
- **読み取りの有限タイムアウト**: `ReadAsync` + `CancellationTokenSource.CancelAfter`
  + `Wait(TimeoutMs + 2000)` deadline の**二重バウンド** — 取り消しを honored する
  ランタイムでは ~TimeoutMs に、しないランタイム（Windows の名前パイプが該当しうる —
  実機未検証）でも Wait deadline で有限時間内に失敗する構造。
- **期限到達時の診断メッセージ**: パイプ名/メソッド/読み取りバイト数
  （`<pipe> '<method>' レスポンスヘッダ: 15000 ms 以内に応答がありませんでした
  （必要 4 バイト中 0 バイト読み取り済み）…`）→ IOException。
- **従来動作の維持**（変更なし）: 接続タイムアウトは Connect のみ / フレーム検証
  （無効な長さ・上限超過・ok=false の IPC エラー）/ 終了処理（finally Dispose）/
  タイムアウトも既存の `ipcOk=false` + `ipcError` 記録経路に乗る（観測は続く —
  ハーネスの成功判定・終了処理の意味を変えない）。
- **`-IpcReadTimeoutMs` 追加**（既定 15000 ms・500〜300000）。起動プローブは
  1 回あたり `min(設定値, 5 秒)` まで bounded（試行は StartupTimeoutSec まで反復）。
- **`scripts/tests/Test-VelocixIpc.ps1` 新設（36 項目）**: 成功（実パイプ + 決定論的
  chunked ストリーム・1 接続 2 メソッド）/ 途中閉じ / **タイムアウト（パイプ版 +
  取り消し honored 経路の silent ストリーム版 — F4 回帰）** / 既存判定の維持
  （IPC エラーコード・無効な長さ・上限超過）。すべて合成データ・決定論的・
  クロスプラットフォーム（macOS/Linux の Unix ドメインソケット上名前パイプ）。

### 検証（macOS 本机 — 誠実な報告: Windows 実機未検証）

- `dotnet build MultiLAN.sln -c Release`: 警告 0 / エラー 0。
- `dotnet test`: **全 665 件合格**（既存 657 + 新規 8 — Core 診断 2 + host 登録ログ
  6・`DOTNET_ROLL_FORWARD=Major` が必要: 本机は .NET 11 ランタイムのみ）。
  **観察**: 初回実行で `ServiceProxyIntegrationTests.GuiEnable_ProxyCarriesTraffic…`
  （VELO-31 既存テスト）の断続的失敗 1 回 — 単体再実行 **3/3 合格**・full suite
  再実行**グリーン**。並列負荷下のタイミング flake と判断（本 PR の host 変更は
  起動時 log 1 行のみ — プロキシ経路・ステータス経路は無変更）。再発場合は別 issue 化推奨。
- PowerShell ロジックテスト: `Test-VelocixIpc` 36/36・`Test-VelocixLongRun` 127/127・
  `Test-VelocixAcceptance` 162/162・`Test-NicInventoryStatistics` 48/48・
  `Test-VelocixReleaseManifest` 190/190・`scripts/build.ps1`（構文チェック +
  build/test）合格。
- **未検証（成功と書かない）**: Windows 実機の名前パイプでのタイムアウト挙動
  （`ReadAsync` の取り消し honored 否かを含む — 構造として bounded）・実スリープ
  実発火（§10 — ユーザーの物理操作必要）・SCM・パイプ ACL 実強制。

### スコープ外（VELO-72 残所見）

F2/F2b（ディスプレイサイクル no-op + 電源イベントのログ行 — ハードウェア依存/可観測性）、
F3（CTRL_BREAK 手順 — 文書化済み）、F5（期待動作）・F6（リファレンス）。実スリープ発火は
BLOCKED のまま（§10 ゲート）。独立レビューは実施担当者以外のエージェント（VELO-65
パターン — PR に記載）。

### レビュー追補（VELO-75 — CHANGES REQUESTED → 修正・2026-12-22）

VELO-75 独立レビュー（Codex-win・Windows 実機）: F1 は確認済み（登録結果ログ 3 行判定・
ADR 0016 方針維持・誠実な境界）。ブロッカー 1 件: **`Test-VelocixIpc.ps1` が Windows 実機
で 90 秒超・出力なしで完走しない** — `New-ConnectedPipePair` フィクスチャの同一スレッド
同期 `Write` が、クライアント側 read より先に実行される箇所（フレーム丸ごと / 分割チャンク /
途中閉じ）で Windows の名前パイプでは背圧により read を待ち得る（macOS本机では再現せず —
Unix ドメインソケット経路の違い。レビュー実施者の実機観察）。

修正（本ブランチ・同一 PR）:

- **該当 3 箇所を `WriteAsync`（非ブロッキング）に変更** — 呼び出しスレッドはブロック
  せず、bounded read（lib 側・二重バウンド）がパイプを並行して drained する。書き込み
  完了は `Wait-FixtureWrite`（10 秒上限・未観察例外 hedge・アサート項目は増やさない —
  36 項目据え置き）で観察。途中閉じは bounded 事前待ち（500 ms）+ Dispose の
  cancelled 書き込みを許容（アサートは閉じ理由を見てバイト数を見ていない）。
- **`Test-VelocixIpc.ps1` を Windows CI（windows-ci.yml）にステージ組み込み** —
  Windows 上でのテスト完走を再現可能に観測する（既存の Acceptance/LongRun/
  ReleaseManifest ステージと同じパターン・境界注記付き: IPC クライアント ロジックの
  検証であり実機の名前パイプ/ACL/SCM 検証ではない）。
- Codex-win の同方向修正コミット（`59bbc07`・WriteAsync）は Windows ランタイムの
  `git push` 認証失敗で未 push だったため、本ブランチで同方向を再実装
  （Codex-win 実機 run: 修正後 31/31 完走 — 項目数は彼の実装依存。本実装は
  36/36・本机 3 回安定）。
- 再検証: `Test-VelocixIpc.ps1` **36/36 × 3 回**（-Verbose で WARN/INFO なし —
  本机は通常ランタイム経路）・Parser 構文チェック・workflow YAML 妥当性。
  .NET コード変更なし（dotnet テストは既行 665/665 のまま有効）。

**CI 観察（再実行対象）**: 本 PR の初回 Windows CI で既存
`NicChangeSignalHostTests.EventDrivenRebuild_StatisticsHistorySurvives_OverIpc` が
`Assert.NotNull(client.ServiceNicList)`（ConnectAsync 直後・[5 s] = RequestTimeout
ウィンドウ）で断続失敗 1 件 — main の CI はグリーン・本 PR の host 変更は起動時 log
1 行のみ（IPC/NIC リスト経路無変更）・workflow 注記どおり build-test ジョブに既知の
timing flake の precedent あり → load 由来の flake と判断し修正 push での再観察対象
（再発時は別 issue 化）。（再実行 run 50881765160 / `82a88d3`・2026-12-22:
**不再現** — 665/665 グリーン。）

### レビュー追補 2（VELO-75 2 回目 — Qwen4-win probe 実測 → 書き込みパスのバウンド・2026-12-22）

2 回目独立レビュー（Qwen4-win・Windows ランタイム）: F1 承認。F4 の**読み**パスは
健全（二重バウンドが実機で有効であることを確認 — probe4: 600 ms 上限 → 646 ms で
診断完全な IOException・ReadAsync の取り消し経路が honored）。ただし受入基準
「`Test-VelocixIpc.ps1` が Windows で完走する」は未達 — 根本原因を新規 probe 計測で
特定: **クライアント側 `Invoke-VelocixIpcMethods` の同期 `Write`/`Flush`** が相手
（サーバー）の accept/読み取りをしない場合無期限ブロックする（probe1: pipe
インスタンスのみ → Connect 成功 → Write 45 s+ ブロック / probe3: accept 済みだが
読まない → Write 40 s+ ブロック）。F4 回帰フィクスチャ（bare `NamedPipeServerStream`・
accept されない）がまさにこの形状で、Write 段でハングし有限読み取りに到達しない
かった。この露呈は**既存**（旧インライン `Invoke-LongRunIpc` も同一の同期
Write+Flush — 抽出忠実性は確認済み）だが、新しいテスト + 新しい CI ステージが
これによって失敗する。

修正（本ブランチ・同一 PR — Codex-win のローカルコミット `4d990b7` と同方向の
再実装。彼の実機検証では 37/37 完走・`git push` 認証失敗で未 push だった）:

- **`scripts/lib/VelocixIpc.ps1` に `Write-ExactStreamBytes` 追加** — リクエスト
  書き込み（ヘッダ/ボディ）を読み取りと同じ二重バウンド（WriteAsync + CancelAfter +
  Wait(TimeoutMs+2000)）でバウンド。`-IpcReadTimeoutMs` を双方向の有限上限として
  再利用（新パラメータなし・呼び出し側変更なし）。タイムアウトはパイプ名/メソッド/
  書き込みバイト数内訳付き診断で失敗。`NamedPipeStream.Flush` は no-op（bounded
  Wait 完了時点でデータはパイプに渡っている）。
- **`Test-VelocixIpc.ps1` F4 回帰を 2 形状に分割（36 → 42 項目）**: ケース A =
  真の F4 形状（probe4: accept → 要求を読み切る → 沈黙。runspace サーバーが受信
  method を返して書き込み配送を実証）— 読み取りタイムアウト経路を全プラットフォーム
  で検証。ケース B = accept されないパイプ（元の形状/probe1）— Windows では bounded
  書き込みが有限タイムアウトを生成（修正前はここで同期 Write が無期限ブロック）、
  macOS/Linux では書き込みがバッファされ読み取りタイムアウト経路になる — いずれの
  経路でも「有限時間内の診断可能失敗」をアサート（ハーネスは無期限ハングしない）。
- `observe-longrun.ps1` の `-IpcReadTimeoutMs` ヘルプテキスト更新（書き込みにも渡す）。
  製品コード変更なし（.cs 変更なし — dotnet 665/665 のまま有効）。

再検証（本机 macOS）: `Test-VelocixIpc.ps1` **42/42 × 3 回**（-Verbose で WARN/INFO
なし）・LongRun 127 / Acceptance 162 / NicInventory 48 / ReleaseManifest 190 全合格・
Parser 構文チェック合格。**Windows CI（windows-ci.yml・commit `82a88d3`・run
50881765160）**: build/test 合格 — dotnet **665/665**・`Test-VelocixIpc.ps1`
**42/42 完走**（Windows 実機の名前パイプで書き込みバウンド経路を含む全ケースが
有限時間に完走 — 前回 run は IPC ステージでハングし cancelled だった）・
LongRun 127/127・package-msi 合格。Codex-win 再レビュー（APPROVED 更新）待ち —
同方向アプローチは Codex-win 実機で検証済み（`4d990b7` 37/37）、読み取り側は
Qwen4-win probe4 で実機有限を確認済み。

## VELO-78: 残存ゲート 実施前 preflight + 成果物静的バリデーション（ツール + テスト + 文書・製品コード変更なし）

**内容**（`docs/ACCEPTANCE_RUNBOOK.md` §11・CHANGELOG [Unreleased] 参照）:

- `scripts/preflight-acceptance.ps1`（新規・読み取り専用）: 残存ゲート（M1 download /
  M1 iperf3 / G2 / B1〜B8）実施前の 1 コマンド診断。NIC 候補・iperf3/CLI 検出・測定先
  アドレス・ポート計画（iperf3 × MultiConn シンク衝突）・到達性 probe（明示指定の TCP 接続確認のみ・`-SkipReachability` 可）・成果物ディレクトリ・実行モード整合を
  PASS / FAIL / BLOCKED の 3 値で報告。終了コード 0 = 全 PASS / 1 = FAIL あり /
  2 = BLOCKED のみ。`-ReportPath` で JSON 保存（issue 添付用）。判定ロジックは
  `scripts/lib/VelocixPreflight.ps1`（純粋関数・hashtable / PSCustomObject 両対応）。
- `scripts/validate-artifacts.ps1`（新規・読み取り専用）: ゲート成果物
  （JSON/CSV/JSONL）の静的整合検査。欠落フィールド/カラム・不正 verdict/enum・
  単独/合算測定の混同（`MODE_CONFLICT`・single/agg 命名ヒント込み）・不完全な証跡の
  PASS 扱い禁止（`INCONSISTENT_PASS`）を ERROR として検出し、測定方向・NIC・判定根拠を
  区別して報告。終了コード 0 = ERROR なし / 1 = ERROR あり。判定ロジックは
  `scripts/lib/VelocixArtifactCheck.ps1`（純粋関数）。未知のファイル形式は WARN のみ。
- いずれも**ゲート status の書き換えない・実測しない・Windows 設定を変更しない**。
  `verify-bandwidth.ps1` / `observe-longrun.ps1` の成功条件は**変更なし**。
- CI: `windows-ci.yml` に `Test-VelocixPreflight.ps1` / `Test-VelocixArtifactCheck.ps1`
  ステージ追加（build-test ジョブ・既存ロジックテストと同じ誠実な境界注記付き）。
- 文書: `docs/ACCEPTANCE_RUNBOOK.md` §11（実行例・終了コード・解除条件・成果物保存形式）
  + §1.4 / §7 相互参照、`docs/VALIDATION_PLAN.md` §6 ポインタ、`CHANGELOG.md` エントリ。

### 検証ログ（この環境 = macOS / pwsh 7.7.1）

- `Test-VelocixPreflight.ps1` **97/97 合格**（合成事実: 3 値判定・終了コード 0/1/2・
  MultiConn+Reverse 併用不可・ポート衝突・非 Windows は BLOCKED 側へ落ちる・
  hashtable/PSCustomObject 回帰・空入力の完走）。`Test-VelocixArtifactCheck.ps1`
  **112/112 合格**（合成フィクスチャ: 全ゲート成果物の整合 PASS + 各 ERROR/WARN 分類 +
  INCONSISTENT_PASS 5 形状 + single/agg 混同）。負制御（偽アサート注入 → exit 1）確認済み。
- `preflight-acceptance.ps1` macOS 実行走査: 全スコープで診断完走（PASS 4 / FAIL 5 /
  BLOCKED 10 → exit 1・JSON レポート生成）、`-Scope G2` + 成果物ディレクトリ作成時は
  FAIL 0 / BLOCKED 3 → exit 2。`validate-artifacts.ps1`: 整合ファイルのみ → exit 0、
  壊れた longrun summary 混在 → exit 1（INCONSISTENT_PASS 検出）。
- `scripts/` 全 .ps1 構文チェック（build.ps1 [1/3] と同じ静的パース）合格。
- **未検証**: Windows 実機での preflight 実行（NIC 検出・到達性・管理者/G2/B 固有条件の
  実評価）と、実機ゲートが生成した本物成果物での `validate-artifacts.ps1` 実行は
  **未実施**（10GbE 受信側・iperf3 サーバー・実機・管理者権限が必要 — 各ゲート実施時が
  初実施）。macOS での走査は「ロジックと終了コード」の検証であり実機 preflight の
  代替ではない（runbook §11・§7.3 のルールどおり未実施を未実施と記録）。

### 独立レビュー修正（Codex-mac レビュー・2026-12-22）

- **修正**: `validate-artifacts` の `Gate.SendCheckCounts` 内部検証の穴 —
  オブジェクトが存在しても内部必須フィールド（`FAIL` / `NOT_OBSERVABLE`）が欠落すると
  `[int]$null = 0` となり `Gate.Verdict=PASS` が `INCONSISTENT_PASS` なしで通っていた
  （Codex-mac 再現: `{ "PASS": 6 }`）。併せて (a) `SendCheckCounts: null` + PASS、
  (b) 非整数値（旧実装は `[int]` キャストで検査全体をクラッシュ）、(c) 負値・浮動小数も
  証跡不完全として `INCONSISTENT_PASS` ERROR 化。PASS 証跡として必要なフィールド
  （Evaluated / Checks / SendCheckCounts 3 フィールド非負整数 / RunsComplete /
  Single+Aggregate 両行）を lib 冒頭コメントに明示。
- **回帰**: `Test-VelocixArtifactCheck.ps1` に 6 アサート追加（レビュー再現・null・
  非整数・負値・浮動小数・完全データの制御）。既存テスト全件 + 静的パース再実行済み。
  Windows 実機での実行は上記どおり未実施（修正もクロスプラットフォーム ロジックテストのみ）。

## VELO-80: REQUIREMENTS §8 UDP/QUIC 状態の現行実装への整合（文書のみ・製品コード変更なし）

Issue VELO-80: `docs/REQUIREMENTS.md` §8 の UDP/QUIC 行が「設計のみ・実装未着手」のまま陳腐化し、
README「設計と開発状況」と本ファイル Phase 6 行・ADR 0013/0014 のコードレベル到達記録と
乖離していた。実装: Qwen4-mac → 独立レビュー: 実装者以外のエージェント（Codex-mac または
Claude 系）。Windows 実機・管理者権限・ドライバーは不要（文書のみの整合）。

### 変更（文書のみ）

- **`docs/REQUIREMENTS.md` §8 UDP/QUIC 行**を次の現状に更新（+ 表直下に VELO-80 更新注記）:
  - **ユーザーモード UDP はコードレベル実装済み**（VELO-51/52 — `docs/adr/0013` UDP フロー
    NIC 固定 seam / `docs/adr/0014` フロー単位 NIC 分散 + ユーザーモード UDP relay・
    CLI `relay-udp`・ループバック/契約テスト合格）。
  - `IP_UNICAST_IF`(UDP) の egress 実効性（IPv6 NIC 固定を含む）と帯域合算は**実機未検証**
    （VELO-10 ゲートへ委任 — `docs/adr/0009` U1）— コードレベル実装と実機検証を混同しない。
  - **QUIC は非実装 — 非採用維持**（`docs/adr/0009` 決定 2）。QUIC spike（`docs/adr/0009`
    分割 #3）/ WFP 由来 UDP relay（分割 #4 本来版・U4）は**未実装のまま後続**。
- **変更しないもの**: §8 の他の行（NIC 検出/M1/プロキシ/GUI/Service/WFP/G2/長時間/
  リリース）の状況、Windows 実機ゲート（M1 / G1〜G3 / WFP live / コード署名 /
  ネットワーク設定）の状態。README.md / 本ファイルの Phase 6 行 / ADR 0009/0013/0014
  自体の文言（これらは既に整合しており正本として参照するだけ）。

### 検証（macOS 本机・文書のみ変更のためビルド/テストは対象外）

- `rg` で REQUIREMENTS / README / DEVELOPMENT_STATUS / ADR 0009/0013/0014 の UDP/QUIC 状態
  文言を突合: 「コードレベル実装済み（VELO-51/52）/ 実機 egress・帯域は未検証（VELO-10
  ゲート・U1）/ QUIC 非採用維持（ADR 0009 決定 2）/ QUIC spike・WFP 由来 UDP relay は後続」
  で一致。
- コードレベルの事実確認: `src/MultiLAN.Core/Net/Datagram/`（seam/セレクタ/統計）・
  `src/MultiLAN.Core/Net/Relay/UdpRelay*`・CLI `relay-udp`（`src/MultiLAN.Cli/Program.cs`）
  が実在。QUIC の実装コードは不在（「非実装」の明示メッセージのみ — `System.Net.Quic`
  参照なし）。
- Markdown 相対リンク検査: リポジトリ全 .md で相対リンク 0 破損（変更前後）。
- **未検証**: Windows 実機での UDP egress 固定・帯域合算は未実施のまま（VELO-10 ゲート —
  本 Issue では実施も成功扱いもしていない）。

## VELO-81: CI flake 修正 — `DefaultSource_ConstructAndDispose_DoesNotThrow` の競合アサーション除去（テストのみ）

Issue VELO-81（done・PR #69 マージ済み `11f0884`）。PR #68（VELO-80）の Windows CI で
`SystemPowerResumeSignalTests.DefaultSource_ConstructAndDispose_DoesNotThrow` が
`Expected 0, Actual 1` で失敗した。原因は**テスト側の環境依存アサーションの競合**であり、
製品コードの欠陥ではない: 実 Windows では登録後・任意の時点で OS が
`WM_POWERBROADCAST`（`GUID_CONSOLE_DISPLAY_STATE` の `PBT_POWERSETTINGCHANGE` 等 —
ADR 0016 が通常のディスプレイアイドルサイクルでも発火すると注記）を配送し得るため、
subscribe と Dispose の間に 1 件届くと正当な `Resumed` でゼロカウント アサーションが
割れる（ADR 0016 決定 2.3 — 実 OS イベントは正しく配送される挙動そのもの）。

- **変更**: テストのみ（`tests/MultiLAN.Core.Tests/SystemPowerResumeSignalTests.cs`・
  **+12/−7**）— ゼロカウント アサーションと
  不使用カウンタを除去。construct + subscribe + dispose + 冪等 dispose のスモーク
  カバレッジは維持。ADR 0016 の契約・製品コードは**不変**。
- **検証**: ローカル **665/665 合格**（Wfp 52 / Presentation 83 / Cli 27 / Core 399 /
  Service 104）・CI run 51061263220 SUCCESS。独立レビュー: Codex-win + Qwen4-mac
  （実装者以外）。再 run ののち PR #68 もマージ済み（`39f520c`）。
- **境界**: §10/B8 の**実機電源ゲート（実スリープ発火）は依然未検証** — 本修正は CI の
  flake 除去であり、実機ゲートの状態を変えない。

## VELO-82: 受入状態文書の最新証跡との整合（文書のみ・コード/基準/設定の変更なし）

Issue VELO-82（本 issue）。最新の実機受入証跡（VELO-10 の 2026-12-22 M1 正本ゲート・
VELO-72 の 2026-12-21 残存ゲート・VELO-81 の CI 修正）と正本文書/README の乖離を解消する。
**文書のみ** — 製品コード・スクリプトの成功基準・`docs/VALIDATION_PLAN.md`（定量基準の正本）・
ネットワーク設定・ドライバー・Firewall・Secure Boot の変更なし。**未実施 → PASS の
書き換えはしていない** — 状態の移動は VELO-10 の実機エビデンス（runbook 付録F）と
ゲートオーナー（Codex-mac）の受入に基づき、歴史的記録（付録A〜E・当日の BLOCKED 記録）は
すべて保持した。

**2026-12-23 レビュー修正（PR #70 独立レビュー・Claude-mac — blocking 1件）**:
初版（`c6bdbee`）は M1 正本ゲート（9 条件）を「PASS（2026-12-22）」と表記していたが、
証跡（`verify-bandwidth.ps1 -Mode Both`・15秒×3回）が判定するのは定量中核 4 項目
（合算比・CoV・run 完了・送出検証 — `Get-M1GateVerdict` の範囲）のみであり、
**T2b（MultiConn・条件4）・T7（スリープ復帰後）・30秒×5回反復 CoV（条件6）は未実施**
（VELO-10 の受理コメントにも免除の記載なし）。全文書で **PASS → PARTIAL** に是正し、
runbook 付録F.2/F.6 に差異と解除条件を記録した。是正に併せて `docs/NETWORK_DESIGN.md`
§10（正本 iperf3 経路の現状）を本 PR に追加（変更ファイル 9 → 10 件）。

### 変更（文書のみ）

- **`docs/ACCEPTANCE_RUNBOOK.md`**: §0.1 の M1 download / M1 iperf3 行を
  PARTIAL（2026-12-22 に実施・定量中核 PASS・9 条件は PARTIAL — レビュー修正後。
  初版は PASS 表記）へ更新（歴史的 BLOCKED は併記）・§0.2/§0.3（upload PASS の範囲）・
  §3.5（download 現状）・§4 冒頭 + §4.5（正本ゲート実施済み・PARTIAL）・
  §9.6（M1 行 = 歴史的記録 + 解消（PARTIAL）・B7 行の依存は部分的解消）・
  付録E.1（M1 のみ翌日実施の追補 — 当該日の記録は保持）+ **付録F 新設**
  （VELO-10 の実機実施記録: 環境・判定表・CLI 補助エビデンス・H4 DNS プローブ・
  TMPDIR 根本原因・検証器の偽陽性・境界と残課題・**9 条件との差異と解除条件（F.2/F.6）**）。
- **`docs/NETWORK_DESIGN.md`**（レビュー修正で追加）: §10 の「正本定量ゲート未実行・
  download 未検証」を 2026-12-22 の実施状態（定量中核 PASS・9 条件 PARTIAL）へ更新。
- **`DEVELOPMENT_STATUS.md`（本ファイル）**: VELO-10 節に 2026-12-22 更新 subsection
  （旧限界項目は supersede 注記付きで歴史的に保持）・実機受入ゲート節（導入・3〜5 項・
  ツール段・各項の観測状態）・既知の制約（download 行・pktmon 行）・VELO-72 節に追補・
  **VELO-81 節新設**（上記）・**本節**。
- **`README.md`**: 「測定の位置づけ」節 — download/正本 iperf3 を 2026-12-22 実施
  （定量中核 PASS・9 条件は PARTIAL — レビュー修正後）へ移動。
  G2/G1/G3/B1〜B8 の未達表記は不変。
- **`docs/REQUIREMENTS.md`** §8: M1 行を更新 + 表直下に VELO-82 注記（§8 はスナップショット —
  正本は runbook §0.1 のまま）。
- **`AGENTS.md`**: §3 の境界 bullet（M1 download/正本 iperf3 実施済み・定量中核 PASS・
  9 条件は PARTIAL へ更新 — レビュー修正後。他は不変のまま明示）+
  SSOT 付録列挙 B/C/D/E → B/C/D/E/F。
- **`docs/BUILD_GUIDE.md`**: 陳腐化した M1「未実施」記述 2 箇所に更新注（§6 一覧・
  VELO-20 歴史段 — 歴史的本文は保持し runbook 付録F へ参照）。
- **変更しないもの**: `docs/VALIDATION_PLAN.md`（定量基準の正本 — 基準変更は本 issue の
  対象外）・`docs/ROADMAP.md`・ゲート判定（G2 PARTIAL・G1/G3/B1〜B8 BLOCKED 等）・
  スクリプトの成功条件・`scripts/` 一式。

### 明示的に未検証のまま残したもの（成功と書かない）

G2 残項目（G2-b/c）・G3/WFP live・G1 署名・B1〜B8・§10 実スリープ発火/B8・
GUI 描画品質/テーマ/高 DPI・ケーブル/WPAD 依存サブケース・§5.1〜5.3・
Tailscale 自体の停止/起動サイクル・pktmon の独立確認（2026-12-18 upload run が唯一の
実績 — 2026-12-22 run は非管理者で NOT_OBSERVABLE）・UDP egress 実機検証・
**M1 9条件の残項目（T2b MultiConn・T7 スリープ復帰後・30秒×5回反復 CoV —
解除条件は runbook 付録F.2/F.6）**。

### 後続 follow-up（本 PR では修正しない — 文書のみ issue のため）

- `scripts/lib/VelocixArtifactCheck.ps1` `Get-ArtifactCsvColumns`（L185–191）: 引用符付き
  CSV ヘッダを単純 split するため `Export-Csv` 出力で必須列を「missing」と誤報告する
  （VELO-10 証跡検証での 2 FAIL / 28 ERROR はいずれもこの偽陽性 — quote-aware 再パースで
  完全性確認済み）。別 PR で引用符対応パースへ修正を推奨（→ **VELO-84 で修正済み** —
  下記 VELO-84 節参照）。
- `scripts/accept-physical-nics.ps1` H4 の `DnsDetail` が空文字列になる問題:
  `$_.IPToString`（メソッド）を `$_.IPAddressToString`（プロパティ）で呼ぶべき箇所の
  誤用と推測（判定への影響なし — VELO-10 で観察）。別 PR 修正を推奨。
  → **VELO-85 で修正**（下記の節参照）。
- 両者とも issue VELO-10 のスレッドに記録済み。

## VELO-83: CI flake 修正 — `Test-NicInventoryStatistics.ps1` の制限時間マージン不足（テストのみ）

PR #70（文書のみ・head `193e20c`）の Windows CI run 51253845312 で `BadNic` 関連の 3 件が
失敗した（45 PASS / 3 FAIL）。**分類: 環境依存のテスト不安定性** — 製品コードの回帰ではない。

- **根拠**: `main` と `193e20c` で `scripts/`・`.github/` に差分なし。同じ PR の前後の run
  （51088141015 / 51257195793）と `main` の run 51259401974 は 48 PASS / 0 FAIL。
- **原因**: ハング検証用の `TimeoutSec=1` が全モックに適用されるため、`BadNic` の処理が
  1 秒を超えると `Error` ではなく `Timeout` と記録され、3 アサーションが連鎖して失敗する。
  プロセス内で初回の `Get-Command` は他のモックより遅い（macOS 実測: 約 250 ms、単純な
  ガッターは 2 回目以降 10 ms 未満）。CI ランナー側が遅くなった要因は特定していない。
- **再現**: `BadNic` に 1.2 秒の遅延を注入すると、修正前は CI と同一の 3 件が失敗、
  修正後は 48 PASS / 0 FAIL。
- **変更**: 該当呼び出しの `TimeoutSec` を 2 に変更。ハング打ち切り・後続継続・
  `Error` / `ErrorId` のアサーションは不変。
- **残存リスク**: 2 秒を超える遅延が起きれば再発し得る（確率の低減であり根絶ではない）。
- **境界**: 合成データによるロジック検証であり、Windows 実機ゲートの状態は変えない。

## VELO-119: H4 の既定経路比較で取得失敗とインターフェースメトリック変更を識別

- **不具合**: `accept-physical-nics.ps1` の H4 は `Get-NetRoute` のエラーを抑制しており、前後とも取得に
  失敗しても `RoutesUnchanged=true` と記録した。`InterfaceMetric` だけの変化も検出できなかった。
- **修正**: `scripts/lib/VelocixDefaultRoute.ps1` を追加し、不変 / 変化 / 判定不能の 3 値で比較する。
  コンソール・JSON・チェック一覧は同じ比較結果を使う。JSON の仕様は `docs/BUILD_GUIDE.md` §9.2。
- **不変**: H4 の Pass・総合判定・終了コードは、従来どおり TCP 再接続と DNS だけで決まる。
- **過去の成果物**: 付録F などの `RoutesUnchanged=true` は旧方式の記録で、再判定していない。
- **テスト**: `scripts/tests/Test-VelocixDefaultRoute.ps1`（合成データ・CI に追加）。Windows では実際の
  `Get-NetRoute` の「該当なし」エラーの識別も確認する。
- **Windows での確認（VELO-120・Codex-win・`5548510`）**: PowerShell 7.6.11 で専用テスト 165 件が合格し、実 API の
  既定経路 3 件は個別照会の結果と一致した。日本語環境の 5.1 は BOM なしのファイルを CP932 と解釈し、構文エラーになった。
- **5.1 対応**: 受入スクリプト・その lib 2 本・専用テストを UTF-8 BOM 付きにした。他のスクリプトは BOM なしのままで、
  同じ制限が残る。
- **未検証**: BOM 付きにした後の 5.1 / 7 での再実行と、物理 NIC を使った受入スクリプトの再実行。
  **実機ゲートの状態は変更なし。**

## VELO-85: H4 `DnsDetail` 空文字化の修正（診断情報のみ）

`scripts/accept-physical-nics.ps1` の H4 DNS プローブが、解決したアドレスを `DnsDetail` に
記録していなかった問題を修正した。

- **原因**: `System.Net.IPAddress` に存在しないメンバー `IPToString` を参照していた。
  PowerShell は（StrictMode 無効時）存在しないプロパティを `$null` として返すため、エラーに
  ならず空文字列になる。正しいプロパティ `IPAddressToString` に変更（1 箇所）。
- **不変**: `DnsOk`・H4 の Pass・総合判定・終了コードは `DnsDetail` に依存せず、変更していない。
- **回帰テスト**: `scripts/tests/Test-VelocixAcceptance.ps1` に H4 ブロックを AST から取り出して
  実行する検査を追加（IPv4 / IPv6 / 複数アドレス / 例外 / 未指定・DNS 通信なし）。
  173 PASS / 0 FAIL。修正前のスクリプトに対しては 3 件が失敗することを確認。
- **未修正の同種誤用**: 同スクリプトの `Test-IsLocalAddress` も `IPToString` を参照しており、
  常に `$false` を返すため「受信側 IP がローカルアドレス」の警告が表示されない
  （警告のみに使用・判定への影響なし）。VELO-85 の範囲外のため変更していない。
- **境界**: macOS の pwsh によるロジック検証のみ。**Windows 実機での受入スクリプト再実行は
  未実施**であり、実機ゲートの状態は変えない。

## VELO-84: 成果物検証の引用符付き CSV ヘッダ パース偽陽性修正（`Get-ArtifactCsvColumns`）

VELO-82 の後続 follow-up（runbook 付録F.5 / 本ファイル VELO-82 節の follow-up 項目）を修正:
`scripts/lib/VelocixArtifactCheck.ps1` の `Get-ArtifactCsvColumns` が CSV ヘッダを単純な
`Split(',')` していたため、`Export-Csv`（Windows PowerShell 5.1 は全フィールドを引用符で
囲む）が書く `"Mode","Direction",...` ヘッダを `"Mode"` 等の引用符付き列名と誤読し、必須列
すべてを「missing」と報告していた — VELO-10 証跡検証での 2 FAIL / 28 ERROR の偽陽性
（証跡そのものの完全性は F.5 で引用符対応再パースにより確認済み）。

- **修正**: `Split-ArtifactCsvLine` を新設（RFC 4180 準拠の引用符対応分割 — 引用符内の
  カンマを区切りと扱わない / `""` はリテラル `"` に復元 / 開始引用符の直前の空白は許容 /
  終端引用符なしの行は不正ヘッダとして行全体を 1 列扱いにする）。`Get-ArtifactCsvColumns` は
  これを使ってヘッダを解釈し、各フィールドの Trim 契約は旧実装のまま。**必須列の存在確認・
  列名の比較・エラー分類・終了コードの契約は不変**（`Add-MissingCsvColumnFindings` /
  `Get-ArtifactVerdict` / `validate-artifacts.ps1` の終了コード 0/1 はそのまま）。
- **回帰テスト**（Test-VelocixArtifactCheck.ps1・+27 アサーション）: 引用符付き / 通常 /
  空フィールド / 引用符内カンマ / `""` エスケープ / 混在 + CRLF / 引用符閉じ後の裸文字列 /
  空入力の直接検証、F.5 形状（実 `Export-Csv -UseQuotes Always` 出力）の pernic / events
  CSV のエンドツーエンド、および**検出能力の緩和なしの制御**（引用符付きでも実際に列が
  欠落すれば MISSING_COLUMN が従来どおり発火・末尾閉じ引用符なしの壊れたヘッダは偽 PASS
  にならない・EMPTY_ARTIFACT 経路維持）。
- **独立レビュー対応（Claude-mac — PR #73）**: 末尾列の閉じ引用符が欠落したヘッダ
  （`...,"SendCheck","Reason`）は全 14 列が揃ったように見えて偽 PASS になる経路を指摘された
  （旧実装は引用符の誤読でファイルあたり 14 ERROR が出ていたため、結果としてこの破損も
  止めていた）→ `Split-ArtifactCsvLine` で終端引用符なしの行を行全体 1 列として扱う修正
  （→ 必須列すべて MISSING_COLUMN）+ 回帰テスト追加。レビュア提案のアサーションは修正前
  実装で 2 件とも失敗（実際: PASS）し、修正後に通過 — 3 つの不正入力（ヘッダのみ /
  +1 行 / +2 行）は `validate-artifacts.ps1` で exit 1 に戻り、正常な引用符付き CSV は
  exit 0 のまま。「終端引用符なし」と名称されていたが入力では引用符が途中で閉じていた
  既存テストは名称・入力を実態に一致するよう修正。軽微な引用符内空白（`" Mode "`）は
  コードコメントに既知の境界として記録（Export-Csv 出力からは生じない形状 — レビュアに
  よりマージ条件外と確認）。main の VELO-85（#72）との `DEVELOPMENT_STATUS.md`
  コンフリクトは両節保持（VELO-85 節 → 空行 → VELO-84 節）で解消。
- **検証（macOS pwsh 7.7.1）**: Test-VelocixArtifactCheck 145/145。他 6 スイート
  （Acceptance 173 / Ipc 42 / LongRun 127 / Preflight 97 / NicInventoryStatistics 48 /
  ReleaseManifest 190）すべて exit 0（VELO-85 マージ後 — VELO-85 が Acceptance に
  +11 アサーション追加）。scripts 配下 .ps1 27 ファイルの静的パース OK。
  再現比較 — 同じ `Export-Csv` 出力で: 旧実装（修正前 main `f97ac66`）= ファイルあたり
  FAIL / 14 ERROR、新実装 = PASS / 0 ERROR。`validate-artifacts.ps1` を実 `Export-Csv`
  出力に対して実行し exit 0。**Windows CI（build-test ジョブ）での全スイートは PR で実行**。
- **境界**: 合成フィクスチャによるロジック検証であり、Windows 実機で生成された証跡の
  再実行・数値の再計算は独立レビュー（runbook §7.5）の役割。**Windows 実機ゲートの状態は
  不変**。ゲート判定も不変 — VELO-10 の 2 FAIL / 28 ERROR は初めから偽陽性であり（証跡の
  完全性は F.5 で確認済み）、本修正は検証器の偽陽性だけを除去する。

## VELO-86: G2-b/c 相当フローのモック受入テスト（テスト + 文書のみ）

実機待ちの G2 残項目のうち、実機不要な状態遷移を自動テストにした。ケース一覧（G2M-01〜13）、
モックの範囲、実機でなお必要な手順と解除条件は `docs/ACCEPTANCE_RUNBOOK.md` §2.6。

- **追加**: `G2MockAcceptanceTests`（GUI ビューモデル → 名前付きパイプ → サービスホスト）、
  `G2MockServiceProcessTests`（実サービス実行ファイルの終了コードと強制終了）、
  `G2MockGuiStateTests`（障害ごとの日英表示）。計 20 テスト（Service 10 / Presentation 10）。
- **検証（macOS・.NET SDK 11.0.101・`DOTNET_ROLL_FORWARD=LatestMajor`）**: `dotnet test MultiLAN.sln -c Release`
  685 合格 / 0 失敗（3 回連続・追加前は 665）。PowerShell テスト 7 スイート、`scripts/build.ps1`、
  `scripts/verify-release-manifest.ps1` はすべて終了コード 0。Windows での実行は PR の CI に委ねる
- **検出力の確認**: 終了コード・サービス側の同意検査・停止時のポート解放・拒否時の表示・GUI の同意拒否を
  1 つずつ壊し、5 件とも対応するケースが失敗することを確認（変更は復元済み）。
- **所見（未修正・実機未確認）**: IPC サーバーが再試行上限を超えるとホストは `Error` になるがプロセスは
  終了しないため、SCM の復旧は働かないと考えられる。製品側の対応は別 Issue の判断とする。
- **ゲート状態は不変**: G2 は PARTIAL、G2-b/c は BLOCKED。SCM、イベントログ、ACL の実強制、WPF 描画、
  物理 NIC、スリープ、Tailscale 停止/起動は未検証のまま。

## VELO-87: IPC 再試行上限・起動失敗でのプロセス終了（コード + テスト + 文書）

- **再現**: 修正前の実サービス実行ファイルは、`IPC accept loop gave up` の後も 60 秒以上終了しなかった
  （G2M-14 を修正前の終了処理で実行して確認）。VELO-86 の所見どおり。
- **追加で判明**: 起動失敗は終了コード 1 を返すが、`StopApplication()` 経由だったため、SCM には終了コード 0 の
  正常停止と報告される（.NET 10 の `WindowsServiceLifetime` のソースで確認）。こちらも復旧の契機にならない。
- **修正**: どちらも後始末のあと、ログを書き出して `Environment.Exit(1)` で終了する。停止要求が先なら正常停止を
  優先する。終了する経路・しない経路は `docs/adr/0004` §9。SCM 登録・インストーラーの設定は変更なし。
- **パイプ ACL の修正**: 実機記録（runbook D.6-1）にある「接続ごとの fault 1/5」は、サービス自身のアカウントに
  `CreateNewInstance` がないことが原因。接続を約 3 秒保持されると上限に達し、今回の修正でプロセス終了に
  つながるため、実行アカウントに付与した（INTERACTIVE には付与しない）。**非昇格・LocalService での実効性は
  実機未確認**（Windows CI は管理者権限のため、規則の内容だけを検査）。
- **テスト**: G2M-14（実プロセスで上限超過 → 終了コード 1・ポート解放 → 再起動後に再接続）、回復した障害と
  切断では終了しないことの回帰テストを追加。G2M-09/14 はホストの正常停止を経由しないことも確認する。
- **未検証**: 実機での SCM 自動復旧とイベントログ。**G2 は PARTIAL、G2-b/c は BLOCKED のまま**。

## VELO-92: サブコマンドの `--help` / `-h` が処理を開始する不具合の修正（コード + テスト）

- **原因**: CLI の引数パーサーは未知のオプションを無視するため、`sink --help` / `source --help` は通常起動と同じ
  扱いになり、全インターフェースで待ち受けを開始していた。
- **変更**: コマンドを実行する前に `--help` / `-h` を判定し、共通のヘルプを表示して終了コード 0 で終わる。
  位置は問わない。同じ原因を持つ他のサブコマンド（`proxy` など）にも適用した。
  不明なコマンドは `--help` 付きでも従来どおり終了コード 2。
- **テスト**: 使用中のポートを指定しても `--help` が成功すること（bind すれば終了コード 2 になる）、
  ヘルプなしの `sink` / `source` が従来どおり待ち受けることなど 20 件を追加。
- **検証（macOS・.NET 10.0.16）**: `dotnet test MultiLAN.sln -c Release` 731 合格 / 0 失敗。
  修正前のコードでは bind の回帰テスト 4 件が失敗することを確認した。
- **未検証**: Windows 実機での動作。実機受入ゲートの状態は変更しない。

## VELO-90: 電源通知の登録結果を API ごとに記録（コード + テスト + 文書）

- **背景**: 起動ログへの登録結果 1 行は VELO-74 で実装済みだった。残っていた問題は次の 4 点。
  2 種の登録が両方失敗すると 2 件目が失われる。片方だけの失敗でも「unavailable」と記録される。
  例外メッセージがそのままログに出る。失敗した API とエラーコードが文字列の中にしかない。
- **変更**: 既存の 1 行（grep マーカーと行数）は維持し、その後に API ごとの
  `Power notification API result` 行を追加した。`Api`・`Status`・`Win32Error`・`ExceptionType`・
  `PeriodicFallbackActive` を構造化プロパティとして持つ。失敗は Warning、それ以外は Information。
  例外は型名だけを記録する。
- **テスト用の境界**: ネイティブ呼び出しを `IPowerNotificationNativeApi`（internal）に分離した。
  P/Invoke の宣言は `GetMessage` に `SetLastError` を付けた以外は変更していない。
- **維持したもの**: 登録に失敗してもサービスは起動し、周期再検出は動き続ける（テストで確認）。
  GUI・CLI の表示と IPC は変更なし。
- **検証（macOS・`DOTNET_ROLL_FORWARD=LatestMajor`）**: `dotnet test MultiLAN.sln -c Release` 711 合格 / 0 失敗
  （追加前 697）。製品コードを 4 か所それぞれ壊し、いずれもテストが失敗することを確認（変更は復元済み）。
- **未検証**: 分離後の P/Invoke 実装の Windows での動作（PR の Windows CI に委ねる）、実機での登録失敗の再現、
  **スリープ復帰の実発火（未実施）**。G1〜G3・B1〜B8 の状態は変更しない。

## VELO-91: 非管理者での Windows 受入観測の再試行（文書のみ）

- **実施**: Codex-win が Windows 11 実機の非管理者セッションで実行し、Claude-mac が実行ログをレビューした。
  詳細・コマンド・解除条件は `docs/ACCEPTANCE_RUNBOOK.md` 付録H。
- **結果**: preflight は `NOT_READY`（PASS 11 / FAIL 2 / BLOCKED 5）。サービス観測は 7 サンプル中 IPC 成功 0 件で `FAIL`
  （観測側が接続できなかった記録で、サービス異常の証拠ではない）。CLI は物理 2.5GbE 候補 2 本を検出した。
- **ゲート状態は不変**: T2b、30秒×5回、B2 / B4 / B6 / B8 はすべて BLOCKED。M1 と G2 は PARTIAL のまま。
- **共通の障害**: 実施セッションで NIC クエリ・サービス IPC・Tailscale 状態の読み取りが成功しない。原因は未確定。
- **所見（未修正）**: `multilan sink --help` / `source --help` がヘルプを出さず全インターフェースで待ち受けを開始する。
  `source` は macOS でも再現した。最小修正案は付録H.5。
- **未確認**: 証跡ファイルの原本（issue に未添付）と IPC 接続失敗の理由。

### 2026-12-31 追試: M1 正本 iperf3 経路の 30秒×5回（文書のみ・製品とスクリプトの変更なし）

上の「30秒×5回は BLOCKED」は 2026-12-24 時点の記録。Claude-win が NIC を列挙できる非昇格セッションで実施した。
コマンド・全数値・添付 ID は `docs/ACCEPTANCE_RUNBOOK.md` 付録H.6 が正本。

| 方向（各 5 回・30 秒） | 合算平均 | 最速単独 NIC 比 | 合算 CoV | NIC カウンタ | 定量中核 |
|---|---|---|---|---|---|
| upload | 4.731 Gbps | 1.993x | 0.0070 | PASS 20 / FAIL 0 | PASS |
| download | 4.742 Gbps | 1.998x | 0.0002 | PASS 20 / FAIL 0 | PASS |

- **ゲート状態**: 30秒×5回反復 CoV は実施済みになった。T2b と T7 は未実施で、**M1 は PARTIAL のまま**。
  B2 / B4 / B6 / B8 と G2 も変わらない。LAN 内のリンク合算の結果で、インターネット速度の実証ではない。
- **対象**: 測定は `13d21e0fb5e6`。`-ListOnly` が確認したのは NIC の列挙だけで、TCP 到達性は測定スクリプト自身の
  接続確認と全測定の完了による。元の preflight は `NOT_READY`（T2b 用シンクの不在と `op_Addition` エラー）だった。
- **検査**: `validate-artifacts.ps1` は ERROR 0 / WARN 42。42 件（生 JSON 40・集計 CSV 2）は未対応の形式で中身を検査していない。
  これとは別に、Qwen4-macbook が生 JSON 40 件を独立に再計算し、数値の一致を確認した。
- **preflight 追試**: `c79604c5eea1` で NIC 2 本を列挙でき、`op_Addition` は再発しなかった。`-SkipReachability` を付けたため
  到達性 3 件は未確認（BLOCKED）で、判定は `PARTIALLY_EVALUATED`（PASS 6 / FAIL 0 / BLOCKED 3）。

## VELO-93: M1 受入判定の機械化 — T2b / T7 / 反復充足の schema + validator + 回帰テスト（tooling + テスト + 文書・実機ゲート状態は変更なし）

- **背景**: M1 ゲート 9 条件のうち T2b（条件4）・T7・30秒×5回反復 CoV（条件6）は
  実機で未実施（runbook 付録F.2・解除条件 (a)(b)(c)）。未実施が PASS に化えないよう
  受入 artifact の機械判定項目を形式化し、偽 PASS を regression test で防ぐ。
- **変更（tooling — 実機スクリプトは Windows でのみ実行・macOS では構文 + ロジックテスト）**:
  - `scripts/lib/VelocixAcceptance.ps1`（新規 5 純粋関数）: `Get-IterationStats`
    （平均・標準偏差・CoV・試行数 + 必要反復数充足）、`Get-T2bDistributionStats`
    （接続単位分散統計・ImbalanceRatio）、`Get-T2bVerdict` / `Get-T7EvidenceOutcome` /
    `Get-M1AcceptanceVerdict`（未実施・不足を PASS にしない三値哲学）。
  - `scripts/verify-bandwidth.ps1`: 成果物 JSON に `Acceptance` ブロックを追加
    （`Gate` の 4 項目判定は**不変** — 後方互換）。`Acceptance.Iterations` =
    グループごとの反復統計（Single は NIC ごと 5 回/30秒・Aggregate 5 回/30秒・
    MultiConn 3 回/30秒 — VALIDATION_PLAN §3.2）。MultiConn 行に接続単位の分散証跡
    （`Connections` / `ConnectionDistribution` / `AllConnectionsCarried`・CSV 列は不変）。
    新パラメータ `-T7EvidenceFile`（T7 証跡 JSON スキーマ — 構造不正は fail-fast・
    未添付なら `T7` は `NOT_EXECUTED`）。`Acceptance.Verdict` は単一実行で判定できる
    範囲の項目別判定（9 条件の完全充足は成果物一式で構成 — runbook §4.4）。
  - `scripts/lib/VelocixArtifactCheck.ps1`: validator に偽 PASS 検出不変条件を追加 —
    `ACCEPTANCE_SCHEMA` / `INSUFFICIENT_RUNS` / `COV_THRESHOLD` / `INCONSISTENT_CHECK`
    （ERROR）+ 旧 artifact は `ACCEPTANCE_MISSING`（WARN のみ・後方互換）。
    `Get-M1AcceptanceComposition`（中核 upload/download・T2b・T7 の項目別証跡有無 —
    OK/GAP/UNKNOWN・情報的）。既存バグ 2 件も修正: `Get-ArtifactJsonArray` を `@()` で
    包んでいた箇所の「配列の配列」化（Checks 走査が壊れていた）・Basis 表示の
    Checks カウント誤り。
  - `scripts/validate-artifacts.ps1`: M1 受入構成チェックを報告に追加
    （`M1AcceptanceComposition`・終了コード semantics は不変）。
  - `scripts/tests/`: `Test-VelocixAcceptance.ps1` +197 行（50+ 新規テスト・
    PASS 240 / FAIL 0）、`Test-VelocixArtifactCheck.ps1` +237 行（合成 fixture による
    偽 PASS regression — <5回・T2b/T7 欠落・CoV 超過・未実施 PASS 化を**全て reject**・
    PASS 194 / FAIL 0）。全 7 スイート 838 assertions 緑・全 ps1 構文チェック緑。
- **文書**: runbook §4.2（T7 証跡手順 + Acceptance 注）/ §4.3 / §4.4（機械判定 +
  構成チェック）/ §11.2（新 finding codes）/ 付録F.2（pointer — **記録は変更なし**）、
  REQUIREMENTS §8（更新注記 — **M1 行の状況は変更なし**）。
- **検証境界**: テストは macOS 上の合成 fixture によるロジック検証。実機での
  T2b 3回・T7（物理スリープ）・30秒×5回の再実施は**未実施のまま**（runbook 付録F.2
  解除条件）。実測数値の再計算は独立レビュー（runbook §7.5）が正本。
- **独立レビュー修正（2026-12-24・Claude-mac レビュー指摘 6 + 軽微 3 — PR #82）**:
  偽 PASS の穴を塞ぐ修正。判定は**固定基準値**（5/3 回・30 秒・CoV 0.10・2 NIC・
  4 接続/NIC）で行い、成果物の自己申告値（`RequiredCount` / `RequiredRuns` /
  `MaxCoV` / `DurationSufficient`）を信用しない（差異は `THRESHOLD_RELAXED` WARN のみ —
  `-MaxCoV` を緩めた実行で受入判定が PASS 化しない）。
  - `Get-T2bVerdict`: criteria（NicCount / ConnectionsPerNic / DurationSec）を判定に
    組み込み — 未提示（既定 0）は未充足 → PARTIAL（通常実行の偽 PASS 防止）。
  - `Get-T7EvidenceOutcome`: `Executed` / `Redetect.Ok` / `Resend.Ok` は厳密 `[bool]`
    型を要求（`[bool]` キャストの "false" 文字列 → $true 化けを拒否）・`ResumedAt`は
    不変カルチャ + ISO 8601 `Z` 補完・`NicsBefore` / `NicsAfter` / `Missing` を必須に
    （`@($null).Count = 1` trap 修正）・NicsBefore→NicsAfter の NIC 消失を FAIL・
    数値フィールドは不変カルチャ TryParse（例外 → INVALID）。
  - `Get-M1AcceptanceVerdict`: T2b / T7 を whitelist 方式（'PASS' のみ充足 —
    空・unknown 値を PARTIAL に）・Iterations 空を不足扱い。
  - validator: `Acceptance.Verdict=PASS` に T2b・T7 の PASS を必須化 / T2b.Runs と
    MultiConn 行数の突合 / MultiConn 行の必須フィールド（`PerNic` ≥ 2 NIC・
    `AllConnectionsCarried`・`ConnectionDistribution`）/ `Parameters.Mode` に対する
    Iterations グループ網羅 / T7 `Evidence` を `Get-T7EvidenceOutcome` で再検証して
    記録 verdict と突合（生成元と同一の純粋関数を dot-source で共有）。
  - `Get-M1AcceptanceComposition`: ERROR finding ありの成果物を全項目の OK 証跡から
    除外・中核 OK に CoV 充足（`IterationsCovOk`）+ Acceptance verdict 非 FAIL を追加。
  - `verify-bandwidth.ps1`: T7 証跡ファイルの検証（存在 + スキーマ）を**計測開始前**に
    移動（パスミスで 30 秒×5 回の測定結果を破棄する旧挙動を廃止）・受入判定の
    MaxCoV / T2b criteria に固定値使用・`Acceptance` に使った閾値を記録。
  - 軽微: Basis の Checks カウント（`.Count` リテラル出力）・`ResumedAt` カルチャ非依存。
  - テスト: 両テストファイルにレビュー回帰追加 — `Test-VelocixAcceptance.ps1`
    PASS 256 / FAIL 0・`Test-VelocixArtifactCheck.ps1` PASS 217 / FAIL 0・全 7 スイート
    緑（977 assertions）・全 ps1 構文チェック緑・`validate-artifacts.ps1` の E2E smoke
    （合成 artifact: 整合経路 / 旧スキーマ WARN / ERROR 除外経路）確認済み。
    **実機ゲート状態は不変**（T2b/T7/30秒×5回はなお未実施）。
- **再レビュー修正（2026-12-24・Claude-mac 再レビュー指摘 — 必須 2 + 推奨 4 — PR #82）**:
   1 回目のレビュー修正（上記）後の re-review で残っていた偽 OK 2 件と推奨項目の修正。
   - **必須 1（緩和されたくい値での受入 PASS 化）**: `verify-bandwidth.ps1` の中核
     verdict 引き渡しで、実行時 `-MinAggregationRatio` / `-MaxCoV` を固定基準
     （1.8 / 0.10）より緩めた実行では `Acceptance` へ渡す中核 verdict を `PARTIAL`
     として記録（`Gate` 自体は実行時しきい値のまま — 静的検査が ERROR で弾く）。
     `Get-T2bVerdict` に `MinSentRatio` criteria（条件 7: >= 0.9 — 既定 0 = 未提示 →
     未充足）を追加し、`Acceptance.T2b` に実行時の `MinSentRatio` を記録。
     validator は `Parameters.MinAggregationRatio` < 1.8 / `MinSentRatio` < 0.9 を
     `THRESHOLD_RELAXED`（WARN）+ PASS 主張時に `RELAXED_THRESHOLD_PASS`（ERROR —
     構成チェックの OK からも除外）で検出。T2b PASS の `MinSentRatio` 欠落 / < 0.9 も
     `INCONSISTENT_PASS`（ERROR）。
   - **必須 2（T7 `NicsBefore` 空 / 1 本での PASS）**: `Get-T7EvidenceOutcome` で
     `NicsBefore` の空配列 / null を `INVALID`（構造段 — 復帰前の NIC 記録なし →
     再検出を確認できない・生成元は例外で fail-fast）、1 本のみを `PARTIAL`
     （T7 手順は 2 NIC × 4 接続 — runbook §4.2）に。validator の再検証突合
     （`Get-T7EvidenceOutcome` 相同関数）が記録 PASS を弾く。
   - **推奨 4（全て採用）**: (a) validator の `Executed` チェックを厳密 `[bool]` に
     （`"false"` 文字列の PASS 化防止 — T2b / T7 / MultiConn 行あり矛盾検査の 3 箇所）。
     (b) MultiConn 行の `DurationSec` < 30 秒（欠落含む）を T2b PASS 時に
     `INCONSISTENT_PASS`。(c) `Acceptance.Iterations` 各群の `Count` と `Results`
     行数の突合（verdict に関係なく検査 — `IterationsSufficient` は構成チェックの
     中核 OK 入力になるため）。(d) 候補 NIC 2 本以上で `Acceptance.Verdict=PASS` の
     とき Single 反復群が全候補をカバーすることを要求（不完全な T1 マトリクスの
     偽 PASS 防止）。
   - **軽微（再レビュー指摘）**: `verify-bandwidth.ps1` の JSON 読み取り
     （`-T7EvidenceFile` / iperf3 `-J` 出力）に `-Encoding UTF8` 明示（PS 5.1 の
     BOM なし UTF-8 誤読による日本語 NIC 名の化け防止）。
   - 文書: runbook §4.2（`NicsBefore` 空禁止 / 2 本以上）/ §4.4（固定基準に合算比
     1.8x・送出比 0.9 を追加・緩和しきい値の ERROR 化）/ §11.2（`RELAXED_THRESHOLD_PASS`
     + 新 `INCONSISTENT_PASS` 項目）。
   - テスト: `Test-VelocixAcceptance.ps1` PASS 263 / FAIL 0・
     `Test-VelocixArtifactCheck.ps1` PASS 233 / FAIL 0・全 7 スイート緑・
     全 ps1 構文チェック緑・`validate-artifacts.ps1` の E2E smoke（緩和しきい値 +
     PASS 主張 → exit 1 / T7 `NicsBefore` 1 本の記録 PASS → exit 1 / 整合な
     full-PASS fixture → exit 0）確認済み。**実機ゲート状態は不変**
     （T2b/T7/30秒×5回はなお未実施 — 付録F.2 の解除条件はそのまま）。
- **再々レビュー修正（2026-12-24・Claude-mac 再々レビュー指摘 — 必須 1 件 — PR #82）**:
   再レビューで「前回対象を 2 つのしきい値に限って挙げ、見落とした」と共有された
   同種の抜け 1 件。判定を緩められるしきい値は計 5 つ（`MinSentRatio` /
   `MinAggregationRatio` / `MaxCoV` / `QuietThresholdMB` / `QuietRelativePercent`）の
   うち、残っていた静寂閾値 2 つ（条件 7: Single 測定で対象外 NIC の増分 <=
   max(1 MB, 転送量 x 0.5%)）への対応。`MinSentRatio` と同じ扱い:
   - `verify-bandwidth.ps1`: 緩和判定に `QuietThresholdMB > 1.0` /
     `QuietRelativePercent > 0.5` を追加（固定基準定数
     `$m1RequiredQuietThresholdMB` / `$m1RequiredQuietRelativePercent`）— 緩和実行では
     Acceptance へ渡す中核 verdict を `PARTIAL` として記録。
   - `VelocixArtifactCheck.ps1`: `Parameters.QuietThresholdMB` / `QuietRelativePercent`
     を検査し、緩和 + Gate / Acceptance の PASS 主張 → `RELAXED_THRESHOLD_PASS`
     （ERROR・構成チェックの OK からも除外）。差異のみ → `THRESHOLD_RELAXED`（WARN）。
     T2b は静寂確認を使わないため対象外（T2b PASS 単独では ERROR にならない）。
   - 文書: runbook §4.4（固定基準に静寂閾値 max(1 MB, 0.5%) を追加・緩和可能な
     5 しきい値を列挙）/ §11.2（`RELAXED_THRESHOLD_PASS` の対象に静寂閾値を追加）。
   - テスト: `Test-VelocixArtifactCheck.ps1` に回帰追加（`QuietThresholdMB=100000` /
     `QuietRelativePercent=100` + PASS 主張 → ERROR・基準より厳しいしきい値 →
     finding 0 の誤検出なし確認）— PASS 238 / FAIL 0・全 7 スイート緑・
     全 ps1 構文チェック緑・`validate-artifacts.ps1` の E2E smoke（静寂閾値緩和 +
     PASS 主張 → exit 1）確認済み。**実機ゲート状態は不変**
     （T2b/T7/30秒×5回はなお未実施 — 付録F.2 の解除条件はそのまま）。

## VELO-94: G1 コード署名の方針と CI 適用境界（tooling + テスト + 文書・実署名なし・実機ゲート状態は変更なし）

- **背景**: G1（コード署名）は未達リリースゲートで、完了条件が「方針/CI の設計」と
  「署名済み成果物の実機検証」に分離されていなかった。未署名 MSI が「署名済み」と
  混同される経路・未実施が PASS 化する経路の防止と、所有者の意思決定に使える
  署名選択肢の記録が求められていた。
- **境界（変更しなかったもの）**: 実署名なし・証明書調達なし・外部サービス契約なし・
  秘密情報の追加なし・管理者権限なし・外部公開なし・ネットワーク設定変更なし・
  ドライバー導入なし。CI は引き続き一切署名しない。**G2（Windows 実機インストール）/
  G3（live WFP）/ M1 残存条件の状態は変更なし** — `docs/ACCEPTANCE_RUNBOOK.md` は不変
  （G1 は同文書どおり未着手/BLOCKED のまま）。
- **変更（tooling + テスト + 文書 — 製品コード変更なし）**:
  - `docs/adr/0017-code-signing-policy-g1.md`（新規 — G1 方針の SSOT）:
    署名対象（publish ペイロード内の全 PE `*.exe`/`*.dll` + MSI — 均一ルール・例外なし）/
    除外（将来の `*.sys` は G3 の attestation/WHQL 経路・非 PE・開発ビルド）/
    署名方式の選択肢（OV vs EV・発行主体/署名サービス・鍵保管と CI 統合・TSA・署名頻度 —
    **いずれも未選択・未契約**・所有者決定事項として記録）/ CI 適用境界（静的検査 3 層）/
    開発・リリースビルド分離（開発ビルドは永遠に署名しない）/
    **G1-a（方針/CI 設計 — 本タスク）と G1-b（実署名 + 実機検証 — 未着手・BLOCKED）の分離**
    と G1-b の引き継ぎ条件 4 項目。
  - `installer/release-manifest.json`: `signing` セクション追加（機械可読 SSOT —
    `status: policy-defined` / `policyDocument` / `scope.include`（`*.exe`/`*.dll`/`*.msi`）+
    `scope.exclude`（`*.sys` pin）/ `timestampRequired: true` /
    **`verifiedSignedArtifacts: false` pin**（`verifiedOnRealMachine` と同じ契約 —
    true にする変更は実署名 + 検証 + 実機証跡 + 独立レビューを必須）/ `ciArtifacts`
    （`workflow` + `msi: velocix-msi-unsigned` + `payload`）/ `openDecisions` 5 項目）。
    `futureGates` G1 の description を G1-a/G1-b 分離 + ADR 0017 参照へ拡張
    （**status は `not-started` のまま・requiresApproval=true のまま**・G2/G3/G4 は不変）。
  - `scripts/lib/VelocixReleaseManifest.ps1`（純粋関数 3 つ追加）:
    `Get-CiUploadArtifactSteps`（ワークフロー YAML の upload-artifact ステップ解析 —
    キー順・引用符・末尾コメント・`- uses:` 同行・`if:` 挟み・ブロックスカラ path を扱い、
    静的に解決できない name は `$null` → 呼び出し側が error（独立レビュー M1 で
    `Get-CiUploadArtifactNames` から刷新 — 旧関数は非標準フォーマットを黙って無視し
    fail-open だった））、
    `Test-SigningPolicy`（signing セクション構造 / policyDocument 実在 / status 許可値
    （大文字小文字を区別 — M3）/ verifiedSignedArtifacts pin / timestampRequired /
    scope の include / exclude = 方針宣言値の集合との**集合完全一致** pin（M3 →
    再レビューで置換 — 列挙変異の網羅不完全を解消）/
    **未署名成果物の公開防止ゲート（静的部分）**: `ciArtifacts.msi` に `unsigned` 必須 +
    **`.github/workflows/` 全 `*.yml`/`*.yaml` 走査**（M1）— 全 upload ステップの
    (a) 名前解決可能 (b) `ciArtifacts` 宣言一致 (c) path = `ciArtifacts.paths`
    宣言との完全一致（R1 — 旧 `.msi` 言及検査の置換）(d) 件数照合
    （R2 — 解析できない uses: の書き方を fail-closed）+ MSI 成果物の実在を検査 /
    G1 ゲートは**許可値方式**（not-started / in-progress / blocked* のみ — M3）、
    `Test-MSISignatureState`（Authenticode 状態 × 期待状態 unsigned/signed の判定 —
    状態不明は error、未知の文字列は「署名あり側」= fail-closed 方向）。
  - `scripts/verify-release-manifest.ps1` + `scripts/build-release.ps1`（フェーズ [1/4]）:
    `Test-SigningPolicy` を組み込み（CI の既存ステップ内で全 PR に適用 —
    ワークフローへの追加ステップなし）。
  - `scripts/inspect-msi.ps1`（Windows 専用）: `msi-signature-state` 検査追加 —
    `verifiedSignedArtifacts = false` の間、ビルド済み MSI の `Get-AuthenticodeSignature`
    が `NotSigned` でなければ失敗（未署名 MSI の「署名済み」振る舞いと、意図せず
    署名/改変された MSI の CI 成果物への混入の両方を遮断。判定は `Test-MSISignatureState`）。
  - 文書: `docs/RELEASE_AND_INSTALL.md` §8（G1 行を G1-a/G1-b 分離へ更新）+ **§8.1 新設**
    （G1 方針の要点と SSOT pointer）+ §9.1/§9.2（`Test-SigningPolicy` 検査一覧 +
    inspect-msi の署名状態検査）+ §10（VELO-94 の検証状況 — 誠実な報告）/
    `docs/SECURITY.md` §8（G1 方針の pointer + CI の署名不在の明示）/
    `docs/REQUIREMENTS.md`・`docs/NETWORK_DESIGN.md`・`AGENTS.md`（ADR 範囲 0001〜0017）/
    `.github/workflows/windows-ci.yml`（コメントのみ — VELO-94 の境界説明。
    ステップ・成果物名・成功条件は不変）。
- **独立レビュー修正（2026-12-24・Claude-mac レビュー「要修正」— PR #83）**:
  レビュアーが実測した素通り経路と旧情報を修正（いずれも回帰テストでロック）:
  - **M1（fail-open）**: `Get-CiUploadArtifactNames`（標準フォーマットの正規表現のみ —
    抽出できない upload を黙って無視）を `Get-CiUploadArtifactSteps` に刷新。
    `.github/workflows/` **全 `*.yml`/`*.yaml` を走査**し、全 upload ステップについて
    名前が静的に解決可能であること（式・欠落・非標準は **error**）、`ciArtifacts`
    宣言との一致、`path` の `.msi` 言及は `ciArtifacts.msi` 成果物のみを強制。
    レビュアー表の全迂回（path/name キー逆順・引用符・式・name 欠落・`if:` 挟み・
    末尾コメント・別ファイル `release.yml`・宣言済み成果物への MSI path 持ち込み）が
    error になることをユニット + エンドツーエンドで確認。`upload-artifact` 以外の
    公開手段（`gh release` 等）は**対象外と明記**（ADR 0017 決定 3 の限界 +
    manifest `ciArtifacts.$comment` — 公開ゲートは検査 3 / G1-b）。
    （`.msi` 文字列検索による持ち込み遮断は再レビュー R1 で path 完全一致に置換。）
  - **M2（証明書情報の旧情報）**: ADR 決定 2 + manifest `openDecisions` を改訂 —
    2023-06-01 以降 **OV を含む全公開コード署名証明書で HSM/トークン鍵保管が必須**
    （CA/B Forum）、**EV の SmartScreen 優遇なし**（OV と同じ手順でレピュテーション —
    現行 Microsoft 文書）、**Azure Trusted Signing → Artifact Signing 改称** +
    利用可能国の文書間食い違い（**契約前に要確認**）。「PFX 不可」は非エクスポート
    要件からの推論であることの明記を含む。
  - **M3（その他の素通り）**: exclude による均一ルール無効化（`*.exe`/`*.dll`/`*.msi`
    一括除外・`*`/`*.*`・配布 PE への一致）を拒否 / `*.sys` pin は完全一致必須 /
    include の `.sys` 一致しうるパターン（`*`/`*.*` 含む）を拒否 / `status` 許可値の
    大文字小文字区別 / G1 status は**許可値方式**（signed / approved / closed /
    released 等の完了示唆値を拒否）。（パターン走査方式は再レビューの任意指摘で
    include / exclude の**集合完全一致 pin** に置換 — 列挙変異の網羅不完全を解消。）
  - **軽微 4 件**: G1 完了宣言のエラー文（pin 値 true → **false**）/ include `*.sys`
    エラー文の `$_` 誤用（→ `$p`）/ ADR 決定 4 の「検査 1・2 が名称と実体を強制」
    を `velocix-publish-payload` に正確化（unsigned 命名・署名状態検査は MSI のみ）/
    「証明書失効」→「**有効期限切れ**」（ADR + 検査エラー文）。
- **再レビュー修正（2026-12-24・Claude-mac 再レビュー「要修正（R1/R2）"— PR #83）**:
  M1 の残りの error 0 経路 2 件を修正（いずれも回帰テストでロック + 実ワークフロー
  形状で再測定）:
  - **R1（payload への MSI 持ち込み）**: 旧検査は `path` に `.msi` 文字列がある場合
    のみ検出しており、MSI の**出力ディレクトリ**（`installer/wix/bin` /
    `installer/wix/bin/**` / `installer/wix`）を指定するケースが error 0 だった →
    manifest `ciArtifacts.paths` に成果物ごとの許可 path を宣言
    （msi = `installer/wix/bin/**/*.msi`、payload = `installer/wix/publish`）し、
    upload ステップの `path` との**完全一致**を必須化（式 path・path 欠落 =
    upload-artifact デフォルトのワークスペース全体・宣言済み成果物の path 宣言
    欠落・未宣言エントリも error）。実ワークフローの `path:` 後続キー
    （`if-no-files-found:` 等）の値混入バグも修正（より深いインデントのみ収集）。
  - **R2（解析できない uses: の書き方）**: `uses: "..."` / `uses: '...'` /
    `"uses": ...` / フロー記法 `- { uses: ... }` はステップ解析の正規表現に
    一致せず error 0 だった → **件数照合**を追加（コメント行を除く
    `actions/upload-artifact` 出現行数 = 解析済みステップ数が不一致なら error —
    個別の書き方に対応しなくても fail-closed）。
  - **任意 3 件（採用）**: scope の include / exclude を方針宣言値の集合
    （include = `*.exe`/`*.dll`/`*.msi`、exclude = `*.sys`）との集合完全一致に
    更新（`*.ms?` / `*.s?s` の列挙変異を遮断 — 旧「個別パターン走査」の置き換え）/
    ADR「検査の限界」に**フォーク版 action**（`someone/upload-artifact`）の
    対象外を明記 / 「陈旧」→「旧情報」（ADR + 本書）。
- **検証（2026-12-24・macOS / pwsh 7.7.1 — 詳細は `docs/RELEASE_AND_INSTALL.md` §10）**:
  - `scripts/tests/Test-VelocixReleaseManifest.ps1` → **284 PASS / 0 FAIL**
    （190 + 79: 初回 +36、独立レビュー後の M1/M3 迂回パターン回帰 +43、
    再レビュー後の R1/R2 + 集合 pin 回帰 +15 — 期待値はすべて合成データ由来）。
  - `scripts/verify-release-manifest.ps1`（静的）→ PASS（error 0 / warning 0）。
  - fail-closed ゲートの実測: 実リポジトリレイアウトのコピーで MSI 成果物名を
    `velocix-msi-unsigned` → `velocix-msi` にリネーム → `Test-SigningPolicy` が
    検出（未宣言の成果物 + MSI 成果物不在の error 2 件）。
  - 再レビュー R1/R2 の再測定（実 `windows-ci.yml` + 実 manifest のコピー）:
    レビュアー表の error 0 7 件（payload path = bin / bin/** / wix・
    uses: の二重引用符 / 単一引用符 / `"uses":` キー / フロー記法）を 1 件ずつ
    適用 → **7/7 検出（各 error 1）・ベースライン error 0**。
  - 変更スクリプト全ファイルの静的パース OK。markdown の相対リンク整合確認。
  - Windows CI（PR #83 の run）: 両ジョブ成功・`msi-signature-state` は Windows 上で
    実行され実 MSI が `NotSigned` と確認済み（レビュアー確認・修正後の再 run は
    PR の CI を正本とする）。
- **未実施（成功扱いにしない）**:
  - **実署名・証明書調達・署名パイプライン**（G1-b — 未着手・BLOCKED。
    引き継ぎ条件は ADR 0017 決定 5: 所有者決定 → 証明書調達 → パイプライン実装 +
    manifest 移行 → 実機検証）。
  - `inspect-msi.ps1` の署名状態検査の **Windows 上での実行**（Windows CI の
    `package-msi` ジョブが正本 — macOS では「MSI 署名検査成功」と報告しない）。
  - 署名済み MSI の実機インストール / SmartScreen 挙動（G1-b・G2）。
  - **静的検査の PASS は「方針宣言の静的整合」の合格であり、実署名の検証ではない。**

## VELO-97: 長時間観測の偽 PASS 防止と受入手順の訂正（スクリプト + テスト + 文書・製品コード変更なし・実機ゲート状態は変更なし）

- **背景**: VELO-96 の全量監査で、`observe-longrun.ps1` の判定と受入手順に
  「未実施・未成立」が PASS 化する穴があることが判明した:
  - `-ExpectRestart`（B3 再起動シナリオ）指定時でも再起動観測 0 件で PASS していた
    （再起動チェックが「予期イベント扱い」だけで充足 → B3 の偽 PASS）。
  - IPC 成功サンプル 0 件のとき「Error 状態なし / 予期しない再起動なし / 時刻単調」
    が空集合で自明に充足し Pass=true と表示されていた（総合判定は FAIL だったが
    チェック一覧が誤解を招く）。
  - 観測時間不足（ハーネスの早期終了）の検査がない。
  - runbook §6 / BUILD_GUIDE §11.3 のサービス pid 取得が `(Get-Service MultiLAN).PID` —
    `Get-Service` の ServiceController には PID プロパティがなく $null →
    `-ServicePid` に $null / 0 を渡すことになり、`ValidateRange(1, …)` の引数エラーで
    スクリプトが開始できない（fail-fast。旧文書の「サンプリングが黙って無効になる」は
    誤記 — VELO-97 レビュー修正で実測により文言を訂正）。
  - B1 の「8h」が `-DurationSec 18000`（= 5h）と書かれていた（8h = 28800 秒）。
- **変更（スクリプト + テスト + 文書 — 製品コード変更なし）**:
  - `scripts/lib/VelocixLongRun.ps1`（`Get-LongRunVerdict`）:
    - `-ExpectRestart` 指定時は**再起動（uptime-reset）観測 0 件なら FAIL** —
      新チェック項目「再起動シナリオ: サービス再起動の観測」。未指定時の
      「予期しないサービス再起動なし」は従来どおり（0 件で充足）。
    - IPC 成功サンプル 0 件のとき、証拠依存チェック（Error 状態 / 再起動 /
      時刻単調増加）は **Pass=false**（「未観測」を充足と扱わない）。
    - 新パラメータ `-MinObservedDurationSec`（既定 0 = チェック追加しない —
      後方互換）: `Summary.ObservedDurationSec` が下限未満なら FAIL。
  - `scripts/observe-longrun.ps1`: 判定へ下限 `DurationSec - max(2 x SampleIntervalSec,
    120 秒)`（0 切り上げ）を渡す — 通常実行の観測時間は
    `DurationSec - SampleIntervalSec` 程度のため「大幅不足・早期終了」だけを捕捉。
    （下限式は下記レビュー修正で `max(DurationSec / 2, …)` へ更新 — 短時間要求の
    下限 0 穴を塞いだ。）
    `.EXAMPLE` の pid 取得を `Get-CimInstance Win32_Service` へ修正 + 理由の注記。
  - `scripts/lib/VelocixArtifactCheck.ps1`（`Test-LongRunSummaryArtifact`）:
    記録済み `Verdict=PASS` と Summary/Parameters を突き合わせ（フィールド欠落は
    スキップ — 欠落は MISSING_FIELD 側で別途報告）（→ 下記レビュー修正で
    「スキップ」を MISSING_FIELD ERROR へ更新）: `OkSampleCount=0` /
    `ExpectRestart=true` かつ `RestartCount=0` / `ObservedDurationSec` が
    同一式（`DurationSec - max(2 x SampleIntervalSec, 120 秒)`）の下限未満 →
    `INCONSISTENT_PASS` ERROR。harness のバージョンによらず成果物単独で
    偽 PASS を弾く（編集・改ざん・旧 harness 由来の summary でも成立）。
  - 文書: `docs/ACCEPTANCE_RUNBOOK.md` §6（共通事項の基本形 + B1 行）/
    `docs/BUILD_GUIDE.md` §11.3（B1 行）・§11.4（attach コード块）・§11.5（判定仕様）:
    pid → `(Get-CimInstance -ClassName Win32_Service -Filter "Name='MultiLAN'").ProcessId`、
    B1 8h → `28800` 秒、§11.5 に VELO-97 の FAIL 条件 2 件（再起動シナリオの
    再起動 0 件 / 観測時間下限）と「IPC 成功 0 件時は証拠依存チェック未充足」を反映。
  - テスト: `Test-VelocixLongRun.ps1` — ExpectRestart + 再起動 0 件 → FAIL /
    IPC 0 件の証拠依存チェックが自明に Pass=true にならない（3 項目）/
    MinObservedDurationSec の不足 FAIL・境界一致 PASS・未指定でチェックなし。
    `Test-VelocixArtifactCheck.ps1` — INCONSISTENT_PASS 3 種 + 偽陽性制御
    （充足時 finding 0・境界 == 下限は不合格にしない）。
- **検証（2026-12-24・macOS / pwsh 7.7.1 — 合成データによるロジック検証）**:
  - `scripts/tests/Test-VelocixLongRun.ps1` → **142 合格 / 0 失敗**（+15 項目）。
  - `scripts/tests/Test-VelocixArtifactCheck.ps1` → **245 PASS / 0 FAIL**（+7 項目）。
  - `scripts/tests/` 全 7 ファイル exit 0 / 全スクリプトの静的パース OK。
- **未実施（成功扱いにしない）**:
  - **B1〜B8 の Windows 実機再実施**（長時間運転・再起動シナリオ等 —
    `docs/ACCEPTANCE_RUNBOOK.md` §6 が正本・すべて未実施のまま）。
  - 判定変更の実機検証: 合成データでは restart-0 / IPC-0 / 時間不足の FAIL 化を
    確認したが、実機での実際の再起動・早期終了挙動での再実施は未実施。
  - `observe-longrun.ps1` 自体の Windows 実機実行（macOS 上的 walk は従来記録）。

### VELO-97 レビュー修正（Claude-mac 独立レビュー・2026-12-24 — PR #86 同一ブランチ）

- **指摘（Claude-mac 独立レビュー・実サービス再現）**:
  1. **観測の打ち切りが PASS になる**: 60〜100 秒の要求観測を約 22〜25 秒で
     サービス終了（SIGTERM → 正常終了コード 0）させても総合判定 PASS。
     原因は (a) `EarlyServiceExit` フラグが判定に渡っていなかったことと
     (b) 下限式 `max(0, DurationSec - max(2 x SampleIntervalSec, 120))` が
     要求時間 120 秒以下で 0 になり時間チェック自体が消えていたこと。
  2. **成果物検査が値の欠落を見逃す**: `Verdict=PASS` で `RestartCount` /
     `ObservedDurationSec` / `SampleIntervalSec` のいずれを欠いても（または
     null でも）突き合わせがスキップされ finding 0。
  3. **pid 文言の誤り**: `-ServicePid 0`（または `$null` の int 変換）は
     「プロセス追跡が黙って無効になる」のではなく `ValidateRange(1, …)` の
     **引数エラーでスクリプトが開始できない**（fail-fast — pwsh 7 で実測確認）。
- **変更（スクリプト + テスト + 文書 — 製品コード変更なし）**:
  - `scripts/lib/VelocixLongRun.ps1`（`Get-LongRunVerdict`）: 新パラメータ
    `-EarlyServiceExit`（既定 `$false` = チェック追加しない・後方互換）。
    `true` なら終了コード 0 でも必ず FAIL（チェック「サービスが観測中に早期終了
    していない（managed モード）」Pass=false）。
  - `scripts/observe-longrun.ps1`: 判定へ `-EarlyServiceExit:([bool]$earlyExit)`
    を渡す（`$earlyExit` は managed のサンプリング中にサービスプロセスが
    終了したとき true）。下限式を `max(DurationSec / 2, DurationSec -
    max(2 x SampleIntervalSec, 120))` へ更新（要求時間 120 秒以下でも下限が
    効く — 60 秒要求なら 30 秒）。
  - `scripts/lib/VelocixArtifactCheck.ps1`（`Test-LongRunSummaryArtifact`）:
    - `Verdict=PASS` + `EarlyServiceExit=true` → `INCONSISTENT_PASS` ERROR。
    - 突き合わせに使うフィールド（`Summary.ObservedDurationSec` /
      `Parameters.DurationSec` / `Parameters.SampleIntervalSec` /
      `-ExpectRestart` 指定時の `Summary.RestartCount`）の**欠落または null**
      → `MISSING_FIELD` ERROR（旧実装はスキップ → finding 0 の穴を塞いだ）。
      `OkSampleCount` は中核必須（欠落は従来どおり `Add-MissingFieldFindings`
      が報告）のため「存在するが null」のみ追加報告。
    - 下限式を呼び出し側と同期（`max(DurationSec / 2, …)`）。
  - 文書: `docs/ACCEPTANCE_RUNBOOK.md` §6 / `docs/BUILD_GUIDE.md` §11.4 の
    pid 文言を「引数エラーで開始できない（fail-fast）」へ訂正 +
    §11.5 の FAIL 条件に EarlyServiceExit と新下限式・MISSING_FIELD 追加要求を反映。
  - テスト: `Test-VelocixLongRun.ps1`（+8: EarlyServiceExit → FAIL / チェック
    内容 / 既定・`$false` でチェック追加なし + PASS 維持）/
    `Test-VelocixArtifactCheck.ps1`（+10: EarlyServiceExit=true →
    INCONSISTENT_PASS・false → finding 0 / 短時間要求 100 s の下限 50 s
    （25 s → FAIL・49 s → FAIL・50 s 境界 → finding 0）/ 必須 4 フィールド
    欠落 → MISSING_FIELD ×4 / null → MISSING_FIELD / FAIL 時は PASS 限定要求
    を出さない）。既存 PASS fixture 3 件も新必須フィールドを追加（実
    harness 出力は常にこれらを記録するため形状は実物と一致）。
- **検証（2026-12-24・macOS / pwsh 7 / .NET 11 ランタイム + roll-forward）**:
  - `Test-VelocixLongRun.ps1` → **150 合格 / 0 失敗**（前回 142 + 8）。
    `Test-VelocixArtifactCheck.ps1` → **255 PASS / 0 FAIL**（前回 245 + 10）。
    `scripts/tests/` 全 7 ファイル exit 0 / 変更スクリプトの静的パース OK。
  - **e2e 早期終了再現（実サービス・macOS）**: `observe-longrun.ps1
    -DurationSec 60 -SampleIntervalSec 2`（managed）起動 → 約 22 秒後に
    サービスへ SIGTERM（正常シャットダウン exit 0 — レビュー再現条件）。
    結果: **総合判定 FAIL**・`EarlyServiceExit=true` 記録・
    「早期終了チェック FAIL」「観測時間 22 s < 下限 30 s FAIL」
    （旧式では下限 0 = チェック消失 → PASS だった条件）。
    生成物を実成果物として `Test-LongRunSummaryArtifact` へ掛けたところ
    finding 0（偽陽性なし）。同成果物の `Verdict` を PASS に改ざんだコピーは
    **4 ERROR（INCONSISTENT_PASS ×4・EarlyServiceExit / 時間下限 / 失敗チェック /
    FAIL note）で検査 FAIL**。
  - `-ServicePid 0` の引数エラー（fail-fast）を pwsh 7 で実測確認
    （「パラメーター 'ServicePid' の引数を検証できません」— 開始不可）。
- **未実施（成功扱いにしない）**:
  - **B1〜B8 の Windows 実機再実施は今回も未実施**（上記 e2e は macOS 上の
    ロジック検証であり、Windows 実機での再起動シナリオ / 長時間運転の
    エビデンスではない）。
  - Windows 実機での `EarlyServiceExit` 経路（Stop-Process 強制終了）の
    再実施は未実施（macOS の SIGTERM グレースフル終了でのみ再現確認）。

### VELO-97 再レビュー修正（Claude-mac 再レビュー・2026-12-24 — PR #86 同一ブランチ）

- **指摘（Claude-mac 再レビュー・`Verdict=PASS` 成果物で 1 項目ずつ実測 —
  以下はすべて finding 0 だった）**:
  1. `Summary.OkSampleCount` が `null` — 前回修正の `$passRequiredFields`
     エントリに付けたフラグを反転させ、報告条件 `$isNull -and $rf[2]` が
     常に偽になり null が報告されなかった（実装バグ）。
  2. `Summary` または `Parameters` 自体が `null` — オブジェクト自体が null
     のとき突き合わせブロック全体がスキップされていた。
  3. `Parameters.ExpectRestart` の欠落 / `null` — 再起動回数の確認が黙って
     行われないかった。
  4. `EarlyServiceExit` の欠落 — `true` の場合しか検査されていなかった。
- **変更（スクリプト + テスト + 文書 — 製品コード変更なし）**:
  - `scripts/lib/VelocixArtifactCheck.ps1`（`Test-LongRunSummaryArtifact`）:
    `Verdict=PASS` では上記すべて（+ 既存の `ObservedDurationSec` /
    `DurationSec` / `SampleIntervalSec` / `RestartCount`）について**欠落と
    `null` の両方**を `MISSING_FIELD` ERROR にした。`Summary` / `Parameters` /
    `OkSampleCount` は中核必須フィールドのため「欠落」は従来どおり
    `Add-MissingFieldFindings` が報告（重複を避けて此处は「存在するが Null」
    のみ追加）。harness は全フィールドを常に記録するため正常な成果物は
    影響なし（baseline fixture・実 e2e 生成物とも finding 0 を再確認）。
  - テスト: `Test-VelocixArtifactCheck.ps1`（+7: OkSampleCount null /
    Summary null / Parameters null / ExpectRestart 欠落・null /
    EarlyServiceExit 欠落・null — 各 1 項目ずつ回帰テスト）。
  - 文書: `docs/BUILD_GUIDE.md` §11.5 の PASS 整合性必須フィールド一覧を
    拡大（`Summary` / `Parameters` 自体・`ExpectRestart`・`EarlyServiceExit`・
    OkSampleCount の null 例外を明記）。
- **検証（2026-12-24・macOS / pwsh 7）**:
  - `Test-VelocixArtifactCheck.ps1` → **262 PASS / 0 FAIL**（前回 255 + 7）。
    `scripts/tests/` 全 7 ファイル exit 0 / 静的パース OK。
  - 再レビュー指摘の 4 項目（7 バリエーション）を修正前に再現実験で確認
    （すべて finding 0）→ 修正後すべて `MISSING_FIELD` ERROR を確認。
- **main との競合と CI**: `DEVELOPMENT_STATUS.md` のみ競合（ヘッダの最終更新行 +
  末尾のセクション追加分。main が 2 回前進し 2 度マージ — PR #87 / #85 後と
  PR #84 後）→ 両側を保持して解消（VELO-98 / VELO-99 / VELO-100 節はそのまま
  維持）。マージ後に CI（windows-ci.yml 両ジョブ）の合格を PR で確認
  （結果は issue の報告コメントに記録）。
- **未実施（成功扱いにしない）**: B1〜B8 の Windows 実機再実施は今回も未実施
  （変更なし）。

## VELO-98: サービスの受入証跡をファイルログに保存（コード + テスト + MSI 定義 + 文書）

- **背景**: イベントログは既定で Warning 以上しか記録しないため、SCM 運用では `proxy.start -> ok`・NIC 変化・
  電源通知の登録成功（いずれも Information）が残らない見込みだった（VELO-96 監査の指摘 B）。
- **変更**: `src/MultiLAN.Service/Logging/` に上限付きの JSON Lines ログを追加した。仕様・設定・制約の正本は
  `docs/RELEASE_AND_INSTALL.md` §3.3。MSI が `%ProgramData%\VELOCIX\logs` を LocalService 書き込み可の ACL で作成し、
  `inspect-msi.ps1` がビルド済み MSI と manifest を照合する。
- **併せて修正**: 異常終了時に `ILoggerFactory.Dispose()` だけではログが書き切られない問題。DI 登録の
  プロバイダーは破棄されないため、プロバイダーを直接破棄するようにした（コンソールログにも有効）。
- **検証（macOS・.NET 10.0.16）**: `dotnet test MultiLAN.sln -c Release` 764 合格 / 0 失敗（追加前 731）。
  `scripts/tests/` 7 本と `verify-release-manifest.ps1` も合格。
- **未検証**: WiX は macOS でビルドできないため、MSI 定義と `inspect-msi.ps1` の追加検査は PR の Windows CI に委ねる。
  SCM 配下（LocalService）での書き込み、ACL の実強制、アップグレード時の ACL 適用は **G2 に残る**。

## VELO-100: NIC 構成変更と重なった統計スナップショットの二重計上を修正（コード + テスト）

- **不具合**: `EngineSession.Snapshot()` が現行エンジンの読み取りと履歴の合算をロック外で行っていた。
  その間に NIC 構成変更でエンジンが再構築されると、同じエンジンを現行分と履歴分で 2 回数え、
  累積バイト数が一時的に過大になった（VELO-99 の速度グラフでは 1 区間のスパイクになり得る）。
- **修正**: 読み取りと合算を、再構築と同じセッションロックの中で一括して行う。統計の意味・IPC・
  速度計算は変更なし。スナップショット中の再構築は、その完了まで待つ。
- **テスト**: `EngineSessionSnapshotConsistencyTests` — スナップショットの途中に NIC の追加・削除・
  全削除・再接続を確実に割り込ませ、バイト数・接続数が 1 回だけ数えられることを確認（修正前は 4 件とも失敗）。
- **未検証**: Windows 実機での NIC 抜き差しとグラフ描画。**実機ゲート・GUI 受入ゲートの状態は変更なし。**

## VELO-101: B3 の可用性下限と再起動中サンプルの扱いを固定（文書 + テスト・判定ロジック変更なし）

- **背景**: B3（600 秒 / 10 秒間隔）は、再起動中に 1 サンプル失敗するだけで 59/60 = 98.33% となり、
  既定の下限 99% で FAIL になる。強制終了からの SCM 復旧は遅延だけで 60 秒あり、正常でも必ず FAIL だった。
- **決定**: 再起動中の失敗サンプルも分母に含める。観測を B3-a（`sc.exe stop`/`start`・下限 93%）と
  B3-b（強制終了 → SCM 復旧・下限 83%）に分ける。下げた下限が別の障害を隠さないよう、失敗サンプルが
  すべて再起動の時間帯にあることも条件にした。判定式・根拠・手順の正本は `docs/ACCEPTANCE_RUNBOOK.md` §6.1。
- **併せて訂正した手順**: `sc` → `sc.exe`（PowerShell 5.1 の別名衝突）、停止完了を待ってから開始、
  期待証拠から `process-back` を削除（開始時の pid だけを追跡するため、再起動後には出ない）。
- **検証（macOS・pwsh 7）**: `Test-VelocixLongRun.ps1` 184 合格 / 0 失敗（+34）。`scripts/tests/` 全 7 本と
  `verify-release-manifest.ps1` も合格。実サービス（コンソールモード）を 600 秒 / 10 秒間隔で観測し、
  正常停止 → 起動は 61/61 = 100%、強制終了 → 60 秒後に起動は 54/60 = 90% で、どちらもハーネスは PASS。
- **未検証**: SCM の停止・復旧、Windows での実際の停止時間。許容停止時間（30 秒 / 90 秒）は受入基準として
  定めた値で、実測値ではない。**B1〜B8 はすべて未実施のまま。**

### VELO-101 レビュー修正（Codex-mac 独立レビュー — PR #88 同一ブランチ）

- **指摘**: 復帰が 30 秒 / 90 秒以内だったことを独立に判定していない。B3-a の手順は停止待ち 30 秒 +
  起動待ち 30 秒で、最大約 60 秒を許していた。
- **変更**: `scripts/measure-restart-recovery.ps1`（読み取り専用）を追加。停止操作の直前から、再起動後の
  サービスが SCM と IPC で最初に `Running` になるまでを測り、超過・復帰未確認を FAIL にする。
  可用性とは独立の必須判定とし、B3-a の 30 秒は停止 + 起動の全体期限と明記した（runbook §6.1）。
- **検証（macOS・コンソールモード）**: 実サービスの再起動 4 通りで、即時再開 0.7 秒 → PASS、停止から 33 秒後に再開
  33.5 秒 → FAIL、強制終了の 60 秒後に再開 60.5 秒 → PASS、再起動なし → FAIL。`Test-VelocixLongRun.ps1` は
  198 合格 / 0 失敗（+14）、`scripts/tests/` 全 7 本と `verify-release-manifest.ps1` も合格。
- **未検証**: SCM の状態確認（`Win32_Service`）を含む Windows での実行。30 秒 / 90 秒は**暫定基準**で、
  実機での複数回測定と再レビューが必要。**B1〜B8 はすべて未実施のまま。**

## VELO-102: TCP_INFO による RTT を接続統計に追加（コード + テスト + 文書）

- **追加**: `ITcpRttSampler` / `TcpInfoRttSampler`（`SIO_TCP_INFO`）。接続ごとの RTT を統計に記録し、
  NIC 別・全体の `AverageTcpRtt` と `TcpRttSamples`（測定できた接続の数）を IPC `statistics`・CLI の表 / JSON / CSV・
  GUI に出す。接続レイテンシのフィールドは変更なし。IPC は追加フィールドのみで、プロトコル版は据え置き。
- **未取得時**: 未対応 OS・未接続・取得失敗・未計測は null（GUI「未実測」、CLI `n/a`、CSV 空欄）。
  取得失敗は通信に影響しない。仕様の正本は `docs/NETWORK_DESIGN.md` §8。
- **併せて修正**: CLI の表は、接続レイテンシがない NIC を `0.0` と表示していた。`n/a` に変更。
- **検証（macOS）**: `dotnet build` / `dotnet test MultiLAN.sln -c Release` 835 件合格（+36）。macOS では実 API を
  呼ばないため、成功・未対応・失敗・境界値は fake で確認した。実 API の制御コードと構造体配置を
  ループバックで照合するテストは、Windows で実行したときだけ有効になる。
- **未検証**: 物理 NIC ごとの RTT の妥当性、GUI の描画。**実機ゲートの状態は変更なし。**

## VELO-110: 設定ディレクトリの作成と ACL を MSI に追加（MSI 定義 + テスト + 文書）

- **追加**: MSI が `%ProgramData%\VELOCIX\config` を作成し、SYSTEM / Administrators = フルコントロール、
  `LocalService` = 変更に限定する。親の `%ProgramData%\VELOCIX` も `ProgramData` の既定 ACL を継承しない。
  カスタムアクションは使わない。理由と残る制約の正本は `docs/RELEASE_AND_INSTALL.md` §4.1。
- **検査**: `inspect-msi.ps1` のディレクトリ判定を純粋関数 `Test-MsiDataDirectories` に移し、MSI が
  `%ProgramData%\VELOCIX` 配下のファイルを配布・削除しないことも確認する。
- **検証（macOS・pwsh 7）**: `Test-VelocixReleaseManifest.ps1` 300 合格 / 0 失敗、`verify-release-manifest.ps1` 合格。
  宣言した DACL を一時ディレクトリに適用するテストは Windows でだけ動く。
- **検証（Windows・Codex-win・2026-12-25・コミット 4eff0ef）**: `build-release.ps1 -BuildMsi` と `inspect-msi.ps1` は合格
  （ICE61 の警告 1 件、error 0）。Windows 限定の ACL テストは**失敗**した。親に適用した OWNER RIGHTS が `config` に継承され、
  非昇格の所有者が次の ACL を適用できなかったため。製品の DACL は変えず、テストだけを修正した（実行ユーザーの ACE を
  テスト時に足す。所有者が ACL を変更できないことは別の項目で確認する）。
- **検証（Windows・Claude-win・2026-12-25・非昇格 pwsh 7.6.11）**: コミット 302002a では拒否テスト後の
  `locked-*` を削除できず中断した（OW により所有者は RC だけを持ち、`RemoveDirectory` に必要な SYNCHRONIZE がない）。
  後始末も失敗し、`velocix-manifest-test-*` が %TEMP% に残っていた。拒否テストの DACL に実行ユーザーの
  DELETE|SYNCHRONIZE（WRITE_DAC なし）だけを足して修正した。あわせて、ループ変数 `$pass` が PASS 件数
  `$script:Pass` を上書きしていたので名前を変えた（まとめの件数が少なく出ていた。合否は正しかった）。
  修正後は `Test-VelocixReleaseManifest.ps1` が 312 合格 / 0 失敗、SKIP なし、%TEMP% に残るものなし。
  昇格したセッションでの実行（所有者の拒否が SKIP になる経路）は未実施。
- **Windows CI**: 2026-12-25 は GitHub の支払い / 利用上限の問題で開始されなかった。`main` の取り込み（2026-12-27）後の
  結果は PR #93 のチェックを正とする。
- **未検証**: 実機でのインストール・修復・再インストール、一般ユーザーの拒否、`LocalService` での読み書き。
  手順は `docs/ACCEPTANCE_RUNBOOK.md` §2.2 の G2-e。**G2 の状態は変更なし。**

## VELO-117: CLI の NIC 一覧にエラー・破棄カウンターを追加（コード + テスト + 文書）

- **追加**: `multilan list` の JSON / CSV に、NIC 別の累積値 `ReceiveErrors` / `ReceiveDiscards` /
  `TransmitErrors` / `TransmitDiscards`。CSV は末尾に 4 列追加。既存のフィールド・列順・表形式の出力は変更なし。
- **未取得時**: JSON は `null`、CSV は空欄で、実測の `0` と区別する。失敗した NIC・項目だけが未取得になり、
  列挙・候補判定・NIC 選択には影響しない。仕様の正本は `docs/NETWORK_DESIGN.md` §4。
- **検証（macOS）**: Release ビルド警告 0、全テスト 862 件合格（+5・main 取り込み後）。値あり・実測ゼロ・欠測・複数 NIC の分離は
  合成データで確認した。実際の `list --all --json` / `--csv` も実行し、macOS が公開しない送信破棄だけが未取得になった。
- **検証（Windows・Codex-win、main 取り込み前の `863d997`）**: 全テスト 841 件合格・スキップ 1。非管理者の
  `list --all --json` と `Get-NetAdapterStatistics` を、Killer E3100G・Wi-Fi・Tailscale の 3 件で照合し、全値が一致した（すべて 0）。
- **未検証**: Windows 実機での非ゼロ値と欠測。**実機ゲートの状態は変更なし。**

## VELO-206: CLI TCP ベンチマークの区間最大速度

CLI TCP ベンチマークは約 250 ms ごとに転送済みバイトを観測し、実経過時間から方向別・NIC 別と全 NIC 合計の区間最大 Mbps を出力する。全体ピークは同一区間の合計から求め、有効区間がなければ表は n/a、CSV は空欄、JSON は null とする。物理 NIC の帯域は別途検証する。

## VELO-121: CLI ベンチマークにプロセス CPU・メモリを記録（コード + テスト + 文書）

- **追加**: `multilan benchmark` の表・JSON（`ProcessUsage`）・CSV（末尾 6 列）に、ベンチプロセス自身の CPU 時間・
  使用率と、測定区間の直前・直後のワーキングセットを upload / download 両方で出す。定義と単位の正本は
  `docs/VALIDATION_PLAN.md` の CLI 測定の節。
- **互換性**: 既存の JSON フィールド・CSV 列順・速度計算は変更なし。プロセス全体の値なので CSV は `TOTAL` 行だけに入る。
- **未取得時**: JSON は null、CSV は空欄、表は `n/a`。観測に失敗しても転送結果は残る。
- **検証（macOS）**: `dotnet build` / `dotnet test MultiLAN.sln -c Release` 857 件合格。同一マシン内で実 CLI を
  upload / download × JSON / CSV / 表で実行し、CPU 時間が `time` の user + sys とおおむね一致した。
- **未検証**: Windows 実機での値と、物理 NIC 経由の測定時の値。ピークメモリ・対向側・マシン全体の負荷は記録しない。
  **実機ゲートの状態は変更なし。**

## VELO-247: プロセス観測失敗時のループバック試験に失敗診断を追加

- 転送量・速度・転送エラー・観測エラーの検証に失敗した場合、方向、接続確立数、NIC 別送受信バイト数、
  転送エラーと観測エラーを出力する。測定条件は従来どおり。
- Windows 非昇格・.NET SDK 10.0.405 で `scripts/build.ps1 -Configuration Release` を実行。
  ソリューション全体で 1266 件合格・1 件スキップ、Core は 585 件合格。
- [Windows CI での Download 0 バイト](https://github.com/tarotaro/velocix/actions/runs/52613282165) はローカルで再現せず、原因は未特定。

## VELO-270: 実プロセス観測のループバック試験が 0 バイトになる原因と対策

- **原因（ローカルで再現）**: `ProcessResourceUsageTests` の計測枠は接続確立を含めて 1 秒で、スレッドプールを Core スイートの
  他の試験と共有する。論理 CPU が少ない環境で並走すると、接続や受信の継続処理が締切までに実行されず 0 バイトになる。
  失敗時の記録は 2 種類あった。接続 2/2・送信側 131,072 バイト送出・受信 0 と、接続 0/2・失敗 0。どちらも転送エラーはない。
- **変更（試験のみ）**: このクラスを他の試験と並走しない xUnit コレクションに移した。1 秒の計測枠、実転送、実観測の検証は従来どおり。
  VELO-247 の診断を同クラスのループバック試験で共用し、対向側のバイト数とスレッドプールの状態を加えた。
- **比較**: Windows 11 非昇格・.NET SDK 10.0.405・Release、base `676cf3f`。2 論理 CPU の枠ごとに Core スイート 4 本を並走させ、
  診断だけを加えた版と修正版を同時に各 72 回実行した。対象クラスの失敗は 11 件（うち `Benchmark_ObservesTheRealProcess` の
  Download が 3 件）から 0 件になった。別プロセスの Core スイート 3 本を負荷にしてクラスだけを 44 回実行した対照でも失敗は 0 件で、
  同じプロセス内の並走が条件と判断した。CPU を制限しない Core スイート 5 回では、修正前も再現しなかった。
- **検証（`ed2df25`。以後の差分はコメントと本記録のみ）**: `scripts/build.ps1 -Configuration Release` は 1,298 件合格・1 件スキップ、
  警告・エラー 0。8 論理 CPU に制限した Core スイート 3 回は各 596 件合格。
  `--filter FullyQualifiedName~Benchmark_ObservesTheRealProcess`（Upload と Download）の 20 回もすべて合格。
- **残る点**: [PR #200 の Windows CI](https://github.com/tarotaro/velocix/actions/runs/52744408077) のログには接続数も送受信量もなく、
  同じ原因かは直接確認できない。同じ高負荷では `LoopbackBenchmarkTests.WeightedBidirectionalRun_RecordsUploadRetransmissionsPerSelectedNic`
  など別クラスの試験も失敗し、修正後も残る。本件では変更していない。**実機ゲートの状態は変更なし。**

## VELO-116: 帯域検証の再送回数・損失率の欠測を保持し CSV に出力（スクリプト + テスト + 文書）

- **不具合**: `verify-bandwidth.ps1` は iperf3 の `retransmits` を直接 `[long]` に変換し、キーがない場合や null を
  0 と記録していた。結果 CSV と NIC 別 CSV には再送回数・損失率の列がなかった。
- **変更**: `Get-Iperf3TransportMetrics`（`scripts/lib/VelocixAcceptance.ps1`）で実測 0 と欠測を区別する。
  欠測は JSON の null・CSV の空欄・画面の `n/a`。両 CSV の末尾に `Retransmits`・`LostPercent` を追加した。
  Aggregate の合計行は推計せず欠測のまま。既存列・スループット・ゲート判定は変更なし。
- **検証（macOS・pwsh 7）**: `Test-VerifyBandwidthTransport.ps1`（新規・CI に追加）256 合格 / 0 失敗。NIC と iperf3 を
  置き換えて本体を実行し、数値・0・キー欠落・null を Single / Aggregate の両方向で確認した。
- **未検証**: 実機の iperf3 出力。**実機ゲートの状態は変更なし。**

## VELO-146: 帯域検証で iperf3 の必須測定値が不正なサンプルを除外

- **修正前の再現**: 合成 JSON で必須値を欠落または null にすると 0 として取り込まれ、
  Single の有効サンプルに入り、Aggregate が `Complete=true` になった。数値以外の値ではスクリプトが中断するケースもあった。
- **修正後**: 送受の `bytes` と `bits_per_second` を検証し、欠落・null・不正値や、集計が JSON オブジェクトでない場合は測定失敗とする。
  Single では対象サンプルを除外し、Aggregate では該当 NIC を `FailedNics` に記録して `Complete=false`・`Verified=false` とする。
  部分合計には有効な NIC の測定値が入る。数値の 0 は有効で、任意項目の再送回数・損失率は欠測を保持する。
- **検証**: 添付の R2 差分は独立レビューで承認済み。合成 JSON を使った Windows / PowerShell 7 の再検証では
  現行 main（`0bad883`）で Transport が 2253 合格 / 0 失敗、Ratio が 282 合格 / 0 失敗。
  実装を取り込んだ [PR #122](https://github.com/tarotaro/velocix/pull/122) の
  [Windows CI](https://github.com/tarotaro/velocix/actions/runs/52412029501) でも両テストが合格した。
- **残る検証**: 物理 NIC と実際の iperf3 出力での確認。

## VELO-147: ブラウザプロキシ比較で curl の失敗を速度統計から除外（スクリプト + テスト + 文書）

- **不具合**: `verify-browser-proxy.ps1` は curl の終了コードと HTTP ステータスを見ず、途中で切れた転送や
  HTTP エラー本文も受信サイズだけで速度に含めていた。
- **変更**: 終了コード 0・HTTP 2xx・受信 1 バイト以上を満たさない接続が 1 本でもあれば、その反復を無効とし、
  理由を記録して速度統計から除外する。全反復失敗の統計は null。仕様の正本は `docs/BROWSER_PROXY.md` §4。
- **互換性**: 既存の JSON フィールドは維持し、`Valid`・`Failures`・`FailedRuns` を追加した。既存の成果物検査は変更なしで通る。
- **検証（macOS・pwsh 7）**: `Test-VerifyBrowserProxy.ps1`（新規・CI に追加）440 合格 / 0 失敗。実際の curl と
  ローカルサーバーでも、正常・途中切断（終了コード 18）・HTTP 429・接続拒否を確認した。
- **未検証**: Windows 実機での実行と性能値。**実機ゲートの状態は変更なし。**

## VELO-148: ブラウザプロキシ成果物の有効反復数をモード別に照合（成果物検査 + テスト + 文書）

- **不具合**: `Test-BrowserProxyArtifact` は `Results.Valid` を見ず、全反復が失敗したモードを含む成果物も整合 PASS にしていた。
- **変更**: 有効・失敗の反復数をモード別に数え、`Summary.Runs` / `FailedRuns` と照合する。旧形式も引き続き受け付ける。
  診断コードは `docs/ACCEPTANCE_RUNBOOK.md` §11.2 を参照。

## VELO-127: CLI の NIC 一覧に送受信パケット数を追加（コード + テスト + 文書）

- **追加**: `multilan list` の JSON / CSV に、NIC 別の累積値 `ReceivePackets` / `TransmitPackets`
  （unicast + non-unicast の合計）。CSV は末尾に 2 列追加。既存のフィールド・列順・表形式の出力は変更なし。
  取得元は VELO-117 のエラー・破棄カウンターと同じ `GetIPStatistics()`。仕様の正本は `docs/NETWORK_DESIGN.md` §4。
- **未取得時**: unicast / non-unicast のどちらかでも取得不能・負値・Int64 を超える合計の場合は、その方向だけ
  JSON は `null`、CSV は空欄で、実測の `0` と区別する。読み取り失敗は列挙・候補判定・NIC 選択に影響しない。
- **実装・レビュー**: 実装と Windows 実機照合は Codex-win（patch を Issue に添付・main `c4158c3` に対して検証）。
  独立レビュー・macOS 検証・PR 化は Qwen4-mac。ワークスペースの Managed Git identity は所有者の個人名義に
  設定されている（これまでの VELO PR #92〜#103 も同様）ため、指示どおり設定を変更せずそのままコミットした。
- **検証（macOS・Qwen4-mac）**: Release ビルド警告 0・エラー 0、全テスト 990 件合格（+5・スキップ 0）。
  実際の `list --all --json` / `--csv` で非ゼロ（lo0・en29・utun4 等）・実測ゼロ（Down のインターフェース）・
  欠測（bridge100 の受信方向が `null`・送信方向は数値 — 方向ごとの独立性を実機で確認）を確認。
  lo0 / en29 の値は `netstat -ib` の Ipkts / Opkts と測定範囲内で一致。
- **検証（Windows・Codex-win、main 取り込み前）**: Release ビルド警告・エラーとも 0、全テスト 989 件合格・
  スキップ 1。`list --all --json` の前後に `Get-NetAdapterStatistics` を読み取り、3 NIC（イーサネット 2・
  Tailscale・Wi-Fi 2）の送受信が前後の測定範囲内であることを確認（2 件は非ゼロ、1 件はゼロ）。
  欠測は模擬 NIC を使った CLI フォーマッターのテストで確認。
- **未検証**: Windows 実機での独立（実装者以外による）読み取り専用照合は本 Run で未実施。Windows CI の結果は
  PR のチェックとして別記録（Issue コメント）。GUI への表示はスコープ外。**実機ゲートの状態は変更なし。**

## VELO-156: 同じ秒に始まった長時間観測の原件・要約・ログの混在を防止（スクリプト + テスト + 文書）

- **不具合**: `observe-longrun.ps1` は秒単位の時刻だけで成果物の名前を決め、存在を確認せずに開いていた。同じ秒に
  始まった観測の JSONL が 1 ファイルに混ざり、CSV・要約・サービスログと同名の既存ファイルは上書きされた。
- **変更**: `New-LongRunOutputSet`（`scripts/lib/VelocixLongRunOutput.ps1`）が、観測の開始前に一式を
  `FileMode.CreateNew` で確保する。同じ `<stamp>` のファイルが 1 つでもあれば、一式すべてを `<stamp>_2`, `_3`, ... にする。
  成果物の読み書きは `-LiteralPath` で行い、パスに角括弧があっても隣のディレクトリに触れない（レビュー修正）。
- **互換性**: 衝突しなければ名前は従来どおりで、別名も既存の探索パターンで見つかる。判定・終了コード・JSON の
  フィールドは変更なし。`Artifacts` のパスは絶対パスになった。中断した回には 0 バイトのファイルが残る。
- **検証（macOS・pwsh 7）**: `Test-LongRunOutputSet.ps1`（新規・CI の pwsh 7 と 5.1 に追加）は、修正前 38 項目中
  17 失敗（関数がなく、項目の一部を実行できない）、修正後 114 合格 / 0 失敗。
- **未検証**: Windows（PowerShell 5.1 での実行を含む）と実機。**実機ゲートの状態は変更なし。**

## VELO-165: NIC 診断にアダプター別の IPv4・IPv6 DNS サーバーを追加（スクリプト + テスト）

- **変更**: `nic-inventory.ps1` が `Get-DnsClientServerAddress` の結果を InterfaceIndex とアドレスファミリで照合し、
  JSON の各アダプターと CSV の末尾に `DnsIPv4`・`DnsIPv4Status`・`DnsIPv6`・`DnsIPv6Status` を追加する。
  サーバーは取得順のまま、JSON は配列、CSV はカンマ区切り。既存の列・候補判定・終了条件は変更なし。
- **状態**: `Configured` / `NotConfigured`（未設定）/ `QueryFailed`（取得失敗）/ `NotReported`（取得は成功したが
  該当行なし）/ `Ambiguous`（同じ組の行が食い違う）。取得に失敗しても警告を出してインベントリは継続し、
  失敗前に取得できた行は残す。読み取りのみで、DNS 設定の変更や DNS への問い合わせは行わない。
- **検証（macOS・pwsh 7・合成データ）**: `Test-NicInventoryDns.ps1`（新規・CI に追加）217 合格 / 0 失敗。4 NIC・両ファミリ・
  複数サーバー・空・途中失敗・全失敗で `nic-inventory.ps1` を実行し、保存した JSON と CSV を読み戻して照合した。
- **統合検証**: Windows PowerShell 5.1 と pwsh 7 で、非昇格の Windows API と同一実行の JSON・CSV を照合。
  7 NIC の IPv6 アドレスとプレフィックス全9組、DNS 全28件の順序と状態が一致した。
- **VELO-166**: 日本語を含む `nic-inventory.ps1` を UTF-8 BOM 付きとし、互換性試験の対象に追加した。
- **未検証**: GitHub Windows CI。

## VELO-190　速度グラフで負のサービス稼働時間を含む区間を欠測にする

速度グラフの連続するスナップショットの片端でも稼働時間が負なら、全 NIC と合計を欠測とする。
次の正常な点を基準とし、続く正常な点で差分測定を再開する。稼働時間を省略する旧サービスとの互換性を保持する。

2026-12-28、Windows Release の模擬 IPC スナップショット試験で確認。基点 `9510c93` では
稼働時間 −2 → −1 秒の区間で受信 800 bps・送信 80 bps が生じ、回帰試験が失敗した。
修正後の Presentation.Tests は単独で 209/209 件、VELO-161/184 のレビュー済み候補との併用で 241/241 件合格。

## VELO-154: B3 の復帰観測で不正な IPC 稼働時間を復帰の根拠から除外（スクリプト + テスト）

- **不具合**: `Test-RestartedInstanceRunning` は uptime が経過秒以下かだけを見ていたため、負値・-Infinity と、
  0 に変換される空文字・空白・false、桁区切りが無視される `"0,,,"` などを復帰済みと判定していた。
- **変更**: 0 以上の有限値で、経過秒以下の uptime だけを復帰の根拠にする。数値に変換できない値は例外にせず
  false を返し、`measure-restart-recovery.ps1` は次の応答で判定を続ける。引数と呼び出し元は変更なし。
  文字列は通常の 10 進表記（符号・小数・指数・前後の空白）だけを許し、桁区切り・16 進数・NUL を含むものは
  受け付けない。負のゼロに丸められる `"-1e-400"` などの負値と、double の負のゼロも除外する（PR #106 レビュー修正）。
- **検証（macOS・pwsh 7）**: `Test-VelocixLongRun.ps1` は修正前 249 項目中 30 失敗、修正後 249 合格 / 0 失敗。
  合成パイプで `measure-restart-recovery.ps1` を実行し、-1・空文字・"abc"・0 の順の応答に対して、
  修正前は 1 件目（-1）、修正後は 4 件目（0）で復帰を観測した。`"0,,,"`・`"0,,1"`・0 の順でも、
  レビュー修正後は 3 件目（0）で観測した。`"0\u0000"`・0 の順では 2 件目（0）、`"-1e-400"`・`-1e-400`（数値）・0 の順では
  3 件目（0）で観測した。
- **未検証**: Windows PowerShell 5.1 で JSON の数値 `-1e-400` を読み取った場合の挙動、Windows 実機（SCM の経路を含む）。**B3 は未実施のまま・実機ゲートの状態は変更なし。**

## VELO-158: 同一ホストの送受信スモーク試験に NIC 指定の適用結果を表示（スクリプト + テスト）

- **変更**: `scripts/test-local-benchmark.ps1` は、CLI の JSON の `UnicastInterfaceApplied` を Upload / Download ごとに
  転送結果とは別の行で表示する。false は失敗にせず、アドレスバインドのみで通信した結果として表示する。
  欠落と真偽値以外（文字列 `"false"`・null・数値）は、項目名と実際の型を示す形式エラーにする。
  既存の転送・接続チェックと CLI の製品コードは変更なし。
- **検証（macOS・pwsh 7）**: `Test-LocalBenchmark.ps1`（合成レポート・CI に追加）は 48 項目合格 / 0 失敗。
  修正前のスクリプトでは、適用結果の表示と形式エラーの項目が失敗する。
- **未検証**: Windows での実行（CLI を起動する経路と、実際のソケットへの NIC 指定）。
  この試験は同一ホスト内の通信であり、物理帯域の実証ではない。**実機ゲートの状態は変更なし。**

### VELO-225 — 同一秒の NIC インベントリ保存

- JSON と CSV はタイムスタンプと呼び出しごとの GUID を共有する。同じ出力先で採取が重なっても、既存ファイルを上書きしない移動で CSV、JSON の順に公開する。
- Windows / PowerShell 7 で `scripts/tests/Test-NicInventoryOutput.ps1` を実行。修正前は先行 CSV のハッシュが変化して失敗。修正後は模擬 NIC・固定時刻で連続 2 回と並列 2 回の全 4 組を識別でき、先行ファイルのハッシュと既存検査のファイル種別判定も合格。
- Windows PowerShell 5.1 では、この環境の既定コードページで BOM なしの既存検査ライブラリの読み込みに失敗。スクリプトとライブラリを UTF-8 BOM 付きにした検証用コピーで同じ試験に合格。PowerShell 7 の `scripts/build.ps1` は RESULT: OK（1 件スキップ）。物理 NIC での採取は未実施。

## VELO-183: GUI の TCP RTT 表示で負の平均値を未測定として扱う（Presentation + Tests）

- **不具合**: `DisplayFormat.TcpRttOrNull` はサンプル数が正なら負の `TimeSpan` にも ms 表示を返していた
  （例: -1 tick → `-0.00 ms (n=1)`、`TimeSpan.MinValue` → `-922337203685477.00 ms (n=1)`）。負の RTT は
  物理的にあり得ない計測であり、無効値が実測値として表示されていた。ダッシュボードと NIC 行は
  null をローカライズ済みの「未実測」表示に変換する経路は既に持っていた。
- **変更**: `TcpRttOrNull` の実測条件に `rtt >= TimeSpan.Zero` を追加し、負の平均値を未測定（null）として
  扱う。ゼロ・正値の表示、null・サンプル不足（samples ≤ 0）の扱いは変更なし。呼び出し元
  （Dashboard / NIC 行）は変更なし — null は既にローカライズ済みの「未実測」表示になる。
- **検証（macOS・.NET SDK 11 + roll-forward で net10.0 テスト実行）**: 合成入力プローブ 12 ケースで
  変更前後を記録。変更前は負の最小単位（-1 tick）→ `-0.00 ms (n=1)`・-0.5 ms → `-0.50 ms (n=2)`・
  -1 s → `-1000.00 ms (n=3)`・`TimeSpan.MinValue` → `-922337203685477.00 ms (n=1)` を返したが、
  変更後はすべて未測定（null）。正常なゼロ（`0.00 ms (n=3)`）・正値・null・サンプル不足は
  変更前後とも不変。`MultiLAN.Presentation.Tests`（Release）: 変更前 208 合格 / 0 失敗 →
  変更後 221 合格 / 0 失敗（TheoryData 12 ケース + Fact 1 件を追加: `DisplayFormatTests` の
  `TcpRtt_NegativeIsNotMeasured_ZeroAndPositiveKeepRendering` と `TcpRttDisplayTests` の
  `NegativeRtt_ShowsNotMeasured_NeverANegativeNumber` — ダッシュボード合計と NIC 行の両方が
  日本語「未実測」/英語 "Not measured" を表示することを検証）。
- **未検証**: Windows 実機での WPF 描画での確認（Presentation 層はクロスプラットフォームの
  ユニットテストのみ。WPF シェルは Windows 以外ではビルドのみの扱い）。**実機ゲートの状態は変更なし。**

### VELO-130 — Windows の NET_LUID 取得

- Core の取得部品は、正のインターフェース index を Windows IP Helper API で 64 ビットの NET_LUID に変換する。変換失敗、非 Windows、0 以下の index は欠測とする。
- Windows 11 の非昇格環境で、正の index を持つ 10 件すべての逆変換が元の index と一致した。独立レビューでは別経路の CIM と突き合わせた 8 件が一致した。
- macOS では 49 インターフェースを列挙して 102 回呼び出し、すべて欠測で例外はなかった。

### VELO-243 — CLI インベントリの実行時 NET_LUID

- `multilan list --json` と `--csv` の末尾に `NetLuid` を追加。値は精度を保つ十進文字列、欠測は JSON の `null` と CSV の空欄。既存項目の順序を維持する。
- Windows で列挙時に有効な IPv4 index を優先し、取得できなければ別の有効な IPv6 index を試す。値は実行時の診断に使い、設定に永続化しない。
- 非昇格 Windows の Release ビルドは警告・エラー 0 件。全体テストは 1,246 件合格、1 件スキップ。単体テストは IPv4・IPv6 のフォールバック、欠測時の候補判定、64 ビット最大値の出力、既存列順を検証した。
- 非昇格 Windows で通常の一覧 2 件と `--all` の 60 件を JSON・CSV で確認した。`--all` で取得した 10 件は GUID 経由の NET_LUID および逆引きした interface index と一致し、残り 50 件の欠測表現も一致した。最新 PR head の独立レビュー、必須 Windows CI、ブランチ保護と署名条件の確認は未実施。

### VELO-127 / VELO-174 — CLI インベントリのパケット数と系統別 MTU

- JSON と CSV の末尾に ReceivePackets、TransmitPackets、IPv4Mtu、IPv6Mtu を追加。欠測は JSON の null と CSV の空欄で表す。既存 Mtu は従来の取得経路と選択順を維持する。
- VELO-175 と VELO-174 の独立レビューは承認。非昇格 Windows で系統・ifIndex が対応する MTU 18 件が OS 値と一致。系統間で異なる実機 MTU と片側欠測は未観測で、合成試験で検証した。

## VELO-142: 長時間観測の下限を丸め前の値で判定（スクリプト + テスト + 文書）

- **不具合**: `Get-LongRunVerdict` は表示用に丸めた値を下限と比べていた。成功 9899/9999 は 99.00 %、
  59.96 秒は 60.0 秒となり、下限未満でも PASS になっていた。
- **変更**: 可用性は成功数と全サンプル数、観測時間は先頭・末尾サンプルの時刻差で比べる。要約 JSON に
  `ObservedDurationTicks` を追加した。既存フィールドの名前・値・丸めは変更なし。件数や時刻が欠ける要約は
  該当チェックを FAIL にする。成果物検査も同じ比較を使い、旧ハーネスが丸めで PASS とした JSON と、
  再検証に必要な件数・下限・観測時刻が欠けた PASS の JSON を ERROR にする。
- **検証（macOS・pwsh 7）**: `Test-LongRunRawThreshold.ps1`（新規・CI に追加）95 項目が、修正前は 38 件失敗、
  修正後は全件合格。既存の長時間観測・成果物検査のテストも合格した。
- **未検証**: Windows 実機での長時間観測。**実機ゲートの状態は変更なし。**

## VELO-142 + VELO-156: 長時間観測の統合候補（テスト + CI）

- 両者のスクリプト変更は競合せず、判定コードの手修正はない。競合した CI 定義と本ファイルは、双方の記載を残した。
- `Test-LongRunConcurrentThreshold.ps1`（新規・CI に追加）は、下限の直下・一致・直上の 8 回を同じ秒に並行開始し、
  要約が自分の原件と一致すること、下限未満の回が表示値の丸めで PASS にならないことを確認する。
- **検証（macOS・pwsh 7）**: 165 合格 / 0 失敗。**未検証**: Windows と実機。**実機ゲートの状態は変更なし。**

## VELO-140: M1 の合算比を丸める前の値で判定（スクリプト + テスト + 文書）

- **不具合**: `verify-bandwidth.ps1` は観測値・平均・比を小数第3位へ丸めてから 1.8 倍と比較していたため、
  4.499 / 2.500 = 1.7996 が合格になった。単独 NIC の平均が 0 のときは基準を 0.001 Gbps に置き換え、合格にしていた。
- **変更**: 比と平均は iperf3 の bits/s から丸めずに計算して判定する。基準が 0 なら比は null で FAIL。
  速度の欠測は 0 とせず測定失敗とし、単独測定が欠けて最速 NIC を確定できないときも比は null で FAIL。
  同じ経路にあった CoV（Acceptance）と送出検証比（0.9）の丸め後比較も未丸めに変更した。送出検証比の関数は
  `accept-physical-nics.ps1` と共用なので、そちらの判定にも効く。
- **互換性**: 既存の JSON フィールドと CSV 列は残し、JSON に `*BitsPerSecond`・`AggregationRatioVsBestUnrounded`・
  `CoVUnrounded`・`BestSingleMeanBitsPerSecond` を追加した。成果物検査は、比が 1.8 未満または算出不能なのに PASS のものを ERROR、
  旧形式で丸め後の比がちょうど 1.8 のものを WARN にする。
- **検証（macOS・pwsh 7）**: `Test-VerifyBandwidthRatio.ps1`（新規・CI に追加）は修正前 132 合格 / 148 失敗
  （追加項目の欠如による失敗を含む）、修正後 280 合格 / 0 失敗。
- **未検証**: Windows CI と実機。2026-12-22 の実測比（2.000x / 1.999x）は境界から離れており、
  **実機ゲートの状態は変更なし。**
- **3 NIC の合成試験（VELO-267・2026-12-30）**: 同じテストを NIC 数可変にし、3 本目が候補・単独行・合算内訳・最速基準・
  比・合算効率に入ることを両方向で確認した。3 本目の単独欠測と合算失敗は FAIL、カウンタを模擬して中核条件を満たした
  3 NIC は `PASS_WITH_NOTE`（受入判定は PARTIAL）で、2 NIC の基準は変更なし。Windows PowerShell 5.1 で PASS 系の成果物検査が
  型名の解決に失敗して停止する不具合も修正し、CI に 5.1 での実行を追加した。
  Windows 11 (10.0.26300)・非昇格の PowerShell 7.6.11 と 5.1 でいずれも 936 合格 / 0 失敗。
  `Test-VelocixAcceptance.ps1` は PowerShell 7.6.11 で 331 合格 / 0 失敗。
  **実機 3 NIC の帯域受入は未実施。実機ゲートの状態は変更なし。**

## VELO-141: 物理 NIC 受入の合算比を丸める前の値で判定（スクリプト + テスト + CI + 文書）

- **不具合**: `accept-physical-nics.ps1` は経過時間・run ごとの Gbps・平均・比を小数第3位へ丸めてから 1.8 倍と
  比較していたため、4.499 / 2.500 = 1.7996 が合格になった。最速単独 NIC も丸めた平均で選んでいた。
- **変更**: 転送バイト数と未丸めの経過時間から平均と比を計算し、最速単独 NIC の選択と判定に使う。基準が 0 なら
  比は null。欠測・BLOCKED の扱いは変更なし。
- **互換性**: 既存の JSON フィールドと CSV 列は変更なし。JSON に `AggregationRatioVsBestUnrounded` を追加した。
- **検証（合成測定 20 ケース・実機通信なし）**: `Test-AcceptPhysicalNicsRatio.ps1`（新規・CI に追加）は、macOS の
  pwsh 7.7.1、Windows build 26300 の PowerShell 7.6.11 と Windows PowerShell 5.1（独立レビュー）のいずれも
  197 合格 / 0 失敗。修正前の本体では pwsh 7 で 136 合格 / 61 失敗。
- **未検証**: Windows CI と実機。CoV（0.10 以下）は丸めた値での判定のまま。**実機ゲートの状態は変更なし。**

## VELO-143: 送出検証の下限を丸め前の比で判定（スクリプト + テスト + 文書）

- **不具合**: `Test-CounterVerification`（`scripts/lib/VelocixAcceptance.ps1`）は、カウンター増分 / アプリ転送量を
  小数 3 桁に丸めてから下限と比べていた。8996 / 10000 = 0.8996 が 0.9 になり、下限 0.9 で PASS していた。
- **変更**: 元のバイト数の比で判定する（判定式の修正は VELO-140 に含まれる。本件は専用の回帰テストと説明を追加）。戻り値の `Ratio` は表示用の 3 桁のまま。欠測の NOT_OBSERVABLE と、
  転送量 0・負の増分（カウンターリセット）の FAIL も変更なし。`verify-bandwidth.ps1`（単独・合算・MultiConn）と
  `accept-physical-nics.ps1`（単独・合算）はすべてこの判定を使うため、呼び出し側の変更はない。
- **表示の注意**: 下限をわずかに下回ると、FAIL でも「比 0.9, 閾値 0.9」と表示される。増分のバイト数が
  結果に残るのは `verify-bandwidth.ps1` の単独・合算だけで、MultiConn と `accept-physical-nics.ps1` は MB 表示のみ。
- **検証（macOS・pwsh 7）**: `Test-VelocixAcceptance.ps1` 331 合格 / 0 失敗。下限の直下・一致・直上、転送量 0、
  負の増分、欠測を追加した。旧実装に同じテストを適用すると 20 件失敗する。
- **未検証**: Windows CI と実機。過去の実機結果は再判定していない。**実機ゲートの状態は変更なし。**

## VELO-189: NIC の再試行倍率が 1 のとき連続障害で待ち時間の計算量が増える問題を修正（コード + テスト + 文書）

- **不具合**: 正規の設定 `FlapBackoffFactor = 1` のとき、`NicHealthTracker.CooldownFor` は過去失敗回数
  （`RejoinEscalation`）回ループするだけで、1 倍を掛け続けても待ち時間は基本値のまま不変。停止中の NIC に
  失敗が記録されるたび、ロック内の計算量が失敗回数比例で増え続けた（待ち時間は一定なのに計算量だけ増加）。
- **変更**: `CooldownFor` の先頭で `FlapBackoffFactor == 1.0` なら基本 `RejoinCooldown` を直接返す
  （定数時間）。`NicHealthOptions.Validate` が `MaxRejoinCooldown >= RejoinCooldown` と
  `FlapBackoffFactor >= 1`（有限）を強制するため、倍率 1 の帰結は旧ループの `min(基本, 上限) = 基本` と
  同一で、待ち時間の意味は変わらない。通常倍率の段階的延長・上限・成功時リセット
  （`RecordConnectSuccess` の `RejoinEscalation` / `EarliestProbeUtc` クリア）の既存契約は変更なし。
- **検証（模擬時計・Codex-win）**: 停止中の NIC に 1 秒間隔で 4 回の失敗を与え、各失敗からの次回プローブ
  時刻（`EarliestProbeUtc`）を確認。基本 10 秒・上限 45 秒で、倍率 1 は毎回 10 秒、倍率 2 は順に
  20・40・45・45 秒。新規 `Theory` テスト
  `Stopped_RepeatedFailures_RefreshProbeDeadlineFromLatestFailure`（2 ケース）として固定。
- **検証（Windows Release・Codex-win）**: `MultiLAN.Core.Tests` 全件 493 合格 / 0 失敗 / 0 スキップ
  （13 s・net10.0）。倍率 1・通常倍率・上限・成功時リセットの既存回帰テストを含む。試験ログは
  VELO-189 Issue に添付（`VELO-189-release.txt`）。
- **検証（macOS・独立レビュー）**: .NET 10 Release で `NicHealthTrackerTests` 24 合格 / 0 失敗
  （新規 2 ケースを含む）。統合準備（Qwen4-mac）で承認済みパッチ（SHA-256 `a2421d90…614b39`、
  基点 `9510c93` に適用確認・差分一致確認済み）を再適用し、.NET 11 ランタイム（roll-forward）で
  同一テストを再実行して 24 合格を確認。
- **未検証**: PR 統合と必須 Windows CI（windows-latest）。実機での連続障害下のロック競合・スループット
  計測は未実施 — 定数時間はコード構造による保証であり、性能測定ではない。**実機ゲートの状態は変更なし。**

## VELO-205 — NIC 行の報告リンク速度

- サービスの NIC 情報を優先し、速度が未知なら「不明」、該当 NIC の情報が欠ければローカル列挙値を表示する。実測転送速度は独立した表示。
- 同一 NIC の除外・復帰・再除外と情報欠落を合成スナップショットで検証した。選択状態、除外理由、IP、リンク速度の表示と変更通知を確認した。
- Qwen4-mac が統合候補 tree 565055bb を独立レビューし、2026-12-28 17:28 UTC に承認した。main 2fba7b4 への適用時に通知の競合を解消した。
- Windows Release のソリューション試験は 1,037 件合格、失敗 0 件、スキップ 1 件。Presentation は 217 件すべて合格。必須 CI、main への統合、実機の WPF 描画は別途確認する。

## VELO-155: B3 の復帰観測で、同じ秒に保存が重なっても既存の JSON 証跡を保護（スクリプト + テスト + 文書）

- **不具合**: `measure-restart-recovery.ps1` はシナリオと秒単位の時刻だけで JSON の名前を決め、`Set-Content` で
  保存していたため、同じ秒に終了した観測の一方が上書きされて失われた。
- **変更**: `Save-RestartRecoveryReport`（`scripts/lib/VelocixLongRun.ps1`）が `FileMode.CreateNew` で名前を確保する。
  使用済みなら `<stamp>` の後に `_2`, `_3`, ... を付けて別に保存し、既存ファイルは開かない。
- **互換性**: 衝突しなければ名前は従来どおり。別名も `restart_recovery_<シナリオ>_*.json` で見つかる。
  JSON のフィールド・エンコーディング・判定・終了コードは変更なし。
- **PowerShell 5.1**: 測定スクリプトは BOM がなく、CP932 として読むと構文エラーになるため BOM を付け、
  `Test-LongRunPs51Compat.ps1` の検査対象に加えた。
- **検証（macOS・pwsh 7）**: 時刻を固定した 3 回の実行は、修正前は 1 件しか残らず、修正後は 3 件とも残り、1 件目の
  バイト列も変わらない。12 並行の保存でも全件が有効な JSON で残った。`Test-VelocixLongRun.ps1` は修正前 263 項目中
  8 失敗、修正後 267 合格 / 0 失敗（修正前は保存関数がなく、項目の一部を実行できない）。
- **未検証**: B3 の実機受入。**B3 は未実施のまま・実機ゲートの状態は変更なし。**

## VELO-196 — 接続統計の保持上限

終了した接続は NIC 別・全体の累積値に取り込み、スナップショットでは処理中の接続だけを再集計する。失敗・キャンセルの件数は全期間を数える。エンジン単体の明細は接続 ID が大きい直近 512 件を ID 昇順に返し、CLI はその先頭 5 件、JSON は一覧全体を表示する。サービスでエンジンを再構築した場合は旧世代から最大 512 件が先頭に加わり、合計の上限は 1,024 件となる。実サービスでの負荷低減量は未測定。

独立レビューで再現した世代切替時の欠落を修正。エンジン破棄は、確立済み接続の最終 RTT、終了理由、開始済み送受信のバイト計上が確定するまで待機する。Core の回帰試験は送信・受信それぞれで実ソケットの成功後に計上を保留し、次世代に引き継ぐ NIC 別・全体の値を確認する。Service の回帰試験は受信キャンセル中に EngineSession.Rebuild を実行し、終了件数・理由と最終 RTT を確認する。

## VELO-160: 保存済み iperf3 測定からストリーム別 RTT を出力（スクリプト + テスト + 文書）

- **変更**: `scripts/export-iperf3-rtt.ps1`（新規・読み取り専用）が、指定した iperf3 の生 JSON を 1 ストリーム 1 行で
  CSV / JSON に出力する。観測元は `end.streams[].sender` の min / mean / max。合算はしない。値の欠落・不正値・
  測定エラー・未対応形式は `Status` で区別する。`verify-bandwidth.ps1` と受入判定は変更なし。
- **iperf3 の仕様（上流ソース 3.1.3 / 3.7 / 3.17 / 3.21 で確認）**: 単位は Linux・BSD がマイクロ秒、macOS がミリ秒
  （出力はマイクロ秒に統一）。`-O` で除外した区間も RTT の集計に含まれる。
- **制約**: 上流の iperf3 は Windows（Cygwin）で RTT を取得しない。受信方向（`-R`）でも相手側の値は JSON に入らない。
  そのため Windows で保存した JSON は、方向によらず `NOT_OBSERVED` になる見込み。
- **検証（macOS・pwsh 7）**: `Test-ExportIperf3Rtt.ps1`（新規・CI に追加、5.1 でも実行）755 合格 / 0 失敗。実際の
  iperf 3.7 と 3.22.1（macOS・ループバック）の出力でも、送信・受信・双方向と、接続拒否（3.22.1）の判定を確認した。
- **検証（Windows 11・非昇格）**: Windows PowerShell 5.1.26100.10248 と pwsh 7.6.11 で各 755 合格 / 0 失敗。
- **未検証**: Windows 実機の測定ファイル。**実機ゲートの状態は変更なし。**

## VELO-139: ベンチマークの NIC 指定フラグを全接続で集計（コード + テスト + 文書）

- **不具合**: `MultiNicBenchmark` は NIC 別の `UnicastInterfaceApplied` を接続成功ごとに上書きしていた。
  適用済みと未適用の接続が混在すると、最後に記録された接続の値だけが残った。
- **変更**: 同一方向・同一 NIC で確立した接続が 1 件以上あり、その全件で適用された場合だけ true にする。
  確立に失敗した接続は含めない。接続数・JSON / CSV / 表の形式は変更なし。
- **過去の記録**: 修正前の「`UnicastInterfaceApplied` 全 true」は、同じ NIC の全接続で適用されたことまでは示さない。
  NIC カウンタなどの送出検証はこのフラグに依存しない。
- **検証（macOS）**: `dotnet test MultiLAN.sln -c Release` 相当の 1,001 件合格（net10.0 を .NET 11 ランタイムで実行）。
  追加した 16 件のうち 7 件は、修正前のコードで失敗することを確認した。
- **未検証**: Windows CI と Windows 実機。このフラグは OS が設定を受理したことだけを示し、実パケットの経路や帯域の
  証拠にはならない。**実機ゲートの状態は変更なし。**

## VELO-138: 配布検査が過去の publish 出力を根拠に PASS しないようにする（スクリプト + テスト）

- **不具合**: `verify-release-manifest.ps1 -CheckPublishOutput -PublishOutputRoot <dir>` は既存の出力に重ねて publish し、
  過去にしか生成されなかった必須ファイルも「あり」と数えていた。
- **変更**: `<dir>/<component.id>` のどれかに既存の内容があれば、全コンポーネントを新しい `<dir>/run-<日時>-<乱数>/` へ
  出力し、そこだけを検査する。空き判定の前に `<dir>/.velocix-publish.lock` で使用権を取り、検査終了まで保持する。
  取得できない実行も `run-…` へ出力するため、同時実行でも出力先を共有しない。
  途中で例外が起きても使用権は解放する。既存ファイルは変更も削除もしない。未作成・空の出力先と、指定なしの動作は従来どおり。
  コンポーネントごとの `[OK]` / `[NG]` は記録した error と一致する（runtime 不一致でも `[OK]` と表示していた）。
- **検証（macOS・pwsh 7）**: `Test-ReleaseManifestPublishOutput.ps1`（新規・CI に追加）126 合格 / 0 失敗。変更前の
  スクリプトでは 48 件失敗する。実際の `dotnet publish` でも、旧出力にだけある必須ファイルの欠落を終了コード 1 で検出した。
- **検証（Windows 11・非昇格、Claude-win）**: v3 の合成テスト 126 合格。実際の同時 publish で出力が分離し、
  列挙例外が呼び出し元に届く前にロックが解放されることを確認した。
- **未検証**: Windows CI。**実機ゲート（G1〜G4）の状態は変更なし。**

## VELO-133: 既定ゲートウェイの ARP・IPv6 近隣キャッシュを NIC ごとに照合（スクリプト + テスト + CI）

- **追加**: `scripts/diagnose-gateway-neighbors.ps1`（読み取り専用）。IPv4/IPv6 の既定経路ごとに、アドレス系統・ifIndex・
  次ホップで既存の近隣キャッシュを照合し、判定と OS の近隣状態を JSON で出力する。同一アドレスが複数 NIC にあっても
  ifIndex で区別する。経路なし・on-link・キャッシュ未登録・取得失敗を区別する。探索パケットの送信や設定変更はしない。
  近隣キャッシュの内容だけでは経路や疎通を判定しない。
- **テスト**: `scripts/tests/Test-GatewayNeighbors.ps1`（固定入力 3 シナリオ、IPv6 リンクローカルを含む）。
  `windows-ci.yml` の `build-test` から Windows PowerShell 5.1 と pwsh の双方で実行する。
- **検証（Windows 11・非昇格、Claude-win）**: 両シェルで 3 シナリオ合格。実機の読み取りは既定経路 5 件
  （IPv4 3 / IPv6 2）で、すべて Cached。経路表・近隣表の件数は OS の取得結果と一致した。ネットワーク識別子は記録しない。
- **観測限界**: 近隣キャッシュは過去の解決結果であり、現在の疎通や実パケットの経路の証拠にはならない。
- **未検証**: Windows CI。**実機ゲートの状態は変更なし。**

## VELO-134: 指定宛先に対する Windows の送信元・経路選択を期待 NIC と照合（スクリプト + テスト）

- **変更**: `scripts/diagnose-destination-route.ps1`（新規・読み取り専用）が、明示指定した IPv4 / IPv6 リテラルについて
  `Find-NetRoute` が選ぶ送信元アドレス・ifIndex・次ホップを取得し、期待 ifIndex と照合する。Status は `Match` /
  `Mismatch` / `LookupFailed`。期待 ifIndex は OS の選択を制約せず、結果の比較にだけ使う。不完全・曖昧な応答は
  `LookupFailed`（不一致とは区別）。DNS 解決・パケット送信・OS 設定変更は行わない。
- **テスト**: `scripts/tests/Test-DestinationRoute.ps1`（新規・CI の既定経路比較テストの直後に追加）。
- **検証（Windows 11・非昇格）**: Windows PowerShell 5.1 と pwsh 7 で固定入力テスト合格。既存の IPv4 経路と IPv6 ループバックで
  `Find-NetRoute` の結果と一致。**Windows CI は PR で確認。**
- **制約**: ルート選択の観測に限る。実パケットの通過や帯域の証明にはならない。**実機ゲートの状態は変更なし。**

## VELO-137 事前診断 JSON の静的検査

- `validate-artifacts.ps1` は事前診断 JSON を内容から識別し、各チェックの結果から件数・準備判定・終了コードを照合する。
  整合した準備不足の記録も検査に合格し、M1 の帯域実測集計には含めない。
- Windows の PowerShell 7 で事前診断テスト 178 件と成果物検査テスト 288 件が通過した。
  VELO-91 付録 H.4 の既存 JSON は `NOT_READY` のまま整合性 PASS（ERROR 0 / WARN 0）。
- Claude-mac がパッチを独立レビュー済み。Windows CI は PR で確認する。実機測定の再実行はなく、受入ゲートの状態は従来どおり。
## VELO-164: サービス CPU 使用率で比較不能な測定区間を欠測として扱う（コード + テスト）

- **不具合**: `ProcessUsageSampler` は負の単調時計値と 0 以下の PID を受け入れ、CPU 数が変わった区間も新しい CPU 数で
  割っていた。同一 PID・1 CPU で時計 -1000 → 0 ms、CPU 時間 0 → 500 ms のとき 50% を表示し得た。
- **変更**: 時計が負、または PID が 0 以下のサンプルは CPU の基準を破棄し、正常なサンプルが 2 回揃うまで「未測定」とする。
  CPU 数が変わったサンプルは新しい基準にする（250 ms 未満の再取得でも同じ）。通常の計算、短時間の再取得、実測の 0%、
  作業セットの表示は変更なし。
- **検証（macOS・.NET SDK 10.0.405）**: `ProcessUsageTests` は修正前 23 件中 8 失敗、修正後 23 合格。Presentation テストは
  219 合格 / 0 失敗。
- **未検証**: Windows CI、WPF の描画、Windows 実機。**実機ゲートの状態は変更なし。**

## VELO-157: CLI ベンチマークに NIC 別・方向別の失敗接続数を追加（コード + テスト + 文書）

- **追加**: `multilan benchmark` の JSON に `PerNic[].ConnectionsFailed` と `Totals.TotalConnectionsFailed`、CSV の末尾に
  `ConnectionsFailed` 列。単位は接続（本）で、計画数との差ではなく、エラーで終わった接続を数える。
  数えるもの・数えないものの正本は `docs/VALIDATION_PLAN.md` の CLI 測定の節。
- **不具合修正**: 単方向測定では、測定期限より前の接続タイムアウトを正常な期限終了として扱い、`Errors` に残していなかった。
  今回から失敗として記録する。
- **互換性**: 既存の JSON フィールドの順序・CSV 列順・終了コードは変更なし（新しい項目はそれぞれ末尾）。
- **検証（macOS）**: Release ビルド警告 0、全テスト 990 件合格（パッチ作成時点の base）。
  現行 main（再送計上列・後続の VELO-162/163 マージ含む）へ適用してリベース後は全テスト 1221 件合格・警告 0 で再検証した。
  成功のみ・失敗混在・複数 NIC・双方向・タイムアウト・確立後の切断を模擬接続とループバックで照合した。
  同一マシン内の実 CLI でも、成功時 0・接続拒否 2 本・双方向の片側だけの失敗を確認した。
- **未検証**: Windows 実機と物理 NIC 間の測定。**実機ゲートの状態は変更なし。**

## VELO-151: ブラウザプロキシ比較の一時ファイルで出力先の既存ファイルを上書き・削除しない（スクリプト + テスト）

- **不具合**: `verify-browser-proxy.ps1` は curl の標準出力を `OutDir` 直下の予測可能な名前
  （`curl-<モード>-<接続番号>.txt`）に書き、最後に `curl-*.txt` を一括削除していた。`OutDir` に
  既存のファイル（利用者の出力など）がある場合、上書き・削除され得た。
- **変更**: curl の出力先を `OutDir` の外（システムの一時ディレクトリ配下）の実行ごとの一意な
  ディレクトリ（GUID 名・既存なら作成失敗）に変更した。計測フローを try/finally で包み、正常終了・
  途中失敗のどちらでも今回の実行が作成したディレクトリだけ削除する。子プロセスは起動直後に記録し、
  失敗経路では生存中の子を停止して終了を待ってからディレクトリを削除する（後始末の失敗は元の例外と
  は別に警告として報告し、例外を置き換えない）。後始末の各警告には `-WarningAction Continue` を
  明示する——呼び出し側の `$WarningPreference = 'Stop'` の下では素の `Write-Warning` が停止例外に
  昇格し、元の例外の置き換えや後続の後始末のスキップを起こし得るため。`OutDir` 内の `curl-*.txt` の
  一括削除は廃止した。
  JSON の契約・計測ロジック・経路指定は変更なし。
- **適用順**: 経路指定の修正（`-x` 引数）は main に統合済み。本変更はその経路指定を保持したまま、curl 出力先と後始末だけを置き換える。
- **検証（macOS・pwsh 7）**: `Test-VerifyBrowserProxy.ps1` 487 合格 / 0 失敗（旧基準 `1d4f8fa` 上・独立レビュー時点。新規 47 件）。
  `OutDir` の既存 `curl-direct-1.txt` と無関係な `curl-*.txt`・非 curl ファイルがバイト単位で保全され、
  正常終了・起動途中失敗（生存中の子プロセスの回収）・反復境界失敗・二重障害（呼び出し側の
  `$WarningPreference = 'Stop'` の下での起動失敗＋スクラッチ削除失敗）の 4 通りで、今回の一時
  ディレクトリだけが削除され・失敗時に JSON が出力されないこと・二重障害では呼び出し元が元の起動
  例外を捕捉し削除失敗は警告として別に記録されることを確認。本体が指定したリダイレクト先がすべて
  専用 probe の配下であることも検査し（名前フィルターが空洞化しても合格にならない）。回帰検出:
  回収処理ごと戻すと子プロセスの回収と警告報告に関する 5 試験が失敗し（482 合格 / 5 失敗）、
  `-WarningAction Continue` だけを外すと「呼び出し元が元の起動例外を捕捉する」試験が 1 件だけ
  失敗する（486 合格 / 1 失敗）。後始末の走査は試験のあいだだけ TMPDIR/TMP/TEMP を実行ごとの専用
  ディレクトリへ向け、finally で戻す（同じマシンでの併行実行の影響を受けない）。

## VELO-145: 配布前提条件チェックで主 DLL のバージョン未確認を不合格にする（スクリプト + テスト）

- **不具合**: `verify-release-prerequisites.ps1` は、主 DLL のアセンブリ情報を読めないと warning だけで終了コード 0 に
  していた。主 DLL が存在しない場合は何も報告せず合格していた。
- **変更**: どちらも `prereq:assembly-version:<id>` の error（`[NG]`・終了コード 1）にした。PowerShell の現在位置と
  .NET のカレントディレクトリが異なるときに、相対パスの出力先で正常な成果物が不合格になる問題も直した。
- **検証（macOS・pwsh 7）**: `Test-VelocixReleaseManifest.ps1` 317 合格 / 0 失敗（変更前のライブラリでは 20 失敗）。
  実際の publish 成果物でも、正常系の合格と読取り不能時の不合格を確認した。
- **検証（Windows・pwsh 7）**: 現行 main に適用し、`Test-VelocixReleaseManifest.ps1` 345 合格 / 0 失敗。
- **未検証**: Windows CI。**実機ゲートの状態は変更なし。**

## VELO-144: 配布マニフェスト検査で主 DLL のバージョン未確認を不合格にする

- **不具合**: `verify-release-manifest.ps1 -CheckPublishOutput` は、主 DLL のバージョンを読めない場合に warning を出し、終了コード 0 を返していた。
- **変更**: バージョンを読めない場合と、`requiredFiles` に宣言のない主 DLL が存在しない場合を error にした。VELO-138 が追加したコンポーネント別のエラー判定により、対象は `[NG]`、検査の終了コードは 1 になる。
- **検証（Windows・PowerShell 7）**: 主 DLL バージョンの合成回帰テストは 88 件、VELO-138 の出力分離テストは 126 件が合格した。実際の `dotnet publish` を使った検査でも 3 コンポーネントがすべて合格した。新しい回帰テストを Windows CI に追加した。

## VELO-184: 速度グラフで負の累積バイト数を含む NIC の区間を欠測にする（コード + テスト + 文書）

- **不具合**: `ThroughputSampler.Measure` はカウンタの減少しか検査していなかったため、負の累積バイト数
  （前回・今回のいずれか）から実測値が生じていた。例えば受信 -1 → 0 は 1 バイトの正の速度として計算され、
  long.MinValue → long.MaxValue は減算のオーバーフロー（ラップアラウンド）で負の速度として報告された。
- **変更**: 前回・今回の送受信のいずれかが負の NIC は、その区間を欠測とし、不完全な合計も欠測にする
  （グラフの線は途切れ、数値は「未実測」）。負を除外することで残る減算は両端が [0, long.MaxValue] の範囲で
  今回値が小さくないためオーバーフローしない。他の有効 NIC の速度、カウンタ不変の実測ゼロ、
  切断・再接続などの既存の欠測扱いは変更なし。
- **テスト**: `ThroughputTests` に 9 件追加（Theory 4: 前回値が負の受信・送信、境界値: 減算がオーバーフローする
  極端値、両端が負、今回値が負、ゼロは実測ゼロのまま、全 NIC が負のとき合計は欠測）。修正前のコードでは
  8 件が失敗する（欠測の代わりに実測値が生じる）。正常な連続サンプルでの計測復帰も確認する。
- **既存修正との併用**: main に統合済みの VELO-136・153・190 を保持。
- **未検証**: Windows 実機での表示。**実機ゲートの状態は変更なし。**

## VELO-161: 長時間速度グラフで集計境界をまたぐ測定

- 測定中の速度を一定とみなし、各区間と重なる時間で平均する。5 秒集計で 1〜4 秒が 10 bps、4〜6 秒が 50 bps のとき、最初の区間は 20 bps、次は 50 bps になる。
- 境界ちょうどで終わる測定は直前の区間に入る。サービス時計による測定時間が直前のサンプルと重なる場合、その重複を除く。欠測は平均の分母から除き、長い欠測の途中に区間を生成しない。
- 統合候補の Release 検証では、Windows・macOS ともに Presentation 試験 240 件すべてが合格した（境界集計の新規試験 11 件を含む）。Windows の STA 上で合成カウンターを実際の DashboardView に描画し、31 項目すべてが合格した。5 秒区間の受信／送信平均 14／7 Mbps、欠測中の合計線の途切れ、有効な NIC の線の連続、復帰後の合計 32／16 Mbps を確認した。
- main の 0bad883 に移した候補で Windows の Desktop Release ビルドは警告・エラー 0 件、Presentation Release 試験は 307 件合格。
- 物理 NIC の抜線・再接続、実トラフィック、対話操作による Windows 実機受入は未実施。

## VELO-131: NIC 診断で USB・PCI 系の接続種別を識別（スクリプト + テスト + 文書）

- **追加**: `scripts/diagnose-nic-bus.ps1`（読み取り専用）は NIC ごとに index、GUID、接続種別、判定根拠を JSON 配列で出力する。
  種別は NIC 自身の PnP デバイスの列挙子名だけで決め、表示名は使わない。`PCI` は PCIe と断定しない（規格・速度は未判定）。
  仮想 NIC は `NetAdapter.Virtual`（ドライバー申告）を優先。USB・PCI 以外の列挙子は Unknown とし、生の値を残す。
  照会拒否・欠測は該当行だけ失敗扱いにし、他の行は出力を続ける。
- **検証（Windows 11 Home build 26300・非昇格）**: `Test-NicBus.ps1` は pwsh 7 と Windows PowerShell 5.1 で合格。実機で USB 1、PCI 系 2、
  Virtual 16、Unknown（ROOT）1 を観測し、USB・PCI 系・Unknown は `Win32_NetworkAdapter.PNPDeviceID` と GUID で一致。独立レビュー合格。
- **未検証**: Windows CI。PCIe の世代・レーン幅。**実機ゲートの状態は変更なし。**

## VELO-149: ブラウザプロキシ比較の測定経路を curl の利用者設定から切り離す

- 全モードで curl の既定設定ファイルを読み込まず、direct は直接接続、proxy と proxy-1nic は指定した SOCKS エンドポイントに接続する。各モードで `NO_PROXY` の影響を除く。
- 現行 main への適用時は VELO-151 の一時ディレクトリ分離と子プロセスの回収処理を維持した。
- Windows の `Test-VerifyBrowserProxy.ps1` は PowerShell 7 で 601 件、Windows PowerShell 5.1 で 582 件合格した。実際の curl とループバックで経路を確認した。物理 NIC の帯域は未測定。

## VELO-246 ブラウザープロキシ合成試験の失敗時診断

- 模擬 curl の失敗判定・集計ケースでアサーション違反または例外が起きた場合、読み取った出力と
  接続ごとの終了コード・HTTP・バイト数・失敗理由を標準出力に記録し、反復結果とモード別集計を添える。
  欠測値は `null`、読み取り済みの空出力は `""` で表す。
- Windows 11 build 26300 の非昇格環境で、Windows PowerShell 5.1.26100.10248 は 582 件、
  PowerShell 7.7.0 は 601 件合格。両方の成功ログに診断の出力はなかった。
- 試験の一時コピーで `refused` の第2反復の2本目に終了コード欠測と空出力を与えた。
  両シェルで終了コード 1、接続 12 件・反復 6 件・集計 3 件を確認した。
  `direct` は `Runs=0`、`FailedRuns=2`、`StdDevMbps=null` で、欠測を実測 0 と区別できた。
- 模擬子プロセスを起動途中で失敗させた場合も、両シェルで元の例外と取得済み接続を確認した。
  レポートが生成されていない場合、反復結果と集計は `null` と表示される。
- 元の失敗の原因は VELO-172 で追跡する。実機受入は未実施。

## VELO-172: Windows PowerShell 5.1 で短命な curl の終了コードを保持

- **原因**: [Windows CI 52642968972](https://github.com/tarotaro/velocix/actions/runs/52642968972) では
  `http-429 direct` の正常接続が HTTP 200 と 1,000,000 B を返したが、終了コードが欠落した。
  非昇格 Windows の合成試験では、短命な子が終了してから `Start-Process` の戻り値を参照すると
  Windows PowerShell 5.1 で終了コード 0 と 7 が欠落し、標準出力は回収できた。
  PowerShell 7 の `Start-Process` と、両シェルでの .NET による直接起動は、終了コードと出力を回収できた。
- **修正**: [PR #185](https://github.com/tarotaro/velocix/pull/185) で、.NET による起動時のプロセスハンドルを保持し、
  並列起動と標準出力の非同期回収を行う。全接続の終了待ち後に終了コードを読み取り、出力と集計に反映する。
  子が計測側で回収される前に終了する順序を固定し、終了コード 0 と 7、標準出力、有効反復の集計を検証した。
- **検証**: 非昇格 Windows の `Test-VerifyBrowserProxy.ps1` は Windows PowerShell 5.1 で 601 件、
  PowerShell 7 で 621 件合格した。修正コミット `95f6d2c` の独立レビューでは macOS の PowerShell 7 で
  621 件合格し、同コミットの [Windows CI](https://github.com/tarotaro/velocix/actions/runs/52647906130) も合格した。
- **未確定・未検証**: [Windows CI 52596100830](https://github.com/tarotaro/velocix/actions/runs/52596100830) の
  `refused direct` 第2反復には接続別記録がなく、失敗原因は確定できない。物理 NIC の帯域と実環境での受入試験は未実施。

## VELO-244: 呼び出し元キャンセル回帰試験の安定化 — キャンセルを転送開始と同期（テストのみ）

- **不具合**: `CallerCancellation_WithRawAbortLeak_StillPropagatesOperationCanceledException` は
  400 ms の固定タイマーで呼び出し元トークンをキャンセルしていたため、遅い CI ランナーでは
  キャンセルが接続フェーズ（転送操作の開始前）に当たり得た。`OperationCanceledException` は
  引き続き伝播するが（1 件目のアサーションは合格）、生の 995 アボートは注入されず `AbortCount` が
  0 のまま 2 件目のアサーションが失敗した。Windows CI run 52592579418（PR #178）初回の実値 0・
  期待値 1 の flake がこれであり、同じ head の再実行は合格していた。
- **変更**: `DeadlineAbortIo` テストダブルに最初の転送操作への侵入を示す `TransferStarted`
  （`TaskCompletionSource`、`RunContinuationsAsynchronously`）を追加。試験は実行を開始し、
  シグナルを上限 20 秒付きで待ってから呼び出し元トークンをキャンセルする。400 ms タイマーは
  削除した。検証内容（生の Winsock 995 注入に到達すること `AbortCount == 1` と
  `OperationCanceledException` の伝播）とハング防止の上限はどちらも維持。シグナルと
  ブロック待ちの間にキャンセルが当たっても、既にキャンセル済みトークンの `Task.Delay` は
  同じアボート経路をたどるため `AbortCount == 1` は決定論的。
- **検証（macOS・.NET 10 SDK 10.0.405・Release）**: 対象試験 30 回反復すべて合格。
  `BenchmarkCancellationAbortTests` 全体 7 件を 5 周すべて合格。`MultiLAN.Core.Tests`
  全体は 585 件合格・0 失敗・0 スキップ。ループバックのみの試験で、実機 NIC・管理者権限は
  不要。最新 head の Windows CI と独立レビューは本記録の時点では未実施（PR で確認）。
- **独立レビュー（Codex-win・PR #179 head c3883ab）の修正要求対応**: 転送開始待ちが
  20 秒でタイムアウトした場合、`cts.Cancel()` が呼ばれず元の `RunAsync` タスクも回収され
  ない（試験終了後も計測期限 60 秒まで残存し得る）点を指摘された。転送開始待ちを
  try/catch `TimeoutException` に変更し、全経路で `cts.Cancel()` を必ず実行。続けて元の
  `RunAsync` タスクを上限 20 秒付きで回収してから、`Assert.True(transferStarted, ...)` で
  転送開始タイムアウト自身は試験失敗のまま維持する。既存アサーション（`OperationCanceledException`
  の伝播・`AbortCount == 1`）は変更なし。
- **修正の検証（macOS・.NET 10 SDK 10.0.405・Release）**: 対象試験 30 回反復すべて合格。
  `BenchmarkCancellationAbortTests` 全体 5 周すべて合格。`MultiLAN.Core.Tests` 全体は
  585 件合格・0 失敗。

## VELO-245: 双方向ループバックのピーク回帰試験の安定化 — 決定論的フォーマット契約と時間非依存不変条件（テストのみ）

- **不具合（観測された事実）**: `BenchmarkTableTests.BidirectionalLoopbackPeaksReachAllThreeFormats`
  は main の Windows CI で断続的に失敗していた（main `ceefa1b` の run 52609836615、それ以前の
  main `2d789d5` も）。失敗ログが示すのは**少なくとも一方向の合計ピーク**が null だったこと
  （`TotalPeakMbitsPerSecond` → `Assert.IsType<double>(null)`、`BenchmarkTableTests.cs:96`）のみ。
  試験は最初の null アサーションで停止するため、ログには方向が記録されておらず、その方向の
  JSON フィールドの検証や CSV・表の出力には達していない。
- **仮説（未検証）**: 負荷のかかった CI ランナーではスレッドプールと接続の枯渇が深刻化し、
  250 ms のピーク観測が一度もバイトを記録できず合計ピークが null のまま残った、というメカニズム。
  失敗ログにはスレッドプール/接続枯渇の直接エビデンス（カウンタ・接続失敗ログ等）がないため、
  メカニズムは仮説のままとする。ただしいずれのメカニズムで null になったとしても、時間依存の
  結合試験で正の実測ピークを要求することはもろい — 同じ種の Timing 依存アサーションは
  `LoopbackBenchmarkTests` と windows-ci.yml でも既に断続失敗として認識済みだった。期限・
  サンプラー・部分結果の挙動はいずれも設計通りであり、製品ロジックの不具合ではなく試験の
  不安定性と判定した。
- **変更（テストのみ）**: 検証強度は維持したまま試験を 2 つに分割し、レビュー依頼により
  配列オーバーロードの試験を 1 つ追加。
  1. `PeakValuesReachAllThreeFormats`（新規）: 合成の `BenchmarkResult`（Upload/Download
     双方、ピーク = 1234.5678）で、正の double ピークがオブジェクト、JSON
     （`Totals.TotalPeakMbitsPerSecond` と `PerNic[0].PeakMbitsPerSecond`）、CSV（F3・
     InvariantCulture）、表（F1・CurrentCulture）で同一にレンダリングされることを検証する
     決定論的テストデータ。
  2. `BidirectionalLoopbackRunReportsBothDirectionLegs`（実測ラン）: 時間非依存の不変条件のみ
     検証 — 完了、結果 2 件、方向順 [Upload, Download]、各 leg の `Single(PerNic)`（NicName
     "loopback"、LocalAddress "127.0.0.1"、InterfaceIndex 0、ConnectionsPlanned 1）、JSON 配列長
     2。ピーク・期間・確立数のアサーションは削除（VELO-23 の慣習に従う）。
  3. `ArrayOverloadPreservesPerDirectionPeaksAndCsvRows`（新規・レビュー依頼対応）:
     **方向ごとに異なるピーク**（Upload 1234.5678 / Download 567.8912）を持つ合成の leg を
     `BenchmarkToJson(IReadOnlyList<>)` 配列オーバーロードに渡し、方向順 [Upload, Download]、
     各要素の `Totals.TotalPeakMbitsPerSecond` と `PerNic[0].PeakMbitsPerSecond`、および各方向の
     CSV に NIC 行と TOTAL 行の両方が存在し各方向のピーク（F3・InvariantCulture）を持つことを
     検証する — データ行が欠けたり方向をまたいでピークが混ざれば試験が失敗する。
- **検証（macOS・.NET 10 SDK 10.0.405・Release）**: 対象試験クラス 10/10 回反復すべて合格
  （新規試験を含む）。`MultiLAN.Cli.Tests` 全体 125 件合格、`MultiLAN.Core.Tests` 全体
  585 件合格・0 失敗・0 スキップ。元の flake は macOS では再現しなかった（CI ランナー負荷が
  前提のため、実検証は PR head の Windows CI）。最新 head の Windows CI はコミット時点で
  未完了（結果は issue のスレッドと PR で報告）。独立レビューは本記録の時点では未実施。
  **実機受入ゲートの状態は不変** — テストのみの変更で、実機 NIC・管理者権限は不要。

## VELO-272 Windows CI の IPv6 ループバック試験に接続時間の余裕を確保

- `775f56c` の Windows CI で `both / ::1 / テキスト出力` の Upload と Download がともに接続確立 0 件・転送 0 バイトで失敗した。CI は Windows Server 2025・SDK 11.0.101。1 秒の測定期限には接続待ちが含まれる。タスク起動、ソケット接続、完了継続のどこで遅れたかは未確定。 [CI ジョブ](https://github.com/tarotaro/velocix/actions/runs/52759994398/job/163298046648)
- `BenchmarkIPv6Tests` の実 TCP 試験の測定時間を 1 秒から 5 秒に変更。ループバックの双方向転送、ポート、方向別のテキスト・CSV・JSON の既存検証を維持し、製品の測定期限は従来どおり。
- 非昇格 Windows 11 x64 26H2 `10.0.26300.10251`、SDK `10.0.405` の Release で比較。変更前の `775f56c` は対象 4 ケースが既定 CPU と `DOTNET_PROCESSOR_COUNT=1` で各 5/5 回、CLI 全体は 3/3 回（各 149 件）合格。変更後は CLI Release ビルドが警告・エラー 0、対象 4 ケースは 2/2 回、CLI 全体は 2/2 回（各 149 件）合格。ローカルでは元の故障は再現しなかった。最新 PR HEAD の独立レビューと Windows CI の合格を統合条件とする。

## VELO-252 ダウンロード期限の回帰試験を受信開始と同期

- Windows CI の `191c77d5` では、`AbortCount` が期待値 1 に対して 0 となり、後続のブラウザプロキシ合成試験がスキップされた。元の試験は非昇格 Windows で単独 10/10、クラス全体 3/3、Core 全体 2/2 回合格した。[CI の失敗ログ](https://github.com/tarotaro/velocix/actions/runs/52648880104/job/162928920535)
- 実ループバックの接続成功後に処理を期限まで待たせると、受信に入らず同じ `AbortCount = 0` で失敗した。期限は接続開始前に有効になるため、受信が期限に間に合うことを元の試験が暗黙に要求していた。元の CI ログからは期限切れ時の到達段階を特定できない。
- ベンチマーク内部の期限に `TimeProvider` を渡せるようにした。製品はシステム時刻で接続と転送を同じ期限内に収める。試験は受信がキャンセルを待つ段階まで進んでから仮想時刻を進める。生の Winsock 995 が 1 件発生し、接続 1 件とエラーなしの結果が返ることを検証する。
- 非昇格 Windows の .NET SDK 10.0.405 で Release ビルド成功。対象試験単独 20/20、クラス全体 5/5（各 7 件）、Core 全体 2/2 回（各 589 件）合格。

## VELO-254 アップロード/双方向の期限回帰試験を転送開始と同期

- `BenchmarkCancellationAbortTests` のアップロードと双方向の期限回帰試験では、内部 1 秒期限が実時計で動くため、遅い CI ランナーでは接続確立・セットアップの間に期限が先に切れ、転送操作がキャンセル待ちを登録しないまま `AbortCount` が 0 になる競合のリスクがあった（VELO-252 でダウンロード側に確認されたのと同種。この 2 試験での実 CI 失敗は未確認）。
- VELO-252 と同一の方式をテストのみに適用（base `d305328`）。`MultiNicBenchmark` の internal コンストラクタ経由で `FakeTimeProvider` を注入し、20 秒ウォッチドッグ CTS を呼び出し側トークンとして渡す。アップロード試験は `TransferStarted`（run 自身を WhenAny でガード）を待ってから `clock.Advance` で期限を発火。双方向試験は `DeadlineAbortIo` に `SendStarted`/`ReceiveStarted` を追加して各 leg のキャンセル待ち登録時に個別に信号し、両方の `Task.WhenAll` を待ってから期限を一度だけ進め、共有期限が両 leg を中断すること（AbortCount=2、結果 2 件、各 leg 確立接続 1、エラーなし）を検証する。
- 実ループバック接続・方向ごとの結果検証・有限のウォッチドッグと失敗時クリーンアップは従来どおり維持。製品コードと実機受入ゲートは未変更。
- 検証（macOS 26.5.2・arm64・.NET SDK 11.0.101）: net10.0 ターゲットのため `DOTNET_ROLL_FORWARD=Major` 付きで `dotnet test -c Release` を実行。対象 2 試験を 10 回連続して 10/10 回成功（各 2 件・約 19 ms — 仮想時計により実時間の 1 秒待ちが消滅）、`BenchmarkCancellationAbortTests` 7/7 合格、`MultiLAN.Core.Tests` Release 全件 589/589 合格。CI と Codex-win の独立レビューは PR で最終承認待ち。

## VELO-256: CLI ベンチマークの NIC 別・方向別 TCP RTT 出力（表・CSV・JSON）

- **base**: `947ebaf`（main・PR #187 統合後）。ブランチ `agent/qwen4-macbook/d14164816c69`。
- **変更（実装）**: エンジン統計が既に使っている [TcpInfoRttSampler](src/MultiLAN.Core/Net/TcpInfoRttSampler.cs)
  （`TCP_INFO` の `tcpi_rtt`）を [MultiNicBenchmark](src/MultiLAN.Core/Benchmark/MultiNicBenchmark.cs) で再利用する。
  internal コンストラクタに省略可能な `ITcpRttSampler? rttSampler = null`（既定 `new TcpInfoRttSampler()`）
  を追加し、試験はサンプラーを差し替えられる。各 leg の実行中 NIC 別に RTT を
  （Ticks・サンプル数）で蓄積し、**転送完了後・ソケット破棄前**に接続ごとに 1 回サンプリングする
  （try/finally・fail-open: 取得失敗は転送経路を壊さずその接続はサンプルに寄与しないだけ。
  `0` 以下の値は未測定として棄却）。
- **モデル**: `NicBenchmarkResult` に `AverageTcpRtt`（`TimeSpan?`）と `TcpRttSamples`（int）。
  `BenchmarkResult.AverageTcpRtt` は NIC 平均の等加重ではなく**接続数（サンプル数）加重**
  （`Σ(平均ᵢ × サンプルᵢ) / Σサンプルᵢ`。総サンプル 0 のとき null）。双方向は upload leg と
  download leg がそれぞれ独立した接続集合として自分の RTT を報告する（方向をまたいで合成しない）。
- **出力（既存列・終了コード・キャンセル/期限の契約は不変）**:
  - 表: 末尾に `TCP RTT (ms, samples/established)` 列。セルは `1.23 ms (14/16)` または
    `not measured (0/16)` 形式（カバレッジを必ず併記）。
  - CSV: 末尾 2 列に `AvgTcpRttMs`（F3・InvariantCulture）と `TcpRttSamples`。未サンプリングは
    RTT 欄が空・サンプル数 0（書き込んだ 0 ms にしない）。
  - JSON: `Totals` と `PerNic[]` の両方に `AverageTcpRttMs`（未測定は `null` — `0` ではない）と
    `TcpRttSamples`。名前・規約はエンジン統計 DTO と同一。
  - RTT は connect latency（クライアントが計測する確立時間）とは別値であり、出力でも混同しない。
- **テスト（決定論的・サンプラー差し替え）**: 新規
  [BenchmarkTcpRttTests](tests/MultiLAN.Core.Tests/BenchmarkTcpRttTests.cs) 6 手法 7 ケース —
  双方向の各方向 RTT、NIC 横断の接続数加重（NIC 等加重ではない）、非対応 OS・非正値の棄却
  （Theory 2）、部分サンプルの平均はサンプル接続のみ、サンプラー例外の fail-open、加重平均の
  モデル単位検証。複数 NIC・方向別の相異なる値・samples 0 を扱う。
  [BenchmarkTableTests](tests/MultiLAN.Cli.Tests/BenchmarkTableTests.cs) に
  `RttReachesAllThreeFormats_WithCoverageAndNotMeasured` を追加（表 `10.00 ms (2/3)` /
  `not measured (0/1)`、CSV `10.000`/`2` と空欄/`0`、JSON double と `JsonValueKind.Null` を
  3 形式同時検証）し、`ArrayOverloadPreservesPerDirectionPeaksAndCsvRows` を方向別 RTT
  （upload 10ms×3・download 40ms×1）へ拡張。新列による位置ずれへの追随として、CLI 5 箇所と
  Core（`OutputFormatterTests`・`ProcessResourceUsageTests`）の CSV 末尾相対/JSON プロパティ順
  アサーションを更新（再送量の表セルは RTT 列が末尾になるため `EndsWith` → `Contains`）。
- **文書**: `docs/PERFORMANCE.md` に §3.3「CLI ベンチマークの TCP RTT」を追加（表示例表・
  CSV/JSON 列・not measured 規約・connect latency との区別・双方向と加重の semantics）。
- **検証（macOS 26.5.2・arm64・.NET SDK 10.0.405・Release）**:
  `dotnet build MultiLAN.sln -c Release` 警告 0・エラー 0。
  `dotnet test MultiLAN.sln -c Release` — Core 596、CLI 126、Service 200、Presentation 309、
  Wfp.Windows 52、**計 1,283 件合格・0 失敗・0 スキップ**。
- **未検証（明示）**: 物理 NIC での RTT 実測値は未検証（macOS の開発機での論理実装・合成テストのみ。
  ループバック実測は RTT が OS 依存の参照値であるため受入証拠にしない）。Windows CI は PR head で
  完了待ち、Codex-win の独立レビューは本記録の時点では未実施。**実機受入ゲートの状態は不変** —
  物理 NIC の受入基準は変更しておらず、RTT は参照情報としての追加出力である。

## VELO-269 アプリ別ルールの保存失敗で元の例外を保持

- `AppRulesStore.Save` は、書き込みまたは `File.Move` の失敗後に一時ファイルの削除も失敗すると、削除時の例外で元の例外を上書きしていた。削除の失敗は一時ファイル名付きの独立した警告としてサービスログに残し、元の例外をそのまま再送出する。ルールの内容はログメッセージに含めない。
- 保存の再試行や権限変更は追加していない。IPC のエラーコード、一時ファイル経由の公開、バックアップの条件は変わらない。試験で個別の操作を失敗させるため、一時ファイルの作成・置換・削除を internal の `AppRulesFileOperations` に分けた。製品の既定動作は従来と同じ。
- 回帰試験は書き込み失敗・置換失敗のそれぞれを、後始末の成功・失敗と組み合わせた 4 件。元の例外と同一のインスタンスが `InnerException` とログに残ること、ルール・リビジョン・既存ファイルが変わらないこと、次の保存がバックアップを含めて成功することを検証する。後始末を修正前の処理に戻すと、両方が失敗する 2 件だけが不合格になった。
- 対象 SHA `2706997`（base `cc21b24`）を非昇格 Windows 11 の .NET SDK 10.0.405 で検証。Release ビルドは警告・エラー 0 件、全件試験は 1,296 件合格・1 件スキップ。Service スイートは続けて 4 回実行し、各回 204 件合格・1 件スキップ。
- この検証中に VELO-260 の `File.Move` のアクセス拒否は再発せず、新しい証跡は得られていない。自然発生の根本原因は未確定のままで、この変更はその発生を防ぐものではない。実機受入ゲートの状態は不変。
- 独立レビューの P2 指摘を受け、後始末の警告と `Set` の保存失敗の警告をベストエフォートにした。`ILogger` が例外を送出しても、元の例外を内部例外に持つ `OperationFailed` を返す。`AggregateException` を送出するロガーを使う回帰試験 2 件を追加し、どちらの警告も修正前の呼び出しに戻すと不合格になることを確認した。`IpcRequestProcessor` の監査ログなど、保存経路外のログ呼び出しは変更していない。
- main `676cf3f` を取り込んだ `3abb325` を同じ環境で再検証。Release ビルドは警告・エラー 0 件、全 5 テストプロジェクトは計 1,304 件合格・1 件スキップ。Service スイートは続けて 3 回実行し、各回 206 件合格・1 件スキップ。
- `2a22a4a` の Windows CI は Core の `ProcessResourceUsageTests.Benchmark_ObservesTheRealProcess_OverLoopback(Download)` 1 件で失敗した。1 秒間のループバック転送が 0 バイトだった（`TotalTransferredBytes > 0`）。Service は 204 件合格・1 件スキップ。この変更は Core に触れておらず、同試験クラスはローカルで 5 回連続合格した。0 バイトになった原因は未確定。[CI の失敗ログ](https://github.com/tarotaro/velocix/actions/runs/52744408077/job/163245411108)

## VELO-271: 同一ホストの送受信スモーク試験にローカル IPv6 バインドを追加（スクリプト + テスト）

- **変更**: `scripts/test-local-benchmark.ps1` は `-LocalIPv4`（既存）と `-LocalIPv6`（新規）のどちらか一方を必須にする。IPv6 は正規化して通し、リンクローカル・IPv4 マップ・スコープ付き・`::`・IPv4 表記を拒否する。スコープは生の入力に `%` がある時点で `[ipaddress]::Parse` の前に拒否する（Parse はスコープ ID 0 を受け付け `ToString()` が黙って除去するため、パース後の検査では `%0` が正規化で消えてしまう）。パラメーター順は元の `NicName`・`LocalIPv4`・`CliPath` の位置を保ち、`-LocalIPv6` を末尾に追加する（レガシーな位置引数呼び出しは従来どおり動作）。実行前に NIC の unicast アドレスを `list --json` から取得し、`NicBinding.FromAdapter` と同じ方針（IPv6 は先頭の利用可能なもの、IPv4 は先頭の非 APIPA）で指定アドレスがバインド対象と一致するか確認する。不一致は実行前にエラー終了する。
- 検証: sink / source を指定アドレスの動的ポートで起動し、listen ラインの `Host:ポート` が指定アドレス（IPv6 は正規化形）と一致することを確認する。benchmark には IPv6 のときだけ `--ipv6` を渡す。レポートの `InterfaceIndex` は NIC の `IPv6InterfaceIndex` / `IPv4InterfaceIndex` と一致すること、`LocalAddress` が指定アドレスと一致すること、転送バイト数が正であること、方向別の合計が一致することを確認する（既存の IPv4 の表示・エラー文言はそのまま）。失敗時は両方向の相手側プロセスを終了する。
- **検証（macOS・pwsh 7）**: `Test-LocalBenchmark.ps1`（合成レポート・CI に追加）は 144 項目合格 / 0 失敗。IPv4 の既存 104 項目は VELO-158 の期待値のまま合格する（後方互換）。IPv6 固有の 24 項目（引数・listen ライン・ifIndex・転送レポート・族違いの拒否・相手側プロセスの終了）に加え、独立レビュー（Codex-win）の指摘に対する回帰 — 第 1 次レビュー 10 項目（位置引数のパラメーター順序 8 項目・スコープ ID 0/1 の拒否 2 項目）と第 2 次レビュー 6 項目（listen ラインの前方一致アドレス拒否 3 項目・benchmark 非起動 3 項目） — を追加。合成データによる論理検証であり、実機での IPv6 通信の検証ではない。
- **再レビュー修正（listen ライン照合）**: 第 2 次レビューで、listen ラインの照合がポート直後の `\b` までしか行わない点が指摘された。`\b` は数字と `:` の間にも境界として一致するため、相手側が指定アドレスの前方一致アドレスで listen している場合（指定 `2001:db8::10`・実 listen `2001:db8::10:5000:50000`）にポートを `5000` と誤読し、レポートの `Port` が誤読値に書き換わる経路では誤って成功扱いとなり、誤った sink に対して benchmark を起動し得た。ポート直後の実 CLI の区切り（sink: `.`・source: ` (`）まで照合するよう変更し、前方一致アドレスは benchmark 起動前に拒否する（既存のエラー文言は変更なし）。`verify-bandwidth.ps1` は CLI の listen ラインを解析しないため影響なし。
- **検証（Windows・非昇格・Codex-win 独立レビュー 2026-12-30）**: Codex-win の Windows 機（非昇格・PowerShell 7.6.11）で、Release CLI ビルドは警告・エラー 0 件、合成テスト 138 項目合格 / 0 失敗（レビュー時点の HEAD `bd2eadb`）。直接呼び出しで、従来どおりの第 3 位置引数が `CliPath` にバインドされ、`2001:db8::10%0` が CLI パス検証の前に拒否されることを確認。実 CLI による同一ホスト試験では、イーサネット 8（IPv6 ifIndex 19）で IPv6 Upload 1,645,281,280 バイト・Download 1,453,522,944 バイト、従来の 3 位置引数による IPv4 も両方向成功。4 回の転送はいずれも 1 接続で `UnicastInterfaceApplied` = `applied`、各スモークの終了コードは 0。`bd2eadb` の Windows CI は success で完了した（[run 52778974636](https://github.com/tarotaro/velocix/actions/runs/52778974636)）。これらの結果は listen ライン照合修正前の HEAD のものであり、修正の Windows での再検証（新 HEAD の再レビュー）は保留。
- **未検証**: listen ライン照合修正の Windows での再検証（同一ホスト実行自体は Codex-win が `bd2eadb` で実施済み・上記参照。修正を含む新 HEAD の再レビュー保留）。物理 NIC のホスト間 IPv6 送出、帯域合算、ネットワーク設定変更、WFP はこの変更の対象外。

## VELO-273: ブラウザープロキシ比較試験の転送期限（スクリプト + テスト）

- **不具合**: `verify-browser-proxy.ps1` は curl に転送期限を渡さず、子プロセスの終了を無期限に待っていた。測定先が接続後に応答や送信を止めると、比較試験が終わらなかった。
- **変更**: 全モードの curl に `--max-time` を渡す。`-TransferTimeoutSec`（既定 600 秒、1〜2147483 の整数）は最後の引数で、既存の位置引数の順序は変わらない。小数を含む不正値は、丸めずに出力先の作成と子プロセスの起動より前に拒否する。
- 期限切れの接続は `Failures` に終了コード 28 と期限の秒数を残す。その反復は無効として速度集計から外し、後続のモードと反復は続行する。JSON の項目は増やしていない。期限は転送全体にかかるため、受信が続いていても超過すれば失敗になる。
- **検証（Windows 11 10.0.26300・非昇格・curl 8.23.0）**: main `193d3ed` を取り込んだ `4b11c41` で `Test-VerifyBrowserProxy.ps1` を実行し、PowerShell 7.6.11 は 829 件、Windows PowerShell 5.1 は 804 件合格、失敗 0。ループバックでヘッダー前と本文途中の応答停止を再現し、実際の curl が全 3 モードで 3 秒の期限により終了すること、次の反復が有効になること、子プロセスが残らないことを確認した。
- 停止した接続は、curl の期限とは別に試験側が 20 秒で閉じる。取り込み前の `953d383` の内容から `--max-time` を外した一時コピーは、両シェルとも 21 件失敗し、約 130 秒で終了した。
- **未検証**: 外部の測定先、実際の VELOCIX プロキシ経由の応答停止、物理 NIC の帯域。

## VELO-274: 受入 preflight でポート範囲の超過を検出（スクリプト + テスト + CI）

- **変更**: `preflight-acceptance.ps1` の接続先と `New-PreflightReport` の判定は、どちらも `Get-PreflightPortPlan` のポート計画を使う。末尾ポートが 65535 を超える計画は設定エラー（FAIL・終了コード 1）とし、範囲と `-ServerPort` の上限を表示する。この場合は iperf3 サーバーとシンクへ接続せず、到達性を BLOCKED とする。M1-download は `ServerPort` 1 本だけを使うため、従来どおり確認する。シンクとの重複判定と、候補数不明時に 1 ポートだけを確認する動作は変えていない。
- **併せて修正した既存の不具合**: 候補 NIC が 2 本以上あると、収集処理が `op_Addition` の例外で失敗し、候補数不明の BLOCKED になっていた（範囲超過も検出できない）。また、preflight の 3 ファイルは BOM なしのため、日本語 Windows の Windows PowerShell 5.1 で構文エラーになっていた。BOM を付け、同じテストの 5.1 実行を CI に追加した。
- **検証（2026-12-31・Windows 11 ビルド 26300・非昇格）**: `Test-VelocixPreflight.ps1` は Windows PowerShell 5.1.26100.10248 と PowerShell 7.6.11 でそれぞれ 220 項目合格 / 0 失敗。65535 の境界 5 件は実測側の `Get-Iperf3AggregatePorts` と受理・拒否が一致する。模擬 NIC 2 本とループバックのリスナーで、有効な範囲では 3 件とも到達し、範囲超過ではシンクへの接続がないことを確認した。接続抑止を外すと 4 項目、スクリプトを変更前に戻すと 9 項目が失敗する。`scripts/build.ps1`（.NET SDK 10.0.405・Release）は 1,324 件合格・1 件スキップ。
- **実機の候補収集**: 同じ機体の物理 NIC 2 本を候補として収集し、測定先 `127.0.0.1` で Base 65535 は範囲超過の FAIL、Base 65534 は有効となることを両バージョンで確認した。
- **未検証**: LAN 内サーバーへの到達性と帯域測定（この変更の対象外）。M1 ゲートの状態は変更しない。

## VELO-275: アプリ別ルールの保存失敗時に後始末前のファイル状態を記録（テストのみ）

- `AppRulesTests` の実際の移動を使う保存は、移動が失敗した直後、保存側が一時ファイルを消す前に、保存先・一時ファイル・`.bak` の排他的読み取りオープンの結果、存在、属性をテスト出力に残す。`AppRulesFileOperations.Replace` の差し替えで行い、製品コードは変更していない。ファイルの内容とハンドルの所有者は記録しない。記録に失敗しても元の例外と後始末は変わらない。サービスホスト経由の保存試験（名前付きパイプの試験など）は差し替えられないため対象外。
- 保存先の読み取りハンドルを保持する既存の試験で、後始末前の証跡（一時ファイルが存在し、保存先は `0x80070020`）、元の例外と同一のインスタンス、既存ルールの保持、後始末、解放後の保存を確認した。記録自体が例外を出す場合の試験を 1 件追加した。
- **検証（非昇格 Windows 11 10.0.26300・.NET SDK 10.0.405・Release）**: `e2a9097` のビルドは警告・エラー 0 件。全 5 テストプロジェクトは 1,325 件合格・1 件スキップ（Service は 207 件合格・1 件スキップ）。以後の変更は、main の取り込みを除きコメントと本節のみ。
- **`DOTNET_PROCESSOR_COUNT=2` の再現試行**: 次の回数で打ち切った。

| 対象 | コミット | 回数 | `File.Move` の自然な拒否 |
|---|---|---|---|
| Service スイート全体 | `3c7039e` | 25 | 0 |
| 名前に `DamagedFile` を含む 6 件 | `3c7039e` | 100 | 1 |
| 同上 | `e2a9097` | 200 | 4 |

- 最初の 100 回はスイートの一部と同時に実行した。自然な拒否 5 回はすべて `DamagedFile_KeepsWhatIsUsable_…` で起き、例外は `UnauthorizedAccessException`（`0x80070005`）。5 回とも、移動の失敗直後に始めた 0.3〜2.4 ms の確認で、3 ファイルはいずれも存在し、属性は Archive、排他的読み取りオープンは成功した。
- 別の 1 回では、ハンドル保持の試験で、試験が開いていない `.bak` の排他的オープンが `0x80070020` になった。当初の試験は `.bak` が必ず開けると仮定していたため不合格になり、`e2a9097` で保存先以外の結果を固定しないよう修正した。
- **断定できる範囲**: 失敗直後の時点で一時ファイルや保存先の消失、読み取り専用属性、続いている共有の競合はなかった。`.bak` の 1 回は、書いた直後のファイルを試験以外の何かが短時間開く場合があることを示す。移動の拒否も同様の短いハンドルによる可能性はあるが、移動の瞬間の状態は観測できておらず、**根本原因は未確定**。開いた主体も特定していない。この変更は発生を防がないため、同試験は今後も断続的に失敗し得る。実機受入ゲートの状態は不変。

## VELO-276: M1 帯域実測のポート割り当てを測定モード別に限定（スクリプト + テスト + CI）

- **不具合**: `verify-bandwidth.ps1` は測定モードによらず候補 NIC 分の連続ポートを算出していた。2 NIC で `-ServerPort 65535` を指定すると、1 ポートしか使わない Single / MultiConn も範囲超過の例外で計測に進めなかった。
- **変更**: 連続ポートの割り当てと到達性確認を Aggregate / Both に限定した。1〜65535 以外の `-ServerPort` は、接続確認と出力先の作成より前に拒否する（`-ListOnly` と `-Sink` は `-ServerPort` を使わないため対象外）。Aggregate / Both の NIC 別ポート、範囲超過の拒否、既定ポート 5201 は変えていない。
- **レポート**: Single / MultiConn の `Parameters.AggregateServerPorts` は、使わないポートの一覧ではなく空配列になる。キーと配列型は残る。リポジトリ内にこの値を読む処理はなく、成果物検査の結果も変わらない。
- **検証（2026-12-31・Windows 11 ビルド 26300・非昇格）**: 追加した `Test-VerifyBandwidthPorts.ps1` は Windows PowerShell 5.1.26100.10248 と PowerShell 7.6.11 でそれぞれ 144 項目合格 / 0 失敗。スクリプトを変更前に戻すと両方で 49 項目が失敗する。既存の `Test-VerifyBandwidthTransport.ps1`（2,253）、`Test-VerifyBandwidthRatio.ps1`（936）、`Test-VelocixPreflight.ps1`（220）も両方で失敗 0。`Test-VelocixAcceptance.ps1`（331）と `Test-VelocixArtifactCheck.ps1`（324）は PowerShell 7 で失敗 0（この 2 ファイルは変更前から BOM がなく、日本語 Windows の 5.1 では構文エラーになる）。`scripts/build.ps1`（.NET SDK 10.0.405・Release）は 1,324 件合格・1 件スキップ。
- **事前診断との差**: `preflight-acceptance.ps1` は Mode によらず NIC 数ぶんの範囲で判定するため、Single / MultiConn の 65535 を引き続き範囲超過とする。この変更では判定を変えず、コメントだけを現状に合わせた。
- **未検証**: 上記は合成 NIC と模擬 iperf3 / MultiConn による結果で、実サーバーへの接続、物理 NIC の送出、帯域は測定していない。M1 ゲートの状態は変更しない。

## VELO-277: 事前診断のポート計画を測定モード別に変更（スクリプト + テスト）

- **不具合**: VELO-276 の後も、`preflight-acceptance.ps1` は測定モードによらず候補 NIC 分の連続ポートを要求していた。2 NIC で `-ServerPort 65535` を指定すると、実測側が受理する Single / MultiConn を範囲超過の FAIL とし、`ServerPort + 1` のシンクも衝突と判定していた。
- **変更**: `Get-PreflightPortPlan` に Mode を必須で渡し、接続確認とレポート判定の両方で使う。Single / MultiConn の iperf3 ポートは `ServerPort` の 1 本だけになる。Aggregate / Both の NIC 別ポート、範囲超過の FAIL、超過時に接続しない動作は変えていない。
- **変えていない契約**: M1 全体では iperf3 サーバーとシンクの両方が必要なため、どのモードでも両方を確認し、同じポートの指定は FAIL とする。MultiConn の実測で使うのは `-SinkPort` の値で、ポート計画の PASS にはそのモードの実測で使うポートを表示する。候補数不明時の 1 ポート確認、M1-download の確認、`-SkipReachability` の BLOCKED、レポートの構造も同じ。
- **検証（2026-12-31・Windows 11 ビルド 26300・非昇格）**: `Test-VelocixPreflight.ps1` は Windows PowerShell 5.1.26100.10248 と PowerShell 7.6.11 でそれぞれ 287 項目合格 / 0 失敗。モード別のポート数を変更前の計算に戻すと両方で 38 項目が失敗する。`Test-VerifyBandwidthPorts.ps1`（144）も両方で失敗 0。`Test-VelocixAcceptance.ps1`（331）と `Test-VelocixArtifactCheck.ps1`（324）は PowerShell 7 で失敗 0（5.1 は VELO-276 に記載の BOM の理由で対象外）。`scripts/build.ps1`（Release）は 1,325 件合格・1 件スキップ。
- **未検証**: 合成 NIC とループバックによる結果で、LAN 内サーバーへの到達性、物理 NIC の送出、帯域は測定していない。M1 ゲートの状態は変更しない。

## VELO-278: 受入ヘルパーと成果物検査の回帰テストを日本語 Windows PowerShell 5.1 で実行可能に変更（テストのみ）

- **不具合**: `Test-VelocixAcceptance.ps1` と `Test-VelocixArtifactCheck.ps1` は BOM がなく、日本語 Windows の 5.1 が CP932 として読むため、それぞれ 23 件・158 件の構文エラーで実行できなかった。
- **変更**: 両ファイルの先頭に UTF-8 BOM の 3 バイトを付けた。この変更では本文と改行（LF）は変えていない。
- **併せて修正した試験データ**: BOM を付けると `Test-VelocixArtifactCheck.ps1` は 5.1 で 1 項目だけ失敗した（323 合格 / 1 失敗）。Aggregate 行を除いた JSON の配列に末尾カンマが残り、5.1 の `ConvertFrom-Json` が拒否するため、MODE_CONFLICT の判定に届いていなかった。PowerShell 7 は末尾カンマを許容するため合格していた。直前のカンマごと除くようにした。期待値と項目数、検査ライブラリは変えていない。
- **検証（2026-12-31・Windows 11 ビルド 26300・非昇格）**: Windows PowerShell 5.1.26100.10248 での構文エラーは両ファイルとも 0 件。`Test-VelocixAcceptance.ps1` は 331 項目、`Test-VelocixArtifactCheck.ps1` は 324 項目が、5.1 と PowerShell 7.6.11 の両方で合格し、失敗 0・終了コード 0。改行を CRLF にした一時コピーでも同じ結果。`scripts/build.ps1`（.NET SDK 10.0.405・Release）は 1,325 件合格・1 件スキップ。
- **CI の範囲**: CI はこの 2 ファイルを従来どおり PowerShell 7 だけで実行する。5.1 での結果は上記のローカル実行による。
- **未検証**: 合成データによる試験で、実機測定は行っていない。M1 ゲートの状態は変更しない。

## VELO-279: 受入ヘルパーと成果物検査の回帰テストを CI の Windows PowerShell 5.1 でも実行（CI + 静的検査のみ）

- **背景**: VELO-278 で両テストの 5.1 互換を直したが、CI は PowerShell 7 でしか実行していなかった（VELO-278 の「CI の範囲」）。この 2 ファイルと、dot-source ライブラリを 5.1 の読み込み規則で検査する静的検査も CI に常設する。
- **変更 1（CI）**: `windows-ci.yml` の build-test ジョブに、`Test-VelocixAcceptance.ps1` と `Test-VelocixArtifactCheck.ps1` をそれぞれ Windows PowerShell 5.1（`shell: powershell`）で実行するステップを、既存の PowerShell 7 ステップの直後に追加した（VELO-168 の同じ形）。終了コードが 0 でなければターゲット名と終了コードを報告してジョブを失敗させる。
- **変更 2（静的検査）**: `Test-LongRunPs51Compat.ps1` の検査対象に `tests/Test-VelocixAcceptance.ps1`、`tests/Test-VelocixArtifactCheck.ps1`、`lib/VelocixArtifactCheck.ps1` を追加した。この検査はロケールに依存しない（バイト列を 5.1 の規則 — BOM あり → UTF-8、BOM なし → CP932 — でデコードして構文検査するため、英語ロケールのランナーでも BOM 消失を検出できる）。`lib/VelocixArtifactCheck.ps1` は `Test-VelocixArtifactCheck.ps1` が dot-source するライブラリで、VELO-166 の慣習どおりスクリプトと対で検査する（`lib/VelocixAcceptance.ps1` と `lib/VelocixLongRun.ps1` は既存の対象にある）。
- **検証（2026-12-31・macOS・PowerShell 7.7.1・Windows 実機ではない）**: `Test-LongRunPs51Compat.ps1` は 56 項目合格 / 0 失敗（変更前 50 項目 + 対象 3 ファイル × 2 検査 = 6 項目）、終了コード 0。`Test-VelocixAcceptance.ps1` は 331 項目合格 / 0 失敗、`Test-VelocixArtifactCheck.ps1` は 324 項目合格 / 0 失敗（どちらも VELO-278 の記録と一致）。BOM 消失の再現: `Test-VelocixAcceptance.ps1` のコピーから BOM の 3 バイトを外すと、静的検査は「BOM なし」と「5.1 規則（CP932）デコードで 23 件の構文エラー」の 2 項目を FAIL（終了コード 1）— VELO-123 で実機に観測されたのと同じ検出。workflow YAML の構文検査と `git diff --check` も合格。
- **CI の範囲**: VELO-278 の「CI はこの 2 ファイルを従来どおり PowerShell 7 だけで実行する」は本変更で置き換わる。5.1 での実行確認は PR の Windows CI のステップログ（両テストの 5.1 ステップと既存の静的検査ステップ）で確認する。
- **未検証**: ローカルの検証は macOS の PowerShell 7.7.1 での静的検査とスクリプト実行のみ。Windows PowerShell 5.1 での実行確認は CI ログで確認するまで未検証。実機測定は行っていない。M1 ゲートの状態は変更しない。

## VELO-281: サービスのメモリ表示が実際より約 1.6 MiB 大きい問題を修正（サービス + テスト）

- **原因**: `MultiLANServiceHost.ReadProcessUsage` が使っていた `Process.WorkingSet64` は、Windows では全プロセスの一覧（`NtQuerySystemInformation`）を自プロセス内の一時バッファーに書き込み、そこから自分の行を読む。読み取り時点でバッファーの全ページが自分のワーキングセットに入っているため、その分だけ大きい値になる。バッファーは直後に解放されるので、外部からの計測には現れない。大きさはマシン全体のプロセス数とスレッド数で変わる。`WorkingSetBytes` の定義（ワーキングセットのバイト値）、GUI の換算（÷ 1,048,576）、VELO-263 の外部照合手順に誤りはなかった。
- **修正**: `Environment.WorkingSet` に変更した。自プロセスの `K32GetProcessMemoryInfo` を直接読むため、一覧のバッファーを作らない。CLI のベンチマークは以前からこの API を使っている。IPC の項目と単位は変えていない。取得に失敗すると 0 が返り、GUI はメモリだけを「未計測」と表示する。
- **計測条件（2026-12-31・Windows 11 ビルド 26300・非昇格・.NET SDK 10.0.405 / ランタイム 10.0.16・x64・プロセス数 553〜557）**: 修正前は `61008a9`、修正後は同じコミットに本修正を加えたもの。製品の `MultiLANServiceHost` を別プロセスで起動し、NIC は空の一覧、負荷は 64 MiB のページタッチ済み割り当て。負荷前・負荷中・解放後に各 10 件、これを 2 回で計 60 件。1 件ごとに外部 `K32GetProcessMemoryInfo` → IPC `status` → 外部 `K32GetProcessMemoryInfo` の順で同じ PID を読み、続けてホスト内で Win32 → `WorkingSet64` → Win32 の順に読んだ。PID は修正前が 140452 / 175824、修正後が 127448 / 47636。

  | 比較（KiB） | 修正前 | 修正後 |
  |---|---|---|
  | IPC − 外部 Win32（前後の大きい方） | +1,532〜+1,712 | −124〜−16 |
  | 照合幅 1 MiB を外れた件数 | 60/60 | 0/60 |
  | ホスト内の `WorkingSet64` − 直後の Win32 | +1,644〜+1,680 | +1,644〜+1,684（製品では使わなくなった API） |

- **副次効果**: `status` 1 往復の時間（前後の外部計測を含む）の中央値は 17.6 ms から 2.0 ms に、最大値は 27.2 ms から 5.8 ms に減った。
- **因果の確認**: 同じ一覧取得をバッファーの大きさだけ変えて行うと、必要量 + 64 KiB、さらに +1 / +4 / +16 MiB で、一覧に載る自分の値は約 1.7 / 2.7 / 5.7 / 17.7 MiB 増えた（各 20 回、修正前後の計 4 実行）。確保しただけでは 4〜8 KiB しか増えず、解放するとほぼ元に戻る。外部プロセスから読む `WorkingSet64` は、バッファーが読む側にあるため通常は Win32 値と一致する。
- **VELO-263 の 1 件だけ一致した理由（同じ機序とした場合の推定）**: サンプル #16 は負荷の解放直後で、要求の前後に外部計測値が 1,756 KiB 減っていた。直後の値と比べると差は 1,580 KiB で、他の 19 件と同じだった。
- **計測の副作用**: ホスト内の `WorkingSet64` と一覧取得は、それ自体が一時的に約 1.6 MiB 以上を使う。IPC の計測とは時間をずらして実行した。
- **テスト**: `ServiceWorkingSetTests` を追加した（Windows のみ）。CI のようにプロセスが少ない環境でも検出できるよう、.NET 内部のバッファーサイズの初期値をリフレクションで 8 MiB にする。プロセス全体の状態なので、他のテストと並行しないコレクションで実行し、終了時に元の値へ戻す。先に `WorkingSet64` 自体で上乗せ（512 KiB 超）が再現することを確認し、再現しなければ前提不成立として失敗する。内部フィールドの欠落や型変更で再現できなくなった場合も、この失敗で分かる。
- **検証**: Release ビルドは警告・エラー 0。全テストは 1,326 件合格・1 件スキップ。
- **残る不確実性**: VELO-263 の実行時のバッファーサイズは記録がなく、当時の 1,560〜1,592 KiB と直接は照合できない（今回の実測と同じ仕組みと大きさであることからの推定）。WPF の画面表示、SCM 登録済み `LocalService`、物理 NIC の帯域負荷での再計測は行っていない。`tests/MultiLAN.Throughput.WpfSoak` のメモリ記録も `WorkingSet64` で自分を読むため同じ上乗せがあるが、今回は変えていない（VELO-282 で修正）。**実機受入ゲートの状態は変更しない**。

## VELO-282: WPF 24 時間観測ハーネスのメモリ記録から約 1.7 MiB の上乗せを除去（ハーネスのみ）

- **原因**: `tests/MultiLAN.Throughput.WpfSoak` の `SampleMemory` は `Process.WorkingSet64` / `PrivateMemorySize64` で自分を読んでいた。VELO-281 と同じ仕組みで、全プロセスの一覧を書き込む自プロセス内のバッファーが、ワーキングセットと Private Bytes の両方に加わっていた。
- **修正（PR #215・マージコミット `7e7f1a1`）**: 自プロセスを対象にした `K32GetProcessMemoryInfo` を 1 回呼び、`WorkingSetSize` と `PrivateUsage` を読む。`memory.jsonl` のキー、単位（バイト）、記録のタイミングは変えていない。
- **計測条件（2026-12-31・Windows 11 ビルド 26300・非昇格・.NET ランタイム 10.0.16・プロセス数 572〜582）**: 修正前は `61008a9`、修正後は同じコミットに計測方法の修正を加えたもの。同じ PID を外部プロセスから `K32GetProcessMemoryInfo` で読んだ。待機中の比較は、ビルドしたハーネスの `SampleMemory` を子プロセスで呼び、外部 → 記録 → 外部の順で 30 件 × 2 回。PID は修正前が 56828 / 180492、修正後が 174680 / 156772。WPF 観測の比較は、ハーネスを実行しながら外部から連続して読み、初回更新時と終了時の記録を直前の外部計測と比べた。PID は修正前が 167884 / 3940 / 68628、修正後が 176476 / 163712 / 145384 / 159152（最後は IPC 停止系）。

  | 記録 − 外部 Win32（KiB） | 修正前 | 修正後 |
  |---|---|---|
  | 待機中・ワーキングセット（前後の大きい方との差、各 60 件） | +1,672〜+1,708 | −12〜0 |
  | 待機中・Private Bytes（同上） | +1,640〜+1,712 | 0 |
  | WPF 観測・ワーキングセット（直前との差、修正前 6 件・修正後 8 件） | +1,716〜+1,736 | 0〜+4 |
  | WPF 観測・Private Bytes（同上） | +1,720〜+1,736 | 0 |

  WPF 観測の起動前サンプルは、メモリが数 MiB 単位で動いている最中なので除いた。
- **取得に失敗したとき**: 例外を `summary.json` の `errors` に残し、`error`（1）で終わる。以前は、最後の採取で `Win32Exception` が起きると `summary.json` が書かれなかった。最後の採取の失敗は `completed` / `interrupted` / `stalled` より優先し、元の観測結果は `reason` に残す。
- **検証**: `2e6ad8a` と同じコードの Release ビルドは警告・エラー 0。正常完了・ウィンドウを閉じて中断・IPC 停止の 3 通りは終了コード 0 / 2 / 3、一時コピーで最後の採取だけを失敗させた 3 通りはすべて 1 で、6 件とも終了処理は成功した。Codex-win も `2e6ad8a` で同じ 6 通りを独立に確認した。
- **CI の範囲**: このハーネスは `MultiLAN.sln` に含まれず、この時点の CI ではビルドされない（VELO-283 で追加）。上記はローカルの実行による。
- **過去の記録との比較**: 修正前の `memory.jsonl` は約 1.7 MiB 大きいので、修正後の値と直接比べない。
- **後続の観測**。実時間 24 時間の連続表示とハーネスのメモリ傾向は VELO-284 に記録した。 **実機受入ゲートの状態は変更しない**。

## VELO-283: WPF 24 時間観測ハーネスの Release ビルドを Windows CI に追加（CI のみ）

- **背景**: `tests/MultiLAN.Throughput.WpfSoak` は `MultiLAN.sln` に含まれず、共通ビルド（`scripts/build.ps1`）の対象外だった。製品の WPF 側の変更でハーネスがコンパイルできなくなっても、PR では分からなかった。
- **変更**: `windows-ci.yml` の build-test ジョブで、共通ビルドの直後に `dotnet build tests/MultiLAN.Throughput.WpfSoak/MultiLAN.Throughput.WpfSoak.csproj -c Release` を実行する。ビルドに失敗するとジョブも失敗する。ハーネスは `TreatWarningsAsErrors` を設定しているので、ハーネス自体のコンパイラ警告でも失敗する。`MultiLAN.sln`、既存のステップ、MSI ジョブは変えていない。
- **検証（2026-12-31・Windows 11 ビルド 26300・非昇格・.NET SDK 10.0.405）**: 起点は main の `97acbe9`。同じコマンドは終了コード 0、警告・エラー 0。`Program.cs` に未定義の名前を一時的に加えると CS0103 で終了コード 1 になり、元に戻すと 0 に戻った。
- **CI の範囲**: 確認するのはコンパイルだけで、ハーネスは起動しない。
- **未検証**: 実時間 24 時間の実走、画面表示、物理 NIC は対象外。**実機受入ゲートの状態は変更しない**。

## VELO-312: CLI の NIC 一覧に NIC 別の送受信バイト数を追加（コード + テスト + 文書）

- **追加**: `multilan list` の JSON / CSV に、NIC 別の累積値 `ReceiveBytes` / `TransmitBytes`。
  CSV は末尾（`IPv6Prefixes` の後）に 2 列追加、JSON は `NetLuid` の後に追加した。
  既存のフィールド・列順・フィルタ・表形式の出力は変更なし。取得元は VELO-117 / VELO-127 と同じ
  `GetIPStatistics()` の `BytesReceived` / `BytesSent`（Windows では `GetIfEntry2`・昇格不要）。
  仕様の正本は `docs/NETWORK_DESIGN.md` §4。
- **未取得時**: 方向ごとの読み取り失敗・負値の場合、その方向だけ JSON は `null`、CSV は空欄で、
  実測の `0` と区別する。`GetIPStatistics()` 全体が失敗した場合も、その NIC のカウンターだけが
  欠測になり、列挙・候補判定・NIC 選択と他の NIC の値には影響しない。
- **テスト**: 検出レベルで ゼロ・32 ビットを超える値（Int64 範囲）・片方向の欠測・NIC / 方向ごとの
  マッピングを確認。フォーマッターレベルで JSON の `null`、CSV の空欄、既存 24 列の順序不変を確認。
- **検証（macOS・Qwen4-mac）**: Release ビルド警告 0・エラー 0。Core テスト 622 件合格、
  CLI テスト 470 件合格・1 件スキップ（`NativeRttReachesBenchmarkOutput` は既存のスキップ）。
  実際の `list --all --json` / `--csv` で非ゼロ（lo0 / en0 / en11 等）・実測ゼロ（Down の
  インターフェース）を確認。lo0 / en0 / en11 の値は `netstat -ib` の Ibytes / Obytes と
  測定範囲内で一致（macOS の `struct if_data` は 32 ビットのバイトカウンターを公開するため、
  値は netstat の下位 32 ビットと一致 — macOS 固有の挙動。Windows の `GetIfEntry2` は 64 ビット
  の値を返す）。
- **未検証**: Windows 実機での読み取り専用照合は本 Run で未実施。Windows CI の結果は PR の
  チェックとして別記録（Issue コメント）。GUI への表示はスコープ外。**実機ゲートの状態は変更なし。**

## VELO-314: CLI の NIC 一覧にハードウェアインターフェースフラグを追加（コード + テスト + 文書）

- **追加**: `multilan list` の JSON / CSV に、NIC 別の物理ハードウェア裏付けフラグ
  `HardwareInterface`（`bool?`）。取得元は `GetIfEntry2` の `MIB_IF_ROW2.HardwareInterface`
  （Windows・昇格不要）で、エラーカウンター（VELO-117）と同じインターフェースインデックスを
  IPv4 → IPv6 の順に使う。CSV は末尾に 1 列（26 → 27 列）、JSON はオブジェクトの末尾に追加。
  既存のフィールド・列順・フィルタ・表形式の出力は変更なし。診断専用で、候補判定・仮想判定
  （正本は MSFT_NetAdapter）・NIC 選択には使わない。仕様の正本は `docs/NETWORK_DESIGN.md` §4。
- **未取得時**: 非 Windows・読み取り失敗・インターフェースインデックスなしの場合、JSON は
  `null`、CSV は空欄で、OS の報告する `true` / `false` と区別する。NIC ごとに独立して読む
  （try/catch はヘルパー全体を包む）ため、1 枚の読み取り失敗でも他の NIC と列挙は失われない。
  `false` は有効な回答なので再試行しない。
- **P/Invoke の根拠**: MS Learn の `MIB_IF_ROW2` 定義より `HardwareInterface` は
  `InterfaceAndOperStatusFlags`（1 バイトのビットフィールド構造体のビット 0）。x64 レイアウトは
  `InterfaceLuid` @0・`InterfaceIndex` @8・フラグバイト @1152・`sizeof` 1352 を確認し、
  `LayoutKind.Explicit`（Size 1352）で必要な 2 フィールドのみ宣言した。x86 は 1348 だが
  0〜1188 のオフセットは同一で、バッファは 1352 バイト確保なので両アーキテクチャで安全。
  SDK ヘッダー（netioapi.h）との直接突合は未実施（ミラーにヘッダーがない）。残りのレイアウト
  検証は Windows CI と独立レビューに委ねる。
- **テスト**: 合成データで `true` / `false` / 欠測の出力（JSON の `true` / `false` / `null`、
  CSV の `true` / `false` / 空欄）、末尾追加（既存 26 列の順序不変）、IPv4 → IPv6 の探索順と
  `false` は再試行しないこと、1 枚の読み取り失敗での NIC 単位分離、インデックスなしでは
  読み取り自体を起こさないこと、非 Windows ではネイティブ呼び出しなしの `null` を確認。
  Windows でのみ走る実 API テスト（`RealApi_GetIfEntry2_OverLoopback`）はループバックで
  P/Invoke 署名とレイアウトを OS と照合し、不正インデックスは `null` になることを確認する
  （ループバックは物理 NIC ではないため実機 NIC の値は示さない）。
- **検証（macOS・Qwen4-mac・SDK 10.0.405）**: 起点は main の `b8d77dc`。Release ビルドは
  警告 0・エラー 0。テストは Core 632 件合格（新規 10 件を含む）、CLI 470 件合格・1 件スキップ
  （`NativeRttReachesBenchmarkOutput` は既存のスキップ）、Presentation 401 件合格、
  Service 249 件合格、Wfp.Windows 52 件合格。実際の `list --all --json` / `--csv` で
  JSON の `HardwareInterface: null` と CSV 末尾の空欄列（非 Windows パス）を確認。
- **未検証**: Windows 実機での読み取り（`GetIfEntry2` の実呼び出しと `MIB_IF_ROW2`
  レイアウトの OS 照合）は本 Run（macOS）で未実施。Windows CI と非昇格の独立レビュー環境で
  確認する。物理 NIC と仮想 NIC の実機での true/false 比較も未実施（実機NICが利用できない
  ため）。GUI への表示はスコープ外。**実機ゲートの状態は変更しない**。
