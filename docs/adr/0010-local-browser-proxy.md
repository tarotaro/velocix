# ADR 0010: ブラウザ等の通常通信向けローカル SOCKS5 / HTTP CONNECT プロキシ

- 状態: 採択（ユーザーモード段階）
- 日付: 2026-12-18
- 対応 issue: VELO-29、VELO-30（フェーズ2 ハードニング）

## 背景

VELO-11（ADR 0005）は *発信側* でのフォワードプロキシ経由接続、VELO-13（ADR 0006）は
固定上流への *リッスン側* 中継を提供した。どちらも、Chrome / Edge / curl / ダウンロード
ツールなどが自分で宛先を決める一般のインターネット通信を VELOCIX 経由にする手段ではない。
VELO-29 は、ユーザーが明示的に設定したアプリの通常 TCP 通信を、TLS を復号せずに複数の
物理 NIC へ接続単位で分散する第一段階（ユーザーモード）を求める。WFP 透過制御・UDP/QUIC は
別フェーズとする。

## 決定

1. **ローカル専用・認証なしのフォワードプロキシサーバー `LocalProxyServer` を追加する。**
   1 つの loopback ポート（既定 `127.0.0.1:18080`）で SOCKS5（RFC 1928、no-auth、CONNECT のみ）と
   HTTP/1.1 CONNECT・absolute-form の平文 HTTP を先頭バイトで自動判別する。listen アドレスは
   loopback 以外を **構築時に拒否し、オプトアウトを設けない**（認証なしプロキシを外部公開しない）。
   Windows では `ExclusiveAddressUse` でポート横取りを防ぐ。

2. **TLS は一切解釈しない。** CONNECT / SOCKS5 のトンネル確立後はバイト列を不透明に中継する。
   証明書生成・中間者化・SNI 解析・ペイロードのログ出力は行わない。平文 HTTP の転送では
   リクエストヘッドのみを origin-form に書き換え、`Proxy-Connection` / `Proxy-Authorization` /
   `Connection` / `Keep-Alive` を除去し `Connection: close` を付与する（1 上流接続 1 リクエスト）。

3. **宛先ごとに `DestinationPolicy` で Accelerate / Direct / Reject を決める（fail-safe）。**
   - Reject: プロキシ自身の listen ポートへの接続（loopback / 0.0.0.0 / 自 NIC アドレス）＝ループ防止。
   - Direct（通常の Windows ルーティング・NIC 固定なし）:
     - 組込み除外: loopback、RFC 1918、CGNAT `100.64/10`（Tailscale）、リンクローカル、ULA
       `fc00::/7`（Tailscale IPv6 含む）、マルチキャスト、ブロードキャスト/予約、単一ラベル名、
       `localhost` / `.local` / `.lan` / `.home.arpa` / `.internal` / `.ts.net`（MagicDNS）等。
     - ユーザー指定の除外 CIDR / ホスト名サフィックス。
     - IPv6 宛先（VELO-30 で明示ゲート化）: `AccelerateIPv6`（既定 false）がオフの間、IPv6 は
       バインド有無やルート判定に関わらず Direct（理由 `ipv6-not-accelerated`）。バインド集合に IPv6 が
       混入しても固定しない多層防御。IPv6 の NIC 固定実測は後続フェーズ。
     - バインドのないアドレスファミリ（IPv6 固定を有効化した場合のフォールバック → `no-binding-for-ipv6`）。
     - **実ルート判定**: `GetBestInterfaceEx`（読み取り専用）で Windows が選ぶ経路の
       インターフェースが、バインド済み物理 NIC のいずれでもなければ Direct。経路が判定不能なら
       Direct。これにより VPN フルトンネル・Tailscale exit node 等が既定ルートを持つ場合、
       VELOCIX は `IP_UNICAST_IF` でそれを迂回しない。
   - Accelerate: 上記以外。注入された `ConnectionEngine` で NIC 固定（bind + `IP_UNICAST_IF`）して
     接続し、新規接続ごとにエンジンの分散方式で NIC を選ぶ。確立済み接続は NIC を移動しない。

4. **失敗時は通常通信へ戻す。** NIC 固定の全試行が失敗した場合（NIC 切断等）、既定で同じ宛先へ
   Direct で接続する（`fallback-direct`、`--no-fallback` で無効化）。SOCKS5 の UDP ASSOCIATE / BIND
   はコマンド非対応（0x07）で応答し、OS 側では何も遮断しない。DNS は OS リゾルバを使い、DNS 設定を
   変更しない。

5. **Windows の設定を一切変更しない。** システムプロキシ（WinINET/WinHTTP）、ルート、DNS、
   アダプター、ドライバー、ファイアウォールに触れない。クライアントは明示設定（`curl -x`、
   `chrome --proxy-server=...`、アプリのプロキシ設定）した場合のみ経由する。プロキシ停止・
   異常終了時に影響を受けるのはそのクライアントのみで、復元処理は不要。

6. **観測性。** 接続ごとに宛先ホスト/ポート・判定・理由・NIC・方向別バイト数・所要時間・エラー
   のみを `ProxyConnectionRecord` として通知する（CLI `--log` で JSON Lines、`--verbose` で
   stderr）。ペイロード・ヘッダ・Cookie・資格情報は記録しない。`Snapshot()` は NIC 別の接続数・
   アクティブ数・バイト数と Direct/Fallback/Reject/失敗数を返す。

## 対象外 / 後続

- GUI（有効/無効・除外先・NIC 別速度表示）と Service への常駐統合、IPC 公開。
- システムプロキシ自動設定（ユーザー承認と確実な復元設計が前提のため本段階では行わない）。
- WFP 透過制御（Phase 5）、UDP/QUIC/HTTP3（Phase 6、ADR 0009）、IPv6 の NIC 固定。
- NIC の IP 変更・挿抜への動的追従（起動時のバインドで固定。Service の NIC インベントリと統合予定）。
  VELO-30 の範囲: 起動時スナップショットの境界は維持しつつ、バインドが使えなくなった NIC でも新規接続が
  健全 NIC へフェイルオーバーし（エンジンの NIC 横断リトライ）、全滅時は Direct に倒れることをテストで確定。
  新しい IP の動的取り込みには引き続き再起動が必要（後続）。
- エンジンの接続統計は接続ごとに保持され続ける（長時間運転でのメモリ増加。要上限化）。

## 検証

- ループバック結合テスト（`LocalProxyServerTests` / `DestinationPolicyTests` /
  `ProxyRequestReaderTests`）: SOCKS5（IPv4/ドメイン）・CONNECT（早期データ転送）・平文 HTTP の
  書き換え、ループ拒否、組込み除外・ルート判定による Direct、全 NIC 失敗時の fallback / 無効時の
  失敗応答、UDP ASSOCIATE 拒否、認証要求クライアント拒否、2 NIC への分散と固定、除外サフィックス。
- Windows 11 実機検証は `docs/BROWSER_PROXY.md` に記録（`scripts/verify-browser-proxy.ps1`）。
- VELO-30 追加: IPv6 明示ゲート（固定無効時の Direct、バインド有無フォールバック、IPv6 宛先の
  end-to-end Direct 中継）、NIC バインド失効時の健全 NIC へのフェイルオーバー、停止時のリッスンポート解放。
  実機依存項目（物理 NIC 抜去継続、2.5Gbps 超の合算）は `docs/BROWSER_PROXY.md` §5.4 に手順・成果物形式を
  定義し、現状は BLOCKED（環境未確保）。
