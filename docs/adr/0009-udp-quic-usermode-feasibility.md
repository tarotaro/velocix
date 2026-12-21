# ADR 0009: Phase 6 UDP/QUIC ユーザーモード対応の実現可否と設計境界

- 状態: 採択（独立レビュー承認済み — PR #14 マージ済み）
- 日付: 2026-12-17（2026-12-21 改訂: VELO-73 — 対応表の REQUIREMENTS.md 復活注記のみ。決定の変更なし）
- 対応 issue: VELO-17
- 関連: ADR 0002（ユーザーモード接続分散）/ ADR 0003（非同期接続エンジン）/ ADR 0005（フォワードプロキシ）/ ADR 0006（TCP 中継リッスン側）/ ADR 0008（NIC 健康状態）/ ROADMAP M6（Phase 6）

## 背景

ROADMAP は Phase 6（M6）で UDP/QUIC 対応を「Phase 5（WFP）とは独立に検討する」とし、特に
「QUIC は接続マイグレーションと NIC 固定の相性が要調査」と明記している。本 ADR は、WFP
ドライバー・管理者権限・Windows ネットワーク設定変更に依存しない**ユーザーモード境界**で
UDP/QUIC をどこまで扱えるかを確定し、実装可否・前提条件・次段階の分割を記録する。

本 ADR は設計文書であり、通信エンジン実装の変更は伴わない（ドキュメント追加のみ）。物理 NIC
帯域合算の実機受入（VELO-10）完了前に WFP ドライバー実装へ進まない方針は維持する。QUIC の
暗号は終端も復号も MITM も行わない。

## 現行コントラクトの調査（UDP/QUIC 設計の前提）

既存のユーザーモード経路（すべて TCP）が確立している契約を、UDP/QUIC 設計の基準として再掲する。

1. **NIC 固定 = `bind`(source IP) + `IP_UNICAST_IF`/`IPV6_UNICAST_IF`。**
   `NicBoundConnector` はソケットを NIC の送信元 IP に `bind` し、さらに `UnicastInterface.TryApply`
   で egress インターフェースを固定する。`bind` 単独では egress NIC は保証されない（Phase 0 findings）。
   `UnicastInterface`（オプション値 31、IPv4 は network byte order、IPv6 は host byte order）は
   プロトコル非依存のソケットオプションであり、**UDP ソケットにもそのまま適用できる**。
2. **分散は接続単位（フロー単位）で、単一フローは分割しない。**
   ARCHITECTURE §3.2 の固定則。`ConnectionEngine` は新規接続ごとに NIC を選択し、確立済み
   接続は途中で他 NIC へ移さない。合算は「複数接続を NIC 間に分散」することで得る。
3. **NIC 選択は注入可能な戦略。** `ConnectionPlanner`（RR/WRR 決定論スロット）、
   `AdaptiveNicBalancer`（opt-in、成功率/スループットスコア）、Least Connections（動的）、
   `NicHealthTracker` による不健全 NIC 除外（全不調時は安全フォールバック）。
4. **キャンセル/タイムアウト契約（ADR 0003）。** per-attempt `ConnectTimeout` と任意の
   `OperationTimeout`。呼び出し側キャンセルは `OperationCanceledException`、操作タイムアウトは
   `TimeoutException`。overlapped 操作のキャンセル後はソケット状態が信頼できないため接続を終端する。
5. **Seam とモックで決定論的にテスト可能。** `INicBoundConnector` をスクリプト化ダブルで差し替え、
   実ネットワークなしでリトライ/タイムアウト/キャンセルを検証する（ADR 0003/0005/0006 の一貫方針）。
6. **統計はペイロード非参照。** 集約バイト数・タイムスタンプ・NIC 名のみ。内容はログ/統計/例外に出さない。

## UDP（生データグラム）の分析

| 観点 | 結論 |
|---|---|
| 接続単位 NIC 選択 | **ユーザーモードで実現可能。** `Socket(ProtocolType.Udp)` に `bind` + `IP_UNICAST_IF` を適用すれば TCP と同形で egress NIC を固定できる。`UnicastInterface` をそのまま再利用可能。 |
| 「接続」の単位 | UDP はコネクションレスのため、分散単位は 5-tuple フロー（送信元/宛先 IP+Port, proto）。`connect()` 済み UDP ソケットで 1 フロー = 1 ソケットとして扱うのが TCP 契約と最も整合する。 |
| 再送/輻輳制御 | **UDP 自体には無い。** 信頼性・順序・輻輳制御はアプリ（または上位の QUIC/独自プロトコル）の責務。エンジンは egress 固定と統計のみを担い、再送ロジックは持たない。 |
| 単一フロー vs 複数フロー | 単一 UDP フローを複数 NIC に分割すると宛先側の送信元アドレス期待・NAT/ステートフル FW が壊れる。TCP と同じく**フロー単位分散のみ**。合算効果は「多数の独立フロー」がある場合に限る。 |
| 暗号化 | 生 UDP に暗号は無い。DTLS/アプリ層暗号はアプリの責務。エンジンは平文を参照しない。 |
| Tailscale/VPN 共存 | Tailscale は UDP（WireGuard, 既定 41641）+ tun インターフェース。既存 `AdapterFilter` が仮想/VPN を既定除外する方針を UDP でも維持。固定は**自前ソケット**にのみ適用し、他プロセスの UDP には干渉しない。 |
| 代表的対象 | DNS、ゲーム、QUIC トランスポート、独自の信頼性付き UDP。多くは**単一フローの低帯域**で、帯域合算の主対象にはなりにくい。 |

**UDP の実現可否の要約**: NIC 固定は TCP と同じ仕組みで技術的に実現可能。ただし帯域合算
（本プロジェクトの 4.0–4.7Gbps 目標）に寄与するのは「多数の独立フローを分散できる」ワークロードに
限られ、単一の大流量 UDP フロー（例: 1 本の QUIC/HTTP3）は原理的に 1 NIC に閉じる。

## QUIC の分析

.NET の `System.Net.Quic`（`QuicConnection` 等）はネイティブ **MsQuic（libmsquic）** を介して動作する。
調査結果に基づく制約は以下。

| 観点 | 結論 |
|---|---|
| NIC 固定の手段 | `QuicClientConnectionOptions.LocalEndPoint`（nullable `IPEndPoint`）で**送信元アドレスの bind のみ**指定できる（.NET 9 で確認）。MsQuic が UDP ソケットを所有するため、**マネージド API から `IP_UNICAST_IF` を設定する seam が無い**。本プロジェクトの原則では「bind 単独では egress NIC を保証しない」ため、QUIC の NIC 固定は現状 bind のみに依存し、保証が弱い。 |
| 接続マイグレーション | QUIC/MsQuic はクライアント側のパスマイグレーション・NAT リバインド（ローカルポート変化）を前提にした設計。固定 NIC との相性は未確定で、`System.Net.Quic` の公開 API にマイグレーション無効化トグルは露出していない。**要実機調査**（ROADMAP の明記事項）。 |
| 単一コネクション内の合算 | QUIC コネクションは 1 本の UDP 4-tuple 上の単一フロー。マルチパス QUIC は MsQuic/.NET 未提供のため、**1 コネクション内でのストリーム多重化は帯域合算にならない**（全ストリームが同一 NIC）。合算は「複数の独立 QUIC コネクション」を別 NIC に張る場合のみ。ただし HTTP/3 はオリジンごとにコネクションを coalesce/再利用するため、実アプリでの合算余地は限定的。 |
| 暗号化 | QUIC は TLS 1.3 必須。終端・復号・MITM は行わない（本プロジェクト方針）。`ClientAuthenticationOptions` の証明書検証を弱めない。 |
| ネイティブ依存 | `libmsquic` のランタイム配布・パッケージング・プラットフォームゲート（`QuicConnection.IsSupported`）が前提。サプライチェーン/インストーラー（ADR 0005/Phase 8）への影響あり。 |
| Tailscale/VPN 共存 | QUIC/UDP を物理 NIC に強制固定すると、Tailscale 等の split-routing やピア宛通信を壊す恐れ。tun/VPN は既定除外のまま、固定は自前ソケットに限定。 |

**QUIC の実現可否の要約**: ユーザーモードで QUIC コネクションを**送信元アドレス単位**に分散すること
自体は `LocalEndPoint` で可能だが、(a) egress 保証が bind 依存で弱い、(b) 接続マイグレーションとの
相性が未確定、(c) 単一コネクションは合算に寄与しない、という 3 点から、**現段階で QUIC を帯域合算の
対象機能として採用しない**。まず UDP データグラム経路と QUIC 検証用の最小 seam／モックのみを整備し、
実機（VELO-10 完了後）で (a)(b) を定量確認してから採否を再判断する。

## 決定

1. **採用候補（Phase 6 で実装検討に進める）: UDP フロー単位の NIC 固定 seam。**
   TCP の `INicBoundConnector`/`NicBoundConnector` と対をなす `INicBoundDatagramBinder` /
   `NicBoundDatagramSocket`（`Socket(ProtocolType.Udp)` に `bind` + `UnicastInterface.TryApply`）を
   **設計として定義**する。`UnicastInterface` を再利用し、egress 固定の実効性は TCP と同じ
   （実機でのみ最終確認）。分散・健康状態・統計は既存戦略（ADR 0003/0008）をフロー単位で再利用する。

2. **非採用（現段階）: QUIC の帯域合算機能化。**
   `LocalEndPoint` のみでは egress 保証が弱く、マイグレーションとの相性が未確定で、単一コネクション内の
   合算が原理的に不可能なため、QUIC を製品機能として採用しない。代わりに**実現可否検証用の
   最小 seam/モック**（`IQuicNicBinder`、既定 no-op）だけを設計に残し、本番ワイヤリングはしない。

3. **既存エンジンは一切変更しない。**
   `ConnectionEngine`/`EngineConnection`（TCP）には手を入れない。UDP はコネクションレスで寿命・
   半クローズ・再送契約が TCP と異なるため、TCP エンジンに相乗りせず**別コンポーネント**
   （将来の `UdpFlowEngine` 相当）として設計する。統計も `ConnectionStatistics` を拡張せず、
   `DatagramFlowStatistics`（フロー数・方向別バイト・タイムスタンプのみ、ペイロード非参照）を別途定義する。

4. **キャンセル/タイムアウト契約は ADR 0003 を踏襲する。**
   per-operation `OperationTimeout`、呼び出し側キャンセルは `OperationCanceledException`、タイムアウトは
   `TimeoutException`。UDP はステートレスだが、relay 用途ではアイドルタイムアウトでフローを終端する
   （ADR 0006 の 4 方向アイドル契約に準拠）。

5. **セキュリティ境界を明示する。**
   WFP・ドライバー・管理者権限・ルーティング/アダプター設定変更は行わない。固定は自前ソケットのみに
   適用し他プロセスのトラフィックに干渉しない。QUIC/DTLS の暗号は終端・復号・MITM しない。
   証明書検証を弱めない。ペイロード・鍵・平文はログ/統計/例外に出さない。`libmsquic` を導入する場合は
   バージョン固定・配布経路・プラットフォームゲートを ADR 化してから。

6. **テストは決定論的 seam/モックで行い、実機差異は実機ゲートに委ねる。**
   `INicBoundDatagramBinder`/`IQuicNicBinder` をスクリプト化ダブルで差し替え、ループバックで
   送受信・タイムアウト・キャンセルを検証する。`IP_UNICAST_IF`/マイグレーションの実効性は
   Windows 実機・複数物理 NIC（VELO-10）でのみ検証済みとする。

## 対象外（本 ADR では扱わない）

- WFP ドライバー、透過リダイレクト、管理者権限、Windows ルーティング/アダプター/DNS 設定変更。
- マルチパス QUIC、QUIC コネクションマイグレーションの実装、QUIC/TLS の終端・復号・MITM。
- 単一 UDP/QUIC フローの複数 NIC への分割（原理的に非対応 — フロー単位分散のみ）。
- 本番コードへのワイヤリング（本 ADR は設計定義のみ。実装は後続 issue）。
- Windows 実機での帯域合算・egress 固定・マイグレーション挙動の検証（VELO-10 ゲートに委ねる）。

## 要件 ↔ 設計 対応表

執筆時点ではリポジトリに `docs/REQUIREMENTS.md` が未収録だったため、プロジェクト概要（VELO-2
指示書）と ROADMAP を正本として対応づけた（2026-12-21 改訂・VELO-73: `docs/REQUIREMENTS.md` は
VELO-2 指示書から復元済み — 本表の対応はそのまま有効）。

| 要求 | 本設計での扱い | 状態 |
|---|---|---|
| UDP 対応（Phase 6） | フロー単位 NIC 固定 seam を採用候補として設計（決定 1） | 設計提案 |
| QUIC 対応（Phase 6） | 合算機能としては非採用、検証用 no-op seam のみ（決定 2） | 保留・要実機調査 |
| 外部 VPN サーバー不要 | ユーザーモード自前ソケット固定のみ。外部 VPN 不要を維持 | 設計一致 |
| 管理者権限/ドライバー非依存 | WFP・admin・設定変更なし（決定 5） | 設計一致 |
| Tailscale 共存 | tun/VPN 既定除外継続、自前ソケットのみ固定（UDP/QUIC 分析） | 設計一致（実機未検証） |
| 動的負荷分散 / 3 本以上の NIC | 既存戦略（RR/WRR/LeastConn/Adaptive）をフロー単位で再利用（決定 1/3） | 設計一致 |
| 4.0–4.7Gbps 目標 | 多数独立フロー時のみ寄与。単一 QUIC/UDP フローは 1 NIC に閉じる（原理的制約） | 制約を明記 |
| 確立済みフロー不移動 | TCP の固定則を UDP フローにも適用（決定 3） | 設計一致 |
| キャンセル/タイムアウト契約 | ADR 0003 踏襲（決定 4） | 設計一致 |
| 計測の誠実性（未検証は未検証） | egress 固定/マイグレーションは実機ゲート委任（決定 6） | 設計一致 |

## 未解決事項（実機/後続で確定）

- **U1**: Windows 実機で UDP ソケットへの `IP_UNICAST_IF` 適用が egress NIC を実際に固定するかの
  カウンタ検証（TCP と同様に VELO-10 ゲートで確認）。
- **U2**: `System.Net.Quic` クライアントの接続マイグレーション／NAT リバインドが固定 NIC を外すか、
  無効化手段（MsQuic 設定の露出有無）があるか。
- **U3**: MsQuic（`libmsquic`）の配布・バージョン固定・プラットフォームゲートのパッケージング方針
  （Phase 8 インストーラーへの影響）。
- **U4**: UDP relay の listen 側境界（WFP 由来トラフィックの受け・再発信）が Phase 5 とどう接続するか
  （ADR 0006 の TCP 中継の UDP 版が必要か）。
- **U5**: 実アプリ（HTTP/3 ブラウザ等）がコネクションを coalesce する前提で、QUIC 分散に実利があるかの
  ワークロード調査。

## 次段階の実装分割（提案サブ issue）

1. **UDP フロー NIC 固定 seam + 送受信コア**（採用候補・決定 1/3）: `INicBoundDatagramBinder` /
   `NicBoundDatagramSocket`、`DatagramFlowStatistics`、ループバック送受信/タイムアウト/キャンセルの
   決定論テスト。既存エンジン無改変。独立にマージ・検証可能。
2. **UDP フロー分散の戦略配線**（決定 3）: 既存 `ConnectionPlanner`/`AdaptiveNicBalancer`/
   `NicHealthTracker` をフロー単位で再利用する `UdpFlowEngine` 相当。1 の後段。
3. **QUIC 検証 spike（非製品）**（決定 2・U2/U5）: `IQuicNicBinder` no-op seam と、実機でのマイグ
   レーション/egress 挙動の調査レポート。コードはモック/計測専用で本番ワイヤリングしない。
4. **（条件付き）UDP relay listen 側**（U4）: Phase 5 接続時のみ。ADR 0006 の UDP 版。

各分割は「1 issue = 1 PR」を既定とし、実機依存（U1/U2）は VELO-10 完了をゲートとする。

## 検証

本 ADR はドキュメント追加のみで、`src/` の通信エンジン実装・テストに変更を加えない。したがって
既存テストスイートへの影響はない。`dotnet build MultiLAN.sln` でソリューション健全性を確認した範囲を
報告し、`IP_UNICAST_IF`（UDP）の egress 実効性と QUIC マイグレーション挙動は Windows 実機・
複数物理 NIC（VELO-10）でのみ検証済みとする。macOS 開発機での確認はデータパス/API 面に限る。
