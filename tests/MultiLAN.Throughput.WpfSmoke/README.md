# Windows WPF の 24 時間速度グラフ・スモークテスト

非昇格の Windows 11 セッションで、リポジトリのルートから実行する。.NET 10 SDK と Windows Desktop Runtime が必要。サービスの起動、物理 NIC、外部測定先、OS 設定変更は不要。

```powershell
git rev-parse HEAD
dotnet --info
dotnet build MultiLAN.sln -c Release
dotnet test tests/MultiLAN.Presentation.Tests -c Release --no-build
dotnet run --project tests/MultiLAN.Throughput.WpfSmoke -c Release
```

最終行に `PASS: 24-hour WPF throughput smoke` が出れば成功。照合に失敗した場合は例外メッセージと終了コード 1 が返る。このプロジェクトは Windows で明示的に実行する。

- テスト専用の単調時刻・UTC 時刻と 2 NIC の累積カウンターを、製品のサンプラーに入力する。約 1 秒間隔で 24 時間分を投入し、2 分バケット境界をまたぐ計測と、実測ゼロ・欠測・部分計測のバケットを作る。
- 製品の `DashboardView` を非表示の WPF ホストに載せ、範囲セレクターを 1 分から 24 時間へ切り替える。両方向の描画、120 秒平均の注記、受信・送信・NIC 別の値、ゼロと欠測の線およびホバー表示を照合する。ホバーにはコントロールの処理を直接呼び、システムカーソルを動かさない。
- 最初の 2 分バケットが保持期限の直前と境界上では残り、境界の直後に外れることを確認する。その後 241 回の更新で最新点への追従を照合し、1 分表示へ戻したときの実測値と、24 時間表示に戻したときの平均値を確認する。

時間計測には `Stopwatch` を使う。範囲切替と継続更新の値には、同期処理、WPF バインディング、レイアウト、ディスパッチャー処理を含む。描画の値は、受信・送信チャートを各 96 DPI の新規 `RenderTargetBitmap` に描画する時間の合計。継続更新は中央値、p95、最大値を出力する。時間は実行環境とともに記録する観測値で、合否閾値は設けていない。

このスモークは合成時刻を使った描画確認。画面への提示時間、実時間 24 時間の連続表示、受入ランブックの B1 はそれぞれ別の検証項目。