# VELOCIX

[![Windows CI](https://github.com/tarotaro/velocix/actions/workflows/windows-ci.yml/badge.svg?branch=main)](https://github.com/tarotaro/velocix/actions/workflows/windows-ci.yml?query=branch%3Amain)

[日本語](#日本語セットアップ) · [English](#english-setup)

## 日本語セットアップ

Windows PC に、空いている LAN ポートや使っていない Wi-Fi はありませんか？ VELOCIX を使うと、複数のネットワーク接続を活用してブラウザ通信を高速化できます。空いているポートに LAN ケーブルをつなぐか、Wi-Fi に接続して、普段の接続と一緒に VELOCIX で選んでください。VELOCIX は Chrome や Edge がローカルプロキシ経由で開く新しい TCP 接続を複数のネットワークアダプターに振り分けます。QUIC / HTTP/3 は対象外です。たとえば複数のファイルを同時にダウンロードするとき、回線に余裕があれば、全体のダウンロード速度が上がります。

Windows 11 x64 に対応しています。設定はすべて画面から行えます。

**ベータ版をお試しの方へ**　テスト用の未署名インストーラーです。Windows で発行元を確認できない旨の警告が表示される場合があります。 正式版にはコード署名が必要です。

1. **インストールする。** 公開版は [GitHub Releases](https://github.com/tarotaro/velocix/releases) の対象バージョンの **Assets** から Windows x64 用の MSI をダウンロードしてダブルクリックします。Assets に MSI がない場合、そのバージョンのインストーラーはまだ配布されていません。ランタイムを求められたら、[Microsoft の .NET 10 ダウンロードページ](https://dotnet.microsoft.com/download/dotnet/10.0) で **.NET Desktop Runtime** の **Windows x64** をインストールし、MSI を開き直します。
2. **使う回線を選ぶ。** スタートメニューの **VELOCIX Dashboard** を開き、サービスに接続されたことを確認します。有線 LAN は既定で自動選択されます。Wi-Fi を併用する場合は Windows で Wi-Fi に接続し、**NIC の選択（新規接続）** で使いたい有線 LAN と Wi-Fi のすべてにチェックを入れ、**選択を適用** を押します。「明示選択」に名前が並べば適用済みです。「物理候補 NIC 数」は自動選択の対象数なので、手動で追加した Wi-Fi はここには含まれません。
3. **高速化を有効にする。** 「ローカルプロキシ」で **プロキシを有効化** を押し、Windows 設定の一時変更を確認します。待受開始後、通常の Chrome や Edge で新しい接続を開きます。切り替わらない場合はブラウザーを再起動してください。
4. **動作を確認する。** 複数接続を使うダウンロード中に、ダッシュボードの「実測速度（リアルタイム）」で NIC 別の受信を確認します。速度を比べるときは、高速化のオン・オフで同じ測定サーバーを使ってください。速度は回線・ルーター・接続先によって変わります。Chrome / Edge の2枚の NIC への分散と統計表示には[実機記録](docs/BROWSER_PROXY.md)があります。ブラウザでの 2.5 Gbps 超と、ワンクリック設定での実通信・復元は[実機受入手順](docs/ACCEPTANCE_RUNBOOK.md)の検証項目です。
5. **元に戻す。** **プロキシを停止** を押すと Windows の設定が復元されます。失敗した場合はブラウザ高速化の欄で復元を再試行してください。

**自動検出と管理設定**

開始時に同意すると、自動検出は停止時まで一時的にオフになります。手動プロキシ、PAC、組織によるプロキシ管理と競合した場合は切り替えません。業務用ネットワークでは事前に管理者に確認してください。

## English setup

Does your Windows PC have a spare Ethernet port or a Wi-Fi adapter you rarely use? VELOCIX can speed up browser traffic by using multiple network connections together. Plug an Ethernet cable into the spare port or connect to Wi-Fi, then select it alongside your usual connection in VELOCIX. VELOCIX distributes new TCP connections that Chrome or Edge opens through the local proxy across the selected adapters. QUIC and HTTP/3 traffic is outside its scope. When you download several files at once, for example, the combined download speed can increase if your network has bandwidth to spare.

VELOCIX runs on Windows 11 x64. You can set it up entirely from the desktop.

**Testing a beta?** This unsigned installer is intended for testing. Windows may warn that the publisher could not be verified. Stable releases require code signing.

1. **Install.** Open [GitHub Releases](https://github.com/tarotaro/velocix/releases), expand **Assets** for the version you want, and double-click the downloaded Windows x64 MSI. If no MSI is listed, the installer for that version is not available yet. If prompted for a runtime, install **.NET Desktop Runtime** for **Windows x64** from [Microsoft's .NET 10 downloads](https://dotnet.microsoft.com/download/dotnet/10.0), then reopen the MSI.
2. **Choose adapters.** Open **VELOCIX Dashboard** from Start and check that the service is connected. Automatic selection uses eligible wired adapters. To include Wi-Fi, connect it in Windows first. Under **NIC selection (new connections)**, check every Ethernet and Wi-Fi adapter you want to use, then click **Apply selection**. Verify the names in the explicit selection. The **Physical candidate NICs** count covers automatic candidates and excludes manually selected Wi-Fi.
3. **Enable acceleration.** Click **Enable proxy** and confirm the temporary switch. Open a new connection in Chrome or Edge. Restart your browser if necessary.
4. **Verify traffic.** Run a download that uses multiple connections and watch each adapter's receive rate in the dashboard. To compare speeds, use the same test server with acceleration off and on. Results depend on the internet connection, router and destination. [Hardware observations](docs/BROWSER_PROXY.md) confirm traffic distribution and statistics across two adapters in Chrome and Edge. Browser throughput above 2.5 Gbps and live traffic and restoration using one-click setup are separate [acceptance checks](docs/ACCEPTANCE_RUNBOOK.md).
5. **Restore settings.** Click **Stop proxy**. If restoration fails, retry from the browser acceleration panel.

**Automatic detection and managed settings**

After confirmation, automatic detection pauses until you stop. Manual proxies, PAC and managed settings block the switch. Consult your administrator on a managed network.

CLI の NIC 統計は [ネットワーク設計](docs/NETWORK_DESIGN.md) を参照してください。
