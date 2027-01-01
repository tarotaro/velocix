# WPF 速度グラフの実時間観測（VELO-266）

Windows 11 の非昇格・対話デスクトップで、製品の WPF ダッシュボードを 24 時間範囲に設定し、実時間で観測する。要求仕様 §4 とユーザーマニュアル §5.5 の連続表示の検証に使う。VELO-257 の短時間の更新間隔計測と、VELO-265 の合成時刻による保持境界検証を補う。

ハーネスを専用プロセスで実行する。G2M-11 と同じ `IIpcTransport` の差し替えと合成 NIC を使い、実際の `IpcServiceConnection` のポーリングから製品の `DashboardViewModel` と WPF の受信・送信グラフまでを通す。GUI 設定はメモリに保持する。モックは同じプロセス内で動作し、`--pipe-strategy-delay-seconds`（後述）を除いて名前付きパイプを使わない。実サービス、外部測定先、物理 NIC、昇格、インストール、OS 設定変更は不要。

## 実行

リポジトリ直下の PowerShell で実行する。.NET 10 SDK を使用する。

~~~powershell
git rev-parse HEAD
dotnet --version
dotnet build tests/MultiLAN.Throughput.WpfSoak -c Release
$soak = 'tests/MultiLAN.Throughput.WpfSoak/bin/Release/net10.0-windows/MultiLAN.Throughput.WpfSoak.dll'

# 正常系。既定は12秒で、終了コードは 0。
dotnet $soak --duration-seconds 12
$LASTEXITCODE

# 更新停止系。表示開始4秒後から統計応答を保留し、終了コードは 3。
dotnet $soak --duration-seconds 15 --pause-ipc-after-seconds 4
$LASTEXITCODE

# 分散方式の応答だけを6秒遅らせる。終了コードは 0（判定方法は後述）。
dotnet $soak --duration-seconds 25 --delay-strategy-seconds 6
$LASTEXITCODE

# 製品の名前付きパイプクライアントを通す。通常時と、分散方式の最初の応答だけを10秒遅らせた場合。
# どちらも終了コードは 0（判定方法は後述）。
dotnet $soak --duration-seconds 25 --pipe-strategy-delay-seconds 0
$LASTEXITCODE
dotnet $soak --duration-seconds 25 --pipe-strategy-delay-seconds 10
$LASTEXITCODE

# 実時間24時間観測を行うときに明示指定する。
dotnet $soak --duration-seconds 86400
$LASTEXITCODE
~~~

観測中はデスクトップを起動・ロック解除した状態で維持し、受信・送信プロットが収まるウィンドウを表示し続ける。途中で操作を終了する場合は、ウィンドウを閉じるか、コンソールで Ctrl+C を入力する。最小化も中断として扱う。終了処理では IPC ポーリングを解除してウィンドウを閉じる。

## 記録

コンソールに表示する `artifacts/wpf-throughput-soak/<run-id>/` を保存する。

- `summary.json` に環境、要求時間、単調時計による実経過時間、表示時間、受信・送信グラフの有効更新数、初回・最終更新時刻（表示開始からの相対秒）、最大更新空白、終了理由、例外、終了処理の成否を記録する。更新空白には表示開始から初回更新までと、最終更新から判定までを含める。統計の基準サンプルと未測定サンプルは更新数から除く。
- WPF の両バインディングに同じ新規測定が反映され、通常のレイアウト・描画処理を経た時点で1更新と数える。WPF ディスパッチャーへ伝わる描画例外を含む未処理例外を捕捉する。GPU の画面提示や画素の正しさは計測範囲外。
- `memory.jsonl` に起動前、初回更新を観測した時点、以後おおむね1分ごと、終了判定時のワーキングセット、プライベートバイト、マネージドヒープ概算を記録する。強制 GC は行わない。傾向の評価には時間系列を使う。
- `completed`（0）は要求時間の経過と2回以上の有効更新を示す。 `error`（1）は起動・描画などのエラー、`interrupted`（2）は操作による中断、`stalled`（3）は5秒以上の更新空白または有効更新不足、`unexpected`（4）は名前付きパイプでの表示が期待と違うことを示す。停止系のスモークでは `ipcPauseObserved: true` と `cleanupSucceeded: true` も確認する。強制終了や電源断では、書き込み済みのメモリ記録を参照できる場合がある。

24時間の実走は VELO-266 の提出時点で保留。B1 と実サービスの長時間受入はそれぞれの手順で判定する。

## 分散方式の応答遅延の再現（VELO-298）

`--delay-strategy-seconds N` は、合成 IPC の `engine.strategy` の応答を毎回 N 秒遅らせる。状態・NIC・統計・プロキシの応答は遅らせない。N は 6 以上、要求時間 − 6 以下。更新空白の上限（5秒）より長いので、グラフが分散方式の応答を待つ製品では `stalled`（3）になる。指定しなければ遅延はない。

同じ `--duration-seconds 25` で、遅延なしと `--delay-strategy-seconds 6` を続けて実行し、`summary.json` を比べる。

| 項目 | 遅延なし | 6秒遅延 |
|---|---|---|
| `status`（終了コード） | `completed`（0） | `completed`（0） |
| `strategyDelaySeconds` | `null` | 6 |
| `chartUpdatesBeforeStrategy`（`strategyShownSeconds` より前のグラフ更新数） | 0 | 1 以上。既定の1秒間隔では 5 前後 |
| `strategyShownSeconds`（「現在の方式」の文字列の反映と選択欄の有効化を観測した時刻。表示開始からの秒） | 1 未満 | 6 をわずかに超える |
| `chartUpdates` / `maxUpdateGapSeconds` | 基準 | 遅延なしと同程度 |

`strategyShownSeconds` は、実際の WPF コントロールの値で判断する。分散方式のカードはグラフと同じスクロール領域の下方にあるため、カードが画面内に見えていることは確認しない。

遅延を指定した場合の期限は要求時間ちょうどで、猶予はない。`strategyShownSeconds` が `requestedSeconds` を超えるか `null` なら `stalled`（3）とする。終了の確認は約 100 ms 間隔なので、期限の直後に反映された時刻が記録されることがあるが、その場合も `stalled` になる。終了コードと `summary.json` は、同じ時点で確定した観測データから作る。遅延なしでは `strategyShownSeconds` を記録するだけで、判定には使わない。

合成 IPC には、実際の名前付きパイプにある要求タイムアウト（5秒）がない。実サービスで応答が6秒遅れると、応答の前にタイムアウトし、分散方式の欄に取得エラーが出る。この観測はその経路を対象にしない。その経路は次節の方法で観測する。

## 名前付きパイプでのタイムアウトと回復（VELO-299）

`--pipe-strategy-delay-seconds N` は、`MainWindow` を製品の `NamedPipeIpcTransport` 経由で、ハーネス内のテスト応答側（`PipeResponder`）につなぐ。パイプ名は実行ごとに一意で、現在のユーザーだけが開ける。サービスの既定のパイプには接続しない。クライアントのタイムアウトは製品の既定値（要求 5 秒、接続 2 秒）のまま。

- N = 0 は通常時で、どの要求にもすぐ応答する。
- N ≥ 6（要求時間 − 6 以下）では、最初の `engine.strategy` の応答だけを N 秒後に送る。状態・NIC・統計・プロキシと、2 回目以降の `engine.strategy` にはすぐ応答する。N を 10 にすると、回復が遅い応答によるものでないことを時刻で見分けやすい。
- 要求時間は 600 秒以下。ほかの遅延・停止の指定とは併用できない。

`summary.json` の `namedPipe` に次を記録する。時刻はすべて表示開始からの秒で、同じ時計を使う。

| 項目 | 内容 |
|---|---|
| `strategyDisplay` | 分散方式カードの実際の WPF コントロールの値が変わるたびに1件。案内文（`message`）、現在の方式、選択欄の有効・選択肢の名前・選択値、その時点のグラフ更新数 |
| `strategyRequests` | 応答側から見た `engine.strategy` の要求。番号と `requested` / `answered`。遅らせた要求では `clientClosed`（クライアントが接続を閉じた）と `lateAnswerUndeliverable`（遅い応答を送ろうとしたが、接続が閉じていた） |
| `statusUpdates` / `maxStatusGapSeconds` / `statusInterrupted` | 状態カードの更新回数、最大更新間隔、途中で「接続済み」以外になったか。応答ごとに変わる番号を状態の詳細欄に表示して数える |
| `requests` | メソッドごとの要求数 |

グラフの更新が 5 秒以上空けば、従来どおり `stalled`（3）。それ以外で次のどれかを満たさなければ `unexpected`（4）とし、理由を `reason` に残す。

- 状態表示が接続済みのまま、5 秒以上空かずに更新される。
- 要求時間内に応答どおりの方式・選択肢・選択値が表示され、選択欄が有効になり、最後までそのまま変わらない。それより前の表示は、取得待ち（タイムアウト時は続けてタイムアウト）だけで、方式・選択肢・選択値は空、選択欄は無効。
- タイムアウト時は、要求タイムアウト固有の文言（`Timed out after 00:00:05 talking to service pipe …`）が表示される。ほかの取得エラーや接続のタイムアウトは該当しない。
- タイムアウト時は、クライアントが最初の要求から 5 秒後以降に接続を閉じ、遅い応答はその後になって届かない。タイムアウトの表示も最初の要求から 5 秒後以降。応答側が要求を読むのはクライアントの計時開始より少し遅いので、0.1 秒の誤差を許す。
- タイムアウト時は、方式の表示より前に 2 回目以降の要求が届き、それに応答している。

既定の1秒間隔では、タイムアウトの直後に次のポーリングが来るため、1回だけのタイムアウトで取得エラーが表示される時間は 0.1 秒に満たない。表示値は WPF の `ContextIdle` で読むので、UI が混み合うと短い取得エラーを読み取れず `unexpected` になることがある。カードが画面内に見えているかは確認しない。

これは隔離した名前付きパイプでの検証で、`LocalService` のサービスや物理 NIC の受入判定には使わない。2027-01-01 の結果は `DEVELOPMENT_STATUS.md` の VELO-299 を参照。

## メモリ計測の方法（VELO-282）

`workingSetBytes` と `privateBytes` は、自プロセスを対象にした Win32 `K32GetProcessMemoryInfo` の `WorkingSetSize` と `PrivateUsage`（どちらもバイト）を1回の呼び出しで読む。以前の `Process.WorkingSet64` / `PrivateMemorySize64` は、全プロセスの一覧を自プロセス内のバッファーに書き込んで値を読むため、両方の値にバッファー分が加わっていた。キーと単位は変わらないが、変更前の記録は約 1.7 MiB 大きいので、変更後の記録と直接比べない。

2026-12-31 に Windows 11 ビルド 26300、非昇格、.NET 10.0.16、プロセス数 572〜582 で、同じ PID を外部プロセスから `K32GetProcessMemoryInfo` で読んで比べた。変更前は `61008a9`。差は「ハーネスの記録 − 外部計測」。

| 比較（KiB） | 変更前 WS | 変更後 WS | 変更前 Private | 変更後 Private |
|---|---|---|---|---|
| 待機中の子プロセスで `SampleMemory` を実行（外部 → 記録 → 外部、前後の大きい方との差、各60件） | +1,672〜+1,708 | −12〜0 | +1,640〜+1,712 | 0 |
| 実際の WPF 観測の初回更新時と終了時（直前の外部計測との差、変更前6件・変更後8件） | +1,716〜+1,736 | 0〜+4 | +1,720〜+1,736 | 0 |

WPF 観測の起動前サンプルは、起動処理でメモリが数 MiB 単位で動いている最中なので、この比較から除いた。

取得に失敗すると `Win32Exception` を `summary.json` の `errors` に残し、`error`（1）で終わる。失敗したサンプルの行は書かない。終了時のサンプルで失敗した場合も `summary.json` を書く。

終了時の記録の失敗は、`completed`、`interrupted`、`stalled`、`unexpected` より優先して `error`（1）とする。元の観測結果は `reason` に `Observed result: stalled (3): …` の形で残り、更新数、最大更新空白、`ipcPauseObserved` も通常どおり記録する。メモリ記録以外の終了処理のエラー（WPF スレッドが終わらない場合など）では、`interrupted`（2）と `stalled`（3）を変えずに `errors` へ追記する。
