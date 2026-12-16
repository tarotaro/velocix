# velocix

VELOCIX Network Accelerator — Beyond the Single Link.
Windows 11 上で複数の物理 LAN アダプターを同時使用し、接続単位で通信を複数の物理 NIC に
分散してアプリケーションレベルの合計スループットを向上させるネットワーク高速化アプリケーション。

![Windows CI](https://github.com/tarotaro/velocix/actions/workflows/windows-ci.yml/badge.svg)

> 単一 TCP 接続の分割は行わない。回線・ルーター・通信先の性能を超えることはできず、
> リンク速度の単純加算は保証値ではない。

## 現在の到達点（Phase 1 最初の成果物）

`MultiLAN.sln` に 3 プロジェクト（**.NET 10 / `net10.0`**、ADR 0001）:

| プロジェクト | 役割 |
|---|---|
| `src/MultiLAN.Core` | 動的 NIC 検出 + フィルタ、NIC 指定 TCP（bind + `IP_UNICAST_IF`）、接続分散プランナー、ベンチマークエンジン、JSON/CSV 出力 |
| `src/MultiLAN.Cli` (`multilan`) | `list` / `benchmark` / `sink` コマンド |
| `tests/MultiLAN.Core.Tests` | xUnit ユニット + ループバック結合テスト |

## Build & Test

- 共通入口（ローカルと CI）: `scripts/build.ps1` — 詳細は `docs/BUILD_GUIDE.md`。
- CI: GitHub Actions「Windows CI」（`.github/workflows/windows-ci.yml`、windows-latest runner、.NET 10 SDK）。
  `MultiLAN.sln` を自動検出して restore / build / test を実行する。
- 実機帯域検証（`scripts/verify-bandwidth.ps1`）は CI の成功条件に含めない（Windows 11 実機 +
  LAN 内許可済み iperf3 サーバーが必要）。検証方針は `docs/VALIDATION_PLAN.md`。

直接呼ぶ場合（.NET 10 SDK が必要）:

```bash
dotnet build MultiLAN.sln -c Release
dotnet test  MultiLAN.sln -c Release
```

## 使い方

```bash
# 物理候補 NIC を一覧（仮想/VPN/無線は既定で除外）
multilan list                 # 表形式
multilan list --all --json    # 除外理由付きで全件を JSON

# 受信側（LAN 内の別マシン、または同一ホスト）で TCP シンクを起動
multilan sink --port 5201

# 候補 NIC に接続を分散してアプリ転送量を測定（JSON/CSV 出力可）
multilan benchmark --host 192.168.1.50 --port 5201 \
    --connections 8 --duration 30 --strategy rr --json
```

負荷分散方式: `rr`（ラウンドロビン）/ `weighted`（リンク速度加重）/ `leastconn`。
製品既定の Adaptive Bandwidth Balancing は後続フェーズ。

## 重要: 測定の位置づけ（未検証事項）

`benchmark` が報告するスループットは **アプリケーションが書き込んだバイト数ベース** であり、
以下は **本リポジトリでは未検証**。成功扱いにしない:

1. Windows 11 x64 実機での NIC 検出・候補フィルタの正しさ
2. `bind` + `IP_UNICAST_IF` による **送出 NIC の実測確認**（`Get-NetAdapterStatistics` カウンタ増分 / pktmon）
3. 2 本以上の物理 NIC での、単独 NIC を再現可能に上回る **合計スループット**
4. 外部 TCP 受信側を用いた両 NIC の実送受信
5. Tailscale 併存時の非干渉と、停止後のネットワーク設定の正常復元

実機受入ゲートの手順は `docs/adr/0002-usermode-connection-distribution.md`、
`docs/VALIDATION_PLAN.md`、`scripts/verify-bandwidth.ps1` を参照。

## 設計と開発状況

- アーキテクチャ全体: `docs/ARCHITECTURE.md`
- Phase 1 の実装範囲と検証ログ: `DEVELOPMENT_STATUS.md`
- WFP ドライバー・Service・WPF・インストーラー・透過プロキシは未着手
  （ユーザーモードでの帯域合算実証を優先する方針のため）。
