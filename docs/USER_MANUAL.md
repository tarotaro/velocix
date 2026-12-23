# VELOCIX ユーザーマニュアル

作成: Qwen4-mac (Multica) / 2026-12-22 (VELO-76)

位置づけ: 利用者向けの手順書です。設計の正本は `docs/ARCHITECTURE.md` + `docs/adr/`、
主機能の詳細な仕様と実機検証記録は `docs/BROWSER_PROXY.md`、ビルドは `docs/BUILD_GUIDE.md`、
配布/インストールは `docs/RELEASE_AND_INSTALL.md`、受入ゲートの状態は
`docs/ACCEPTANCE_RUNBOOK.md` §0.1 + `DEVELOPMENT_STATUS.md` が正本です。
本文書と正本文書が食い違った場合は正本文書を優先してください。

**前提となる率直な注意（必读）:**

- VELOCIX は**プレリリース（0.x・未リリース）**です。署名付きの配布インストーラーは
  提供されていません（`docs/RELEASE_AND_INSTALL.md` ゲート G1/G2 参照）。
- 高速化の効果は**複数接続の合計帯域**に現れます。単一接続の速度や遅延は改善しません。
  回線・ルーター・通信先の性能を超えられず、リンク速度の単純加算は保証値ではありません。
- 実機で確認済みなのは「Chrome / Edge の接続が 2 NIC に分散すること」までです。
  **合計帯域の向上（高速化）は未検証**です（測定先が律速 — `docs/BROWSER_PROXY.md` §3/§5.4）。

## 1. VELOCIX とは

Windows 11 上で、ブラウザなどの一般的なインターネット通信を、明示的なローカルプロキシ経由で
複数の物理 LAN アダプター（有線 NIC）へ**接続単位**で分散するネットワーク高速化アプリケーションです。
1 つの TCP 接続を分割することはありません。外部 VPN サーバーやルーター側設定（LACP 等）は不要です。

- 対象: 明示的にプロキシを設定したアプリ（Chrome / Edge / curl / ダウンロードツール等）の
  **新規 TCP 接続**。
- やらないこと: TLS の復号・中間者化、Windows のネットワーク設定（ルート/DNS/アダプター/
  ファイアウォール）の無断変更、ドライバー導入、セキュリティ機能（Defender / Secure Boot 等）の
  無効化。詳細は `docs/SECURITY.md`。
- LAN 内 / loopback / Tailscale / VPN 経路 / IPv6 の宛先は NIC 固定せず、通常の Windows
  ルーティングで直接接続します（VPN を迂回しません）。

## 2. 動作要件

| 項目 | 要件 |
|---|---|
| OS | Windows 11 x64（GUI / サービス）。CLI はクロスプラットフォーム（開発・診断用） |
| ランタイム | .NET 10 ランタイム（GUI は Windows Desktop ランタイム・`Microsoft.WindowsDesktop.App`）。SDK からのビルドには .NET 10 SDK |
| NIC | 分散に使う物理有線 NIC 2 本以上（Up・IPv4 あり）。仮想/VPN/無線は既定で除外 |
| その他 | Tailscale 等の VPN と併存可能（非干渉を設計・CLI 経路で実機確認済み） |

## 3. コンポーネント

| コンポーネント | 実行ファイル | 役割 |
|---|---|---|
| GUI | `MultiLAN.Desktop.exe` | WPF ダッシュボード（状態・NIC・統計・プロキシ/NIC 選択の操作） |
| サービス | `MultiLAN.Service.exe` | 常駐ホスト + ローカル IPC + 常駐ローカルプロキシ。`--console` でコンソール実行も可（管理者不要） |
| CLI | `multilan.exe` | 診断・開発・受入検証用（`proxy` がブラウザ向け入口。その他はエンジン検証用 — §7） |

配布構成・バージョン方針は `docs/RELEASE_AND_INSTALL.md` §1〜§2。

## 4. セットアップ

### 4.1 インストーラーについて（現状）

CI は未署名の MSI をビルドしますが、**実機インストールの検証は完了しておらず（G2 PARTIAL）、
署名も行っていません（G1 未着手）**。現時点ではソースからのビルド利用を推奨します:

1. .NET 10 SDK をインストールします。
2. リポジトリを取得し、`scripts/build.ps1`（または `dotnet build MultiLAN.sln -c Release`）で
   ビルドします（詳細は `docs/BUILD_GUIDE.md`）。
3. 実行ファイルの場所:
   - CLI: `src\MultiLAN.Cli\bin\Release\net10.0\multilan.exe`
   - サービス: `dotnet run --project src\MultiLAN.Service -- --console`（開発時）または
     `dotnet publish src/MultiLAN.Service -c Release -o <出力先>`
   - GUI: `src\MultiLAN.Desktop` の publish 成果物（Windows のみ実行可）

### 4.2 サービスの起動

```powershell
# コンソールモード（開発・テスト用・管理者不要・Ctrl+C で停止）
dotnet run --project src/MultiLAN.Service -- --console
```

Windows サービスとして登録する場合は管理者権限が必要です（`docs/BUILD_GUIDE.md` §7.2 の
`sc.exe` 手順、または MSI の `ServiceInstall`）。**SCM 登録での運用は実機検証が PARTIAL のまま
です**（`docs/ACCEPTANCE_RUNBOOK.md` §2）。サービス未接続でも GUI は「利用不可」を明示表示し、
クラッシュしません。

## 5. 主機能 — ブラウザ・一般通信の高速化

利用経路は 2 系統あります。**どちらも VELOCIX がシステムプロキシを無断で変更することはありません。**

### 5.1 経路 A: アプリごとにプロキシを明示設定（推奨・検証済み範囲が広い）

1. ローカルプロキシを起動します（CLI または サービス経由 — §5.3）。
2. 対象アプリにプロキシ `127.0.0.1:18080`（SOCKS5 または HTTP）を**明示的に**設定します:

```powershell
# CLI でプロキシ起動（Ctrl+C で停止）
multilan proxy --port 18080 --log proxy.jsonl --stats-interval 5

# curl 経由の例
curl.exe -x socks5h://127.0.0.1:18080 https://example.com/

# Chrome / Edge（既存プロファイルを汚さないよう専用プロファイルで起動する例）
& "C:\Program Files\Google\Chrome\Application\chrome.exe" --proxy-server="socks5://127.0.0.1:18080" --user-data-dir="$env:TEMP\velocix-chrome"
```

停止・異常終了時は Windows 設定を変えていないため復元作業は不要です。クライアントのプロキシ指定を
外せば通常通信に戻ります。主なオプション（`--strategy` / `--nic-exact` / `--exclude` 等）は
`docs/BROWSER_PROXY.md` §2。

### 5.2 経路 B: GUI のワンクリック「ブラウザ高速化」（明示同意制・実機検証は部分実施）

GUI（`MultiLAN.Desktop`）の「ブラウザ高速化を有効化」カードから、**明示的な同意ダイアログ**（既定
「いいえ」）で WinINET の per-user プロキシ設定（HKCU・管理者不要）を一時的に VELOCIX の
ループバックプロキシへ向け、通常起動の Chrome/Edge をそのまま高速化経路に載せられます
（`docs/BROWSER_PROXY.md` §7）。

安全性の仕組み（OS 非依存テストで検証済み）:

- 変更前に現設定をディスクへ**退避**してから適用（クラッシュしても次回起動で復元可能）。
- 既存プロキシ / PAC / 自動検出（WPAD）/ 組織ポリシーとの**競合を検出したら上書きせず停止**。
- 停止時は元設定へ**厳密復元**（再読込で完全一致を確認）。復元できない場合はバックアップを
  保持し、GUI が再試行を促します。
- アプリ終了時（トレイの「終了」）に管理中なら自動的に復元します。

**率直な状態**: 実機受入は部分実施です（WPAD 競合拒否 PASS / トレイ常駐・終了時フック PARTIAL /
Apply・Restore のラウンドトリップ等は BLOCKED — `docs/ACCEPTANCE_RUNBOOK.md` 付録C）。
実環境で WPAD 自動検出が有効な場合、この経路は競合拒否されるのが仕様どおりの挙動です。

### 5.3 サービス経由の常駐プロキシ

GUI の「ローカルプロキシ（ブラウザ向け）」カードで **プロキシを有効化** を押すと（確認ダイアログで
「はい」選んだ時のみ）、サービスが loopback で待受を開始します（`docs/BROWSER_PROXY.md` §6）。

- 有効化は永続化されず、サービス再起動後は常に停止状態から始まります。
- 「プロキシを停止」でポートを即解放します。サービス停止時も解放されます。
- 候補 NIC がゼロの間はポートを閉じ「候補 NIC 待ち」、戻れば自動再開します。
- ブラウザ高速化（§5.2）は、このローカルプロキシが実際にリッスンしている間のみ有効化できます。

### 5.4 NIC の選択

ダッシュボードの NIC 候補行のチェックボックスで利用 NIC を明示選択（または「自動に戻す」）できます。
選択は**新規接続のみ**に影響し、確立済み接続は引き移りません。サービス再起動後は自動モードへ戻ります。
切断/復旧時は選択と現行候補の再計算で自動反映されます。Wi-Fi は「Wi-Fi（既定では除外）」
と表示され、自動モードでは使用しません。使う場合は接続中の Wi-Fi にチェックを入れて「選択を適用」してください。

## 6. トレイと終了

- ウィンドウを閉じてもタスクトレイに常駐し、高速化を維持します。メニューは
  「ウィンドウを開く / ブラウザ高速化を停止して元に戻す / 終了」。
- **実アプリの終了はトレイの「終了」で行ってください**（終了時に WinINET 設定を管理中なら
  復元するフックがあるため）。

## 7. 開発者向け診断 CLI（上級者向け）

`multilan` の `transfer` / `relay` / `benchmark` / `sink` / `source` / `relay-udp` は、
NIC 検出・接続分散・送受信カウンター・プロキシ経路を**検証するための診断/受入テスト用**であり、
製品の主利用方法ではありません。使用例と注意は `README.md`「開発者向け診断CLI」を参照してください。
実機帯域検証のスクリプトは `docs/BUILD_GUIDE.md` §9〜§11。

## 8. トラブルシューティング

| 症状 | 確認事項 |
|---|---|
| ブラウザが速くならない / 効果がない | 分散は**複数接続の合計帯域**にのみ効果が出る設計です。単一接続の速度は改善しません。効果が測定できるのは、複数接続が並びかつ測定先/回線が NIC 1 本の上限に届く構成の場合です（`docs/BROWSER_PROXY.md` §3/§5.4） |
| プロキシ経由で接続できない | プロキシが起動しているか確認（`netstat -ano | findstr 18080`）。クライアント側のプロキシ指定（アドレス/ポート/プロトコル）を確認。サービス経由の場合はカードの状態（停止中 / 候補 NIC 待ち / 待受中）を確認 |
| GUI で「利用不可」と表示される | サービスが起動していないか、パイプ接続権限不足です。サービス（コンソールモードでも可）を起動し、再接続を待ちます（5 秒ポーリングで自動追いつきます） |
| ブラウザ高速化が競合で停止する | 既存プロキシ / PAC / WPAD 自動検出 / 組織ポリシーが検出されたため**上書きせず停止しています**（仕様）。自動検出の無効化など環境側の整理が必要か、経路 A（明示設定）を使ってください |
| ポート 18080 が使用中 | `multilan proxy --port <空きポート>` で変更するか、既存のプロキシを停止してください |
| NIC の IP が変わった | プロキシのバインドは起動時スナップショットです。新しい IP を取り込むにはプロキシ/サービスの再起動が必要です（`docs/BROWSER_PROXY.md` §5.2） |

## 9. 既知の制限（要約 — 正本は DEVELOPMENT_STATUS.md）

- 単一 TCP 接続は分割しない。リンク速度の単純加算は保証値ではない。
- NIC 固定は IPv4 のみ（IPv6 宛先は安全側の直接接続）。
- TLS は復号しない（トンネルは不透明中継）。資格情報は保存も転送もしない。
- UDP/QUIC は対象外（UDP relay は診断用のみ・QUIC 非採用 — `docs/adr/0009`/`0014`）。
- WFP による透過リダイレクトはまだ実トラフィックに影響しません（コード境界のみ —
  `docs/DRIVER_DESIGN.md`）。
- GUI の描画品質・高 DPI・SCM サイクル・イベントログ等の一部実機検証は未完了です
  （`docs/ACCEPTANCE_RUNBOOK.md` §0.1）。

## 10. 関連文書

| 内容 | 文書 |
|---|---|
| 主機能の仕様・実機検証記録・手順 | `docs/BROWSER_PROXY.md` |
| ビルド・実行・受入スクリプト | `docs/BUILD_GUIDE.md` |
| 配布・インストーラー・ゲート G1〜G4 | `docs/RELEASE_AND_INSTALL.md` |
| 残存 Windows 実機ゲートの手順と状態 | `docs/ACCEPTANCE_RUNBOOK.md` |
| セキュリティの方針と不変条件 | `docs/SECURITY.md` |
| 設計の正本 | `docs/ARCHITECTURE.md` + `docs/adr/` |
| 要求仕様 | `docs/REQUIREMENTS.md` |