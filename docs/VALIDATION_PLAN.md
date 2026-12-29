# ユーザーモード帯域合算 検証方針（Phase 1 / M1 ゲート）

作成: opencode-win (Research & QA) / 2026-12-16
Rev 2: Claude 独立レビュー (2026-12-16) の F1–F6 および Codex 指示（単一宛先への接続単位分散・5 回反復の CoV・LAN 内 10GbE サーバー前提）を反映。
Rev 3: PR #1 コードレビュー (Claude, 2026-12-16) の B1（MultiConn の Connect 前 IPv4 `IP_UNICAST_IF` 適用）と N1–N5（最速 NIC 基準＋効率併記、ゲート根拠の表示・JSON 永続化、静寂閾値の相対化、MultiConn 到達性事前チェック・接続タイムアウト、IPv4 限定の明記）を反映。
目的: Windows 11 x64・複数物理 NIC・Tailscale 共存を前提に、**ユーザーモード（ドライバーなし）で複数 NIC の帯域合算が実現できるか**を、計測で実証する。実証前に WFP ドライバへ進まない（指示書・スクワッドルールのゲート）。

## 0. M1 ゲートの前提条件（必須）

1. **LAN 内 10GbE サーバー構成を必須とする。** 同一サブネット/同一ルーター（検証想定: 両 NIC → Archer BE900）で合算を測ると上流が単一 WAN であるため、純粋なリンク合算を示せない。測定先は LAN 内の許可された iperf3 サーバー（10GbE 推奨）とし、**結果は「リンク合算の実証」であって「インターネット速度が倍になる」実証ではない**ことを報告に明記する。
2. **5 回反復と CoV（標準偏差/平均）を必須とする。** 1 回の測定で合算を主張しない。
3. **送出検証（NIC カウンタ）を全テストで必須とする。** bind だけでは送出 NIC は保証されない（R1）。対象 NIC のカウンタ増分 >= 0.9 x アプリ転送量、かつ Single モードでは対象外 NIC がノイズ閾値（既定 1 MB）以下の増分であること。
4. 初回は必ず `-ListOnly` を実行し、Killer E3100G と USB 2.5GbE が候補に入ることを確認してから計測へ進む（F5: 物理 NIC 判定は MSFT_NetAdapter の Virtual / ConnectorPresent / HardwareInterface を主、文字列一致は補助。PhysicalMediaType は USB NIC で 802.3 を返さない個体があるため有線フィルタは 802.11 除外方式）。

## 1. 検証する仮説

| # | 仮説 | 検証方法 | 成功判定 |
|---|---|---|---|
| H1 | NIC ごとの明示バインド（`bind` + `IP_UNICAST_IF`）で、トラフィックが想定 NIC から送出される | NIC カウンタ増分（`Get-NetAdapterStatistics` の `SentBytes`/`ReceivedBytes`）をテスト前後で比較 | 対象 NIC の増分 >= 0.9 x アプリ転送量。Single モードでは対象外 NIC も閾値以下 |
| H2 | 複数接続を NIC 間で分散すると、合計スループットが単一 NIC を超える | 単独 NIC と複数 NIC 同時（Aggregate）の比較測定、5 回反復 | **Aggregate 平均 >= 1.8 x Single 平均（2 NIC 構成）、CoV <= 0.10、全テスト送出検証合格** |
| H2b | **同一宛先への複数接続を接続単位で複数 NIC に分散できる（製品 ConnectionPlanner の機構）** | MultiConn モード: 同一 server:port へ NIC ごとの複数接続を張り、**各ソケットは Connect 送出前に IPv4 `IP_UNICAST_IF`（htonl(ifIndex)）を適用**（B1・Rev 3 で実装）、接続ごとに NIC が使われることをカウンタで確認 | 全 NIC でカウンタ増分 >= 0.9 x 当該 NIC のアプリ転送量、かつ全 NIC で転送量 > 0（分散成立） |
| H3 | Tailscale（wintun）との共存で相互干渉しない | Tailscale Up 状態で H1/H2/H2b を再実行＋Tailscale 通信確認 | 分散が正常かつ `tailscale status`/ping が正常 |
| H4 | 検証後にネットワークが正常へ復元する | 検証終了後・ツール停止後の connectivity 確認 | 通常通信（DNS/HTTP/ファイル共有）が回復 |

## 2. 検証環境（想定）

- Windows 11 x64、ASRock X670E Taichi 相当。
- 物理 NIC: Killer E3100G 2.5GbE（オンボード）＋USB Ethernet 2.5GbE（現在 Up）。Killer Wi-Fi 6E AX1675x は任意（既定除外）。
- ルーター: TP-Link Archer BE900 相当（同一ルーター接続）。
- **測定先: LAN 内 10GbE サーバー（必須・許可済み）。** 第三者 Speedtest 等への自動大量通信は行わない（Ookla は公式アプリ/ブラウザで実機テスト）。
- Tailscale: Up。TAP-Windows / Wi-Fi: Disconnected（現状）。
- iperf3 サーバー: LAN 内サーバーで **NIC 数ぶん** `iperf3 -s -p 5201` / `iperf3 -s -p 5202`（…）を起動（Single は `-ServerPort`、Aggregate は NIC i が `-ServerPort + i` に接続する。標準 iperf3 サーバーは同時に 1 テストしか受け付けず、同一ポート共有では 2 本目が失敗する — VELO-27 で実機確認）＋ MultiConn 用には `verify-bandwidth.ps1 -Sink` を別ポートで並行起動。`multilan sink` は iperf3 と非互換（iperf3 クライアントは応答待ちになる。スクリプトは `DurationSec + 60` 秒で打ち切る）。

## 3. 測定方法

### 3.1 ツール

- `verify-bandwidth.ps1` Rev 3（添付）: NIC 検出・候補フィルタ（F5 対応）・Single / Aggregate / **MultiConn** モード、`-Reverse`（F6: download 方向）、NIC カウンタ自動検証（F1: 閾値 0.9＋対象外 NIC 静寂確認、N3: 静寂閾値は max(1 MB, 対象転送量 x 0.5%)）、CoV 算出と定量ゲート判定（F3/N1: 最速単独 NIC 基準＋合算効率併記、N2: ゲート根拠の JSON 永続化）、JSON/CSV 出力、`-ListOnly` 事前確認、`-Sink`（MultiConn 用 TCP レシーバー）。**MultiConn は各ソケットで Connect 送出前に IPv4 `IP_UNICAST_IF`（htonl(ifIndex)）を適用し、宛先到達性事前チェック＋接続タイムアウト 10 秒を備える（B1/N4・Rev 3）。IPv4 のみ（N5）。**
- iperf3（`-B` バインド、`-P` 並列ストリーム、`-R` 逆方向、`-J` JSON、`-O 3` ウォームアップ除外）。
- 任意: pktmon / Wireshark でパケットレベル確認（H1 の裏付け、特に `IP_UNICAST_IF` 適用確認）。

#### クロスプラットフォーム CLI（`multilan`）による双方向測定（VELO-35）

`verify-bandwidth.ps1`（Windows 専用）とは独立に、`multilan` CLI 自体が upload・download 双方向の
ユーザーモード測定を提供する。macOS/Linux/Windows で同一の決定論的ユニット／ループバック結合テストが
走り、実機ゲート前の回帰検証に使える。

- **upload（既定）**: `multilan benchmark --host <ip> --port <N> --direction up`。クライアントが
  ペイロードを送出し送信バイトを集計する。受信側は `multilan sink`（または iperf3 サーバー）。
- **download**: `multilan benchmark --host <ip> --port <N> --direction down`。クライアントが
  リモートから送出されたバイトを読み取り受信バイトを集計する。送出側は `multilan source`
  （または iperf3 逆方向 `iperf3 -s` に対する `-R`）。
- NIC 固定（`--nic` / `--nic-exact`）、複数 NIC 分散（`--strategy`）、`--duration` によるキャンセル／
  タイムアウト、per-NIC 統計、JSON/CSV 出力は両方向で共通。download 方向の JSON は per-NIC に
  `BytesReceived` / `Direction` と総計 `TotalBytesReceived` / `TotalTransferredBytes` を追加する
  （既存の `BytesSent` / `TotalBytesSent` フィールドと CSV の先頭列順は不変）。`MbitsPerSecond` は
  測定方向のバイト（upload=送信、download=受信）から算出される。
- **ベンチプロセス自身の CPU・メモリ（VELO-121）**: 両方向の JSON 末尾に `ProcessUsage`、CSV 末尾に 6 列を出力する。
  対象は `multilan benchmark` のプロセスだけで、対向（`sink` / `source`）やマシン全体の負荷ではない。

  | JSON（`ProcessUsage`） | CSV | 定義・単位 |
  |---|---|---|
  | `CpuTimeMs` | `ProcessCpuTimeMs` | 測定区間の user + kernel CPU 時間の差（ミリ秒） |
  | `CpuPercentOfOneLogicalProcessor` | `ProcessCpuPercentOfOneLogicalProcessor` | CPU 時間 ÷ `DurationSeconds` × 100。論理プロセッサ 1 個の全使用 = 100（100 を超えうる） |
  | `CpuPercentOfAllLogicalProcessors` | `ProcessCpuPercentOfAllLogicalProcessors` | 上の値 ÷ `LogicalProcessorCount` |
  | `LogicalProcessorCount` | `LogicalProcessorCount` | プロセスが使える論理プロセッサ数 |
  | `WorkingSetStartBytes` / `WorkingSetEndBytes` | `ProcessWorkingSetStartBytes` / `ProcessWorkingSetEndBytes` | 測定区間の直前 / 直後のワーキングセット（バイト）。ピーク値ではない |

  プロセス全体の値なので NIC には割り当てず、CSV では `TOTAL` 行だけに入れて NIC 行は空欄にする。取得できない値は
  JSON が null、CSV が空欄、表が `n/a`（0 は実測の 0）。理由は `ProcessUsage.Errors` に入り、転送結果には影響しない。
- **失敗した接続数（VELO-157）**: JSON は `PerNic[].ConnectionsFailed` と `Totals.TotalConnectionsFailed`、CSV は末尾の
  `ConnectionsFailed` 列（NIC 行は NIC 別、`TOTAL` 行はその方向の合計）。`--direction both` では方向ごとに独立して数える。
  - **単位は接続（本）**。計画した接続のうち、確立時または確立後の転送中にエラーで終わったものを、1 本につき最大 1 と数える。
    確立後の失敗は `ConnectionsEstablished` にも含まれるため、計画数 − 確立数とは一致しない。
  - **数えるもの**: 接続拒否、接続タイムアウト（既定 5 秒・測定期限より前）、転送中の切断（RST など）、双方向測定で
    source が期限前に閉じた場合。
  - **数えないもの**: 測定期限で打ち切られた接続（確立待ちを含む）、双方向測定で他の接続の失敗により止められた接続、
    単方向 download で相手が正常に閉じた場合（従来どおり終了扱い）。
  - 双方向測定で、ある方向が 1 本も確立せずに終わると、NIC 単位の注記 `No connection established before the measurement ended.`
    が `Errors` に入り終了コードは 1 になる。接続ごとの失敗ではないので `ConnectionsFailed` には数えない。
    測定の成否は `ConnectionsFailed` だけでなく、`Errors` と終了コードも合わせて判断する。

**再現可能な測定手順（起動オーバーヘッドを帯域判定に含めない）**: 短時間測定では接続確立とランプ
アップが実効レートを押し下げるため、`--duration` を十分長く（実機では 30 秒、ループバック回帰では
1〜2 秒）取るか、十分な転送量が流れるまで測定を継続する。`benchmark` の duration デッドラインは接続
確立も含めて全体を打ち切るため、ハングした接続が測定窓を超えて走り続けることはなく、デッドライン到達は
正常な部分結果として扱われる（呼び出し側キャンセルのみ `OperationCanceledException` として伝播）。

### 3.2 テストマトリクス

| ケース | 内容 | 接続数 | 時間 | 反復 |
|---|---|---|---|---|
| T1 | NIC 単独（各 NIC 個別）ベースライン（upload） | 4/NIC | 30 秒 | **5 回** |
| T1d | T1 の download 版（`-Reverse`、受信カウンタで検証） | 4/NIC | 30 秒 | 5 回 |
| T2 | 全 NIC 同時（iperf3 並走、各 NIC 別パイプ） | NIC 数 x 4 | 30 秒 | **5 回** |
| T2d | T2 の download 版（`-Reverse`） | NIC 数 x 4 | 30 秒 | 5 回 |
| **T2b** | **MultiConn: 単一宛先 server:port への複数接続を NIC 分散（製品機構の最小実証）** | ** ConnectionsPerNic=4/NIC** | 30 秒 | 3 回以上 |
| T3 | 接続数スキャン | 1/2/4/8/16/32/64 | 30 秒 | 各 3 回 |
| T4 | 長時間安定性 | 8 | 5 分 | 1 回 |
| T5 | Tailscale Up 状態での T1/T2/T2b 再実行 | 同上 | 同上 | 同上 |
| T6 | 検証中 NIC 拔・再挿入（USB NIC） | 8 | 60 秒 | 1 回 |
| T7 | スリープ復帰後 | 8 | 60 秒 | 1 回 |

- T2b が H2b（単一宛先への接続単位分散）の検証。Aggregate（T2）は「2 本の独立パイプの並走」に相当し、これだけでは製品の合算機構は実証されないため **T2b は M1 ゲート必須**（F2）。
- 各測定: アプリ転送量（iperf3 JSON / MultiConn 結果）と NIC カウンタ増分の両方を記録し、乖離を分析（オフロード影響）。
- 統計: 平均・中央値・**CoV（標準偏差/平均）**を報告。リンク速度の単純加算は行わない。仮想 NIC の二重計上をしない。

### 3.3 成功条件（定量ゲート、指示書＋レビュー反映）

**M1 ゲート（2 NIC 構成の合算実証）は以下を全て満たすこと:**

1. 物理 NIC が正しく検出・分類される（仮想/VPN が除外され、Killer E3100G と USB 2.5GbE が候補に入る）。
2. NIC 指定の独立 TCP 接続が確立する。
3. 複数 NIC で同時通信が成立する（T2）。
4. **T2b: 同一宛先への複数接続が NIC ごとに分散され、全 NIC のカウンタで実送受信が確認できる（H2b）。**
5. **Aggregate 平均 >= 1.8 x 最速単独 NIC の平均**（2 NIC 構成。N1: 基準は NIC 混在の総平均ではなく最速単独 NIC とすることで非対称 NIC 構成での誤 PASS を防止。合算効率 = Aggregate 平均 / Σ各 NIC 単独平均も併記報告。3 NIC 以上は ideal ratio ~NIC 数を目安に評価）。比は iperf3 の観測値から丸めずに判定する。単独平均がすべて 0、または単独測定が欠けて最速 NIC を確定できないなら、比は算出不能で不合格（VELO-140）。
6. **5 回反復の CoV <= 0.10。**
7. **全テストで送出検証合格**（対象 NIC 増分 >= 0.9 x アプリ転送量、Single では対象外 NIC が有効閾値（max(1 MB, 対象転送量 x 0.5%)、N3）以下で静寂）。
8. Tailscale が非干渉（H3、T5）。
9. 停止後の正常復元（H4）。

最終目標（保証値ではない）: 十分な上流帯域下で 2.5Gbps×2 の実効 4.0 Gbps 以上、理想 4.5–4.7 Gbps。ただし M1 ゲートの合算判定は上記 5–7 の相対条件を優先する（上流帯域に依存しないため）。

## 4. 失敗時の対応（実証できない場合）

- 原因の切り分け順序: (a) 送出 NIC が想定と違う（H1 失敗）→ ルート/メトリクス/オフロードの確認、`IP_UNICAST_IF` の適用確認（pktmon）。(b) 単一 NIC で既にリンク速度が出ない → 上流/ルーター/ケーブル/ドライバー確認。(c) 同時測定で片方が遅い → フローアフィニティ/割当ロジック確認（T2b の NIC 偏重も確認）。(d) 上流帯域不足 → LAN 内 10GbE サーバーで再検証。(e) CoV 大 → 他トラフィック/省電力/温度サーマルスロットリング確認。
- 帯域合算が実証できない場合は原因と実現可能性を再評価し、**WFP ドライバに進まない**。結果を Codex に報告し、方針を再調整する。

## 5. 本次（Phase 0 Rev 2）での検証結果と未検証事項

### 実施済み（macOS 上の調査・文書検証）

- NIC 指定 API（`bind`/`IP_UNICAST_IF`/`IPV6_UNICAST_IF`/`ConnectEx`）の存在とサポート範囲を公式ドキュメントで確認。
- **F4: `IP_UNICAST_IF` は ifIndex をネットワークバイトオーダで渡す（MS 公式ドキュメント・参照実装で確認）。`IPV6_UNICAST_IF` はホストオーダ。** 詳細は PHASE0_FINDINGS.md 実装メモ参照。
- **F5: 物理 NIC 判定に MSFT_NetAdapter の `Virtual`/`ConnectorPresent`/`HardwareInterface` プロパティを使用（MS 公式クラス仕様で確認）。**
- `Get-NetAdapterStatistics` のカウンタ項目（`ReceivedBytes`/`SentBytes`）を確認。
- .NET LTS の現状確認（.NET 10 が現行 LTS、.NET 8 は 2026-11-10 EOL 済み）。
- Windows 11 クライアントにサポート対象の NIC チーミングがないことを確認 → アプリレベル分散の妥当性を確認。
- Tailscale/VPN 共存の既知問題（tailscale#22772）を確認し、設計判断に反映。
- スクリプト Rev 2 の静的レビュー（F1–F6 反映、構文・ロジック。MultiConn は Add-Type でその場コンパイルする C# を埋め込み、外部依存なし）。
- **Rev 3（PR #1 レビュー反映）**: MultiConn の各ソケットに Connect 前の IPv4 `IP_UNICAST_IF`（`IPAddress.HostToNetworkOrder(ifIndex)`）を実装（B1）。定量ゲート基準を最速単独 NIC 比＋合算効率併記に変更（N1）。ゲート根拠の表示書式を修正し、チェック一覧・数値・総合判定・実行パラメータ・候補 NIC を結果 JSON に永続化（N2）。対象外 NIC 静寂閾値を相対化（N3）。MultiConn の宛先到達性事前チェックと接続タイムアウト 10 秒を追加（N4）。IPv4 限定をスクリプト注释に明記（N5）。

### 未検証（Windows 11 x64 実機が必要）

- `verify-bandwidth.ps1` Rev 2 の実行自体（本環境は macOS のため未実行・未デバッグ）。MultiConn の C# 埋め込みコードのコンパイル・実行含む。
- 仮説 H1–H4 のすべてと実効スループットの実測値（目標値・ゲート閾値はいずれも目標であり、実測ではない）。
- `IP_UNICAST_IF` 実機適用時の挙動（ pktmon での送出 NIC 確認）。
- **`multilan benchmark --direction down` の実機 download 帯域（VELO-35）**: 本作業で追加したのは
  macOS 上の決定論的ユニット／ループバック結合テストで検証したユーザーモード測定ロジックのみ。
  Windows 物理 NIC での download 方向の実効帯域・合算速度・送受信 NIC カウンタ整合・Tailscale 共存は
  未実施であり、別ゲート（M1 実機）として未検証のまま扱う。アプリレベルの受信バイトは NIC カウンタ／
  pktmon による裏付けなしに成功扱いしない。

→ **M1 ゲートは Windows 11 x64 実機での T1/T1d/T2/T2d/T2b/T5/T7 実行とセクション 3.3 の定量ゲート充足を必須とする。** スクリプトは Windows 11 で初回実行時にデバッグする前提（既知の調整点: アダプター除外パターン、iperf3 パス、`-Sink` のファイアウォール例外）。

> M1 の残存ゲート（download 方向 T1d/T2d・正本 iperf3 経路 T1/T2/T2b）の実行手順・権限・
> エビデンス保存先・PASS/PARTIAL/FAIL 判定の統合 runbook は `docs/ACCEPTANCE_RUNBOOK.md`
> §3/§4。定量基準の正本は本書セクション 3.3 のまま。

## 6. スクリプトの使い方（要約）

> 実施前 preflight と成果物静的バリデーション（VELO-78・読み取り専用）は
> `docs/ACCEPTANCE_RUNBOOK.md` §11 を参照。

```powershell
# 0. 事前準備（LAN 内サーバー側・別マシン）:
#    iperf3 サーバー（NIC 数ぶん・Aggregate は NIC ごとに別ポート）:
#        iperf3 -s -p 5201   と   iperf3 -s -p 5202
#    MultiConn 用シンク（iperf3 と別ポート）: .\verify-bandwidth.ps1 -Sink -ListenPort 5301

# 1. NIC と候補の確認（トラフィックなし・安全・初回は必須）
.\verify-bandwidth.ps1 -ServerIp <10GbEserver> -ListOnly

# 2. 単独 NIC ベースライン（T1、5 回反復）
.\verify-bandwidth.ps1 -ServerIp <10GbEserver> -Mode Single -ParallelStreams 4 -DurationSec 30 -Runs 5

# 3. download 方向（T1d/T2d、F6）
.\verify-bandwidth.ps1 -ServerIp <10GbEserver> -Mode Both -Reverse -Runs 5

# 4. 全 NIC 同時（T2）＋定量ゲート判定（F3）
.\verify-bandwidth.ps1 -ServerIp <10GbEserver> -Mode Both -ParallelStreams 4 -DurationSec 30 -Runs 5

# 5. 単一宛先への接続単位分散（T2b、F2・M1 ゲート必須）
.\verify-bandwidth.ps1 -ServerIp <10GbEserver> -Mode MultiConn -ConnectionsPerNic 4 -Runs 3

# 6. 結果は artifacts\ に JSON/CSV で出力される。ゲート判定はスクリプト末尾の
#    「定量ゲート判定 (F3)」出力と Verified 列を併せて評価する。
```

詳細なパラメータはスクリプトの `Get-Help` / 冒頭コメントを参照。
