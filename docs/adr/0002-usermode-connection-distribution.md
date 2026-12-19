# ADR 0002: ユーザーモードでの接続単位 NIC 分散

- 状態: 採択
- 日付: 2026-12-16

## 背景

Windows 11 クライアントにはサポート対象の NIC チーミング機能がなく（Server 機能）、
SMB Multichannel は SMB 限定・類似 NIC 前提。異メーカー（オンボード 2.5GbE + USB 2.5GbE）
構成で汎用的に帯域を活用する手段として、指示書は「アプリレベルで接続単位を複数 NIC へ
分散する」ユーザーモード方式を指定している。

## 決定

- 単一 TCP の分割は行わず、**複数の独立接続を物理 NIC に割り当てる**。
- NIC 固定は **`bind`（送信元 IP）+ `IP_UNICAST_IF`/`IPV6_UNICAST_IF`（送出 IF）** の併用で行う。
  bind 単独は送出 NIC を保証しないため（同一サブネットに複数 NIC が並ぶ構成や VPN 併存時に
  期待と異なる IF から送出され得る）。
- グローバルルート/メトリクスは変更しない。経路判断不能な宛先は Windows 標準動作に委ねる。
- WFP ドライバーには進まず、まずユーザーモードで帯域合算を実証する。

## 検証方針（実機受入ゲート）

アプリ転送量だけでは送出 NIC を保証できないため、Windows 実機で以下を必須とする:

1. `Get-NetAdapterStatistics` の送出バイト増分が、対象 NIC に比例配分されていること。
2. 必要に応じ pktmon/Wireshark で送出 IF を確認。
3. 単独 NIC を再現可能に上回る合計（同条件を複数回、平均・中央値・CoV 比較）。

手順の実体は（別ブランチ/PR の）`scripts/verify-bandwidth.ps1` を用いる。CLI の
`multilan benchmark` はアプリ転送量側の測定を担い、NIC カウンタ検証と突き合わせる。

## 影響

- IPv4 を主経路として先行実装。IPv6 の送出確定は実機個別検証（Phase 1 後半）。
- Adaptive Bandwidth Balancing（製品既定）は後続フェーズ。現状は RR/Weighted/LeastConn。
