# WPF 速度グラフの実時間観測（VELO-266）

Windows 11 の非昇格・対話デスクトップで、製品の WPF ダッシュボードを 24 時間範囲に設定し、実時間で観測する。要求仕様 §4 とユーザーマニュアル §5.5 の連続表示の検証に使う。VELO-257 の短時間の更新間隔計測と、VELO-265 の合成時刻による保持境界検証を補う。

ハーネスを専用プロセスで実行する。G2M-11 と同じ `IIpcTransport` の差し替えと合成 NIC を使い、実際の `IpcServiceConnection` のポーリングから製品の `DashboardViewModel` と WPF の受信・送信グラフまでを通す。GUI 設定はメモリに保持する。モックは同じプロセス内で動作し、実サービス、名前付きパイプ、外部測定先、物理 NIC、昇格、インストール、OS 設定変更は不要。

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
- `completed`（0）は要求時間の経過と2回以上の有効更新を示す。 `error`（1）は起動・描画などのエラー、`interrupted`（2）は操作による中断、`stalled`（3）は5秒以上の更新空白または有効更新不足を示す。停止系のスモークでは `ipcPauseObserved: true` と `cleanupSucceeded: true` も確認する。強制終了や電源断では、書き込み済みのメモリ記録を参照できる場合がある。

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

合成 IPC には、実際の名前付きパイプにある要求タイムアウト（5秒）がない。実サービスで応答が6秒遅れると、応答の前にタイムアウトし、分散方式の欄に取得エラーが出る。この観測はその経路を対象にしない。

## メモリ計測の方法（VELO-282）

`workingSetBytes` と `privateBytes` は、自プロセスを対象にした Win32 `K32GetProcessMemoryInfo` の `WorkingSetSize` と `PrivateUsage`（どちらもバイト）を1回の呼び出しで読む。以前の `Process.WorkingSet64` / `PrivateMemorySize64` は、全プロセスの一覧を自プロセス内のバッファーに書き込んで値を読むため、両方の値にバッファー分が加わっていた。キーと単位は変わらないが、変更前の記録は約 1.7 MiB 大きいので、変更後の記録と直接比べない。

2026-12-31 に Windows 11 ビルド 26300、非昇格、.NET 10.0.16、プロセス数 572〜582 で、同じ PID を外部プロセスから `K32GetProcessMemoryInfo` で読んで比べた。変更前は `61008a9`。差は「ハーネスの記録 − 外部計測」。

| 比較（KiB） | 変更前 WS | 変更後 WS | 変更前 Private | 変更後 Private |
|---|---|---|---|---|
| 待機中の子プロセスで `SampleMemory` を実行（外部 → 記録 → 外部、前後の大きい方との差、各60件） | +1,672〜+1,708 | −12〜0 | +1,640〜+1,712 | 0 |
| 実際の WPF 観測の初回更新時と終了時（直前の外部計測との差、変更前6件・変更後8件） | +1,716〜+1,736 | 0〜+4 | +1,720〜+1,736 | 0 |

WPF 観測の起動前サンプルは、起動処理でメモリが数 MiB 単位で動いている最中なので、この比較から除いた。

取得に失敗すると `Win32Exception` を `summary.json` の `errors` に残し、`error`（1）で終わる。失敗したサンプルの行は書かない。終了時のサンプルで失敗した場合も `summary.json` を書く。

終了時の記録の失敗は、`completed`、`interrupted`、`stalled` より優先して `error`（1）とする。元の観測結果は `reason` に `Observed result: stalled (3): …` の形で残り、更新数、最大更新空白、`ipcPauseObserved` も通常どおり記録する。メモリ記録以外の終了処理のエラー（WPF スレッドが終わらない場合など）では、`interrupted`（2）と `stalled`（3）を変えずに `errors` へ追記する。
