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
