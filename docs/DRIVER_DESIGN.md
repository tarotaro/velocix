# VELOCIX WFP ドライバー設計（境界整理）

作成: Qwen4-mac (Multica) / 2026-12-22 (VELO-76)

位置づけ: 本書は Phase 5（WFP TCP 透過制御）の**設計境界の参照整理文書**である。正本は
`docs/adr/0012-wfp-redirect-boundary.md`（+ UDP 系の `docs/adr/0009`/`0013`/`0014`）、
`docs/RELEASE_AND_INSTALL.md` §8（ゲート G1/G3）、`docs/ARCHITECTURE.md` §2（WfpDriver の位置づけ）。
**本書は設計・受入状態を再判定しない**。WFP の現在地は「設計境界 + managed コードレベル実装済み・
live 未検証・Service/CLI 未結線」であり、その状態の正本は `DEVELOPMENT_STATUS.md` と
`docs/ACCEPTANCE_RUNBOOK.md` §0.1（G3 は未着手）。

## 1. 大原則（変更してはならない制約）

1. **ユーザーモードで帯域合算を実証する前に WFP ドライバへ進まない**
   （`docs/ROADMAP.md`・`docs/REQUIREMENTS.md` §4/§7・`docs/PHASE0_FINDINGS.md` §5）。
   M1 ゲート（物理 NIC 帯域合算の実機実証・正本 iperf3 経路）の通過が前提
   （`docs/RELEASE_AND_INSTALL.md` §8 G3）。
2. **ドライバーは正式署名要件に従う**。テスト署名は開発 VM までに限定し、署名なしの場合は
   ユーザーモード版を独立動作させる（`docs/REQUIREMENTS.md` §5・`docs/ARCHITECTURE.md` §2/§4）。
3. **ドライバー導入・管理者権限操作は承認を得る**（`docs/REQUIREMENTS.md` §7）。
4. **Defender / Firewall / Secure Boot / メモリ整合性（HVCI）を無効化しない・要求しない**。
   いかなる配布物にもドライバーを含まない（`docs/RELEASE_AND_INSTALL.md` §0/§7 —
   manifest の `safety` フラグとして CI が強制）。
5. **未対応プロトコルは遮断せず通常通信へ戻す**（fail-open — `docs/REQUIREMENTS.md` §4・
   `docs/adr/0012`）。

## 2. 設計の正本（`docs/adr/0012` の決定の要約）

- Phase 5 は `MultiLAN.Core.Wfp` の**純粋なポリシー seam** から始まる。TCP フローを分類し
  `Bypass` または loopback リダイレクトを返すだけ。seam は WFP フィルターを登録せず、
  ルートを変更せず、ソケットを開かない、透過動作を主張しない。
- 将来のカーネルコールアウトは **ALE connect/bind リダイレクト**を用い、元宛先をフロー単位の
  リダイレクト状態として保持する。ローカルプロキシは置換エンドポイントではなく**元宛先**を消費する。
- **対象は明示的に設定されたプロセスパスのみ**。Loopback、プロキシ自身、DNS、DHCP、ARP、
  IPv6 ニーバー探索、LAN 宛先、VPN/Tailscale フローはバイパス。**IPv6 は固有実装とテストゲートが
  できるまで既定バイパス**。非 TCP は常にバイパス。
- ドライバー/サービス契約はフロー識別・エンドポイント・ビルド/バージョン情報・明示的な
  `FailOpen` 応答のみを運ぶ。ドライバー不在・タイムアウト・不正状態・未対応フローでは
  **通常の Windows ネットワークへ fail-open**（ルート/アダプター設定は一切変更しない）。

## 3. 実装済みのもの（コードレベル・クロスプラットフォーム ユニットテスト合格）

VELO-32/40/43/44 の成果（詳細は `docs/adr/0012` と `DEVELOPMENT_STATUS.md`
「VELO-40/43/44」節・`README.md`）:

| 要素 | 内容 |
|---|---|
| ポリシー seam（`MultiLAN.Core/Wfp`） | 対象プロセス選択・元宛先保持・LAN/VPN/Tailscale/DNS/DHCP/ARP/IPv6 ND 除外・既定 IPv6 バイパス・fail-open 契約 |
| リダイレクト ライフサイクル（VELO-40） | `WfpRedirectCoordinator`（単一エントリポイント）/ `WfpFlowRedirectTable`（TTL・FlowId 相関・上限付き保持）/ `WfpRedirectSession`（Stopped/Active/Faulted/StopFailed 状態機械・状態別 fail-open） |
| arm plan + 設置可能性プローブ（VELO-43） | 静的契約検査・arm 前提条件の検証 |
| FWPM ユーザーモード arm/teardown 結線（VELO-44・`src/MultiLAN.Wfp.Windows`） | 動的セッション・単一トランザクション・失敗時 abort。**現状 WFP オジェクトを一切登録しない**（`Start` は fail-open・never throws） |

## 4. 実装していないもの（G3 — 未着手・未検証）

- **カーネルドライバー本体**（ALE callout・リダイレクトレコードのカーネル側実装）。
- **live WFP 登録**（provider/sublayer/callout/filters の実登録）・**実トラフィック誘導**。
- **ドライバー署名**（WHQL / attestation — ゲート G1 の一部）・**HVCI/Secure Boot 互換性検証**。
- Service / CLI への coordinator 結線（呼び出し側が存在しない）。
- UDP の WFP 由来リダイレクト（`docs/adr/0014` の分割 #4・U4）と QUIC spike（分割 #3）。

## 5. ゲートと前提（`docs/RELEASE_AND_INSTALL.md` §8）

| ID | ゲート | 状態（正本は同文書 + runbook §0.1） |
|---|---|---|
| G1 | コード署名（全バイナリ + 将来 MSI の Authenticode・証明書調達・CI 署名パイプライン） | 未着手 |
| G3 | WFP ドライバー（ドライバー導入 + 署名 + HVCI 互換 + live 登録 + 実トラフィック誘導） | 未着手。**M1 ゲート通過が前提**。明示的承認 + テスト署名は開発 VM まで |

ゲートルール: G1〜G4 のいずれも未通過の間、WFP のいかなる部分も「導入済み」「透過動作する」と
して報告してはならない（`docs/RELEASE_AND_INSTALL.md` §8）。

## 6. UDP / QUIC との境界

- UDP フローの NIC 固定 seam（`docs/adr/0013`）とユーザーモード UDP relay
  （`docs/adr/0014`・CLI `relay-udp`・loopback 既定）は**コードレベル実装済み・実機未検証・診断用**。
  WFP ドライバーとは独立したユーザーモード経路。
- QUIC は**非採用維持**（`docs/adr/0009` — `System.Net.Quic` の egress 保証が弱く NIC 固定・
  帯域合算に寄与しない）。QUIC/DTLS の暗号は終端・復号・MITM しない方針
  （`docs/adr/0009`/`0014` — TLS 非復号は `docs/SECURITY.md` の不変条件）。

## 7. 将来ドライバー実装時の要求（決定済みの事項のみ・再設計しない）

`docs/adr/0012` / `docs/RELEASE_AND_INSTALL.md` §8 で確定している事項:

1. ALE connect/bind レイヤーでのリダイレクト + 元宛先の保持（プロキシは元宛先を消費）。
2. バージョニングされたドライバー/サービス契約（`WfpDriverContract`・FlowId 相関・
   明示的 `FailOpen` 応答）。
3. fail-open: ドライバー不在・タイムアウト・不正状態・未対応フロー・IPv6（現状）は
   通常の Windows ネットワークへ。
4. 署名要件（正式署名・テスト署名は開発 VM まで）・HVCI/メモリ整合性との互換性検証。
5. いかなる配布物にもドライバーを同梱しない（manifest `safety` / `inspect-msi.ps1` の禁止パターン
   `*.sys` で CI が強制 — `docs/RELEASE_AND_INSTALL.md` §9.2）。

## 8. 参照

- `docs/adr/0012-wfp-redirect-boundary.md`（正本）
- `docs/adr/0009-udp-quic-usermode-feasibility.md` / `docs/adr/0013` / `docs/adr/0014`
- `docs/RELEASE_AND_INSTALL.md` §0/§7/§8（ゲート G1/G3・安全不変条件）
- `docs/SECURITY.md`（セキュリティ不変条件の整理）
- `docs/NETWORK_DESIGN.md`（ユーザーモード経路の全体整理）
- `DEVELOPMENT_STATUS.md`「VELO-40/43/44」節（実装・未実施の詳述）