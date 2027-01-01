# ブラウザ・一般通信の複数 NIC 利用（ローカルプロキシ）— 利用手順と実機検証記録

対象: VELO-29 / 設計: `docs/adr/0010-local-browser-proxy.md`

本機能をVELOCIXの主利用経路とする。PC間の直接転送・受信・ベンチマークCLIは、内部エンジンの
診断・開発・受入検証用として残す。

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
直接接続へ戻さない）、`--idle-timeout S`（既定 300 秒。送信・受信の
**どちらにも**転送がない時間がこれに達した接続を閉じる。片方向だけの長いダウンロードは切らない）、`--verbose`。
無通信で閉じた接続は、`--log` / `--verbose` の `error` に `idle timeout: no data in either direction` と残る。

LAN内の大容量WebサーバーでNIC合算を測定する場合だけ、`--allow-lan-for-testing` を追加できる。
これはテスト専用で、通常利用では指定しない。指定時もWindowsのルート・DNS・システムプロキシは変更せず、
対象サーバーへの接続だけを候補NICへ固定する。VPN/Tailscale等の除外とプロキシ自身のループ防止は維持する。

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

各接続は、curl の終了コード 0・HTTP 2xx・受信 1 バイト以上をすべて満たしたときだけ成功とする。1 接続でも
失敗した反復は `Valid=false`・`Mbps=null` とし、接続ごとの理由を `Failures` に残して速度統計から除外する。
`Summary` の `Runs` は有効な反復数、`FailedRuns` は除外した反復数。有効な反復がないモードの平均・中央値・
標準偏差は 0 ではなく null になる（VELO-147）。§3 の記録はこの判定を入れる前の測定値である。

各接続には、接続開始から受信完了までの転送期限がある（既定 600 秒）。測定先が応答や送信を止めると、その接続は
期限で終了し、`Failures` に curl の終了コード 28 と期限の秒数が残る。その反復は無効になり、後続のモードと反復は
続行する。期限は `-TransferTimeoutSec <秒>`（1〜2147483 の整数）で変更できる。停止を早く検出したいときは短くし、
正常な転送に 600 秒以上かかる回線やファイルでは長くする。期限内に終わらない転送は、受信が続いていても失敗になる
（VELO-273）。

各モードの経路は curl の引数で固定する。`direct` はプロキシを使わず、`proxy` / `proxy-1nic` は必ず指定ポートの
SOCKS エンドポイントを使う。プロキシ環境変数（`HTTP_PROXY`・`HTTPS_PROXY`・`ALL_PROXY`・`NO_PROXY`）と curl の
既定設定ファイル（`.curlrc`）は結果に影響せず、変更もしない（VELO-149）。§3 の測定時の環境変数と curl 設定は
記録がないため、当時の経路への影響の有無は確認できない。

## 5. VELO-30 フェーズ2 ハードニングと受入ギャップの扱い

VELO-29 のレビューで残った実装・受入ギャップを、コードで解消できる項目と Windows 実機依存項目に
分離して整理する。コード項目にはテストを追加済み（`LocalProxyServerTests` / `DestinationPolicyTests`）。

### 5.1 IPv6 宛先の NIC 固定方針（コードで確定・テスト済み）

- 方針: **この段階では IPv6 宛先を NIC 固定しない。** 常に通常の Windows ルーティングで Direct 接続する
  （フェイルセーフ）。これは「バインド生成が IPv4 のみ」という副作用ではなく、`DestinationPolicy` の
  明示的なゲート（`DestinationPolicyOptions.AccelerateIPv6`、既定 `false`）として確定した。IPv6 バインドが
  万一バインド集合へ混入しても、IPv6 を誤って固定しない多層防御になっている（判定理由 `ipv6-not-accelerated`）。
- テスト: 公開 IPv6 は IPv6 バインドがあっても（かつ Windows 経路がそのバインド NIC を指しても）Direct、
  SOCKS5/ATYP=4 の IPv6 宛先が Direct で正しく中継されること、フラグ有効化時はバインド有無のフォールバック
  （`no-binding-for-ipv6`）へ戻ることを確認。
- 実機での IPv6 egress-NIC 固定（`IP_UNICAST_IF` の IPv6 版）の実測は、IPv6 を持つ 2 本の物理 NIC と
  十分な受信側が要るため後続フェーズ。本段階では未実装であることを明示する（安全側 Direct で確定）。

### 5.2 NIC の IP 変更・再接続時の挙動（コードで確定・テスト済み）

- 確立済み接続は NIC を移動しない（従来どおり）。NIC 障害やプロキシ停止でも、確立済みソケットは独立に扱う。
- 新規接続: バインド済みローカルアドレスが使えなくなった NIC（IP 変更・抜去でバインド不能）に当たっても、
  エンジンの NIC 横断リトライ（`MaxConnectAttempts >= NIC 数`）で**健全な NIC に自動フェイルオーバー**し、
  接続は壊れない。全 NIC 失敗時は `fallback-direct`（`--no-fallback` で無効化）。テストで確認済み。
- 既知の境界（honest boundary）: バインドは**起動時にスナップショット**する。NIC の **新しい IP を動的に
  取り込む**には現状プロキシの再起動が必要（Service の NIC インベントリとの動的統合は後続。ADR 0010 対象外）。
  この間も安全側（健全 NIC へフェイルオーバー、または Direct）に倒れるため通信は壊れない。

### 5.3 GUI / Windows Service 統合の監査結果

現状（監査）:

- `multilan proxy` は **CLI 専用**のオプトイン起動であり、GUI・Service からの有効化/停止導線は未実装。
- Service の `EngineSession` はエンジンを生成するがプロキシ通信は駆動しない（Phase 4 の設計どおり）。
- IPC は **読み取り専用**（`status` / `nics` / `statistics`）で、プロキシ有効化・状態・停止の書き込みメソッドは
  プロトコルに存在しない（`docs/adr/0004` のとおり書き込みは未導入）。

重要不変条件は**現状でも維持**されている（監査で確認）: プロキシは loopback 専用で、システムプロキシ
（WinINET/WinHTTP）・既定ルート・DNS・アダプター設定を**一切変更しない**。コード上もこれらを変更する API
（`netsh` / `route` / レジストリ `ProxyServer` / DNS 設定 API）を呼ぶ箇所は無い。したがって「GUI/Service 統合が
未実装」であることは安全性の後退ではなく、常駐導線という機能ギャップである。

判定: GUI/Service からのプロキシ制御・NIC 別速度表示・停止時復旧の統合は、IPC 書き込みメソッド追加と
UI 設計・ユーザー承認フローを伴う**後続の独立作業**とし、本 PR の対象外とする（スコープ肥大と未検証実装を避ける）。
既定ルート・DNS・システムプロキシの無断変更は行わない方針を維持。

> **VELO-31 で実装済み**（§6、ADR 0011）。上記の監査は VELO-30 時点の記録として残す。

### 5.4 Windows 実機依存の受入項目（BLOCKED — 手順・成果物形式を整備）

本作業環境は macOS / .NET のみで、Windows 実機・2.5Gbps 超の受信側・物理 NIC 抜去が無い。以下は
**BLOCKED（未実施）**。実施時の手順と成果物形式を定める。

> 本 2 項目 + SCM サービス経由のプロキシ経路（§6.3 の未検証項）の実行手順・権限/物理操作・
> エビデンス保存先・PASS/PARTIAL/FAIL 判定の統合 runbook は `docs/ACCEPTANCE_RUNBOOK.md` §5。
> 成果物パスの計画（`artifacts/velo30/`）は同 runbook で `-OutDir` の指定として明文化する。

1. 物理 NIC 抜去・再接続中の通信継続
   - 手順: 2 NIC で `multilan proxy --log proxy.jsonl --stats-interval 2` を起動 → `verify-browser-proxy.ps1`
     で 8 並列ダウンロードを継続中に、片方の NIC の LAN ケーブルを**物理的に抜く**（アダプター無効化=設定変更は
     しない）→ ~10 秒後に再接続。
   - 期待: 既存接続は壊れても、新規接続が健全 NIC（または Direct フォールバック）に追従し、ダウンロードは継続。
     抜去中の判定が `accelerated(健全NIC)` / `fallback-direct` に寄ること、再接続後に 2 NIC 分散へ戻ること。
   - 成果物（再計算可能な JSON）: `artifacts/velo30/nic-detach.json` に、各フェーズ（抜去前 / 抜去中 / 再接続後）の
     開始・終了時刻、`proxy.jsonl` 由来の route 別件数・NIC 別接続数、`Win32_PerfRawData_Tcpip_NetworkInterface`
     の NIC 別受信バイト増分、ダウンロード成否・所要時間を記録。PASS/FAIL を根拠付きで判定。

2. 2.5Gbps 超の合算スループット（高速化の実証）
   - VELO-29 時点で「分散は NIC カウンターで確認済み、合計帯域向上は未検証」。2.5GbE 1 本の実効上限を超えて
     配信できる**利用許可のある測定先**（LAN 内 10GbE サーバー、または上限の高い自前サーバー）が必須。
   - 手順: §4 の再現手順で direct / proxy-1nic / proxy(2NIC) を各 3 回。NIC カウンターは USB NIC で値を返す
     `Win32_PerfRawData_Tcpip_NetworkInterface` を使用。
   - 成果物: `artifacts/velo30/verify-browser-proxy.json`（各回の NIC 別カウンター増分、合算比、Windows 設定の
     前後比較）。合算 ≳ 単一 NIC 上限を超えれば PASS、律速が相手/経路側なら FAIL(環境要因) として根拠を明記。
   - 現状判定: **BLOCKED**（適切な測定先が未確保）。未実施を成功扱いしない。

### 5.5 回帰（Tailscale/VPN・LAN 除外・HTTPS 非復号・停止後復帰）

ループバック統合テストで維持を確認済み: CGNAT/Tailscale・ULA・`*.ts.net` は Direct、Windows 経路が物理 NIC 以外
（VPN/exit node）なら Direct（`RouteCheck_AcceleratesOnlyViaBoundNics`）、LAN/loopback 除外、HTTPS は不透明中継で
非復号（`HttpConnect_TunnelsOpaqueBytes...`）、プロキシ停止でリッスンポートが解放されクライアントは proxy を失うだけ
（`Dispose_ReleasesListenPort...`）。Windows 設定の前後一致は実機スクリプト（§3）で確認。

## 6. GUI / Windows Service からの有効化（VELO-31、ADR 0011）

### 6.1 使い方

1. `MultiLAN.Service` を起動（SCM 登録済みサービス、または開発時 `MultiLAN.Service.exe --console`）。
2. GUI（`MultiLAN.Desktop`）の「ローカルプロキシ（ブラウザ向け）」カードで **プロキシを有効化** を押す。
3. 確認ダイアログ（待受 `127.0.0.1:18080`・明示設定したアプリのみ対象・Windows 設定は不変・LAN/VPN/Tailscale は
   直接・停止時の影響）で **はい** を選んだときだけ、サービスが loopback で待受を開始する（既定ボタンは「いいえ」）。
4. ブラウザ等に SOCKS5 / HTTP プロキシ `127.0.0.1:18080` を**明示的に**設定する（§2 と同じ。システムプロキシは
   VELOCIX が変更しない）。
5. **プロキシを停止** でポートを即解放（確認なし）。サービス停止でも解放される。有効化は永続化されず、
   サービス再起動後は常に停止状態から始まる。

カードには状態（停止中 / 待受中 / 候補 NIC 待ち / 再開失敗）、待受アドレス、接続カウンター（受付・実行中・NIC 分散・
直接・直接フォールバック・失敗 — 件数であり速度ではない）を表示する。プロキシ経由の NIC 別送受信バイトは既存の
NIC 表・合計転送統計（エンジン統計）にそのまま反映される。

NIC 変化時: 候補 NIC 集合が変わるとエンジン再構築に合わせて同一ポートで自動再待受（確立済み接続は切れ、
クライアントは再接続）。候補 NIC がゼロの間はポートを閉じて「候補 NIC 待ち」、戻れば自動再開。

### 6.2 IPC（プロトコル v1 への追加・後方互換）

| メソッド | 種別 | params | 備考 |
|---|---|---|---|
| `proxy.status` | 読み取り | なし | 状態・待受・カウンター・NIC 別カウンター。`systemProxyModified` は常に false |
| `proxy.start` | 書き込み | `{ "port"?: 1024..65535, "userConsent": true }` | 同意なし→`ConsentRequired`、範囲外→`InvalidParams`、待受失敗→`OperationFailed`（何も有効化されない） |
| `proxy.stop` | 書き込み | なし | 冪等 |

旧サービスは `UnknownMethod` を返し、GUI はトグルを無効化して「このサービスはプロキシ制御に未対応」と表示する。

### 6.3 実機検証記録（2026-12-18、Windows 11、Killer E3100G 2.5GbE + USB Ethernet、非昇格ユーザー）

実サービス（`--console`・実パイプ ACL）+ 実 GUI（UI Automation で操作）で確認した事項:

- パイプ ACL 不具合を発見・修正: 修正前は非昇格 GUI ユーザーが `Access denied`（INTERACTIVE に
  ReadData|WriteData のみ）。修正後（ReadWrite|Synchronize）に接続成功。回帰テスト `PipeAclTests`。
- `proxy.start` 同意なし→`ConsentRequired`、ポート 80→`InvalidParams`、同意あり→`127.0.0.1:18080` のみで
  LISTEN（netstat）。
- curl（`socks5h://` / HTTP CONNECT）で HTTPS 200。LAN 宛て（192.168.1.1）は `direct`。8 並列 × 20 MB の
  ダウンロードで新規接続が 2 NIC に 4/4 分散、NIC 別受信は各約 80 MB（プロキシの NIC 別カウンター）。エンジン統計
  （IPC `statistics`）に同じバイトが反映。
- GUI: 有効化→確認ダイアログ→はい→「待受中 / 127.0.0.1:18080 / 高速化の有効状態: 有効」、停止→「停止中」。
  サービス側監査ログに `proxy.start -> ok` / `proxy.stop -> ok`。
- 停止後: LISTEN なし、プロキシ経由 curl は接続失敗（exit 7）。停止直後の同一ポート再有効化も成功。
- 有効中・停止後とも WinINET `ProxyEnable=0`、WinHTTP「直接アクセス」で不変。

**未検証（成功扱いにしない）**: SCM 登録サービス（LocalSystem）での実行、物理 NIC 抜去中の自動再待受
（ロジックは合成 NIC で結合テスト済み）、2.5Gbps 超の合算スループット（§5.4 BLOCKED のまま）。

## 7. ワンクリック導線：WinINET システムプロキシの明示同意付き利用（VELO-54、バックエンド）

VELO-31 までは「ブラウザに `127.0.0.1:18080` を手動設定」が必要だった。VELO-54 は、利用者の
**明示同意のもと**で Windows 標準の per-user プロキシ設定（WinINET）を一時的に VELOCIX の
ループバックプロキシへ向け、**通常起動の Chrome/Edge をそのまま**高速化経路に載せる導線を目指す。
TLS 復号や Chrome への注入は行わない（§の方針どおり）。

実装状況: **安全性の中核（退避→適用→復元→競合検出）は VELO-54（PR #48）で実装**し、OS 非依存の
ユニットテストで検証済み。**ユーザー導線（GUI 同意ダイアログ・タスクトレイ・終了時復元フック）は
VELO-56（PR #50）で実装**、**GUI NIC 候補の表示/明示/自動選択（`nics.select` IPC）とローカルプロキシ
稼働ゲートは VELO-56 継続（PR #52）で実装** — いずれも §7.4 参照（独立レビュー VELO-55/57/59 合格・
Windows CI 成功済み）。**Windows 実機受入は VELO-58 で部分実施済み**（2026-12-20・PR #50 コードが対象 —
`docs/ACCEPTANCE_RUNBOOK.md` 付録C: WPAD 競合拒否 PASS / トレイ常駐・終了時フック PARTIAL /
Apply・Restore ラウンドトリップ・50×ストレス・サービス停止/アンインストール等は BLOCKED）。
**NIC 選択（PR #52 コード）の実機検証は未実施**。残作業と未検証境界は §7.5〜§7.6 に明示する
（未検証を完成扱いにしない方針）。

### 7.1 設計（`MultiLAN.Core/Net/Proxy/SystemProxy`）

- `WinInetProxySettings`（record）: WinINET の per-connection 設定一式（direct/proxy/auto の各フラグ、
  ProxyServer、ProxyBypass、PAC URL、auto-detect）の値オブジェクト。**復元の「完全一致」は record の
  等価比較で検証**する。
- `ISystemProxyStore`: 生の WinINET 設定の read/write シーム。`IsAvailable`（Windows かつユーザー
  コンテキスト）、`IsManagedByPolicy`（組織ポリシー所有）も公開。**変更できるのは WinINET プロキシのみ**で、
  ルート・DNS・アダプター・Firewall には一切触れない契約。
- `SystemProxyManager`: 状態機械。
  - **同意必須**: `Apply(endpoint, userConsent)` は同意が無ければ何も読み書きしない。
  - **先に退避**: 変更前の設定を捕捉し、`ISystemProxyBackupStore` で**ディスクへ永続化してから**適用する
    （クラッシュしても次回起動で復元可能）。
  - **競合安全**: 既存プロキシ／PAC／auto-detect／組織ポリシーを検出したら**上書きせず停止**し、現在値を返す。
  - **厳密復元**: `Restore()` は退避値を書き戻し、再読込で**完全一致を確認**してからバックアップを消す。
    不一致・書込失敗時はバックアップを保持し、現在値をそれ以上**上書きしない**（GUI は警告＋再試行）。
  - 冪等・ドリフト検出（管理中に第三者が変更した場合を `GetStatus().Drifted` で表面化）。
- `JsonFileSystemProxyBackupStore`: 退避の永続化（`%LOCALAPPDATA%\VELOCIX\system-proxy-backup.json`、
  原子的置換、資格情報・通信本文は保存しない）。壊れたファイルは null 扱いで管理を阻害しない。
- `InMemorySystemProxyStore`: テスト／設計時用のフェイク（unavailable・policy・write 失敗・sticky write を
  再現）。

**per-user（非昇格）の根拠**: WinINET プロキシは HKCU の per-user 設定であり、変更は対話ユーザーの
プロセス（`MultiLAN.Desktop`）で行う。LocalSystem サービスからの HKCU 変更を避けるため、WinINET 変更は
サービスではなくユーザー側 UI プロセスが所有する（管理者権限不要）。

### 7.2 Windows 実装（`MultiLAN.Desktop/SystemProxy/WinInetSystemProxyStore.cs`）

`InternetQueryOption` / `InternetSetOption`（`INTERNET_OPTION_PER_CONNECTION_OPTION`）で per-user の
WinINET プロキシを読み書きし、`INTERNET_OPTION_SETTINGS_CHANGED` + `REFRESH` で**起動中アプリの新規接続へ
反映**する（Chrome 起動オプション不要）。組織ポリシー検出は
`Software\Policies\Microsoft\Windows\CurrentVersion\Internet Settings` を best-effort で参照。
`netsh`・route・DNS・アダプター・Firewall の呼び出しは**無い**。

**正直な境界**: この P/Invoke は参照アセンブリでビルドは通り（Windows CI でのコンパイル＋macOS ローカル
ビルドで確認。CI は `windows-ci.yml` のみで macOS CI は存在しない）。**実機検証（VELO-58・2026-12-20・
付録C.2）**: **Read 経路は実機で動作確認済み**（`Read()`・dwOptionError=0・GlobalFree 経路・実効状態
「auto-detect (WPAD)」の正しい報告）。**Write（Apply/Restore）経路は実機未検証のまま** — 本実機構成では
Win11 既定の WPAD 自動検出が競合となり Apply が安全に拒否されるため clean 基線を作れない（競合安全は
仕様どおり・コード欠陥ではない）。解除条件は付録C.5（ユーザーが自動検出を無効化 or 一回限り変更を承認
→ QA ハーネスで再実行）。

> VELO-56 で `dwOptionError`（オプション単位の部分失敗）を Read/Write 双方で検査し、部分失敗を
> `SystemProxyStoreException` として表面化するよう強化した（独立レビュー VELO-55 の H1-3 対応）。フラグ
> 正規化のラウンドトリップ（H1-1）と `GlobalFree`（H1-2）は実機検証項目として残る（§7.5）。

### 7.3 検証済み（OS 非依存ユニットテスト）

`tests/MultiLAN.Core.Tests/SystemProxyManagerTests.cs`・`JsonFileSystemProxyBackupStoreTests.cs`・
`tests/MultiLAN.Presentation.Tests/BrowserAccelerationViewModelTests.cs`:

- 同意なし／unavailable／組織ポリシーでは**何も変更しない**。
- クリーンな direct 環境で、**退避→VELOCIX プロキシ適用**（退避は変更前の値＝元設定）。
- 既存プロキシ／PAC／auto-detect を**競合として停止**（現在値を保持・返却）。
- 同一エンドポイント再適用は冪等（二重 write しない）、別エンドポイントは再適用し**元の退避は保持**。
- 適用時の write 失敗は**ロールバック**（管理状態にしない、元設定のまま）。
- 復元は**完全一致を検証**してバックアップ消去。書込が反映されない（sticky）／失敗／unavailable では
  **バックアップ保持・現在値を上書きしない・再試行で成功**。
- クラッシュ復旧: 永続化バックアップを別インスタンスが拾って復元。
- バックアップ JSON の全フィールド往復・原子的置換・壊れファイルの非throw。

### 7.4 VELO-56 で実装したユーザー導線（GUI／トレイ／復元フック）

- **GUI カード「ブラウザ高速化を有効化」**（`MultiLAN.Desktop/Views/DashboardView.xaml`、
  `MultiLAN.Presentation/ViewModels/BrowserAccelerationViewModel.cs`）:
  - 明示同意ダイアログ（既定「いいえ」、対象範囲・変更内容・停止時復元・対象外を日本語/英語で明示）。
  - 状態表示（有効/無効/ドリフト/利用不可）、適用中エンドポイント、退避日時、現在の WinINET 設定の診断表示。
  - 停止＝元設定への復元、復元が検証できないときの**再試行導線**（`NeedsRestoreRetry`）。
  - 適用の**再読込検証**（反映されなければ `VerifyFailed` として正直に報告し、成功扱いにしない。独立レビュー
    VELO-55 の M2 対応）。
  - 競合（既存プロキシ/PAC/auto-detect/組織ポリシー）は上書きせず停止し、現在値を表示。
  - **日英ローカライズ**（Core 側の固定日本語メッセージに依存せず、アウトカムを UI 層でローカライズ。L4 対応）。
  - すべて `ISystemProxyControl` seam 越しで、OS 非依存のユニットテスト
    （`tests/MultiLAN.Presentation.Tests/BrowserAccelerationViewModelTests.cs`）で検証。
- **タスクトレイ常駐**（`MultiLAN.Desktop/Tray/VelocixTrayIcon.cs`）: ウィンドウを閉じてもトレイに常駐し
  高速化を維持。メニューは「ウィンドウを開く／ブラウザ高速化を停止して元に戻す／終了」。終了時のみ実アプリ
  終了。
- **アプリ終了時の復元フック**（`MultiLAN.Desktop/App.xaml.cs` `OnExit`）: 終了時に管理中であれば同期的に
  `Restore()` を呼び、停止済み loopback プロキシへブラウザが向いたまま残らないようにする。
- **安全性の強化（VELO-55 独立レビュー対応、`MultiLAN.Core`）**:
  - `SystemProxyManager` の「never throws」契約を厳密化。バックアップストア I/O（Save/Load/Clear）と
    `GetStatus` の live read を try/catch し、例外ではなく結果へマップ（M1）。バックアップを永続化できない
    場合は**プロキシを変更しない**（復元不能な変更を禁止）。
  - `Apply` に再読込検証を追加（M2）。`JsonFileSystemProxyBackupStore` は未知スキーマを破損扱い（L1）。
- **ローカルプロキシゲート（VELO-56 継続レビュー M1 対応）**: ブラウザ高速化の有効化は VELOCIX
  ローカルプロキシが**実際にリッスンしている間のみ**可能（`BrowserAccelerationViewModel` の
  `isLocalProxyRunning` seam、`CanEnable` / `EnableAsync` の実行時再チェック）。プロキシ停止中に管理中へ
  なった場合は明示的な警告（`GateWarningText`）を表示。停止・復元はゲート対象外（復元は接続回復にしか
  ならないため）。
- **NIC の明示/自動選択（VELO-56 継続、`nics.select` IPC メソッド）**: ダッシュボードの候補 NIC 行に
  チェックボックス（明示選択）と「自動に戻す」を追加。選択は IPC の書き込みメソッド `nics.select`
  （同意フラグ必須、旧サービスは `UnknownMethod` → 選択 UI 無効化）でサービスへ渡り、
  `NicSelectionPolicy` が候補インベントリへ射影してエンジン再構築に反映する（**新規接続のみ**に影響、
  確立済み接続は引き移らない、サービス再起動後は自動モードへ戻る）。切断/復旧は selection ∩ 現行候補の
  再計算で自動反映され、利用不可の選択 NIC は警告表示上も区別される（`ActiveNames` / `UnavailableNames`）。
  Wi-Fi は自動モードでは除外のまま（`IsCandidate=false`）で、接続中のみ明示選択できる
  （`IsExplicitlySelectable`、VELO-89）。明示選択時も有線と同じヘルス監視の対象となる。

### 7.5 残作業（未検証・未実装）

1. ~~**複数 NIC 明示/自動選択 UI と結線**~~ — **VELO-56 継続 PR で実装済み**（§7.4 の
   「NIC の明示/自動選択」項、`nics.select` IPC + `NicSelectionPolicy` + ダッシュボードのチェックボックス
   / 自動モード / 切断・復旧時の自動更新 / Wi-Fi 表示）。Wi-Fi の明示オプトインは VELO-89 で実装（実機未検証）。
   **残るもの**: Windows 実機での振る舞い検証（§7.6 項 7 — **未実施**。VELO-58 は PR #50 コードが対象のため
   NIC 選択（PR #52 コード）の実機検証を含まない — 項 3 参照）。クロスプラットフォームのユニット /
   IPC 統合テストは `NicSelectionPolicyTests` / `NicSelectionIpcRequestTests` /
   `NicSelectionHostIntegrationTests` / `DashboardNicSelectionTests` で実施済み。
2. **サービス停止・アンインストール時の確実な復元**（インストーラ連携。アプリ終了フックは VELO-56 で実装済み・
   実機検証は VELO-58 の D-9 が BLOCKED — 付録C.5）。
3. **Windows 実機受入**（§7.6 の受入手順）。**VELO-58 で部分実施済み**（2026-12-20・PR #50 コード `bdc9a81`
   が対象 — 付録C: ゲート B の WPAD 競合拒否 PASS / D-7 トレイ常駐・D-8 終了時フック PARTIAL /
   A・C・D-9・E BLOCKED）。**NIC 選択（PR #52 コード）の実機検証は未実施** — 実サービス稼働下の選択の
   振る舞い・実トラフィックへの効果・切断/復旧時の選択再参加・M1 ゲートの実状態遷移・実無線アダプタでの
   Wi-Fi 表示は VELO-59 独立レビューが未検証として列挙（付録C の「選択: 未実装」は実施対象コミットの
   記述であり、現行 main では UI 実装済み・実機未検証）。

### 7.6 Windows 実機受入手順（未実施項目を成功扱いにしない — VELO-58 で部分実施済み）

`docs/ACCEPTANCE_RUNBOOK.md` の「VELO-54/56 ブラウザ高速化」節（§5.4）に証跡フォーマットを追加済み。
**VELO-58 の実施記録（2026-12-20・PR #50 コードが対象・判定表と解除条件付き）は同 runbook 付録C** —
以下の手順は残項目（A の実通信・C のラウンドトリップ・D-9 のサービス lifecycle・E のストレス・
NIC 選択の実機確認）の正本手順としてそのまま有効。受入は実機で以下を記録する:

1. **通常起動 Chrome/Edge**: 高速化 ON で起動オプションなしに新規接続がプロキシ経由になること。OFF/停止で
   直結へ戻ること。
2. **既存プロキシ/PAC/組織ポリシー競合**: 競合検出で上書きせず停止し、現在値を表示すること。強制プロキシ/
   強制 direct/変更禁止/WPAD × HKCU/HKLM の実測マトリクス（レビュー M3）。
3. **フラグ正規化ラウンドトリップ（H1-1）**: direct→VELOCIX→restore で `Restore` が完全一致検証を通ること。
4. **プロセス健全性（H1-2）**: 連続 Apply/Restore 後にクラッシュしないこと（必要なら PageHeap 併用）。
5. **再起動・サービス停止・アンインストール後の完全一致復元**と証跡。
6. **トレイ常駐/最小化/復元**の実機動作、終了時復元。
7. **NIC 切断/復旧**時に新規接続候補が更新されること、NIC 別カウンターでの分散確認。
8. **非昇格ユーザー**での書き込み成功と、誤った HKCU を書かないこと。
