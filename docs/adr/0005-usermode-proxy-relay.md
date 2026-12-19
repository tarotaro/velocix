# ADR 0005: Phase 2 ユーザーモード HTTP CONNECT / SOCKS5 プロキシ中継

- 状態: 採択
- 日付: 2026-12-17
- 対応 issue: VELO-11

## 背景

Phase 2 の接続エンジン（ADR 0003）は NIC 固定接続（`INicBoundConnector`）と接続単位分散を
提供するが、通信先へは常に直接接続する。ROADMAP M2 は、許可されたフォワードプロキシ経由の
通信を、Windows 実機の WFP ドライバーや物理 NIC 帯域受入（VELO-10）とは独立して、プロトコル
境界・入力検証・テスト可能な中継処理として整備することを求める。WFP、透過リダイレクト、
管理者権限、Windows ネットワーク設定変更は本 ADR の対象外とする。

## 決定

1. **プロキシ中継は `INicBoundConnector` の装飾として実装する。**
   `ProxyConnector` は内側コネクタ（本番は `NicBoundConnector`、テストはスクリプト化ダブル）を
   ラップし、最終ターゲットではなく *プロキシ* へ NIC 固定ソケットで接続してから、ハンドシェイクで
   同一ソケットをターゲットへのトンネルへ昇格させる。これにより egress NIC 固定（`bind` +
   `IP_UNICAST_IF`）とエンジンのリトライ/キャンセル/タイムアウト契約（ADR 0003）がそのまま保たれ、
   エンジン側の変更は不要になる。

2. **ハンドシェイク本体は `ITcpProxyNegotiator` の seam に分離する。**
   `HttpConnectProxyNegotiator`（RFC 7231 §4.3.6, no-auth）と `Socks5ProxyNegotiator`
   （RFC 1928, no-auth のみ）を実装する。接続済みソケットとターゲット `IPEndPoint` を受け取り、
   プロトコル交換のみを行い、失敗時はソケットを破棄せず例外を投げる（破棄はソケット所有者が担う）。

3. **既定は直接接続のまま、選択は明示的に行う。**
   `ProxyKind { Direct, HttpConnect, Socks5 }` と、構築時に検証する `ProxySettings` を導入する。
   `ProxyConnectorFactory` は `Direct` のとき内側コネクタをそのまま返し（既存挙動を一切変えない）、
   プロキシ種別のときのみ装飾する。CLI は `transfer --proxy http|socks5 --proxy-host --proxy-port`
   で明示選択し、フラグ未指定時は直接接続。公開 API は追加のみで後方互換。

4. **入力検証・タイムアウト・資格情報非漏えいを境界で担保する。**
   プロキシエンドポイント・ポート範囲・ハンドシェイク応答サイズ上限を `ProxySettings` で検証する。
   connect とハンドシェイクは単一のデッドライン（エンジンの `ConnectTimeout`）配下で実行し、呼び出し
   側キャンセルは伝播、タイムアウトは `NicBoundConnector` と同形の `OperationCanceledException` に
   正規化してエンジンがリトライ対象として分類できるようにする。ハンドシェイク応答は上限バイト数で
   打ち切り、HTTP は 1 バイトずつ読んでヘッダ終端でトンネルデータを食わない。認証は提供せず、
   407 の `Proxy-Authenticate` チャレンジや SOCKS5 の生応答バイトは例外メッセージに含めない。
   トンネルのペイロード/TLS 平文はハンドシェイク層を通らないため、ログ・統計・エラーへ出力されない。

## 対象外（本 ADR では扱わない）

- WFP ドライバー、透過リダイレクト、管理者権限、Windows ルーティング/アダプター設定変更。
- プロキシ認証（Basic/NTLM/GSSAPI 等）、プロキシ側 TLS（HTTPS プロキシ）、UDP ASSOCIATE。
- Windows 実機でのサービス登録・物理 NIC 帯域合算の検証（VELO-10 の受入ゲートに委ねる）。

## 検証

ループバック上のスクリプト化プロキシサーバーを用いた結合テストで、正常系トンネル往復、認証拒否、
malformed/truncated 応答、接続切断、キャンセル、per-attempt タイムアウト、ハンドシェイク失敗時の
ソケット破棄、資格情報非漏えいをカバーする。`dotnet build/test MultiLAN.sln -c Release`。
macOS/Linux での検証であり、Windows 実機のサービス登録・WFP・物理 NIC 帯域は検証済みとしない。
