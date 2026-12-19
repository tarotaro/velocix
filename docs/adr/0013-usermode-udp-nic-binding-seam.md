# ADR 0013: ユーザーモード UDP NIC 固定 seam の実装（QUIC 非採用の確認）

- 状態: 採択（実装済み・独立レビュー待ち）
- 日付: 2026-12-19
- 対応 issue: VELO-51
- 関連: ADR 0009（UDP/QUIC ユーザーモード実現可否の設計）/ ADR 0002（ユーザーモード接続分散）/ ADR 0003（非同期接続エンジン：キャンセル・タイムアウト契約）/ ADR 0008（NIC 健康状態）

## 背景

ADR 0009 は Phase 6 の UDP/QUIC を**ユーザーモード境界**で分析し、「UDP フロー単位 NIC 固定 seam」を
採用候補（決定 1/3）、「QUIC 帯域合算機能化」を非採用（決定 2）とした。ADR 0009 は設計定義のみで
コードを含まない。本 ADR は ADR 0009 の **分割 #1（UDP フロー NIC 固定 seam + 送受信コア）** を
実装した結果を記録する。WFP ドライバー・署名・管理者権限・Windows ネットワーク設定変更は対象外で、
既存 TCP 経路と公開 CLI の既定値は変更しない。

## 決定（実装内容）

1. **UDP フロー NIC 固定 seam を実装した。** TCP の `INicBoundConnector` / `NicBoundConnector` と
   対をなす以下を `MultiLAN.Core.Net.Datagram` に追加した。
   - `INicBoundDatagramBinder` / `NicBoundDatagramBinder`: `Socket(Dgram, Udp)` を
     (a) アダプターの送信元 IP に `bind` し、(b) `UnicastInterface.TryApply` で
     `IP_UNICAST_IF` / `IPV6_UNICAST_IF` を適用し、(c) `connect()` して
     **1 ソケット = 1 フロー（5-tuple）** とする。NIC 選択・リトライ・健康状態ロジックは持たず、
     それらは engine 層（分割 #2）で既存戦略を再利用する。
   - `INicBoundDatagramFlow` / `NicBoundDatagramFlow`: キャンセル可能な単発
     `SendAsync` / `ReceiveAsync`。per-operation タイムアウトは `TimeoutException`、呼び出し側
     キャンセルは `OperationCanceledException` を送出し、いずれもフローを終端する（ADR 0003 契約を
     ADR 0009 決定 4 のとおり UDP に踏襲）。
   - `DatagramFlowStatistics` / `DatagramFlowStatus`: フロー単位の方向別バイト数・データグラム数・
     ライフサイクルのタイムスタンプ・NIC 割当のみ。`ConnectionStatistics` は拡張せず別定義とした
     （ADR 0009 決定 3）。**ペイロードは一切参照・記録・ログ出力しない**（ADR 0009 決定 5）。

2. **IPv4 / IPv6 を共通の選択 API から安全に扱う。** `NicBinding` に族非依存の
   `FromAdapter(adapter, family)` と `FromAdapterIPv6` を追加した（既存 `FromAdapterIPv4` は
   これに委譲）。族ごとに正しい ifIndex（IPv4/IPv6）を対応づけるため、`UnicastInterface` の
   バイトオーダー契約（IPv4 = network order / IPv6 = host order、オプション値 31）が下流で正しく効く。
   使用不能な送信元（IPv4 APIPA `169.254/16`、IPv6 リンクローカル `fe80::/10`）は選択から除外する。
   `NicBoundDatagramBinder.Bind` は binding と remote の族不一致を `ArgumentException` で拒否する。

3. **QUIC は本 issue でも実装しない（ADR 0009 決定 2 を維持）。** `System.Net.Quic` は
   `LocalEndPoint` による送信元アドレス bind しか公開せず、`IP_UNICAST_IF` を設定する seam が無いため
   egress 保証が弱い。加えて接続マイグレーションとの相性が未確定で、単一コネクション内では合算に
   寄与しない。したがって QUIC は帯域合算の対象機能として採用せず、**コードも追加しない**
   （no-op seam すら本 issue の対象外とした）。採否は実機検証（ADR 0009 U2/U5、VELO-10 ゲート後）で
   再判断する。本 ADR と ADR 0009 以外に QUIC を実装済みと誤認させる記述は置かない。

4. **既存 TCP エンジン・CLI は無改変。** `ConnectionEngine` / `EngineConnection` には手を入れず、
   UDP は別コンポーネントとして配置した。公開 CLI の既定値も変更していない。

## 対象外（本 ADR / 本 issue では扱わない）

- UDP フロー分散の戦略配線（`UdpFlowEngine` 相当 — ADR 0009 分割 #2）。
- QUIC の実装・no-op seat・spike（ADR 0009 分割 #3）。
- UDP relay listen 側（ADR 0009 分割 #4 / U4）。
- WFP・ドライバー・管理者権限・署名・ルーティング/アダプター/DNS 設定変更。
- Windows 実機での egress 固定の実効性検証（VELO-10 ゲートに委任）。

## 検証

- `dotnet build`（Core / Core.Tests）成功。
- `MultiLAN.Core.Tests` 全 313 件成功（うち本作業の新規 14 件: UDP ループバック送受信 IPv4/IPv6、
  per-flow 統計、operation タイムアウト→`TimeoutException`、呼び出し側キャンセル→
  `OperationCanceledException`、close 後の操作拒否、族不一致拒否、共通 NIC 選択 API の
  IPv4/IPv6・リンクローカル除外・ifIndex 対応・該当アドレス無し時の null）。
- `git diff --check` クリーン。
- `IP_UNICAST_IF`（UDP）の egress 実効性は loopback では ifIndex 0 のため確認できず、
  Windows 実機・複数物理 NIC（VELO-10）での検証に委任する（ADR 0009 U1）。未検証を完成済みとして
  報告しない。
