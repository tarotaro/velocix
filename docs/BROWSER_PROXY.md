# ブラウザ・一般通信の複数 NIC 利用（ローカルプロキシ）— 利用手順と実機検証記録

対象: VELO-29 / 設計: `docs/adr/0010-local-browser-proxy.md`

## 1. 何ができるか（と、できないこと）

- `multilan proxy` は `127.0.0.1:18080`（既定）で SOCKS5 と HTTP CONNECT / 平文 HTTP を待ち受ける。
- 明示的にプロキシを設定したアプリ（Chrome / Edge / curl / ダウンロードツール等）の **新規 TCP 接続**
  を、インターネット宛てなら物理 NIC のどれか 1 本に固定して接続単位で分散する。1 本の接続は
  最後まで同じ NIC を使う（1 接続を複数 NIC に分割はしない）。
- HTTPS は復号しない（トンネルを不透明に中継。証明書はサーバー本来のもの）。
- LAN 内 / loopback / Tailscale（100.64/10・fd7a:115c:a1e0::/48・`*.ts.net`）/ リンクローカル /
  マルチキャスト / IPv6（現状 NIC 固定は IPv4 のみ）/ Windows の経路が物理 NIC 以外（VPN 等）の宛先は、
  **NIC 固定せず通常の Windows ルーティングで直接接続**する（VPN を迂回しない）。
- Windows のプロキシ設定・ルート・DNS・アダプター・ドライバーは変更しない。プロキシ非対応アプリ・
  UDP/QUIC は今まで通り Windows が直接通信する（遮断しない）。
- 速度は回線・ルーター・相手サーバーの上限を超えない。効果が出るのは **複数接続の合計帯域** で、
  単一接続の速度や遅延は改善しない。

## 2. 使い方

```powershell
# 起動（Ctrl+C で停止）。--log は 1 接続 1 行の JSON（宛先・判定・NIC・バイト数のみ。本文は記録しない）
multilan proxy --port 18080 --log proxy.jsonl --stats-interval 5

# curl
curl.exe -x socks5h://127.0.0.1:18080 https://example.com/

# Chrome / Edge（既存プロファイルを汚さないよう専用プロファイルで起動する例）
& "C:\Program Files\Google\Chrome\Application\chrome.exe" --proxy-server="socks5://127.0.0.1:18080" --user-data-dir="$env:TEMP\velocix-chrome"
```

主なオプション: `--strategy rr|weighted|leastconn|adaptive`（既定 rr）、`--nic-exact <ifIndex>`、
`--exclude 203.0.113.0/24,...`、`--exclude-host corp.example,...`、`--no-fallback`（全 NIC 失敗時に
直接接続へ戻さない）、`--idle-timeout S`（既定 300 秒）、`--verbose`。

停止・異常終了時: Windows 設定を変えていないので復元作業は不要。プロキシを設定したクライアントだけが
接続できなくなる（curl は即時 `connection refused`）。クライアントのプロキシ指定を外せば通常通信に戻る。

## 3. 実機検証記録（2026-12-18、Windows 11 x64、Killer E3100G 2.5GbE + USB 2.5GbE、Tailscale 稼働）

両 NIC とも同一ルーター配下 `192.168.0.0/24`、IPv4 既定ルートは 2 本ともメトリック 20。

| 項目 | 結果 |
|---|---|
| curl HTTPS（SOCKS5h / HTTP CONNECT）・平文 HTTP | 200。接続はログ上 2 NIC へ交互に固定 |
| HTTPS 非復号 | プロキシに TLS 実装なし。curl（Schannel、証明書検証有効）で 200＝サーバー本来の証明書で検証成功 |
| Edge（headless、`--proxy-server=socks5://`） | 35 接続すべて accelerated、NIC 2: 17 / USB: 18 |
| Chrome（headless、Wikipedia 読込、DOM 124 KB・title 取得） | 32 接続すべて accelerated、16 / 16 |
| LAN（192.168.0.1） | direct（`excluded-network:192.168.0.0/16`） |
| Tailscale ピア（100.117.224.125） | direct（`excluded-network:100.64.0.0/10`）。NIC 固定しない |
| IPv6（Cloudflare / Google の IPv6 宛先） | direct（`no-binding-for-ipv6`）、通信成功 |
| 強制終了（Stop-Process）後 | プロキシなし通信 200、プロキシ経由は即時拒否（exit 7）、再起動後 200 |
| Windows 設定 | システムプロキシ・既定ルート・DNS サーバーは前後で一致（スクリプトで比較） |
| NIC 切断 | **未検証**（アダプター無効化は設定変更にあたるため未実施。fallback はテストで確認） |

### 複数接続ダウンロード（`scripts/verify-browser-proxy.ps1`、8 並列 × 100 MB、各 3 回）

宛先: Vultr 東京の速度測定用ファイル。NIC カウンターは `Win32_PerfRawData_Tcpip_NetworkInterface`
（`Get-NetAdapterStatistics` は USB NIC で値を返さず、Killer でも遅延するため不使用）。

| モード | 平均 Mbps | 中央値 | 標準偏差 | NIC 受信バイト（各回ほぼ同じ） |
|---|---|---|---|---|
| direct（プロキシなし） | 982 | 887 | 213 | Killer ≈ 873 MB / USB ≈ 0 |
| proxy-1nic（`--nic-exact 26`） | 721 | 607 | 164 | Killer ≈ 873 MB / USB ≈ 0 |
| proxy（2 NIC） | 1033 | 884 | 284 | Killer ≈ 436 MB / USB ≈ 436 MB |

- **分散は NIC カウンターで確認済み**（2 NIC モードで受信がほぼ 50/50）。
- **この宛先では合計速度の向上は確認できない**: どのモードも約 0.6〜1.4 Gbps で、相手サーバー/経路
  側が律速（単一 NIC の上限 2.5 Gbps に届いていない）。ばらつきも大きい。
- 参考（カウンター無効のため受入根拠にしない）: 同日に Cloudflare 速度測定エンドポイント（8 × 50 MB）
  では direct 1.76 / 1.74 / 2.19 Gbps に対し proxy 2.38 / 2.77 / 2.79 Gbps を観測。2.5GbE 1 本の
  実効上限を超える値だが、その回の NIC カウンター取得が不正だったうえ、直後に 429（レート制限）となり
  再測定できなかった。
- 結論: **ブラウザ通信の複数 NIC 分散は動作確認済み。ブラウザ／一般通信の高速化（合計帯域向上）は
  未検証** — 2.5 Gbps を超えて配信できる、利用許可のある測定先（LAN 内 10GbE サーバー、または
  上限の高い自前サーバー）での再測定が必要。

## 4. 再現手順

```powershell
dotnet build MultiLAN.sln -c Release
$cli = "src\MultiLAN.Cli\bin\Release\net10.0\multilan.exe"
Start-Process $cli "proxy --port 18080 --log proxy.jsonl"
Start-Process $cli "proxy --port 18081 --nic-exact <単一NICのifIndex> --log proxy1.jsonl"
.\scripts\verify-browser-proxy.ps1 -Url "<許可された大容量ファイルURL>" -Connections 8 -Repeat 3 -SingleNicProxyPort 18081
```

結果は `artifacts/velo29/verify-browser-proxy.json`（各回の NIC 別カウンター増分と、Windows 設定の
前後比較を含む）。
