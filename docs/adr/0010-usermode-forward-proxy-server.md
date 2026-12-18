# ADR 0010: ローカル ユーザーモード フォワードプロキシ（ブラウザ含むインターネット全般の複数NICアクセラレーション）

- 状態: 採択
- 日付: 2026-12-18
- 対応 issue: VELO-29

## 背景

これまでの VELOCIX は、`transfer` / `relay`（ADR 0003/0005/0006）で VELOCIX を明示的に通した通信を
接続単位で複数 NIC へ分散できた。一方 Chrome/Edge などのブラウザや一般のインターネット通信は、まだ
自動的に VELOCIX を経由しない。VELO-29 は、ブラウザ・curl・ダウンロードツール等の通常の TCP 通信を、
ユーザーが明示的に有効化した場合に VELOCIX 経由にして複数 NIC を活用できるようにすることを求める。

第一段階はユーザーモードのローカル HTTP CONNECT / SOCKS5 プロキシとし、TLS を復号・中間者化しない。
プロキシ非対応アプリやシステム全体の透過制御（WFP）、UDP/QUIC/HTTP3 は、検証済みのユーザーモード
実装後に別フェーズで扱う。WFP、透過リダイレクト、管理者権限、Windows ネットワーク設定変更は本 ADR の
対象外とする。

既存のクライアント側ネゴシエーター（`HttpConnectProxyNegotiator` / `Socks5ProxyNegotiator`、ADR 0005）は
*上流プロキシへ発信する*側であり、`TcpRelayListener`（ADR 0006）は*固定の上流*へ中継するリッスン側で
あった。本 ADR が追加するのは、クライアントのハンドシェイクから*動的な宛先*を読み取って接続エンジン経由で
開く、サーバー側のフォワードプロキシである。

## 決定

1. **ローカル フォワードプロキシサーバーを `ForwardProxyServer` として実装する。**
   loopback 既定・認証なしで HTTP CONNECT / SOCKS5 の受信接続を受け付け、ハンドシェイクから宛先
   `host:port` を解析し、接続ごとに注入された `ConnectionEngine.OpenAsync` で宛先へ上流接続を開く。
   これにより NIC 固定（`bind` + `IP_UNICAST_IF`）・接続単位分散（既定 Round Robin、`--strategy` で
   Adaptive 等）・リトライ/キャンセル/タイムアウト契約（ADR 0003）がそのまま再利用され、確立済み接続は
   同一 NIC に固定される（途中移動しない）。エンジンのライフサイクルは呼び出し側が所有する。

2. **サーバー側ハンドシェイクは `InboundProxyConnection` に分離する。**
   最初の 1 バイトでプロトコルを判定する（SOCKS5 は `0x05`、HTTP CONNECT は ASCII `'C'`）。HTTP は
   リクエスト行＋ヘッダを CRLFCRLF まで 1 バイトずつ・上限付きで読み（トンネルデータを食わない）、
   `CONNECT host:port` を解析する。SOCKS5 は no-auth のみを受理（他メソッドは `05 FF` で拒否）し、
   CONNECT コマンドのみ対応（BIND/UDP ASSOCIATE は `0x07`）、ATYP は IPv4/IPv6/ドメインに対応する。
   成功時は各プロトコルの成功応答（HTTP `200 Connection Established` / SOCKS5 `REP=0x00`）を返してから
   トンネルへ昇格させる。認証は提供せず、資格情報・ペイロード・TLS 平文はログ・統計・例外に出さない。

3. **双方向中継は `TcpRelayListener` と共有する `DuplexRelayPump` で行う。**
   半クローズ伝播（片方向 EOF で相手の送信方向のみ `Shutdown(Send)` し残りを排出）、全 4 方向への
   per-op アイドルタイムアウト、エラー時の共有トークンキャンセルは 1 実装に集約し、リッスン側中継と
   フォワードプロキシが同一の実証済み経路を使う。TLS を含むバイト列は不透明に中継する（復号しない）。

4. **宛先の除外・ループ防止を `ProxyDestinationPolicy` で境界化する。**
   既定ではインターネットにルーティング可能なパブリック宛先のみを許可し、loopback、LAN（RFC 1918 /
   IPv6 ULA）、link-local、マルチキャスト/未指定、CGNAT 100.64.0.0/10（Tailscale が割り当てる範囲）を
   除外する。これにより VPN/LAN/Tailscale/ループバック通信を物理 NIC へ再発信せず、プロキシを自身の
   リッスンポートへループさせない（自ポートは追加で明示ガード）。宛先が DNS 名のときは通常のシステム
   リゾルバーで解決し（DNS をハイジャックしない）、解決後アドレスにポリシーを適用する。除外された要求は
   プロキシ層でプロトコル準拠の拒否応答（HTTP 403 / SOCKS5 `REP=0x02`）を返し、クライアントは通常の
   接続経路へフォールバックする。各除外カテゴリには明示オプトイン（`--allow-loopback` 等、主に検証用）を
   用意する。

5. **既定は loopback 限定・認証なし・明示オプトイン。**
   `ForwardProxyOptions` は構築時に検証する不変設定（listen エンドポイント、最大同時接続、バッファ、
   接続/アイドル/ハンドシェイクタイムアウト、ハンドシェイク上限バイト、backlog、ポリシー）。listen が
   loopback でなければ `allowNonLoopbackListen` を明示しない限り拒否する。CLI は新規サブコマンド
   `proxy --listen-port N [...]` として追加し、既存コマンドの既定動作は一切変えない。ハンドシェイク全体に
   タイムアウトを課し、沈黙クライアントがスロットを占有しないようにする。同時接続は `SemaphoreSlim` で
   上限管理（バックプレッシャ）、`DisposeAsync` は進行中接続を許容時間 drain してから共有プリミティブを
   破棄する。

## 対象外（本 ADR では扱わない）

- WFP ドライバー、透過リダイレクト、管理者権限、Windows ルーティング/アダプター/DNS 設定変更。
- プロキシ認証（Basic/NTLM/GSSAPI 等）、プロキシ側 TLS、TLS 復号・中間者化。
- 非 CONNECT の HTTP メソッド（絶対形式リクエストの転送）、SOCKS BIND / UDP ASSOCIATE。
- UDP/QUIC/HTTP3（TCP 実装の受入後に別途決定、ADR 0009 参照）。
- Windows 実機でのサービス登録・物理 NIC 帯域合算の検証（実機受入ゲートに委ねる）。

## 検証

ループバック上のエコー/リクエスト応答サーバーを用いた結合テスト（`ForwardProxyServerTests`）で、
HTTP CONNECT / SOCKS5(IPv4・ドメイン) のトンネル往復とエコー、ポリシー拒否（HTTP 403 / SOCKS5 0x02）、
自ポートへのループ拒否、上流到達不能（502 / 0x04）、未知ハンドシェイク拒否、no-auth 未提供拒否、
dispose 時のトンネル破棄、設定検証をカバーする。除外ロジックは `ProxyDestinationPolicyTests` で単体検証する。
さらに実クライアント `curl` で、SOCKS5 経由のローカル HTTP 取得・`--proxytunnel` による HTTP CONNECT
経由のローカル HTTP 取得・自ポートループ拒否を手動確認した。`dotnet build/test MultiLAN.sln -c Release`。

macOS/Linux でのループバック検証であり、egress NIC 固定の実効（どの物理 NIC から出たか）、ブラウザ実機での
複数 NIC 分散、合計帯域向上、Tailscale/VPN 併存、停止後復元は Windows 実機の受入ゲートに委ね、本 ADR では
検証済みとしない。
