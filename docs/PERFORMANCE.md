# VELOCIX 性能目標と測定（参照整理）

作成: Qwen4-mac (Multica) / 2026-12-22 (VELO-76)

位置づけ: 本書は性能目標・測定方法・これまでに得られた実測の**参照整理文書**である。正本:

| 内容 | 正本 |
|---|---|
| 実効スループット目標（保証値ではない） | `docs/REQUIREMENTS.md` §1 |
| M1 定量ゲート 9 条件・テストマトリクス T1〜T7 | `docs/VALIDATION_PLAN.md` §3.2/§3.3 |
| 測定ツールの使い方 | `docs/BUILD_GUIDE.md` §9（物理 NIC 受入）・§11（長時間観測）・`docs/VALIDATION_PLAN.md` §6 |
| upload PASS の経緯と限界 | `DEVELOPMENT_STATUS.md` VELO-10 節 |
| ブラウザプロキシの実測記録 | `docs/BROWSER_PROXY.md` §3 |
| 現在のゲート状態 | `docs/ACCEPTANCE_RUNBOOK.md` §0.1 |

**本書は受入状態を再判定しない**。数値の引用は必ず出典（正本）を優先すること。

## 1. 目標値（保証値ではない — `docs/REQUIREMENTS.md` §1）

十分な上流帯域下での実効スループット目標:

| 物理構成 | 実効目標 |
|---|---|
| 2.5Gbps × 1 | 2.2〜2.4Gbps |
| 2.5Gbps × 2 | 4.0〜4.7Gbps |
| 5Gbps × 2 | 8.0〜9.4Gbps |
| 10Gbps × 2 | 16〜18.8Gbps |

- 最終目標は 2.5Gbps×2 で実効 4.0Gbps 以上（理想 4.5〜4.7Gbps）。
  **この目標の実機検証（download・正本 iperf3 経路）は 2026-12-22 に実施済み** —
  4.744 Gbps・1.999x（15秒×3回・付録F）、30秒×5回反復は 2026-12-31 に両方向で
  **download 4.742 Gbps・1.998x・CoV 0.0002**（定量中核 PASS — 付録H.6）であり、
  4.0〜4.7Gbps 目標圏への到達は LAN 内リンク合算の実測記録であって保証値でも
  インターネット速度の実証でもない — 文書の記載によって達成扱いにしてはならない。
- **回線・ルーター・通信先の性能を超えられない**。リンク速度の単純加算は保証値ではない。
- M1 ゲートの合算判定は相対条件（Aggregate >= 1.8x 最速単独 NIC・CoV <= 0.10）を優先する
  （上流帯域に依存しないため — `docs/VALIDATION_PLAN.md` §3.3 末尾）。

## 2. 測定方法の原則（`docs/VALIDATION_PLAN.md` §0/§3）

1. **送出検証（NIC カウンタ）を全テストで必須**: 対象 NIC のカウンタ増分 >= 0.9 x アプリ転送量、
   Single モードでは対象外 NIC がノイズ閾値（max(1 MB, 対象転送量 x 0.5%)）以下。
   bind だけでは送出 NIC は保証されない（R1）。必要に応じ pktmon で独立確認。
2. **5 回反復と CoV（標準偏差/平均）を必須**。1 回の測定で合算を主張しない。
   統計は平均・中央値・CoV を報告。
3. **測定先は LAN 内の許可されたサーバー（M1 は 10GbE 推奨・必須）**。
   結果は「リンク合算の実証」であって「インターネット速度が倍になる」実証ではない。
   第三者 Speedtest 等への自動大量通信はしない（Speedtest 公式アプリ/ブラウザはユーザー向け参照のみ）。
4. アプリ転送量（`benchmark`/`transfer` の出力）と NIC カウンタ増分の両方を記録し、
   乖離を分析する（LRO/RSS 等のオフロード影響 — `docs/PHASE0_FINDINGS.md` R6）。
5. 仮想 NIC の二重計上はしない。リンク速度の単純加算は行わない。
6. 短時間測定では起動オーバーヘッドが実効レートを押し下げるため、`--duration` を十分長く取る
   （実機 30 秒推奨 — VELO-10 初回 FAIL の教訓: 短時間転送ではオーバーヘッド支配）。
7. 定量測定は直列で実行する（他トラフィックが CoV と送出検証を壊す —
   `docs/ACCEPTANCE_RUNBOOK.md` §1.4）。

## 3. 測定ツール

| ツール | 用途 | 備考 |
|---|---|---|
| `scripts/verify-bandwidth.ps1` | **M1 正本定量ゲート**（Single / Aggregate / MultiConn・`-Reverse`・NIC カウンタ自動検証・CoV・定量ゲート判定） | iperf3 サーバー必要。**2026-12-22 に実施・upload/download 両方向 定量中核 PASS・30秒×5回反復は 2026-12-31 に両方向で実施済み（定量中核 PASS — upload 4.731 Gbps・1.993x / download 4.742 Gbps・1.998x）** — 9 条件は PARTIAL のまま（T2b/T7 は未実施）・`docs/ACCEPTANCE_RUNBOOK.md` 付録F.2/F.6/H.6 |
| `scripts/export-iperf3-rtt.ps1` | 保存済み iperf3 JSON からストリーム別 RTT を CSV/JSON に出力（オフライン・読み取り専用） | iperf3 の Windows 版と受信方向（`-R`）は RTT を記録しないため `NOT_OBSERVED` になる。値が得られるのは送信側が Linux / BSD / macOS（新しい版）の JSON |
| `scripts/accept-physical-nics.ps1` | 物理 NIC 受入（CLI `list`/`transfer` + NIC カウンタ検証・単独/複数 NIC 比較・JSON/CSV 永続化） | 2026-12-18 に **PASS（upload・CLI 受入経路のみ）** |
| `scripts/nic-inventory.ps1` | 事前診断（読み取り専用・カウンタ差分・Tailscale 状態・既定ルート） | 実機完走済み（VELO-18） |
| `multilan benchmark` / `transfer` | アプリ転送量側測定（upload 既定 / `--direction down`・per-NIC 統計・`benchmark` はプロセス自身の CPU/メモリも記録・JSON/CSV・TCP 再送量と RTT — §3.1〜3.3） | download は 2026-12-22 に実測（CLI 経路 9-run マトリクス合算 2.000x — runbook 付録F） |
| `multilan sink` / `source` | 生 TCP 受信側 / 送出側（iperf3 とは非互換 — `docs/ACCEPTANCE_RUNBOOK.md` §0.3） | |
| `scripts/verify-browser-proxy.ps1` | ブラウザプロキシの direct / 1NIC / 2NIC 比較 + NIC カウンター | 結果は宛先依存（§5） |
| `scripts/observe-longrun.ps1` | 長時間観測ハーネス（B1〜B8・読み取り専用 IPC サンプリング） | 解析ロジックは macOS で検証済み・実機未実施 |
| iperf3（`-B`/`-P`/`-R`/`-J`/`-O 3`） | 正本経路の外部ツール | `-B` は bind のみで `IP_UNICAST_IF` 相当なし — 保証はカウンタ検証に委ねる（`docs/PHASE0_FINDINGS.md` §7.1） |

### 3.1 TCP 再送の読み方（要求仕様 §3）

CLI ベンチマークは転送バイト数を出力する。§3.2 の TCP 再送バイト数と観測接続数は [VELO-217（PR #139）](https://github.com/tarotaro/velocix/pull/139) で追加され、2026-12-29 に main に統合された。統合前の基点 `5ad7c6a` の出力には両項目がない。[要求仕様 §3](REQUIREMENTS.md)・[CLI の JSON/CSV 出力](../src/MultiLAN.Core/Output/OutputFormatter.cs)

main の iperf3 経路では、`verify-bandwidth.ps1` が送信側の `end.sum_sent.retransmits` を **再送回数（回）** として `Retransmits` に記録する。たとえば `12` は送信側が報告した 12 回の再送を表す。1 回あたりのバイト数はこの値から分からない。`LostPercent` は別の指標で、受信側の `end.sum_received.lost_percent` に由来する損失率（%）。[iperf3 指標の抽出](../scripts/lib/VelocixAcceptance.ps1)

Single は run の行、Aggregate は NIC 別 CSV（`velocix-verify_pernic_*.csv`）の各行を読む。Aggregate の合計行では再送回数を集計しない。報告値が 0 なら数値の `0`、取得できなければ画面は `n/a`、CSV は空欄、JSON は `null` になる。[測定スクリプト](../scripts/verify-bandwidth.ps1)・[出力例を検査する回帰テスト](../scripts/tests/Test-VerifyBandwidthTransport.ps1)

### 3.2 CLI ベンチマークの TCP 再送量と観測範囲

表の `TCP retrans B (observed/established)` は、Upload で観測できた送信側の **TCP 再送バイト数（B）** を示す。括弧の左は再送量を取得できた接続数、右は確立した接続数。NIC 行はその NIC の接続、`TOTAL` 行は全 NIC の接続が対象になる。

| 方向・ケース | 表の表示例 | 読み方 |
|---|---|---|
| Upload・全件観測 | `5000000000 (2/2)` | 確立した 2 接続の合計で 5,000,000,000 B を再送した。 |
| Upload・部分観測 | `17 subtotal (1/2)` | 取得できた 1 接続の小計が 17 B。残り 1 接続の再送量と全体の合計は不明。 |
| Upload・実測ゼロ | `0 (1/1)` | 確立した 1 接続を観測し、再送量は 0 B だった。 |
| Upload・全件欠測 | `unavailable (0/2)` | 2 接続とも確立したが、どちらの再送量も取得できなかった。 |
| Download・対象外 | `not applicable` | ローカルは受信側。対向送信側の再送量はこの測定の対象外。 |

CSV の末尾 2 列は順に `ObservedRetransmittedBytes`（B）、`RetransmissionObservations`（接続数）。観測範囲の分母には NIC 行・`TOTAL` 行とも `ConnectionsEstablished` を使う。JSON でも再送量と観測数の名前は同じで、分母は `PerNic[]` の `ConnectionsEstablished`、`Totals` の `TotalConnectionsEstablished` に入る。部分観測の数値には CSV/JSON 上で `subtotal` が付かないため、必ず観測数と分母を併記する。全件欠測と対象外はともにバイト欄が CSV で空、JSON で `null`、観測数は 0。両者は `Direction` で区別する。

VELO-217 の Windows 統合回帰（tree `eacc8fc`）の添付 `integration-loopback.log` では、127.0.0.1 の各方向 1 接続で NIC 行と合計行が一致した。Upload は表が `0 (1/1)`、CSV 末尾が `0,1`、JSON が順に `0` と `1`。Download は表が `not applicable`、CSV 末尾が `,,0`（バイト欄は空）、JSON が `null` と `0` だった。表中の全件観測の非ゼロ例・部分観測例・全件欠測例は CLI 回帰テストの入力に基づく。ループバックで確認したのは出力と観測範囲の対応であり、物理 NIC の受入値は §4 の実機測定を参照する。

### 3.3 CLI ベンチマークの TCP RTT（接続の往復時間 — VELO-256）

表の `TCP RTT (ms, samples/established)` は、**OS（TCP スタック）が計測した接続の平均 RTT（ms）** を示す。括弧の左は RTT サンプルを取得できた接続数、右は確立した接続数。NIC 行はその NIC の接続、`TOTAL` 行は全 NIC の接続が対象になる。実装はエンジン統計と同じ [TcpInfoRttSampler](../src/MultiLAN.Core/Net/TcpInfoRttSampler.cs)（`TCP_INFO` の `tcpi_rtt`）を [MultiNicBenchmark](../src/MultiLAN.Core/Benchmark/MultiNicBenchmark.cs) で再利用し、**転送完了後・ソケット破棄前に接続ごとに 1 回**サンプリングする。

**RTT と接続確立時間（connect latency）は別物**: connect latency はクライアント自身が SYN 送信から確立完了までを計測した値、RTT は確立後の接続について TCP スタックが ACK から動的に推定する往復時間。ベンチマークの connect 所要時間と RTT を混同して報告しないこと。

| ケース | 表の表示例 | 読み方 |
|---|---|---|
| 全件サンプル | `1.23 ms (16/16)` | 確立 16 接続すべてから RTT を取り、平均 1.23 ms。 |
| 部分サンプル | `2.50 ms (3/16)` | 取できた 3 接続の平均。カバレッジが狭いことを必ず併記する。 |
| 全件欠測（非対応 OS 等） | `not measured (0/16)` | 1 接続も測定できなかった。**0 ms として扱わない**。 |

- **双方向**: upload leg と download leg はそれぞれ独立した接続集合であり、**各方向が自分の RTT を報告する**（方向をまたいで値を合成しない）。
- **TOTAL 行の加重**: NIC ごとに等加重ではなく、**接続数（サンプル数）で加重した平均**（`Σ(平均ᵢ × サンプルᵢ) / Σサンプルᵢ`）。サンプル 0 の NIC は重みも 0 に貢献しない。
- **サンプリングは fail-open**: RTT の取得失敗（非対応 OS・例外）は転送経路を壊さず、その接続はサンプルに寄与しないだけ。`0` 以下の値も未測定として棄却する。
- **CSV** の末尾 2 列は順に `AvgTcpRttMs`（ms・F3・InvariantCulture）、`TcpRttSamples`（接続数）。未測定は RTT 欄が空・サンプル数 0。**JSON** は `PerNic[]` と `Totals` の両方に `AverageTcpRttMs`（未測定は `null` — `0` ではない）と `TcpRttSamples` が入り、エンジン統計の DTO と同じ命名。
- RTT は OS と経路依存の接続状態の参照値であり、ループバックと物理 NIC で値は異なる。**物理 NIC の受入基準は変わらない**（§4・`docs/ACCEPTANCE_RUNBOOK.md`）。

## 4. 実測済み（範囲を限定して — 正本は `DEVELOPMENT_STATUS.md` VELO-10 節）

**upload 方向・CLI 受入経路（`accept-physical-nics.ps1` + `multilan sink` + NIC カウンタ + pktmon）**:

- 合算比 **1.967x** >= 1.8x（5 run・最速単独 NIC 平均 1.042 Gbps / Aggregate 平均 2.05 Gbps・
  CoV 0.0372・送出検証 単独 10/10 + 合算 5/5 — 2026-12-18）。
- 15 秒 × 3 測定では合算 約 4.75 Gbps（単独比 約 2.00x）。
- 1 GB/接続の再測定（VELO-26）: **2.00x / 4.696 Gbps・CoV 0.0004・送出検証 15/15 PASS**。
- 独立レビューが生 JSON/CSV を突き合わせ（改ざん・集計ミスなし）、別セッションで pktmon により
  2 本の物理 NIC からの実送出を独立確認。
- 経緯: 初回 0.74x FAIL は受信側 Wi-Fi 律速 + 測定方法のアーティファクト（オーバーヘッド支配・
  「統計取得不能」と「未送出」の混同）であり、製品側の帯域合算失敗を立証しないものだった
  （VELO-19 切り分け・VELO-20 修正）。

**M1 正本定量ゲート + download 方向 — 2026-12-22 に実施・定量中核 PASS
（9 条件は PARTIAL — VELO-10・`docs/ACCEPTANCE_RUNBOOK.md` 付録F.2/F.6）**:

- 正本 `verify-bandwidth.ps1`（受信側 Mac 192.168.0.53・iperf3 5301/5302 + `multilan sink/source`）:
  upload Aggregate **4.746 Gbps・2.000x・CoV 0.0001** / download（`-Reverse`）Aggregate
  **4.744 Gbps・1.999x・CoV 0.0001** — いずれも `Evaluated=true, Verdict=PASS`・
  NIC カウンタ二系統（if26=`NetAdapterStatistics` / if18=`PerfCounterRaw`）24 checks PASS。
- pktmon は非管理者で NOT_OBSERVABLE → NIC カウンタフォールバックをゲートオーナー受理
  （基準の緩和ではなく許容された代替証拠 — 付録F.2）。
- CLI 補助エビデンス: `benchmark --direction down` 9-run マトリクス合算 4736.5 Mbps = 2.000x。
- **範囲は「リンク合算の実証」（LAN 内測定）**— インターネット速度の向上保証ではない。

**2026-12-18 upload PASS の範囲外（混同しないこと — `docs/ACCEPTANCE_RUNBOOK.md` §0.3）**:
GUI/Service 経路、ブラウザ通信の合計帯域向上、長時間（B1〜B8）。
（download 方向と正本 iperf3 経路は上記どおり 2026-12-22 に別 run で実施 —
定量中核 PASS・9 条件は PARTIAL。）

## 5. ブラウザプロキシの実測（`docs/BROWSER_PROXY.md` §3 — 分散は確認・帯域向上は未検証）

- Chrome / Edge の新規接続が 2 NIC に分散されることは NIC カウンターで確認済み
  （Edge 35 接続: 17/18、Chrome 32 接続: 16/16）。
- 複数接続ダウンロード（8 並列 × 100 MB・Vultr 東京）: direct 平均 982 Mbps /
  proxy-1nic 721 / proxy(2NIC) 1033 — **この宛先では合計速度の向上は確認できない**
  （相手サーバー/経路側が律速・単一 NIC 上限 2.5Gbps に未達・分散は NIC カウンターで 50/50 確認）。
- 結論: **ブラウザ/一般通信の高速化（合計帯域向上）は未検証**。2.5Gbps を超えて配信できる
  利用許可のある測定先（LAN 内 10GbE サーバー等）での再測定が必要（BLOCKED —
  `docs/BROWSER_PROXY.md` §5.4 項目 2）。

## 6. 未測定の項目（性能の主張をする前に解消が必要）

1. ~~**download 方向の実効帯域・カウンタ整合・Tailscale 共存**（M1 実機ゲート — runbook §3）~~
   → **2026-12-22 に実施・定量中核 PASS**（runbook 付録F — Tailscale 非干渉含む・
   当日のマトリクス定義 30秒×5回は 15秒×3回で実施 — 付録F.6・**30秒×5回は
   2026-12-31 に両方向で実施済み（定量中核 PASS）— 付録H.6**）。
2. ~~**正本 iperf3 経路の 9 条件**（runbook §4）~~ → **2026-12-22 に実施・
   定量中核 4 項目 PASS・9 条件は PARTIAL のまま**（T2b/T7 は未実施 —
   付録F.2・30秒×5回反復は 2026-12-31 に実施済み — 付録H.6・
   pktmon は非管理者で NOT_OBSERVABLE・NIC カウンタフォールバック受理）。
3. **2.5Gbps を超える合計帯域**（ブラウザ・一般通信とも。許可済み測定先の確保が前提）。
4. **長時間安定性**（5〜24 時間・B1〜B8 — 短時間観測の PASS は長時間安定性の証明ではない —
   `docs/BUILD_GUIDE.md` §11.1）。
5. IPv6 送出の確定（実機個別検証）。

## 7. 性能に関する既知の境界（設計上の制約 — `docs/NETWORK_DESIGN.md` §10）

- **単一接続は分割しない**: 効果が出るのは複数接続の合計帯域のみ。単一接続の速度・遅延は
  改善しない。ゲームランチャーなど単一接続が支配的な用途には効果がないことがある。
- 確立済み接続は NIC を移動しない（再接続時のみ再割当）。
- 分散の粒度は接続単位。接続数が少ないと分散の効果が薄い（T3 の接続数スキャン 1〜64 で評価）。
- 短時間測定は起動オーバーヘッド（接続確立・ランプアップ）に占拠されやすい（§2.6）。
- Wi-Fi は既定除外。USB NIC は OS 統計オブジェクト欠落の個体がある（`PerfCounterRaw`
  フォールバックで対応 — VELO-20）。
- 測定値はアプリ転送量ベース。NIC カウンタ/pktmon による裏付けなしに成功扱いしない
  （`docs/VALIDATION_PLAN.md` §5）。
