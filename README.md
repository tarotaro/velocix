# VELOCIX

VELOCIX Network Accelerator — Beyond the Single Link.
Windows 11 上でブラウザなどの一般的なインターネット通信を、明示的なローカルプロキシ経由で
複数の物理 LAN アダプターへ接続単位で分散するネットワーク高速化アプリケーション。
CLI の直接転送・受信・ベンチマーク機能は、エンジンとNIC分散を検証する開発者向け診断機能として提供する。

![Windows CI](https://github.com/tarotaro/velocix/actions/workflows/windows-ci.yml/badge.svg)

> 単一 TCP 接続の分割は行わない。回線・ルーター・通信先の性能を超えることはできず、
> リンク速度の単純加算は保証値ではない。

[日本語](#日本語セットアップ) · [English](#english-setup)

## 日本語セットアップ

VELOCIX は Windows 11 x64 向けのアプリです。普段使う Chrome や Edge の新しい接続を複数のネットワークアダプターに振り分けます。以下の操作はすべて画面から行えます。

1. **インストールする。** 公開版は [GitHub Releases](https://github.com/tarotaro/velocix/releases) の対象バージョンの **Assets** から Windows x64 用の MSI をダウンロードしてダブルクリックします。Assets に MSI がない場合、そのバージョンのインストーラーはまだ配布されていません。ランタイムを求められたら、[Microsoft の .NET 10 ダウンロードページ](https://dotnet.microsoft.com/download/dotnet/10.0) で **.NET Desktop Runtime** の **Windows x64** をインストールし、MSI を開き直します。
2. **使う回線を選ぶ。** スタートメニューの **VELOCIX Dashboard** を開き、サービスに接続されたことを確認します。有線 LAN は既定で自動選択されます。Wi-Fi を併用する場合は Windows で Wi-Fi に接続し、**NIC の選択（新規接続）** で使いたい有線 LAN と Wi-Fi のすべてにチェックを入れ、**選択を適用** を押します。「明示選択」に名前が並べば適用済みです。「物理候補 NIC 数」は自動選択の対象数なので、手動で追加した Wi-Fi はここには含まれません。
3. **高速化を有効にする。** 「ローカルプロキシ」で **プロキシを有効化** を押し、実行中になったら **ブラウザ高速化を有効化** を押して変更を確認します。いつもの Chrome / Edge で新しいタブを開きます。反映されない場合はブラウザのウィンドウをすべて閉じて開き直します。
4. **動作を確認する。** 複数接続を使うダウンロード中に、ダッシュボードの「実測速度（リアルタイム）」で NIC 別の受信を確認します。速度を比べるときは、高速化のオン・オフで同じ測定サーバーを使ってください。速度は回線・ルーター・接続先によって変わります。
5. **元に戻す。** **停止して元の設定に戻す** を押してブラウザ高速化を解除します。

**「プロキシの自動検出が有効です」と表示されたら**

VELOCIX は Windows の既存設定を保護するため、有効化を中断します。個人 PC で自動検出を使っていない場合は、Windows の **設定 → ネットワークとインターネット → プロキシ → 設定を自動的に検出する** をオフにして、手順 3 を再試行します。セットアップスクリプトや手動プロキシはそのままにしてください。テスト後は手順 5 を行ってから、手動で変更した自動検出をオンに戻します。会社・学校の管理 PC や業務用 VPN では、変更前に管理者に確認してください。

## English setup

VELOCIX distributes new browser connections across multiple network adapters on Windows 11 x64. You can set it up entirely from the desktop and use Chrome or Edge as usual.

1. **Install.** Open [GitHub Releases](https://github.com/tarotaro/velocix/releases), expand **Assets** for the version you want, and double-click the downloaded Windows x64 MSI. If no MSI is listed, the installer for that version is not available yet. If prompted for a runtime, install **.NET Desktop Runtime** for **Windows x64** from [Microsoft's .NET 10 downloads](https://dotnet.microsoft.com/download/dotnet/10.0), then reopen the MSI.
2. **Choose adapters.** Open **VELOCIX Dashboard** from Start and check that the service is connected. Automatic selection uses eligible wired adapters. To include Wi-Fi, connect it in Windows first. Under **NIC selection (new connections)**, check every Ethernet and Wi-Fi adapter you want to use, then click **Apply selection**. Verify the names in the explicit selection. The **Physical candidate NICs** count covers automatic candidates and excludes manually selected Wi-Fi.
3. **Enable acceleration.** In the local proxy card, click **Enable proxy**. Once it is running, click **Enable browser acceleration** and confirm. Open a new tab in your usual Chrome or Edge window. If the change does not appear to take effect, close all browser windows and reopen the browser.
4. **Verify traffic.** Run a download that uses multiple connections and watch each adapter's receive rate in the dashboard. To compare speeds, use the same test server with acceleration off and on. Results depend on the internet connection, router and destination.
5. **Restore settings.** Click **Stop and restore original settings** to turn off browser acceleration.

**If VELOCIX reports that proxy auto-detection is enabled**

VELOCIX stops before changing your existing proxy settings. On a personal PC that does not rely on automatic detection, open **Settings → Network & internet → Proxy** in Windows, turn off **Automatically detect settings**, and retry step 3. Leave the setup script and manual proxy settings as they are. After testing, complete step 5 and turn automatic detection back on yourself. On a managed PC or a work VPN, check with your administrator before changing this setting.

## 現在の到達点（ブラウザ・一般通信向けプロキシを主機能として実装、帯域向上は宛先依存で継続検証）

`MultiLAN.sln` に 11 プロジェクト（ソース 6 + テスト 5・**.NET 10**、ADR 0001）:

| プロジェクト | TFM | 役割 |
|---|---|---|
| `src/MultiLAN.Core` | `net10.0` | 動的 NIC 検出 + フィルタ、NIC 指定 TCP（bind + `IP_UNICAST_IF`）、接続分散プランナー、ベンチマークエンジン、**ユーザーモード非同期接続エンジン（`ConnectionEngine`）+ 接続統計**、**Adaptive バランサ / NIC 健康状態 / TCP 中継 / プロキシネゴシエーション（Phase 2 拡張）**、**IPC 契約（`Ipc/`）**、JSON/CSV 出力 |
| `src/MultiLAN.Cli` (`multilan`) | `net10.0` | 主に診断・開発用。`proxy` がブラウザ／一般通信向け入口、その他はNIC分散エンジンの検証用 |
| `src/MultiLAN.Service` | `net10.0` | **Windows サービスホスト（Phase 4）** + ローカル IPC サーバー（名前パイプ・status/nics/statistics + 同意必須の proxy.start/stop、VELO-31）+ 常駐ローカルプロキシ。コンソール実行でも同一ロジック（`--console`） |
| `src/MultiLAN.Presentation` | `net10.0` | **WPF 非依存のクロスプラットフォーム** MVVM 層（ビューモデル・サービス接続抽象・**IPC クライアント**・NIC インベントリ・ローカライズ・表示整形）。どの OS でもテスト可能 |
| `src/MultiLAN.Desktop` | `net10.0-windows` | **WPF ダッシュボード シェル**（XAML/テーマ/配線）。非 Windows でもビルドのみ可（`EnableWindowsTargeting`）、**実行は Windows のみ** |
| `src/MultiLAN.Wfp.Windows` | `net10.0-windows` | **Phase 5 WFP の Windows ゲート（VELO-40/43/44）**: arm plan / 設置可能性プローブ + FWPM ユーザーモード arm/teardown P/Invoke（動的セッション・単一トランザクション）。非 Windows でもビルドのみ可（`EnableWindowsTargeting`）、**実行は Windows のみ**。現状 WFP オジェクトを一切登録しない（fail-open・`docs/adr/0012`） |
| `tests/MultiLAN.Core.Tests` | `net10.0` | xUnit ユニット + ループバック結合テスト |
| `tests/MultiLAN.Service.Tests` | `net10.0` | サービスホスト/IPC の単体 + 実パイプ経由の結合テスト（E2E 転送統計含む） |
| `tests/MultiLAN.Presentation.Tests` | `net10.0` | ビューモデル/変換/IPC クライアントの単体テスト |
| `tests/MultiLAN.Cli.Tests` | `net10.0` | CLI の NIC 選択（`--nic-exact` 等）単体 + 終了コード契約テスト（トラフィックは開かない） |
| `tests/MultiLAN.Wfp.Windows.Tests` | `net10.0-windows` | WFP arm plan / 設置可能性 / エンジン fail-open の契約テスト（純粋ロジックのみ・P/Invoke なし — 任意 OS と Windows CI で実行） |

Phase 2 のエンジン（ADR 0003）は Phase 1 の部品を再利用し、キャンセル可能な NIC 固定接続・
接続失敗時の別 NIC リトライ・RR/Weighted/Least Connections 分散・構造化統計を提供する。
確立済み接続の NIC 移動は行わない。その上の拡張（いずれも**コードレベル実装済み・
Windows 実機での検証は未実施**）: HTTP CONNECT / SOCKS5（no-auth）フォワードプロキシ中継
（VELO-11、ADR 0005、CLI `--proxy`・既定は直接接続）、ユーザーモード TCP 中継リッスン
（VELO-13、ADR 0006、CLI `relay`・既定 loopback 限定）、Adaptive 分散
（VELO-14、ADR 0007、CLI `--strategy adaptive`・opt-in）、NIC 健康状態と安全な再参加
（VELO-15、ADR 0008、Service 経路）。

**主機能 — ブラウザ・一般通信向けローカルプロキシ（VELO-29、ADR 0010、CLI `proxy`）**: `127.0.0.1:18080` で
SOCKS5 / HTTP CONNECT を待ち受け、明示設定したアプリ（Chrome / Edge / curl 等）の新規 TCP 接続を
物理 NIC へ接続単位で分散する。TLS 非復号、LAN / Tailscale / VPN 経路 / IPv6 は通常の Windows
ルーティングで直接接続、Windows 設定は変更しない。Windows 11 実機で Chrome / Edge の接続が 2 NIC に
分散されることを NIC カウンターで確認済み。**合計帯域の向上は未検証**（測定先が律速。
`docs/BROWSER_PROXY.md`）。

Phase 3 の WPF ダッシュボード（VELO-6）は Core の NIC 検出/フィルタと接続統計モデルを再利用し、
サービス状態・物理候補 NIC 数・NIC 別リンク速度（**OS 報告値。実測スループットとは明確に区別**）・
接続数・分散方式・NIC 別/合計の転送統計を表示する。日本語/英語切替・ダーク/ライトテーマ・
高 DPI に対応。Windows 実機での GUI 実行・描画は未検証。

Phase 4 のサービスホスト + ローカル IPC（VELO-7、ADR 0004）は、コンソール/Windows サービス
（SCM）で同一ロジックの `MultiLAN.Service` と、名前パイプ上の読み取り専用 IPC
（`status` / `nics` / `statistics`）を提供する。GUI は `IpcServiceConnection` 経由で
サービスに実接続し、**サービス未接続・権限不足・不正リクエストをそれぞれ明示的な状態として
表示する**（クラッシュも嘘データも出ない）。VELO-31（ADR 0011）で GUI から確認ダイアログ付きで
サービス常駐のローカルプロキシ（loopback 専用・Windows 設定は不変）を有効化/停止できるようになり、
`AccelerationActive` はプロキシ待受中のみ true（明示設定したアプリだけが分散対象。帯域向上の実証ではない —
`docs/BROWSER_PROXY.md` §6）。SCM 登録・実パイプ ACL・イベントログは
Windows 実機でのみ検証可能で**未検証**（手順は `docs/BUILD_GUIDE.md` セクション 7）。

Phase 5 の WFP 透過リダイレクトは**設計境界 + managed コードレベルで実装済み
（VELO-32/40/43/44・ADR 0012）**: `MultiLAN.Core.Wfp` のポリシー seam（対象プロセス選択・
元宛先保持・LAN/VPN/Tailscale/DNS/DHCP/ARP/IPv6 除外・既定 IPv6 バイパス・fail-open）+
リダイレクト ライフサイクル/保持スキャフォールド（coordinator / フローテーブル / セッション
状態機械）+ arm plan（静的契約検査）/ 設置可能性プローブ + FWPM ユーザーモード arm/teardown
結線（`MultiLAN.Wfp.Windows`・動的セッション・単一トランザクション・失敗時 abort）が
コードレベル実装済みで、クロスプラットフォーム ユニットテストに合格（Windows CI:
Core 299 / Wfp.Windows 52 全合格）。**ただし実トラフィックは一切誘導しない** —
ドライバー導入・コード署名（G1）・実機サービス登録（G2）・live WFP 登録・実トラフィック
誘導・HVCI/Secure Boot 互換はすべて未実施・未検証（G3）であり、Service/CLI にも未結線
（`docs/adr/0012-wfp-redirect-boundary.md`）。

## Build & Test

- 共通入口（ローカルと CI）: `scripts/build.ps1` — 詳細は `docs/BUILD_GUIDE.md`。
- CI: GitHub Actions「Windows CI」（`.github/workflows/windows-ci.yml`、windows-latest runner、.NET 10 SDK）。
  `build-test` ジョブが `MultiLAN.sln` を自動検出して restore / build / test を実行する。加えて受入/観測/
  リリースマニフェストスクリプトのロジックテスト（`scripts/tests/`・合成データ）と
  リリースマニフェストの静的検証（publish 構成検査を含む）を実行する。
  `package-msi` ジョブ（VELO-22 / VELO-41）はマージ publish → リリース前提の静的検査
  （`scripts/verify-release-prerequisites.ps1`・.NET 10 ランタイム宣言 / Windows x64 /
  framework-dependent を PASS/FAIL で検査）→ WiX v5 で MSI ビルド → ビルド済み MSI の
  静的検査（`scripts/inspect-msi.ps1`・レイアウト/サービス登録表 vs manifest）→ 未署名 MSI 成果物 +
  publish ペイロード（`velocix-publish-payload`）のアップロードまでを行う。
  **CI がビルドする MSI は未署名でインストールしない**（実機インストール/
  サービス登録検証はゲート G2）。前提検査は成果物の「前提宣言」の静的検査であり、
  ターゲットマシンへのランタイムインストール済み・インストール成功の証明ではない。
- 実機帯域検証（`scripts/verify-bandwidth.ps1`）は CI の成功条件に含めない（Windows 11 実機 +
  LAN 内許可済み iperf3 サーバーが必要）。検証方針は `docs/VALIDATION_PLAN.md`。

直接呼ぶ場合（.NET 10 SDK が必要）:

```bash
dotnet build MultiLAN.sln -c Release
dotnet test  MultiLAN.sln -c Release
```

## CLI からローカルプロキシを使う場合

ブラウザのプロキシ設定または起動オプションで、`127.0.0.1:18080` を明示的に指定する。
プロキシを使わないWindows通信は変更せず、停止時も通常通信へ戻る。詳細は
`docs/BROWSER_PROXY.md` を参照。

```bash
multilan proxy --port 18080 --log proxy.jsonl --stats-interval 5
```

## 開発者向け診断CLI

以下のCLIは、PC間のテスト通信を製品の主利用方法として提供するものではない。NIC検出・接続分散・
送受信カウンター・プロキシ経路を検証するための診断／受入テスト用として維持する。

```bash
# 物理候補 NIC を一覧（仮想/VPN/無線は既定で除外）
multilan list                 # 表形式
multilan list --all --json    # 除外理由付きで全件を JSON（NIC 別の累積エラー・破棄数を含む。null = 未取得）

# 受信側（LAN 内の別マシン、または同一ホスト）で TCP シンクを起動
multilan sink --port 5201

# 候補 NIC に接続を分散してアプリ転送量を測定（JSON/CSV 出力可）
multilan benchmark --host 192.168.1.50 --port 5201 \
    --connections 8 --duration 30 --strategy rr --json

# Phase 2 エンジン経由で分散送信し、接続統計（per-NIC バイト数・失敗・接続レイテンシ・TCP RTT）を確認。
# 任意: --proxy http|socks5（フォワードプロキシ中継）・--nic-exact（単一 NIC 完全一致指定）・
#       --strategy adaptive（ランタイム観測による分散・opt-in）
multilan transfer --host 192.168.1.50 --port 5201 \
    --connections 8 --bytes 16777216 --strategy leastconn --json

# ユーザーモード TCP 中継（既定 loopback でリッスンし、エンジン経由で上流へ転送）
multilan relay --listen-port 9000 --upstream-host 192.168.1.50 --upstream-port 80

# ブラウザ等向けローカルプロキシ（明示設定したクライアントのみ経由。例: curl -x socks5h://127.0.0.1:18080）
multilan proxy --port 18080 --log proxy.jsonl --stats-interval 5

# Phase 4 サービスホスト（コンソールモード・管理者不要。GUI はこのパイプに接続する）
dotnet run --project src/MultiLAN.Service -- --console
```

負荷分散方式: `rr`（ラウンドロビン・CLI 既定）/ `weighted`（リンク速度加重）/ `leastconn` /
`adaptive`（ランタイム観測による分散 — `transfer`/`relay` 限定の opt-in。静的プランナーの
`benchmark` は `adaptive` を拒否する）。

## 重要: 測定の位置づけ（M1 upload は実機受入 PASS・download/正本 iperf3 は実施済み・定量中核 PASS・他ゲートは残存）

`benchmark` が報告するスループットは **アプリケーションが書き込んだバイト数ベース** であり、
upload 方向（Windows → 受信側）の実機受入は NIC カウンタ + pktmon の二系統の証拠で
確認済み（2026-12-18・VELO-10/26 — 下記 VELO-10 節と `DEVELOPMENT_STATUS.md` 参照）。
download 方向と正本 iperf3 経路は **2026-12-22 に実機実施（定量中核 PASS・
9 条件は PARTIAL — T2b/T7/30秒×5回未実施）**（VELO-10 —
`docs/ACCEPTANCE_RUNBOOK.md` 付録F.2/F.6）。各項目の状態:

1. Windows 11 x64 実機での NIC 検出・候補フィルタの正しさ — **PASS**（物理候補 2 本・
   製品候補と診断候補が一致）
2. `bind` + `IP_UNICAST_IF` による **送出 NIC の実測確認** — **PASS**（2 系統の NIC カウンタ
   増分 ≈ アプリ転送量 + pktmon による独立確認）
3. 2 本以上の物理 NIC での、単独 NIC を再現可能に上回る **合計スループット** — **PASS（upload）+ 定量中核 PASS（download）**
   （upload: 合算比 1.967x ≥ 1.8x・5 run、CoV 0.0372。1 GB/接続再測定は 2.00x・約 4.70 Gbps。
   **download: 2026-12-22 に正本ゲートで実施・定量中核 PASS** — upload 4.746 Gbps・2.000x /
   download 4.744 Gbps・1.999x・`verify-bandwidth.ps1` 両方向 `Verdict=PASS`・付録F —
   9 条件は PARTIAL: T2b/T7/30秒×5回未実施・付録F.2/F.6。
   目標圏到達は LAN 内実測の記録であって保証値ではない）
4. 外部 TCP 受信側を用いた両 NIC の実送受信 — **PASS**（2026-12-18 は生 TCP シンク
   `multilan sink`。**2026-12-22 に正本 iperf3 経路でも両方向実施** — 受信側 Mac の
   iperf3 + `multilan sink/source`・NIC カウンタ 24 checks PASS・pktmon は非管理者で
   NOT_OBSERVABLE → NIC カウンタフォールバックをゲートオーナー受理）
5. Tailscale 併存時の非干渉と、停止後のネットワーク設定の正常復元 — **PASS**（Tailscale 併存 +
   停止後の TCP 再接続・既定ルート不変・**2026-12-22 に DNS 復元プローブも初実行成功**
   （`-RestoreProbeDomain example.com`）。Tailscale 自体の停止/起動サイクルは含まない — 依然未検証）

**未達（上記 PASS と混同しないこと）**: GUI/Service 実機ゲート（G2）、コード署名（G1）、
WFP（G3）、長時間運転ゲート B1〜B8。

実機受入ゲートの手順は `docs/adr/0002-usermode-connection-distribution.md`、
`docs/VALIDATION_PLAN.md`、`scripts/verify-bandwidth.ps1` を参照。

物理 NIC の実機受入ツール（VELO-8、Windows 11 実機・手動実行）:
`scripts/nic-inventory.ps1`（読み取り専用診断）→ `scripts/accept-physical-nics.ps1`
（CLI `list`/`transfer` + NIC カウンタ検証による単独/複数 NIC 比較・JSON/CSV 永続化）。
手順は `docs/BUILD_GUIDE.md` セクション 9。

**実機受入の経緯（2026-12-18・VELO-10/19/20/26・upload 方向）**:

1. **初回実行 — FAIL**: Windows 11 x64 実機（MURAKUMO: Killer E3100G 2.5GbE + USB 2.5GbE +
   Tailscale）で `accept-physical-nics.ps1 -Runs 3 -CheckTailscale` → 合算比 0.74x
   （しきい値 1.8x 未達）。Tailscale 併存と停止後復元は PASS。2本目（USB）NIC は
   OS 統計オブジェクト欠落で送出検証不能。
2. **独立レビュー（VELO-19）**: この FAIL は **測定方法と判定ロジックの欠陥に起因**
   （短時間転送での起動オーバーヘッド支配、「統計取得不能」と「未送出」の混同）し、
   製品側の帯域合算失敗を立証しない。blocking 項目 B1〜B3 のまま。
3. **修正（VELO-20）**: USB NIC 統計のフォールバック（`PerfCounterRaw`）と送出検証の三値化
   （PASS/FAIL/NOT_OBSERVABLE）。原因切り分けで **受信側 Mac が Wi-Fi 経由・経路上限
   約 1.1 Gbps** が合算低下の主要因であることを特定。
4. **再測定 — PASS**: 受信側を 10GbE 有線 + VELOCIX sink に変更し
   `accept-physical-nics.ps1 -Runs 5 -CheckTailscale` → 総合判定 **PASS**（合算比 **1.967x** ≥ 1.8x・
   最速単独 NIC 平均 1.042 Gbps / Aggregate 平均 2.05 Gbps、CoV 0.0372、送出検証
   単独 10/10 + 合算 5/5、USB は `PerfCounterRaw` で確認。成果物
   `velo10_acceptance_PASS_20261218.zip`）。15 秒 × 3 測定では合算 約 4.75 Gbps
   （単独比 約 2.00x）。1 GB/接続の再測定（VELO-26）は **2.00x / 4.696 Gbps・CoV 0.0004・
   送出検証 15/15 PASS**（`velo26_acceptance_PASS_20261218.zip`）。
5. **独立レビュー + pktmon 確認**: 品質管理レビューが生 JSON/CSV（要約値ではなく）を
   突き合わせ、改ざん・集計ミスなしを確認。別管理者セッションで pktmon により
   2 本の物理 NIC からの実送出を独立確認（`PktMon-VELO10.pcapng`）。

上記の 2026-12-18 PASS は **upload 方向・CLI 受入ゲート経路限定**の記録であり、
2026-12-22 の download/正本 iperf3 PASS（付録F）とは別の出来事である。
GUI/Service 実機ゲート（G2）、署名（G1）、WFP（G3）、長時間運転（B1〜B8）は
**依然未達 — 混同しないこと**。詳細は `DEVELOPMENT_STATUS.md` の VELO-10 セクション
（2026-12-22 更新 subsection 含む）参照。

## 設計と開発状況

- 要求仕様: `docs/REQUIREMENTS.md`（VELO-73 で VELO-2 指示書から復元 — 食い違う場合は指示書原文
  （issue VELO-2）が優先。受入状態の主張は行わない — 状態の SSOT は
  `docs/ACCEPTANCE_RUNBOOK.md` §0.1 + `DEVELOPMENT_STATUS.md`）
- アーキテクチャ全体: `docs/ARCHITECTURE.md`
- フェーズごとの実装範囲と検証ログ: `DEVELOPMENT_STATUS.md`
- ユーザーマニュアル: `docs/USER_MANUAL.md`（利用者向け手順・VELO-76 で追加）
- 変更履歴: `CHANGELOG.md`（実装済みと実機検証の要約 — 状態の SSOT は引き続き runbook §0.1 +
  `DEVELOPMENT_STATUS.md`）
- 参照整理文書（VELO-76 で追加・いずれも上記正本への参照と現時点の境界の整理であり、
  設計・受入状態の正本ではない）: `docs/NETWORK_DESIGN.md`（ネットワーク設計）/
  `docs/DRIVER_DESIGN.md`（WFP の境界）/ `docs/SECURITY.md`（セキュリティ不変条件）/
  `docs/TEST_PLAN.md`（テスト全体像）/ `docs/PERFORMANCE.md`（性能目標と測定）
- `LICENSE`: **保留** — ライセンス種別をリポジトリ履歴・ビルドメタデータ・公開情報のいずれからも
  確定できず、リポジトリ所有者の明示的な判断が必要（VELO-76 で明示的ブロッカーとして報告）。
- Phase 6（UDP/QUIC）: 実現可否・設計（VELO-17、ADR 0009・独立レビュー承認済み・
  PR #14 マージ済み）+ **ユーザーモード UDP はコードレベル実装済み**（VELO-51/52・
  ADR 0013/0014・ループバック/契約テスト合格）: UDP フロー NIC 固定 seam
  （`MultiLAN.Core.Net.Datagram` — `bind` + `IP_UNICAST_IF`/`IPV6_UNICAST_IF` + `connect`、
  1 ソケット = 1 フロー）、フロー単位 NIC 分散セレクタ、ユーザーモード UDP relay
  （loopback 既定・CLI `relay-udp`）。既存 TCP エンジン/公開 CLI 既定は無改変。
  **QUIC は非実装 — 非採用維持**（ADR 0009 決定 2）。`IP_UNICAST_IF`(UDP) の egress 実効性
  と帯域合算は**実機未検証**（VELO-10 ゲート・ADR 0009 U1 へ委任）— コードレベル実装と
  実機検証を混同しないこと。QUIC spike（ADR 0009 分割 #3）/WFP 由来 UDP relay
  （分割 #4 本来版・U4）は後続。
- Phase 7 は**検証計画 + 読み取り専用観測ハーネス**（VELO-16、`docs/BUILD_GUIDE.md`
  セクション 11、`scripts/observe-longrun.ps1`）。Windows 実機ゲート B1〜B8
  （長時間運転 / NIC フラップ / 再起動 / Tailscale 併存 / Speedtest 形式）は
  **すべて未実施**。
- リリース/インストーラー: 設計（VELO-9）+ **MSI パッケージング + リリース publish パイプラインを
  コード + CI レベルで実装（VELO-22 / VELO-41・ゲート G4 の一部）**。WiX v5 MSI 定義
  （`installer/wix/` — `ServiceInstall`/`ServiceControl`、メジャーアップグレード/ロールバック、
  Start Menu）、マージ publish（`scripts/publish-components.ps1`）、ビルド済み MSI の静的検査
  （`scripts/inspect-msi.ps1`・CI `package-msi` ジョブ）、バージョン同期検証
  （`Directory.Build.props` ↔ manifest ↔ `.wixproj`）。VELO-41 で再現可能な共通入口
  `scripts/build-release.ps1`（バージョン入力整合 → マージ publish → 前提検査 →
  [Windows] MSI ビルド + 検査）、成果物の .NET ランタイム / Windows x64 前提を PASS/FAIL で
  検査する `scripts/verify-release-prerequisites.ps1`（静的・任意 OS）、CI の前提検査ステップ +
  publish ペイロード成果物（`velocix-publish-payload`）を追加。設計/配布 SSOT は
  `docs/RELEASE_AND_INSTALL.md` + `installer/release-manifest.json`。
  **CI がビルドする MSI は未署名で、CI はインストールしない — 実機インストール成功ではない。
  前提検査は静的検査であり、実機のランタイムインストール済み証明ではない。**
  未着手（G4 の残）: コード署名（G1）、実機インストール/サービス登録検証（G2）、
  インストーラー UX でのインストール時ランタイム存在検出。
- Phase 5 WFP 透過リダイレクト: ポリシー seam + リダイレクトスキャフォールド + arm plan +
  FWPM ユーザーモード arm/teardown 結線は**コードレベル実装済み**（VELO-32/40/43/44・
  ADR 0012・クロスプラットフォーム ユニットテスト合格）。**ドライバー導入・署名（G1）・
  live WFP 登録・実トラフィック誘導・HVCI/Secure Boot 互換は未着手・未検証（G3）** —
  実トラフィックは一切誘導せず、Service/CLI にも未結線（ユーザーモードでの帯域合算
  実証を優先する方針は継続）。
