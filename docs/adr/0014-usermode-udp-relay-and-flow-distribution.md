# ADR 0014: ユーザーモード UDP relay とフロー単位分散の実装（QUIC 非実装の境界確認）

- 状態: 採択（実装済み・独立レビュー待ち）
- 日付: 2026-12-20
- 対応 issue: VELO-52
- 関連: ADR 0009（UDP/QUIC ユーザーモード実現可否の設計）/ ADR 0013（UDP フロー NIC 固定 seam）/ ADR 0006（ユーザーモード TCP 中継リッスン側）/ ADR 0002（ユーザーモード接続分散）/ ADR 0003（非同期接続エンジン：キャンセル・タイムアウト契約）

## 背景

ADR 0009 は Phase 6 の UDP/QUIC をユーザーモード境界で分析し、分割 #1（UDP フロー NIC 固定 seam）を
VELO-51/ADR 0013 で実装した。本 ADR はその後段である **分割 #2（UDP フロー分散の戦略配線）** と
**分割 #4 相当のユーザーモード UDP relay 入口**を VELO-52 として実装した結果を記録する。ADR 0009 の
分割 #4 は「Phase 5（WFP）接続時のみ」の listen 側を条件付きとしていたが、本 issue は WFP に依存しない
**純ユーザーモードの loopback relay**（WFP 由来トラフィックの受けではなく、明示的に relay 宛へ送られた
データグラムの中継）に限定して先行実装する。WFP・ドライバー・管理者権限・Windows ネットワーク設定変更は
対象外で、既存 TCP 経路と公開 CLI の既定動作は変更しない。

## 決定（実装内容）

1. **フロー単位 NIC 分散セレクタを実装した。** `MultiLAN.Core.Net.Datagram` に
   `IDatagramFlowNicSelector` / `DatagramFlowNicSelector` を追加した。TCP のバッチプランナ
   `ConnectionPlanner` と同じ分散則（RoundRobin / WeightedByLinkSpeed / LeastConnections）を、
   フローが 1 本ずつ到着する relay 用途向けに**逐次（インクリメンタル）**で適用する。
   - `Select()` は新規フローに NIC を割り当て、`Release()` はフロー終了を通知する
     （LeastConnections のみがライブフロー数を参照する唯一の負荷依存戦略）。
   - `Adaptive` は TCP エンジンのランタイムフィードバックを持たない relay では weighted 事前分布へ
     **縮退**する（静的プランナと同じ扱い）。「実装していない挙動をさも実装済みのように見せない」
     という本プロジェクトの誠実報告原則に従う。
   - NIC が 0 本の場合は構築時に例外（fail-safe）。フローは生涯 1 NIC に固定し、分割・移動しない
     （ADR 0009 決定 1/3）。

2. **ユーザーモード UDP relay を実装した。** `MultiLAN.Core.Net.Relay` に
   `UdpRelayOptions` / `UdpRelayStatistics` / `UdpRelayListener` を追加した。TCP の
   `TcpRelayListener`（ADR 0006）と対をなす。
   - loopback 既定の 1 ソケットでデータグラムを受信し、**クライアント送信元エンドポイント（5-tuple
     フロー）ごとに** `INicBoundDatagramBinder` で NIC 固定した上流 UDP フローを開き、
     `IDatagramFlowNicSelector` で NIC を分散する。client → 固定 NIC → upstream、
     upstream → 元クライアント、の双方向をデータグラム単位で中継する。
   - listen アドレスは既定で loopback 限定。非 loopback は `allowNonLoopbackListen` の明示 opt-in が
     必要で、暗黙の外部公開はしない。listen 側と upstream 側のアドレスファミリは独立（IPv4 listen /
     IPv6 upstream とその逆を許容）で、NIC 固定は upstream のファミリに合わせる。
   - アイドルフロー（双方向とも無通信が `IdleTimeout` 既定 30s を超過）はスイーパがフローを終端し、
     ソケットと NIC スロットを回収する。同時フロー数は `MaxConcurrentFlows`（既定 1024）で上限し、
     上限超過の新規クライアントのデータグラムは破棄（`FlowsRejected` 計上）して既存フローは退避しない。
   - NIC 固定 bind 失敗は fail-safe：NIC スロットを解放し当該データグラムを破棄、`UpstreamBindFailures`
     を計上して受信ループは継続する。キャンセル/タイムアウト契約は ADR 0003/0009 決定 4 を踏襲。
   - 統計はフロー数・方向別データグラム/バイト・NIC 別分散のみ。**ペイロードは参照・保存・ログ・例外に
     一切出さない**（ADR 0009 決定 6）。注入した binder / selector は relay が所有・破棄しない。

3. **CLI 入口 `relay-udp` を追加した。** 既定動作は追加のみで、既存 `relay`（TCP）・`proxy` など公開
   コマンドの挙動は不変。`--nic` / `--nic-exact` の NIC 選択契約を upstream ファミリ向けに再利用し、
   `--strategy` でフロー分散を選ぶ。loopback 既定・`--allow-nonloopback` opt-in・`--listen6` で IPv6
   listen。QUIC は実装していない旨を起動時メッセージに明記する。

4. **QUIC は実装しない（ADR 0009 決定 2 を維持）。** `System.Net.Quic` は MsQuic が UDP ソケットを
   所有し、マネージド API から `IP_UNICAST_IF` を適用する seam が無いため egress 固定が bind 依存で
   弱く、単一コネクションは原理的に合算へ寄与しない。本 issue でも QUIC のワイヤリングは行わず、
   `relay-udp` の対象外（生 UDP データグラムのみ）とする。QUIC の採否再判断は実機（VELO-10）での
   egress / マイグレーション検証後（ADR 0009 U2/U5）。

## セキュリティ境界（本実装で維持する不変条件）

- WFP・ドライバー・管理者権限・ルーティング/アダプター/DNS 設定変更は行わない。
- 固定は relay 自身のソケットにのみ適用し、他プロセスの UDP には干渉しない。DNS・DHCP・ARP・
  IPv6 近隣探索・loopback 以外の意図しない宛先は扱わず、relay 宛に明示送信されたデータグラムのみ中継する。
- 暗号（DTLS/QUIC/アプリ層）は終端・復号・MITM しない。ペイロード・鍵・平文はログ/統計/例外に出さない。

## テスト方法

macOS/Linux で実行可能な loopback テストのみで検証する（実 NIC・WFP・管理者権限・Windows 設定変更は
要求しない）。

- `DatagramFlowNicSelectorTests`: RR の巡回、weighted の比率、LeastConnections の release 会計、
  Adaptive の weighted 縮退一致、空 NIC の fail-safe、release の非負保証（純ロジック）。
- `UdpRelayOptionsTests`: loopback 既定・非 loopback 拒否/opt-in・ポート/サイズ/アイドル範囲・
  listen と upstream のファミリ独立。
- `UdpRelayListenerTests`: loopback echo peer を用いた IPv4/IPv6 の往復と方向別バイト計上、複数
  クライアントの NIC 別フロー分散（RR）、同時フロー上限の拒否、アイドルフローのスイープ回収、
  NIC bind 失敗の fail-safe と受信ループ継続、ライブフローありの clean dispose、二重 Start 拒否。

## 実機ゲート（未検証事項）

- `IP_UNICAST_IF`(UDP) による egress NIC 固定の実効性は loopback（ifIndex 0）では観測できず、
  Windows 実機・複数物理 NIC（VELO-10 / ADR 0009 U1）でのみ最終確認する。
- 本 relay は「多数の独立 UDP フロー」がある場合にのみ帯域合算に寄与する。単一の大流量 UDP/QUIC
  フローは原理的に 1 NIC に閉じる（ADR 0009 の恒久制約）。
- 過大データグラム（バッファ超過）の Windows `WSAEMSGSIZE` vs Unix 切り詰めの差異は
  `INicBoundDatagramFlow.ReceiveAsync` の記載どおり実機側の関心事（本 relay は既定で最大 UDP
  ペイロードのバッファを確保する）。

## 対象外（本 ADR では扱わない）

- WFP 由来トラフィックの受け・再発信（ADR 0009 U4 の本来の分割 #4）、透過リダイレクト。
- QUIC の実装・コネクションマイグレーション・マルチパス・TLS 終端。
- GUI / Windows Service への本格統合。
- 単一 UDP/QUIC フローの複数 NIC 分割（原理的に非対応 — フロー単位分散のみ）。
