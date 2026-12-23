# ADR 0004: Phase 4 Windows Service ホストとローカル IPC

- 状態: 採択（§4 の読み取り専用・§8 の INTERACTIVE 権限・§11 の `AccelerationActive` は ADR 0011 / VELO-31 で更新）
- 日付: 2026-12-17
- 対応 issue: VELO-7

## 背景

Phase 3 まで GUI は `IServiceConnection` 抽象の背後に明示的な unavailable 実装を置いていた。
Phase 4 の目標は、(1) コンソール実行と Windows サービス（SCM）実行で**同一のホストロジック**
を使う .NET サービスホスト、(2) GUI ⇄ サービスのローカル IPC（status / NIC 一覧 / 統計の
読み取り専用契約）、(3) ライフサイクル（開始/停止/キャンセル/異常回復/スリープ復帰）、
(4) IPC のセキュリティ境界（ACL・検証・サイズ上限・ログ）である。WFP・ドライバ・管理者
インストール・ネットワーク設定変更は引き続き対象外。

## 決定

1. **IPC 契約は `MultiLAN.Core/Ipc` に置く（サービス側サーバーと GUI 側クライアントの両方が参照）。**
   ARCHITECTURE の「Core = 共有モデル」方針に従い、ワイヤ形式・メッセージ・フラレーミングを
   1 か所に保つ。Presentation は Core を参照済みのため依存方向は変わらない。
2. **トランスポートは `NamedPipeServerStream` / `NamedPipeClientStream`。**
   Windows では ACL 付きの本来の名前パイプ。Unix では .NET が同一 API を Unix ドメイン
   ソケットで実装するため、**開発・テスト（macOS/Linux）でも同一の IPC コードパスが
   プロセス間通信で動く**（実測確認済み）。プロトコル分岐を作らない。
3. **フレーミングは 4 バイト LittleEndian 長さ前置 + UTF-8 JSON**
   （`JsonSerializerDefaults.Web` + 文字列 enum）。サイズ上限は**本文読み取り前に前置部で
   判定**し、過大フレームをバッファ確保前に拒否する。プロトコルバージョンは 1 で
   **完全一致のみ受理**（不一致は `ProtocolMismatch` エラーで明示的に失敗させる）。
   パイプ名も `.v1` サフィックスを持ち、破壊的変更は新パイプ名として切り出す。
4. **メソッドは読み取り専用 3 つ**: `status` / `nics` / `statistics`。Phase 4 に書き込み操作は
   存在しない（未知メソッドは `UnknownMethod`）。統計は Core の `EngineStatistics` をそのまま
   シリアライズし、GUI 側で統計モデルを複製しない。
5. **ホスティングは `Microsoft.Extensions.Hosting` + `AddWindowsService`。**
   `Program.cs` の分岐は「Windows かつ SCM 起動かつ `--console` 未指定」のときのみサービス
   モード。それ以外はコンソールモードで、`MultiLANServiceHost` のロジックは両モードで共通。
   `AddEventLog` / パイプ ACL は `OperatingSystem.IsWindows()` でガード（非 Windows で
   登録時例外になるため）。**サービス登録・起動は CI の成否条件にしない。**
6. **クライアントは Phase 3 の `IServiceConnection` 抽象そのものを実装する**
   （`IpcServiceConnection`）。ビューモデルは無変更。トランスポートは接続ごと
   （1 リクエスト = 1 短命接続）の `IIpcTransport` Seam 経由で、サービス再起動やパイプ断は
   次リクエストで観測され、明示的な可用性状態に写像される。
7. **GUI エラー契約（すべて明示的な状態。クラッシュも嘘データも出さない）:**
   - サービス未接続（接続拒否/タイムアウト/パイプ断）→ `Unavailable`（理由を Detail に）。
   - 権限不足（パイプ ACL 拒否 = OS が `UnauthorizedAccessException`）→ `Error`
     （「権限不足」を明示。パイプ ACL はプロセスを開けないためエラーコードではなく
     トランスポート例外として到達する）。
   - 不正リクエスト/プロトコル不一致/サービス側エラー → `Error`（エラーコード付き）。
   - サーバー側予期例外は**汎用メッセージのみ**クライアントへ返し、詳細はログのみ
     （内部情報の漏洩防止。リクエストペイロードは原則ログしない）。
8. **セキュリティ**: Windows のパイプ ACL は SYSTEM + Administrators（FullControl）+
   INTERACTIVE（ReadWrite）のみ。それ以外は既定拒否。リクエスト/レスポンスともサイズ上限
   （既定 64KB / 1MB）を前置部で強制。接続数はセマフォで上限（既定 8、超過時は accept
   停止 = バックプレッシャー）。アイドル接続はタイムアウトで閉じる。認証情報・TLS 鍵は
   プロトコル上也保存もしない。Unix 上にはパイプ ACL API が無いためランタイムの UDS ファイル
   権限に委ねる（開発・テスト用途。本番対象は Windows）。
9. **異常回復**: IPC accept ループは監視下にあり、一過性障害は遅延付きリトライ
   （既定 500ms・連続 5 回まで）。予算超過で `FatalError` → ホスト状態 `Error`
   （無限スピンしない）。NIC 検出失敗は前回インベントリを維持（一時的な列挙失敗を許容）。
   - **プロセス終了の契約（VELO-87）**: 起動失敗と、IPC の再試行上限超過は致命的とし、後始末
     （上限 15 秒）のあと `Environment.Exit(1)` で終了する。`Environment.ExitCode` +
     `StopApplication()` は使わない: `WindowsServiceLifetime` が終了コード 0 の
     `SERVICE_STOPPED` を報告し、SCM が正常停止とみなして復旧（restart）を実行しないため。
   - **終了しない経路**: 上限内で回復した障害、クライアントの切断・アイドル・不正要求、
     NIC 検出失敗、GUI 側の「利用不可」表示。停止要求が先に来た場合は正常停止を優先する。
   - **前提となる ACL 修正**: §8 の ACL ではサービス自身（`LocalService`）が 2 本目以降のパイプ
     インスタンスを作れず、接続中のクライアントがいるだけで障害として数えられていた（runbook D.6-1）。
     約 3 秒の接続保持で上限に達しうるため、実行アカウントに `CreateNewInstance` を付与した。
     INTERACTIVE には引き続き付与しない。同じ `LocalService` の他サービスはインスタンスを作成できる。
   - **トレードオフ**: 終了するとプロキシも止まり、再起動後は無効のまま（ADR 0011）。それでも、
     `Running` のまま制御不能なサービスを残すより復旧可能な状態を優先する。
10. **スリープ復帰 / NIC ホットプラグは周期再検出（既定 30s）で扱う。**
    `WM_POWERBROADCAST`（PBT_POWERSETTINGCHANGE）によるイベント駆動は後続。候補集合が
    変わったときのみエンジンセッションを再構築する（**統計はリセット** — 旧エンジンの接続
    記録は破棄される。永続統計は後続フェーズ）。
11. **Phase 4 の `AccelerationActive` は常に false。**
    エンジンセッションは存在するが、トラフィックの誘導（プロキシ/WFP）は Phase 5 のため
    活性化を報告しない（未検証の成功をcompleteと書かない方針の適用）。
12. **スコープ外（本次）:** WFP/ドライバ、管理者インストール、ルーティング/アダプター/DNS/
    ファイアウォール設定変更（いずれも行わない）、IPC の書き込みメソッド、サービスからの
    自動起動制御、パイプ ACL のユーザー別 SID スコープ（現状は INTERACTIVE 一律）。

## 影響

- `MultiLAN.Core` に `Ipc/`（契約・フラレーミング）が増えるが既存 API は不変。
- `MultiLAN.Presentation` に `Services/Ipc/`（クライアント）が増えるが `IServiceConnection`
  境界は不変。Desktop の配線が `UnavailableServiceConnection` から `IpcServiceConnection`
  に差し替わる（サービス不在でも Unavailable 表示で従来どおり動作）。
- `MultiLAN.Service`（新規）と `tests/MultiLAN.Service.Tests`（新規）がソリューションに
  加わり、CI（windows-latest）は全テストをそのまま実行する。サービス登録は CI 条件にしない。
- Windows 固有の挙動（SCM ライフサイクル、実パイプ ACL の強制、イベントログ、電源イベント）
  は macOS 開発では検証不可。`docs/BUILD_GUIDE.md` に実機手順と未検証項目を明記する。
-  観察事項: 開発 Mac で `utun12`（Tailscale）が候補になるケースを確認。Phase 1 の
  `AdapterFilter` の名前パターンでは macOS の `utun*` 名称を拾えない。検出フィルタの課題として
  Phase 5 以降の実機ゲート（Tailscale 併存時非干渉）で扱う（本次のスコープ外）。