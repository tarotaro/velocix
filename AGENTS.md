# AGENTS.md

VELOCIX の開発・検証・安全運用ルール（このリポジトリを直接 checkout する開発者・AI エージェント向け）。
作成: Qwen4-mac (Multica) / 2026-12-22 (VELO-79)

位置づけ: 本文書は**ルールと正本へのナビゲーション**であり、受入・検証状態を独自に再判定しない。
状態の SSOT は `docs/ACCEPTANCE_RUNBOOK.md` §0.1 + `DEVELOPMENT_STATUS.md`「実機受入ゲート —
未検証項目の状態」+ 付録B/C/D/E/F。要求仕様は `docs/REQUIREMENTS.md`（VELO-2 指示書と食い違う
場合は指示書原文を優先）。本文書が正本文書と食い違った場合は**正本文書を優先**し、その
食い違いを issue に記録すること（`docs/ACCEPTANCE_RUNBOOK.md` と同じ規約）。

## 1. プロジェクトと対象環境

- VELOCIX は Windows 11 x64 上で**複数の物理 LAN アダプターを同時利用**し、通信を接続単位で
  異なる物理 NIC へ分散して実効スループットを向上させるアプリケーション。外部 VPN サーバーや
  ルーター側 LACP を不要とする。
- 現在の主機能は「明示設定したアプリのみが対象のローカルプロキシ（ブラウザ・一般通信向け）」
  （`docs/BROWSER_PROXY.md`）。WFP 透過リダイレクトは後続フェーズ（`docs/DRIVER_DESIGN.md`・
  `docs/adr/0012-wfp-redirect-boundary.md`）。
- 技術基準（`docs/REQUIREMENTS.md` §7・採用バージョンの決定記録は `docs/adr/0001-target-framework.md`）:
  C#/.NET 10 LTS（`net10.0`）/WPF/MVVM、C++20 以降/Winsock2/IOCP、Windows IP Helper API、
  Windows Service、Named Pipe、WFP、WiX v5、テストは xUnit（C#）/ PowerShell ロジックテスト。
- NIC 名・IP・インターフェース番号を**ハードコードしない**（動的検出）。仮想アダプター
  （Tailscale/TAP-Windows/WireGuard/Hyper-V/WSL/VM/Docker 等）は既定で除外する。
- スループット目標（例: 2.5Gbps×2 で実効 4.0〜4.7Gbps）は**保証値ではなく、実機検証は未完了** —
  `docs/REQUIREMENTS.md` §1 の記載を達成の証拠にしないこと。
- 設計・構成の正本: `docs/ARCHITECTURE.md` + `docs/adr/`（0001〜0017）。マイルストーン M0〜M8 と
  ゲートは `docs/ROADMAP.md`。定量検証計画（M1 ゲート 9 条件・T1〜T7）は
  `docs/VALIDATION_PLAN.md` §3.2/§3.3。

## 2. ビルドとテスト

- 共通入口（ローカルと CI が同一）: `scripts/build.ps1` — `scripts/*.ps1` の構文チェック →
  ソリューション自動検出 → restore/build/test（既定 Release・終了コード 0 = 成功）。
  詳細は `docs/BUILD_GUIDE.md` §1。
- 直接呼ぶ場合（.NET 10 SDK が必要）:

  ```bash
  dotnet build MultiLAN.sln -c Release
  dotnet test  MultiLAN.sln -c Release
  ```

- 受入・観測スクリプトのロジックテスト: `scripts/tests/`（合成データ・クロスプラットフォーム・
  決定論的）。リリースマニフェストの静的検査: `scripts/verify-release-manifest.ps1`。
- CI: `.github/workflows/windows-ci.yml`（Windows runner の build-test + package-msi —
  **未署名 MSI** のビルドと静的検査まで。インストールの成功ではない）。
- **境界**: ビルド/テストの PASS は**コードレベル検証**を意味し、Windows 実機受入を意味しない。
  `scripts/verify-bandwidth.ps1` などの実機検証は CI/ローカルの成功条件に含めない
  （`docs/BUILD_GUIDE.md` §3「CI テスト vs 実機検証」）。

## 3. 検証境界 — 未検証を成功と報告しない

- 実装ごとに **ビルド → テスト → コミット → `DEVELOPMENT_STATUS.md` 更新** を行う
  （`docs/ROADMAP.md` 横断ルール）。
- **モックと実測を区別**し、未検証は未検証と明示する。TODO だけを残して実装済みとしない。
  **GUI 表示だけで成功と判断しない**（定量判定は `docs/VALIDATION_PLAN.md` が正本 —
  NIC カウンタ/pktmon による送出検証、同一条件の複数回測定と CoV 比較を含む）。
- 現在の境界の概要（2026-12-31 時点 — **最新状態は必ず SSOT を参照**）:
  - upload 方向の CLI 受入ゲートは PASS（2026-12-18・`accept-physical-nics.ps1` 経路）。
    download 方向と正本 iperf3 経路（`scripts/verify-bandwidth.ps1`）も **2026-12-22 に
    実機実施（定量中核 PASS・両方向 `Verdict=PASS` — `docs/ACCEPTANCE_RUNBOOK.md` 付録F.2/F.6）**。
    マトリクス定義の 30秒×5回反復は **2026-12-31 に両方向で実施済み（定量中核 PASS —
    upload 4.731 Gbps・1.993x・CoV 0.0070 / download 4.742 Gbps・1.998x・CoV 0.0002 —
    付録H.6）**。9 条件は **PARTIAL のまま**（T2b/T7 は未実施 — 付録F.2）。
    **いずれも「リンク合算の実証」（LAN 内測定）であり、インターネット速度の向上保証ではない**。
    GUI/Service ゲート（G2）、コード署名（G1）、WFP live（G3）、長時間運転ゲート B1〜B8 は
    未実施 / PARTIAL / BLOCKED のまま。
  - Issue/ボードの完了は**実機受入ゲート完了を意味しない**（`DEVELOPMENT_STATUS.md`
    「実機受入ゲート」節の追跡方法参照）。
- **次を完了扱いにしないこと**: 未実施の Windows 実機ゲート、コード署名（G1）、
  ドライバー/WFP 導入（G3）、ネットワーク設定変更。これらは明示的な承認と
  実機・ユーザー操作が解消されて初めて実施・報告できる（`docs/ACCEPTANCE_RUNBOOK.md` §9.6）。
- 文書の状態記載を変更する場合も **未実施 → PASS への書き換えをしてはならない** —
  状態の移動は実機エビデンス（runbook 付録B/C/D/E/F の形式）と独立レビューを経てのみ行う。

## 4. Git 運用

- **main への直接編集は禁止**。作業単位でブランチ/worktree を切り、PR + 実装者以外の
  エージェントによる独立レビューを通す。
- コミットメッセージは英語。フェーズごとにコミットし、`DEVELOPMENT_STATUS.md` を
  同じ変更内で更新する。
- エージェント間の同時編集を避ける。実機実施の派遣は VELO-49/58/64 のパターンに従い
  実施追跡 Issue を作成する（同じゲートの重複 Issue は作らない）。

## 5. 安全上の禁止事項（不変条件）

- **管理者権限・ドライバー導入・既存ネットワーク設定変更は事前の承認を必ず得る**
  （`docs/REQUIREMENTS.md` §7）。
- 受入・観測スクリプトは Windows ネットワーク設定（ルート/DNS/プロキシ/アダプター/
  ファイアウォール）を**変更しない** — 読み取り + 明示宛先のトラフィック生成のみ
  （`docs/ACCEPTANCE_RUNBOOK.md` §1.1）。
- Windows Defender / Firewall / Secure Boot / メモリ整合性（HVCI）を**無効化しないし、
  要求もしない**。配布物にドライバーを**含めない**。
- **インバウンドのネットワークリスナーを持たない**: IPC は ACL 付きローカル名前パイプのみ、
  ユーザーモードプロキシはループバック（既定 127.0.0.1:18080）のみ。ファイアウォールルールの
  変更を必要としないこと（`docs/SECURITY.md` §1）。
- 資格情報・TLS 鍵を保存も転送もしない。**TLS を復号しない**（MITM・中間者証明書なし・
  `docs/SECURITY.md` §2）。VPN キルスイッチやセキュリティポリシーを迂回しない。
- GUI は昇格しない。サービスは既定 `LocalService`（最小権限）。
- 測定先は**明示的に許可された受信側マシン/URL のみ**。第三者 Speedtest 等への自動大量通信は
  しない（Speedtest 公式アプリ/ブラウザはユーザー向け参照のみ）。
- Tailscale と共存する（既定除外のまま非干渉を確認）。リンク速度の単純加算や仮想 NIC の
  二重計上を報告に含めない。

## 6. ライセンス

- `LICENSE` は**保留** — ライセンス種別をリポジトリ履歴・ビルドメタデータ・公開情報のいずれから
  も確定できず、リポジトリ所有者の明示的な判断が必要（VELO-76 で明示的ブロッカーとして報告・
  `docs/REQUIREMENTS.md` §9 の更新注記参照）。**種別を推測して記載せず、ライセンスファイルを
  勝手に追加しない**。既存の判断（保留）を変更しない。

## 7. 正本文書マップ（ナビゲーション — 状態の主張はしない）

| 内容 | 正本 |
|---|---|
| 要求仕様（食い違う場合は VELO-2 指示書原文が優先） | [docs/REQUIREMENTS.md](docs/REQUIREMENTS.md) |
| マイルストーン M0〜M8 とゲート・横断ルール | [docs/ROADMAP.md](docs/ROADMAP.md) |
| アーキテクチャ・設計原則 | [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) + [docs/adr/](docs/adr/)（0001〜0017） |
| M1 定量ゲート（9 条件）・テストマトリクス T1〜T7 | [docs/VALIDATION_PLAN.md](docs/VALIDATION_PLAN.md) |
| ビルド・CI・実機受入手順 | [docs/BUILD_GUIDE.md](docs/BUILD_GUIDE.md) |
| 残存 Windows 実機ゲートの実行手順と状態 | [docs/ACCEPTANCE_RUNBOOK.md](docs/ACCEPTANCE_RUNBOOK.md) |
| 実装状況・検証ログ・実機受入ゲートの状態 | [DEVELOPMENT_STATUS.md](DEVELOPMENT_STATUS.md) |
| 主機能（ブラウザ・一般通信向けプロキシ）の範囲と受入 | [docs/BROWSER_PROXY.md](docs/BROWSER_PROXY.md) |
| リリース/インストーラー・ゲート G1〜G4・安全不変条件の機械検証 | [docs/RELEASE_AND_INSTALL.md](docs/RELEASE_AND_INSTALL.md) |
| セキュリティ不変条件 | [docs/SECURITY.md](docs/SECURITY.md) |
| WFP の境界（後続フェーズ） | [docs/DRIVER_DESIGN.md](docs/DRIVER_DESIGN.md) |
| ユーザーマニュアル / 変更履歴 | [docs/USER_MANUAL.md](docs/USER_MANUAL.md) / [CHANGELOG.md](CHANGELOG.md) |
| README（概要・Build & Test・測定の位置づけ） | [README.md](README.md) |
