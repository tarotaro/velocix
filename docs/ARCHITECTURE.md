# ARCHITECTURE (Phase 1 slice)

本書は現時点で実装済みのユーザーモード縦切り（CLI + Core ライブラリ）の構成を記す。
GUI/Service/WFP/Proxy 等の全体構成は後続フェーズで拡張する。

## レイヤ構成

```
MultiLAN.Cli (multilan)         コマンド解釈 / 表示（list, benchmark, sink）
        │
        ▼
MultiLAN.Core
  Detection/   INetworkAdapterSource ─ SystemNetworkAdapterSource (OS 列挙)
               AdapterFilter (純粋な分類ポリシー) ─ AdapterDiscovery
  Net/         UnicastInterface (IP_UNICAST_IF バイトオーダ)
               NicBinding, NicBoundConnector (bind + UNICAST_IF)
  Balancing/   ConnectionPlanner (RR / Weighted / LeastConn)
  Benchmark/   MultiNicBenchmark, TcpSink, BenchmarkResult
  Output/      OutputFormatter (JSON / CSV)
```

## 設計上の要点

- **検出とポリシーの分離**: OS 列挙（`SystemNetworkAdapterSource`）と分類ロジック
  （`AdapterFilter`）を分けることで、分類を実ハードウェアなしでユニットテストできる。
  `INetworkAdapterSource` にテスト用の合成データを差し込む。
- **bind だけに依存しない**: `bind()` は送信元 IP を決めるのみで送出 NIC を保証しない。
  `NicBoundConnector` は Connect 前に `IP_UNICAST_IF`（IPv4=ネットワークバイトオーダ）/
  `IPV6_UNICAST_IF`（IPv6=ホストバイトオーダ）を適用して送出インターフェースを固定する。
  非 Windows 開発ホストでは OS が拒否するため、例外を投げずフォールバックする
  （`UnicastInterfaceApplied` フラグで可観測化）。
- **接続単位分散**: 単一 TCP の分割はしない。複数の独立接続を物理 NIC に割り当てる
  （`ConnectionPlanner`）。製品既定の Adaptive Bandwidth Balancing は後続フェーズ。
- **測定の正直さ**: `BenchmarkResult.MeasurementBasis` はアプリ転送量ベースであることを
  明示する。NIC カウンタ / pktmon による送出検証は Windows 実機ゲートに委ねる。

## 依存とターゲット

- 現状 `net7.0`（ビルド環境の SDK 制約。製品は .NET 10 LTS、ADR 0001）。
- 外部依存はテストの xUnit のみ。Core/Cli は BCL のみ。
