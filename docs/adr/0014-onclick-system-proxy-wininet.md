# ADR 0014: ワンクリック Windows システムプロキシ（WinINET）— ユーザー単位の適用と完全復元

- 状態: 採択
- 日付: 2026-12-20
- 対応 issue: VELO-54
- 関連: ADR 0010（ローカルブラウザプロキシ）、ADR 0011 §8（システムプロキシ自動設定の予約）、`docs/BROWSER_PROXY.md` §7

## 背景

VELO-31 までのローカルプロキシ（`LocalProxyServer`、ADR 0010/0011）は、ブラウザがプロキシを
**明示的に**設定した場合だけ経由する。通常の起動のままの Chrome / Edge（システムプロキシ＝WinINET を
読む）は VELOCIX を通らないため、「ワンクリックでブラウザ通信を高速化する」にはシステムプロキシの
自動設定が要る。ADR 0011 §8 はこれを明示的に先送りしており、「確実な復元設計（クラッシュ時復元を
含む）を伴う別 ADR」と定めていた。本 ADR がその設計である。

issue（VELO-54）の要件: GUI のワンクリックで WinINET システムプロキシを設定し、正常起動の
Chrome / Edge が VELOCIX 経由になること。初回有効化には日本語の同意ダイアログ（影響範囲・変更内容・
復元方法）が要る。既存プロキシ / PAC / 組織方針との競合は現在値を示して安全に停止すること。
管理者権限なし・ユーザー単位（HKCU）のみ。停止 / サービス停止 / アンインストール時に**完全復元**すること。
Windows のルート・DNS・アダプター・ファイアウォールは一切変更しない。

## 決定

1. **新しいクロスプラットフォームライブラリ `MultiLAN.SystemProxy`**:
   - `IWinINETProxyStore` を Seam とする。レジストリを触るのは `WinINETProxyStore` **ただ 1 つ**のみ
     （`[SupportedOSPlatform("windows")]`、他 OS では `PlatformNotSupportedException`）。
     テスト / デザイナーは `InMemoryWinINETProxyStore`（障害注入付き）を使う。
   - `SystemProxyManager` が Orchestrator（競合 → バックアップ → 書き込み → 検証 → ブロードキャスト、
     復元は検証付き + バックアップ削除のみ検証後）。`SystemProxyPaths`（バックアップ / ログ、既定
     `%LOCALAPPDATA%\VELOCIX`）、`SystemProxyBackup`（アトミック JSON、バージョン付き、破損は null）、
     `SystemProxyText`（資格情報マスク）、`SystemProxyConflictDetector`。
   - Presentation は `ISystemProxyService`（`SystemProxyServiceAdapter` / `MockSystemProxyService`）
     経由でのみ触り、VM ロジックはレジストリを一切知らない（クロスプラットフォームのまま）。

2. **ユーザー単位 HKCU のみ・昇格なし**: 対象は
   `HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings` の 6 値
   （`ProxyEnable` / `ProxyServer` / `Proxy`（legacy）/ `ProxyOverride` / `AutoConfigURL` / `AutoDetect`）。
   **存在（presence）もモデルに含む**: 値が無いことと空文字は別状態であり、復元は「無かったら消す」
   まで再現する（`DeepEquals` / 検証付き復元）。HKLM・WinHTTP・`DefaultConnectionSettings`・
   ルート・DNS・アダプター・ファイアウォールは触らない。

3. **書き込み主体は GUI / CLI プロセスのみ**: サービス（LocalSystem）は HKCU を**書かない**
   （サービスアカウントの HKCU は対話ユーザーのそれとは別ハイブのため、サービスが書いても
   ユーザーのブラウザには効かない）。IPC は読み取り専用（`SystemProxyModified` は常に false のまま）。
   適用 / 復元は対話ユーザーの GUI（または CLI `system-proxy`）が実行する。

4. **競合は同意の前に検出し、現在値（マスク済み）を示して安全に停止**:
   既存プロキシ（`ProxyEnable=1`）/ PAC（`AutoConfigURL`）/ WPAD（`AutoDetect=1`）/
   組織方針（ポリシーハイブの**プロキシ関連値名**のみ走査 — キーの存在は Windows 自身が unrelated な
   値で作るため基準にしない。`ProxyUser`/`ProxyPass` の値は**読まない**）/
   `ProxySettingsPerUser=0`（マシン全体強制 → ユーザー単位の適用は構造的に不可）。
   PAC / AutoDetect は WinINET では固定プロキシに優先するため、上書きすると**黙って無効化**される —
   機能的必要性でもあり、競合は「失礼」ではなく「無効化の防止」。

5. **同意フロー（初回有効化のみ）**: 日本語 / 英文のダイアログで影響範囲
   （システムプロキシを使うアプリの HTTP/HTTPS・LAN/VPN/Tailscale はローカルプロキシが直接
   接続するため直接のまま（既存の除外リストはそのまま保持）・
   QUIC/HTTP3・UDP・プロキシ非対応アプリは対象外）、変更内容（ユーザー単位の WinINET のみ・
   ルート/DNS/アダプター/ファイアウォールは不変・昇格不要）、復元方法（バックアップ → 停止 /
   サービス停止 / 手動で完全復元）を明示し、既定ボタンは「いいえ」。確認手段が無い場合は
   送信しない（同意は仮定しない）。競合が先に検出された場合、拒否される操作の同意は**聞かない**
   （現在値の表示で停止）。

6. **ワンクリックの完全性（順序）**: 競合チェック → 同意 → サービスプロキシの待受確認
   （`Connected` かつ制御可能であること。非 listening なら `proxy.start` を試み、失敗したら
   **Windows 設定に何も触れずに**拒否 — 死んだポートを向けない）→ 適用 + 検証 →
   `InternetSetOption(INTERNET_OPTION_SETTINGS_CHANGED | REFRESH)` で即反映。
   すでに適用済みなら冪等（何も書き直さない）。バックアップ保留中なら拒否
   （上書きすると本来の初期設定を失う）。

7. **完全復元の経路（すべて存在厳密 + 検証付き）**:
   - GUI / トレイの「元の設定に戻す」、および「高速化を停止」（プロキシ停止時にシステムプロキシも
     同時に復元 — 死んだポートを向いたままにしない）。
   - **サービス消失時の自動復元**: 適用中 & 連続 3 回（既定 5 秒ポーリング ≈ 15 秒）の
     非接続スナップショットで 1 度だけ復元（サービスの一時的な再起動でフラップしない）。
     `WaitingForNics` / `Faulted` 等の接続中の非 listening は**警告のみ**（自動復元しない —
     一時的で復帰し得るため、ユーザーの適用設定を勝手に壊さない）。
   - **起動時残留チェック**: 前回セッションの適用が残っていれば復元を**提案**（「いいえ」なら
     適用したまま残す）。外部で設定が変わっていた場合（バックアップと現在値が不一致）は
     **上書きせず警告のみ**（ユーザーの自前設定を VELOCIX が消さない）。
   - **終了時**: トレイからの終了のみ（X はトレイへ隠す）。適用中なら復元を提案。
   - 復元失敗時はバックアップを**保持**し他を一切書かない（再試行が常に安全）。

8. **アンインストールは MSI カスタムアクションをしない**: CI は MSI を一切インストールしないため、
   インストーラーに復元コードを置くと**未検証のコードを出荷することになる**。代わりに
   (a) CLI `multilan system-proxy restore`（`--root` でバックアップ位置指定可）、
   (b) 起動時残留チェック（GUI を開けば案内される）、(c) `docs/BROWSER_PROXY.md` §7 の
   手順書（手動復元 + レジストリの直接修復）でカバーする。バックアップは
   `%LOCALAPPDATA%\VELOCIX`（ユーザー単位）にあり、MSI はそこを触らない。

9. **トレイ（WinForms `NotifyIcon`、WPF プロジェクトに `UseWindowsForms`）**: 状態ヘッダ
   （高速化 on/off・システムプロキシ on/off）、ワンクリックで高速化 / 高速化を停止 /
   元の設定に戻す / 診断 / 開く / 終了。X・最小化はトレイへ隠す。アイコンは
   `SystemIcons.Application`（リポジトリに .ico が無いため — 後続で差し替え可）。
   メニューは開くたび VM の現状態から再構築。

10. **CLI `multilan system-proxy status|enable|restore [--port N] [--root <dir>]`**:
    `status` は読み取り専用（診断・受入検証用）、`enable` は実際のレジストリを書き換えるため
    **自動テストでは実行しない**（実機受入でのみ）、`restore` は冪等。`--root` は
    バックアップ / ログの位置のみ変更（レジストリは常に実際の HKCU）。

11. **ログ / 表示は資格情報をマスクせずに一切出力しない**: `ProxyServer` は `user:pass@host` を含み得るため、
    表示・ログ・メッセージは `SystemProxyText.MaskProxyServer` / `MaskUrlUserInfo` を通す。
    バックアップファイルは**生値を保持**（復元は完全一致でなければならなく、ファイルはレジストリ
    キーと同じ保護レベルの設定ファイル）。状態ログは遷移のみ（ペイロード・ヘッダー・資格情報なし）。

12. **対象外（安全なフォールバックのまま）**: QUIC/HTTP3・UDP・システムプロキシを使わないアプリ
    （通常通信のまま。遮断しない）。WinHTTP（システムサービスのプロキシ — 別問題）。
    マシン全体設定・昇格。NIC 選択と Wi-Fi 扱いは**後続のサブ issue**（本 PR の範囲外）。

## 影響

- 新規: `src/MultiLAN.SystemProxy`（ライブラリ）、`tests/MultiLAN.SystemProxy.Tests`（60 テスト:
  テキスト / 競合 / バックアップ / マネージャの安全規則）、`docs/adr/0014`。
- Presentation: `ISystemProxyService` + adapter + mock、`DashboardViewModel`（トグル / 復元コマンド、
  同意・競合・サービス自動起動・サービス消失自動復元・起動時残留チェック・診断テキスト、日英
  `SysProxy.*` / `Tray.*` 文言）、`DesignDashboardViewModel`。
- Desktop: 配線（`WinINETProxyStore` → `SystemProxyManager` → VM）、システムプロキシカード、
  トレイ（`UseWindowsForms`、X → トレイへ隠す、終了はトレイのみ + 復元提案）。
- CLI: `system-proxy` サブコマンド（`Multilan.Cli.Tests` に HERMETIC テスト — `enable` は実行しない）。
- ADR 0010 §「Windows 設定を変更しない」/ ADR 0011 §8 の不変条件は**本 ADR で意図的に限定**される:
  「ユーザー単位の WinINET プロキシ 6 値」のみを、同意 + バックアップ + 検証付き復元を伴って
  変更し得る。それ以外（WinHTTP・ルート・DNS・アダプター・ファイアウォール・マシン全体・
  サービスによる書き込み）は従来どおり一切変更しない。
- 実機受入: `docs/ACCEPTANCE_RUNBOOK.md` §5.4 / `docs/BROWSER_PROXY.md` §7（Chrome / Edge、
  競合、PAC、サービス停止、再起動、復元のエビデンス）。
