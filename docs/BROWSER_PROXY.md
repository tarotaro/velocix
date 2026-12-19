# ブラウザ・一般通信の複数 NIC 利用（ローカルプロキシ）— 利用手順と実機検証記録

対象: VELO-29 / 設計: `docs/adr/0010-local-browser-proxy.md`（§7 のシステムプロキシ自動設定は
`docs/adr/0014-onclick-system-proxy-wininet.md`・VELO-54）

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
- Windows のプロキシ設定・ルート・DNS・アダプター・ドライバーは変更しない（例外: VELO-54 の
  ワンクリックシステムプロキシが**ユーザー単位の WinINET プロキシ 6 値のみ**を、同意・バックアップ・
  検証付き復元を伴って変更し得る — §7 / ADR 0014。それ以外と WinHTTP・マシン全体は不変）。
  プロキシ非対応アプリ・UDP/QUIC は今まで通り Windows が直接通信する（遮断しない）。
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

## 7. ワンクリックシステムプロキシ（VELO-54、ADR 0014）

通常起動のままの Chrome / Edge（WinINET システムプロキシを読む）を VELOCIX 経由にする。GUI / トレイ /
CLI のいずれか 1 操作で、**ユーザー単位（HKCU）の WinINET プロキシ 6 値のみ**を変更する。
昇格は不要。Windows のルート・DNS・アダプター・ファイアウォール・WinHTTP・マシン全体設定は
一切変更しない（§1 の注記・ADR 0014 §決定2）。

### 7.1 使い方

```powershell
# 状態の確認（読み取り専用。競合・方針・バックアップ・現在の値 — 資格情報はマスク済み）
multilan system-proxy status

# GUI: 「システムプロキシ」カードのワンクリック（初回は日本語の同意ダイアログ → 影響範囲・変更内容・復元方法）
# トレイ: 「システムプロキシを有効化 / 無効化」「元の設定に戻す」「診断」
# CLI（実際のレジストリを書き換える — 自動テストでは実行しない）:
multilan system-proxy enable [--port 18080]
multilan system-proxy restore
```

ワンクリックの順序（ADR 0014 §決定6）: **競合チェック → 同意 → サービス待受確認 → 適用 + 検証**。
競合時は同意ダイアログすら出さず、現在値（マスク済み）を示して停止する。サービスプロキシが
待受でなければ `proxy.start` を試し、失敗したら Windows 設定に**何も触れずに**拒否する
（死んだポートを向けない）。

### 7.2 競合（安全停止の条件）

| 競合 | 検出 | 動作 |
|---|---|---|
| 既存プロキシ | `ProxyEnable=1` | 現在値を表示して停止（上書きしない） |
| PAC スクリプト | `AutoConfigURL` あり | 停止（PAC は固定プロキシに優先 — 上書きすると黙って無効化される） |
| WPAD 自動検出 | `AutoDetect=1` | 停止（同上） |
| 組織方針 | ポリシーハイブの**プロキシ関連値名**（`ProxyUser`/`ProxyPass` の値は読まない） | 停止（管理下設定と戦わない） |
| マシン全体強制 | `ProxySettingsPerUser=0` | 停止（ユーザー単位の適用は構造的に不可） |
| バックアップ保留 | 前回適用のバックアップがあり現在値と不一致 | 停止（`restore` を先に。ユーザーの自前設定を消さない） |

VELOCIX **自身が**適用した値は競合扱いしない（バックアップで証明できるため、冪等に成功）。

### 7.3 復元経路（すべて存在厳密・検証付き）

- **停止**: GUI / トレイの「高速化を停止」はシステムプロキシも同時に復元する。
- **手動**: 「元の設定に戻す」（GUI / トレイ）または `multilan system-proxy restore`（冪等）。
- **サービス消失**: 適用中 & 連続 3 回（約 15 秒）の非接続で自動復元（一時的な再起動でフラップしない）。
- **次回起動時**: 前セッションの適用が残っていれば復元を提案（「いいえ」なら適用したまま残す）。
- **終了時**: トレイからの終了のみ（X はトレイへ隠す）。適用中なら復元を提案。
- 復元は**存在（presence）厳密**: 元々無かった値は復元後に消え、空文字は空文字のまま戻る。
  書き戻し後は読み戻しで検証し、不一致ならバックアップを保持して再試行を促す（成功を偽らない）。
- バックアップ: `%LOCALAPPDATA%\VELOCIX\system-proxy-backup.json`（ユーザー単位・MSI は触らない）。
  生値を保持（完全復元のため）。状態ログ `system-proxy.log` は遷移のみ・資格情報なし。

### 7.4 アンインストール後の復元（MSI カスタムアクションはしない — ADR 0014 §決定8）

CI が MSI をインストールしないため、インストーラーに復元コードを置くと未検証コードを出荷する
ことになる。代替経路:

1. GUI を起動すれば**起動時チェックが復元を案内する**（推奨）。
2. `multilan system-proxy restore`（バックアップが `%LOCALAPPDATA%\VELOCIX` にある限り動作）。
3. 手動（バックアップを紛失した場合）: 「設定 → ネットワークとインターネット → プロキシ」で
   手動プロキシ設定をオフにする。またはレジストリを直接修復:
   `HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings` の
   `ProxyEnable` を元値（多くの環境では `0`）に戻し、`ProxyServer` / `AutoConfigURL` / `ProxyOverride` /
   `AutoDetect` を元値に設定（不明な場合は VELOCIX が設定した `ProxyServer=127.0.0.1:18080` 等と
   `ProxyEnable=1` を削除）。変更後はブラウザの再起動（または `InternetSetOption` の代わりとして
   ログオフ/ログイン）で反映される。

### 7.5 対象外（安全なフォールバックのまま）

- QUIC/HTTP3・UDP・システムプロキシを使わないアプリ: 通常通信のまま（遮断しない）。
- プロキシ対応アプリだが明示設定しているもの: 自前の設定がそのまま効く（VELOCIX は触らない）。
- WinHTTP（システムサービスのプロキシ）: 別問題として変更しない。
- NIC 選択と Wi-Fi 扱いは後続サブ issue（本節の範囲外）。

### 7.6 実機検証記録（2026-12-20・Windows 11 x64・CLI 経路・非昇格シェル）

`docs/ACCEPTANCE_RUNBOOK.md` §5.4 のコア経路（有効化 → 適用 → 復元 → ベースライン完全一致）を
CLI 経路で実施。GUI と同じ `SystemProxyManager` を通る。エビデンスは実行側
`artifacts/velo54/`（gitignore 済み・再実行スクリプト `run-acceptance.ps1` 同梱）:

- ベースライン: `ProxyEnable=0`・`ProxyOverride=*.local`・`ProxyServer`/`Proxy`/
  `AutoConfigURL`/`AutoDetect` absent・競合なし・方針値なし・バックアップなし
  （`status-before.txt` / `reg-before.txt`）。
- 適用窓中は一時 `multilan proxy --port 18080` を起動（`Get-NetTCPConnection` で
  `127.0.0.1:18080` LISTEN を確認・完了後停止 — `listener-check.txt`）。
- `enable` → `ProxyEnable=1`・`ProxyServer=127.0.0.1:18080`・`ProxyOverride` は**そのまま保持**・
  バックアップ作成（`reg-after-enable.txt` / `status-enabled.txt`）。
- `restore` → 検証済み復元・バックアップ削除・**レジストリがベースラインと存在厳密に一致**
  （`Compare-Object` 空 — `verdict.txt` PASS / `reg-after-restore.txt` / `status-final.txt`）。
- 状態ログは遷移とマスク値のみ: `applied | port=18080 | server=127.0.0.1:18080` /
  `restored | ...`（`%LOCALAPPDATA%\VELOCIX\logs\system-proxy.log`）。

**未検証（成功扱いにしない）**: GUI 同意ダイアログ + ワンクリック（サービス自動起動を含む）・
トレイ操作・Chrome / Edge の実機経路観察・競合ダイアログの実機表示・サービス消失自動復元・
再起動 + 起動時残留チェック・アンインストール経路 — runbook §5.4 の手順 1/4/5/6。
サービスは非昇格シェルでは起動不可（`Start-Service` 拒否）で、本検証はサービス無しの
CLI 経路。ロジックは SystemProxy / Presentation テスト（計 131 件）でカバー。
