# VELOCIX / MultiLAN Accelerator

Windows 11 x64 上で複数の物理 LAN アダプターを同時利用し、接続単位で通信を複数の
物理 NIC に分散してアプリケーションレベルの合計スループットを高めることを目指す
ネットワーク高速化アプリケーション。本リポジトリは **Phase 0/1 のユーザーモード縦切り**
（CLI による NIC 検出・NIC 指定 TCP・複数 NIC 分散ベンチマーク）を含む。

> 単一 TCP 接続の分割は行わない。回線・ルーター・通信先の性能を超えることはできず、
> リンク速度の単純加算は保証値ではない。

## 現在の到達点（Phase 1 最初の成果物）

`MultiLAN.sln` に 3 プロジェクト:

| プロジェクト | 役割 |
|---|---|
| `src/MultiLAN.Core` | 動的 NIC 検出 + フィルタ、NIC 指定 TCP（bind + `IP_UNICAST_IF`）、接続分散プランナー、ベンチマークエンジン、JSON/CSV 出力 |
| `src/MultiLAN.Cli` (`multilan`) | `list` / `benchmark` / `sink` コマンド |
| `tests/MultiLAN.Core.Tests` | xUnit ユニット + ループバック結合テスト |

## ビルドとテスト

```bash
dotnet build MultiLAN.sln -c Release
dotnet test  MultiLAN.sln -c Release
```

> **フレームワーク注記:** 製品ターゲットは **.NET 10 (LTS)**（`docs/adr/0001-target-framework.md`）。
> 現在のビルド/開発ランタイムに入っている SDK が .NET 7 のみのため、暫定的に `net7.0` で
> ビルド・テストしている。.NET 10 SDK が利用可能になり次第 `<TargetFramework>` を引き上げる。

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

実機受入ゲートの手順とスクリプトは `docs/adr/0002-usermode-connection-distribution.md`
および（別ブランチ/PR の）`scripts/verify-bandwidth.ps1` を参照。

## 開発状況

`DEVELOPMENT_STATUS.md` を参照。WFP ドライバー・Service・WPF・インストーラー・透過プロキシ
は未着手（ユーザーモードでの帯域合算実証を優先する方針のため）。
