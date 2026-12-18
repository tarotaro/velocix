# ADR 0011: サービス常駐プロキシと IPC 書き込み経路（GUI からの有効化/停止）

- 状態: 採択
- 日付: 2026-12-18
- 対応 issue: VELO-31
- 関連: ADR 0004（Service ホストと IPC）、ADR 0010（ローカルブラウザプロキシ）、`docs/BROWSER_PROXY.md` §5.3 / §6

## 背景

VELO-29/30 のローカルプロキシ（`LocalProxyServer`）は CLI `multilan proxy` からのみ起動できた。
VELO-30 の監査（`docs/BROWSER_PROXY.md` §5.3）で、GUI・Windows Service からの有効化/停止導線、
停止時復旧の統合、NIC 別表示の統合が機能ギャップとして残っていた。IPC は ADR 0004 §4 で
読み取り専用（`status` / `nics` / `statistics`）と定めており、書き込みメソッドが存在しなかった。

## 決定

1. **IPC v1 への追加的拡張**（プロトコルバージョンは 1 のまま・パイプ名も不変）:
   - `proxy.status`（読み取り）: 状態・待受エンドポイント・接続カウンター・NIC 別カウンター。
   - `proxy.start`（書き込み）: `params: { port?: int, userConsent: bool }`。
   - `proxy.stop`（書き込み・冪等）。
   - `IpcRequest.Params`（任意の JSON）を追加。既存メソッドは無視するため旧クライアントは無影響。
     旧サービスは新メソッドに `UnknownMethod` を返し、GUI は「プロキシ制御に未対応」と表示して
     トグルを無効化する（後方互換をテストで固定）。
   - エラーコード追加: `ConsentRequired` / `InvalidParams` / `OperationFailed`。
2. **ユーザー承認フロー**: `proxy.start` は `userConsent: true` が無ければ `ConsentRequired` で拒否し
   何も変更しない。GUI は有効化前に必ず確認ダイアログ（待受アドレス・「明示設定したアプリのみ対象」・
   「システムプロキシ/既定ルート/DNS/アダプター設定は変更しない」・LAN/VPN/Tailscale は直接・停止時の
   影響を明記、既定ボタンは「いいえ」）を表示し、同意時のみ送信する。確認手段が無い場合
   （コールバック未設定）は送信しない。停止は確認不要。
   - `userConsent` は**意図の表明であり認証ではない**: パイプに書き込める主体（ACL 上 SYSTEM /
     Administrators / INTERACTIVE）は自己申告できる。境界はパイプ ACL のまま（後述 6）。
3. **入力検証**: ポートは 1024..65535（特権ポート拒否、既定 18080）。待受アドレスは指定不可で
   常に loopback（`LocalProxyOptions.Create` が非 loopback を拒否する既存の不変条件）。
4. **サービス側ホスティング（`ProxyController`）**:
   - `EngineSession` の現行エンジンで `LocalProxyServer` を動かす。プロキシ経由の接続は既存の
     エンジン統計（NIC 別 送受信・接続数）にそのまま現れ、ダッシュボードの NIC 表と合計統計に統合される。
   - **永続化しない**: サービス起動直後は常に `Disabled`。有効化は実行ごとの明示操作（無断の自動起動なし）。
   - エンジン再構築（NIC 集合の変化）時は、旧エンジン破棄**前**に待受を停止し、新エンジンで**同一ポート**
     に再待受する（`RunEngineRebuildAsync`）。確立済みのプロキシ接続は旧エンジンと共に閉じる（クライアントは
     再接続）。
   - 候補 NIC がゼロ → `WaitingForNics`（ポートは閉じる＝設定済みクライアントは即失敗し、黙って経路が
     変わることはない）。再待受失敗（ポート占有等）→ `Faulted`。どちらも NIC 再検出ごと（既定 30 秒）に
     自動再試行し、候補が戻れば同一ポートで `Running` に復帰。
   - 停止・サービス停止は待受を破棄しポートを即解放（ホスト停止順: IPC → 再検出ループ → プロキシ → エンジン）。
5. **`AccelerationActive` の意味を更新（ADR 0004 §11 を置換）**: プロキシが `Running` の間のみ true。
   `Detail` に「明示設定したクライアントのみ分散・Windows 設定は不変」を明記する。これは**分散が稼働中**
   であることの表示であり、帯域向上の実証ではない（合算スループットは `docs/BROWSER_PROXY.md` §5.4 の
   BLOCKED 項目のまま）。
6. **パイプ ACL の修正（ADR 0004 §8 の実装不具合）**: INTERACTIVE に `ReadData | WriteData` しか
   与えておらず、`NamedPipeClientStream(InOut)` が要求する GENERIC_READ/GENERIC_WRITE（属性・READ_CONTROL・
   SYNCHRONIZE を含む）を満たせないため、**非昇格の GUI ユーザーは常にアクセス拒否**されていた
   （VELO-31 の Windows 11 実機で発見。CI は昇格ランナーのため Administrators 規則で通過し顕在化しなかった）。
   `ReadWrite | Synchronize` に修正。`CreateNewInstance` は引き続き付与しない（対話ユーザーによる
   サーバーインスタンス乗っ取り防止）。Windows 専用回帰テスト `PipeAclTests` を追加。
7. **監査ログ**: 書き込みメソッドはメソッド名・結果コード・検証済みポートのみを記録（ペイロード・
   ヘッダー・資格情報は記録しない）。プロキシの有効化/停止/再開/失敗は理由付きで記録。
8. **システムプロキシ自動設定は行わない**: WinINET/WinHTTP のシステムプロキシ・既定ルート・DNS・
   アダプター設定を変更する API は追加していない。`IpcProxyStatusResult.SystemProxyModified` は常に
   false で、この不変条件をクライアントに明示する。自動設定を導入する場合は、確実な復元設計
   （クラッシュ時復元を含む）を伴う別 ADR とする。

## 影響

- Core: `IpcMethods`（proxy.* と `IsWrite`）、`IpcRequest.Params`、`IpcProxy*` 型、エラーコード 3 種。
- Service: `Proxy/ProxyController`、`IpcRequestProcessor.ProcessAsync`（書き込み検証・監査）、
  `EngineSession.Current`、ホスト配線、パイプ ACL 修正。
- Presentation: `IProxyControlConnection`、`ServiceSnapshot.Proxy` / `ProxyControlSupported`、
  `IpcServiceConnection` の書き込み経路（失敗は例外ではなく結果で返す）、`DashboardViewModel` のトグル・
  状態・カウンター・確認フロー、日英文言。Desktop: ローカルプロキシカードと `MessageBox` 確認。
- 実行主体: SCM 登録時のサービスは LocalSystem で動くため、プロキシ経由の外向き接続はブラウザではなく
  サービスプロセスから発生する（アプリ単位のファイアウォール規則はサービス側に適用される）。
- 未対応（後続）: GUI からのポート変更、プロキシ有効化の永続化/自動起動、ユーザー別 SID の ACL スコープ、
  ローカル他ユーザーによる loopback プロキシ利用の制限（プロキシ自体は無認証・loopback 限定のまま —
  ADR 0010 と同じ前提）、サービス生成の `Detail` 文言の多言語化。
