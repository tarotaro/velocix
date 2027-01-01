# VELOCIX セキュリティ方針（参照整理）

作成: Qwen4-mac (Multica) / 2026-12-22 (VELO-76)

位置づけ: 本書は VELOCIX のセキュリティ設計・不変条件の**参照整理文書**である。正本は
`docs/ARCHITECTURE.md` §4、`docs/adr/0004`（IPC・§8）、`docs/adr/0010`（ローカルプロキシ）、
`docs/adr/0011`（サービス常駐プロキシ・§6）、`docs/adr/0012`（WFP fail-open）、
`docs/RELEASE_AND_INSTALL.md` §7（配布物の安全不変条件・CI 強制）、
`docs/REQUIREMENTS.md` §5（VPN 共存・セキュリティ要件）。
**本書は設計・受入状態を再判定しない**。実機検証の状態は `docs/ACCEPTANCE_RUNBOOK.md` §0.1。

## 1. セキュリティ不変条件（変更禁止 — CI が反転を検出して失敗するものも含む）

`docs/RELEASE_AND_INSTALL.md` §7 の一覧（manifest の `safety` フラグ / `uninstall.neverTouch`
として機械検証可能）:

1. **Windows Defender / Firewall / Secure Boot / メモリ整合性（HVCI）は常に有効のまま**。
   除外設定の要求・セキュリティ機能の無効化は行わないし、要求もしない。
2. **いかなる配布物にもドライバーを含まない**（WFP は将来ゲート G3 — `docs/DRIVER_DESIGN.md`）。
   MSI の禁止パターン検査（`*.sys` 等）が `scripts/inspect-msi.ps1` で強制される。
3. **インバウンドのネットワークリスナーを持たない**: IPC は ACL 付きローカル名前パイプのみ、
   エンジンはアウトバウンド TCP クライアントのみ。ファイアウォールルールの変更は不要
   （manifest `safety.opensInboundPorts = false` を CI が強制）。ユーザーが GUI で有効化した
   ときのみローカルプロキシが **loopback**（既定 127.0.0.1:18080）で待受する（外部公開なし）。
4. インストールは管理者権限を要する（`installRequiresElevation = true` を CI で強制）。
   コンソールモードは管理者不要（`consoleModeRequiresElevation = false` に pin）。
5. **資格情報・TLS 鍵は保存も転送もしない**。IPC ペイロードにも認証情報を持たせない。
   サービスのファイルログは、資格情報に見える文字列を伏せて書く（`docs/RELEASE_AND_INSTALL.md` §3.3）。
6. 上記 1〜5 は manifest 宣言として CI が検証する（`docs/RELEASE_AND_INSTALL.md` §9）。

## 2. TLS・暗号の扱い（非復号方針）

- プロキシは **TLS を一切解釈しない**: CONNECT / SOCKS5 のトンネル確立後はバイト列を不透明に
  中継する。証明書生成・中間者化（MITM）・SNI 解析・ペイロードのログ出力は行わない
  （`docs/adr/0010` 決定 2・`docs/BROWSER_PROXY.md` §1）。
- 平文 HTTP の転送ではリクエストヘッドのみを origin-form に書き換え、
  `Proxy-Connection` / `Proxy-Authorization` / `Connection` / `Keep-Alive` を除去する
  （`Proxy-Authorization` の上流持ち込みを避ける）。
- 資格情報の保存・転送なし（§1.5）。QUIC/DTLS 等の暗号も終端・復号・MITM しない
  （`docs/adr/0009`/`0014`）。

## 3. 権限と最小権限（`docs/ARCHITECTURE.md` §4）

| 領域 | 方針 |
|---|---|
| サービス | 既定アカウント `LocalService`（最小権限）+ 復旧設定。NIC 情報の読み取りは管理者不要 API が中心 |
| 設定ディレクトリ | MSI が `%ProgramData%\VELOCIX\config` と親の ACL を限定し、一般ユーザーの変更を防ぐ（`docs/RELEASE_AND_INSTALL.md` §4.1）。実機での強制は未検証（G2） |
| GUI | **一切昇格しない**（UAC プロンプトを出さない）。サービス開始/停止は SCM 経由のみ |
| WinINET プロキシ変更 | HKCU の per-user 設定のため**対話ユーザーの GUI プロセスが所有**（LocalSystem からの HKCU 変更を避ける・管理者不要 — `docs/BROWSER_PROXY.md` §7.1） |
| NIC 検出 | 読み取りのみ（`System.Net.NetworkInformation`）。管理者権限不要 |
| WFP 導入時（将来） | 管理者/SYSTEM が必要（G3・明示的承認） |

## 4. IPC セキュリティ（`docs/adr/0004` §8・`docs/adr/0011`）

- 名前パイプ ACL: SYSTEM / Administrators = FullControl、INTERACTIVE = ReadWrite + Synchronize、
  サービス自身の実行アカウント = ReadWrite + Synchronize + CreateNewInstance（VELO-87）、
  それ以外は拒否。実パイプ ACL の強制（非対話ユーザー拒否）は Windows 実機ゲート G2 の検証項目
  （非昇格ユーザーの ACL 不具合は VELO-31 で発見・修正済み — `docs/BROWSER_PROXY.md` §6.3）。
- メッセージはスキーマ検証。サイズ上限は `IpcProtocol`（CI が定数と manifest を突合）。
- プロトコルバージョンは完全一致のみ受理（`MultiLAN.Ipc.v1`・新旧混在は `ProtocolMismatch`
  として明示的に失敗 — 黙って混ざらない）。
- **書き込みメソッドは `proxy.start` / `proxy.stop` / `nics.select` / `apps.rules.set` /
  `engine.strategy.set` のみ**（いずれも
  監査ログ。有効化・変更には同意フラグ必須）。`apps.rules.set`（VELO-103）はアプリ別設定を保存するだけで、
  通信には影響しない。監査ログには件数だけを残し、実行ファイルのパスは書かない。
  `engine.strategy.set`（VELO-294）は対応済みの分散方式の名前だけを受け付け、次回のサービス起動から新規接続の
  NIC の選び方に影響する。現在のサービス起動で読み取った状態に基づかない要求は `Conflict` で拒否する（VELO-296）。保存先の `%ProgramData%\VELOCIX\config` は MSI が一般ユーザーの書き込みを禁止する
  （§3・実機での強制は未検証）。MSI を使わずに登録したサービスでは `docs/BUILD_GUIDE.md` の手順で ACL を設定する。汎用の設定変更書き込みメソッドは持たない（`DEVELOPMENT_STATUS.md`「既知の制約」）。
- `proxy.start` は `userConsent: true` がないと `ConsentRequired` を返して何も有効化しない。

## 5. ローカルプロキシの安全性（`docs/adr/0010`）

- **loopback 専用**: listen アドレスは loopback 以外を構築時に拒否し、オプトアウトを設けない
  （認証なしプロキシを外部公開しない）。Windows では `ExclusiveAddressUse` でポート横取りを防止。
- **ループ防止**: プロキシ自身の listen ポートへの接続（loopback / 0.0.0.0 / 自 NIC アドレス）は
  `DestinationPolicy` で Reject。
- **fail-safe な宛先判定**: 判定不能・対象外（LAN / Tailscale / VPN 経路 / IPv6 / リンクローカル等）は
  常に Direct（通常の Windows ルーティング）。**VPN キルスイッチやセキュリティポリシーを迂回しない**。
  経路判断不能なら適用しない（`docs/REQUIREMENTS.md` §5）。
- **ログの最小化**: `--log proxy.jsonl` は 1 接続 1 行の JSON で**宛先・判定・NIC・バイト数のみ**。
  通信本文は記録しない。
- Windows のプロキシ設定・ルート・DNS・アダプター・ドライバーは変更しない。コード上もこれらを
  変更する API（`netsh` / `route` / レジストリ `ProxyServer` / DNS 設定 API）を呼ぶ箇所はない
  （`docs/BROWSER_PROXY.md` §5.3 の監査で確認）。

## 6. WinINET システムプロキシ変更の安全設計（`docs/BROWSER_PROXY.md` §7）

ワンクリック「ブラウザ高速化」（VELO-54/56）が変更するのは **WinINET の per-user プロキシ設定のみ**。

- **同意必須**: `Apply(endpoint, userConsent)` は同意がなければ何も読み書きしない。
- **先に退避**: 変更前の設定を捕捉し `ISystemProxyBackupStore` でディスクへ永続化してから適用
  （クラッシュしても次回起動で復元可能）。退避を永続化できない場合は**プロキシを変更しない**
  （復元不能な変更を禁止 — VELO-55 レビュー対応）。
- **競合安全**: 既存プロキシ / PAC / auto-detect（WPAD）/ 組織ポリシーを検出したら上書きせず停止。
- **厳密復元**: `Restore()` は退避値を書き戻し、再読込で完全一致を確認してからバックアップを消す。
  不一致・書込失敗時はバックアップを保持し、現在値をそれ以上上書きしない。
- バックアップは `%LOCALAPPDATA%\VELOCIX\system-proxy-backup.json`（原子的置換・
  **資格情報・通信本文は保存しない**）。
- `netsh`・route・DNS・アダプター・Firewall の呼び出しはない。

## 7. WFP のセキュリティ境界（`docs/adr/0012`・`docs/DRIVER_DESIGN.md`）

- 現状 WFP オジェクトは**一切登録しない**（fail-open・never throws）。
- 対象は明示設定プロセスのみ。DNS/DHCP/ARP/IPv6 ND/LAN/VPN/Tailscale/loopback/プロキシ自身はバイパス。
- ドライバー不在・タイムアウト・不正状態・未対応フローでは通常の Windows ネットワークへ
  fail-open（ルート/アダプター設定は変更しない）。
- ドライバーは正式署名要件に従い、テスト署名は開発 VM まで（G1/G3 — 未着手）。

## 8. 配布物の安全検証（`docs/RELEASE_AND_INSTALL.md` §9）

- manifest の `safety` フラグ（ネットワーク設定変更なし・セキュリティ機能無効化なし・
  ドライバー導入なし・インバウンドポートなし・インストールは昇格必須）と
  `uninstall.neverTouch`（Windows ネットワーク設定・Tailscale/VPN・セキュリティ機能・
  宣言ルート外ファイル）を CI が検証し、反転を検出して失敗する。
- CI がビルドする MSI は**未署名**で、CI はインストールしない。署名（G1）・実機インストール
  検証（G2）は別ゲート。
- **コード署名（G1）の方針と CI 適用境界**は VELO-94 で確定: 署名方針の SSOT は
  `docs/adr/0017-code-signing-policy-g1.md`（機械可読宣言は manifest `signing` セクション）。
  対象 = publish ペイロード内の全 PE + MSI、`*.sys` は除外（G3 の attestation/WHQL 経路）、
  タイムスタンプ必須。`Test-SigningPolicy`（任意 OS・CI 組み込み）が未署名成果物の公開防止
  ゲート（CI 成果物名 + ワークフロー突合・fail-closed）と `verifiedSignedArtifacts = false`
  pin を静的強制し、`inspect-msi.ps1`（Windows）がビルド済み MSI の実際の署名状態
  （`NotSigned` 必須）を照合する。**実署名は行っていない**（G1-b は未着手・BLOCKED —
  証明書は存在せず、CI は一切署名しない）。詳細は
  `docs/RELEASE_AND_INSTALL.md` §8.1。
- アンインストールは宣言ルート（`installRoot` / `startMenuRoot`）に限定し、
  ユーザーデータ（ProgramData / LOCALAPPDATA）は保持する。

## 9. 脆弱性の報告

本リポジトリは**非公開（private）**であり、脆弱性報告の手順（報告先・受付フロー・
対応方針）は定めていません。これは VELO-76 の報告どおり**所有者判断が必要な未確定項目**の
1 つです（`LICENSE` の種別確定と同じくリポジトリ所有者の判断を要する）。
重大な不変条件の**反転**（§1）を見つけた場合は、CI が検出すべき項目として即座に
チーム内（Multica issue）で報告してください。

## 10. 検証状態（正本へのポインタ — 再判定しない）

- 上記の多くは OS 非依存ユニットテスト + クロスプラットフォーム結合テストで検証済み
  （`docs/BROWSER_PROXY.md` §5.5/§7.3 等）。
- 実パイプ ACL の強制・SCM ライフサイクル・イベントログ・WinINET Apply/Restore の実機動作・
  実機での競合検出行列は **Windows 実機ゲート（G2・付録C）の検証項目**であり、すべて
  PARTIAL / BLOCKED のまま（`docs/ACCEPTANCE_RUNBOOK.md` §0.1/§2・付録C）。
  未検証の安全主張を完了と書かない（`docs/RELEASE_AND_INSTALL.md` §8 ゲートルール）。