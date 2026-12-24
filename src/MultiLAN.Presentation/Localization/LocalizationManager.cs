using System.ComponentModel;

namespace MultiLAN.Presentation.Localization;

/// <summary>
/// In-memory localizer for the dashboard. Holds a Japanese and an English string table and
/// resolves keys for the selected <see cref="Language"/>. Changing the language raises
/// <c>PropertyChanged("Item[]")</c> (the WPF indexer-binding convention) so every bound
/// label updates live.
///
/// String tables are kept in code (not .resx) on purpose: the presentation layer is a plain
/// cross-platform library, this keeps the catalogue unit-testable without satellite-assembly
/// tooling, and a missing key degrades to the key name rather than throwing.
/// </summary>
public sealed class LocalizationManager : ILocalizer
{
    private static readonly IReadOnlyDictionary<string, string> Japanese = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["App.Title"] = "VELOCIX ネットワークアクセラレーター",
        ["Dashboard.Title"] = "ダッシュボード",
        ["Dashboard.ServiceStatus"] = "サービス状態",
        ["Dashboard.AccelerationState"] = "高速化の有効状態",
        ["Dashboard.Strategy"] = "分散方式",
        ["Dashboard.CandidateNicCount"] = "物理候補 NIC 数",
        ["Dashboard.Connections"] = "接続数",
        ["Dashboard.ServiceCpu"] = "CPU 使用率（サービス）",
        ["Dashboard.ServiceMemory"] = "メモリ使用量（サービス）",
        ["Dashboard.PerNicStats"] = "NIC 別転送統計",
        ["Dashboard.TotalStats"] = "合計転送統計",
        ["Dashboard.Nics"] = "ネットワークアダプター",
        ["Dashboard.Refresh"] = "更新",
        ["Dashboard.NoNics"] = "候補となる物理 NIC が検出されませんでした。",

        ["State.Active"] = "有効",
        ["State.Inactive"] = "無効",
        ["State.Unknown"] = "不明",

        ["Service.Unavailable"] = "利用不可",
        ["Service.Connecting"] = "接続中",
        ["Service.Connected"] = "接続済み",
        ["Service.Error"] = "エラー",
        ["Service.NotImplementedDetail"] = "Windows サービスは未実装です（Phase 4）。実測統計は表示できません。",

        ["Nic.Name"] = "名前",
        ["Nic.LinkSpeed"] = "リンク速度（OS 報告値）",
        ["Nic.MeasuredThroughput"] = "実測スループット",
        ["Nic.Address"] = "アドレス",
        ["Nic.Sent"] = "送信",
        ["Nic.Received"] = "受信",
        ["Nic.TcpRtt"] = "RTT（TCP 平均）",
        ["Nic.Status"] = "状態",
        ["Nic.Candidate"] = "候補",
        ["Nic.Excluded"] = "除外",
        ["Nic.Virtual"] = "仮想/VPN",
        ["Nic.ExclusionReason"] = "理由: {0}",
        ["Nic.HealthReason"] = "理由: {0}",
        ["Nic.Health.Stopped"] = "停止（ヘルス監視）",
        ["Nic.Health.Degraded"] = "劣化（ヘルス監視）",
        ["Nic.Health.Revalidating"] = "再検証中（ヘルス監視）",
        ["Nic.Wireless"] = "Wi-Fi（既定では除外）",
        ["Nic.Selection.Use"] = "新規接続で使用",
        ["Nic.Selection.Title"] = "NIC の選択（新規接続）",
        ["Nic.Selection.Help"] = "チェックした NIC のみ新規接続に使用します。確立済みの接続は引き移りません。サービス再起動後は自動モードに戻ります。",
        ["Nic.Selection.StateAuto"] = "自動: 候補 NIC {0} 本を新規接続に使用",
        ["Nic.Selection.StateExplicit"] = "明示選択: {0}",
        ["Nic.Selection.Apply"] = "選択を適用",
        ["Nic.Selection.UseAuto"] = "自動に戻す",
        ["Nic.Selection.PendingText"] = "未適用の変更があります。「選択を適用」で確定してください。",
        ["Nic.Selection.ApplyBlocked"] = "NIC を 1 つ以上選択してください。",
        ["Nic.Selection.CommandFailed"] = "NIC 選択を変更できませんでした: {0}",
        ["Nic.Selection.NoneActiveWarning"] = "選択中の NIC が現在すべて利用不可です。復帰すると自動的に再参加します。",
        ["Nic.Selection.UnavailableWarning"] = "一部の選択 NIC は現在利用不可（切断/除去）: {0}。復帰すると自動的に再参加します。",
        ["Nic.Selection.Unsupported"] = "接続中のサービスは NIC 選択に対応していないため、選択機能は無効です。",

        ["Throughput.Title"] = "実測速度（リアルタイム）",
        ["Throughput.Received"] = "受信",
        ["Throughput.Sent"] = "送信",
        ["Throughput.Total"] = "合計（物理 NIC の和）",
        ["Throughput.RateFormat"] = "受信 {0} / 送信 {1}",
        ["Throughput.Range"] = "表示範囲",
        ["Throughput.Range.30s"] = "30 秒",
        ["Throughput.Range.1m"] = "1 分",
        ["Throughput.Range.5m"] = "5 分",
        ["Throughput.Range.10m"] = "10 分",
        ["Throughput.Range.1h"] = "1 時間",
        ["Throughput.Range.6h"] = "6 時間",
        ["Throughput.Range.24h"] = "24 時間",
        ["Throughput.Resolution"] = "この範囲では、各点は {0} 秒間の平均です。履歴はアプリの終了時に消えます。",
        ["Throughput.Ago"] = "{0}前",
        ["Throughput.Now"] = "現在",
        ["Throughput.NoData"] = "この範囲に実測データはありません。",
        ["Throughput.Note"] = "VELOCIX が各物理 NIC で転送したバイト数から算出した値で、リンク速度ではありません。線の途切れは未実測の区間です。NIC を指定しない直接接続のプロキシ通信は含みません。",

        ["Stats.Sent"] = "送信",
        ["Stats.Received"] = "受信",
        ["Stats.Established"] = "確立",
        ["Stats.Unavailable"] = "—（サービス未接続）",
        ["Value.NotMeasured"] = "未実測",
        ["Value.Unknown"] = "不明",

        ["Toolbar.Theme"] = "テーマ",
        ["Toolbar.Language"] = "言語",
        ["Theme.Light"] = "ライト",
        ["Theme.Dark"] = "ダーク",

        ["Proxy.Title"] = "ローカルプロキシ（ブラウザ向け）",
        ["Proxy.State"] = "状態",
        ["Proxy.Endpoint"] = "待受アドレス",
        ["Proxy.Enable"] = "プロキシを有効化",
        ["Proxy.Disable"] = "プロキシを停止",
        ["Proxy.Unsupported"] = "このサービスはプロキシ制御に未対応",
        ["Proxy.State.Disabled"] = "停止中",
        ["Proxy.State.Running"] = "待受中",
        ["Proxy.State.WaitingForNics"] = "候補 NIC 待ち（待受停止中）",
        ["Proxy.State.Faulted"] = "再開失敗（自動再試行）",
        ["Proxy.Counters"] = "受付 {0} / 実行中 {1} / NIC 分散 {2} / 直接 {3} / 直接フォールバック {4} / 失敗 {5}",
        ["Proxy.UsageHint"] = "ブラウザ等で SOCKS5 または HTTP プロキシ 127.0.0.1:{0} を明示的に設定したアプリだけが対象です。Windows のプロキシ・ルート・DNS・アダプター設定は変更しません。",
        ["Proxy.ConfirmTitle"] = "ローカルプロキシの有効化",
        ["Proxy.ConfirmMessage"] = "VELOCIX サービスがループバック 127.0.0.1:{0} でプロキシの待受を開始します。\n\n・このプロキシを明示的に設定したアプリの通信だけが複数 NIC に分散されます。\n・Windows のシステムプロキシ、既定ルート、DNS、アダプター設定は一切変更しません。\n・LAN / VPN / Tailscale 宛ては通常の Windows ルーティングで直接接続されます。\n・停止するとポートは解放され、設定したアプリはプロキシに接続できなくなります。\n\n有効化しますか？",
        ["Proxy.ConfirmUnavailable"] = "確認ダイアログを表示できないため、プロキシは有効化しませんでした。",
        ["Proxy.Declined"] = "プロキシの有効化をキャンセルしました。",
        ["Proxy.CommandFailed"] = "プロキシ操作に失敗しました: {0}",

        ["Disclaimer.Measured"] = "表示のリンク速度は OS 報告値であり、実測の帯域合算結果ではありません。",

        ["BrowserAccel.Title"] = "ブラウザ高速化（Windows プロキシ連携）",
        ["BrowserAccel.Description"] = "通常起動の Chrome / Edge を、起動オプションなしで VELOCIX ループバックプロキシ経由にします。有効化前に現在のプロキシ設定を退避し、停止・終了・アンインストール時に元へ戻します。既存のプロキシ / PAC / 組織ポリシーがある場合は上書きせず停止します。",
        ["BrowserAccel.Enable"] = "ブラウザ高速化を有効化",
        ["BrowserAccel.Disable"] = "停止して元の設定に戻す",
        ["BrowserAccel.State.Unavailable"] = "利用不可（Windows のユーザーコンテキストでのみ有効）",
        ["BrowserAccel.State.On"] = "有効（Windows プロキシを VELOCIX に設定中）",
        ["BrowserAccel.State.Off"] = "無効（Windows プロキシは変更していません）",
        ["BrowserAccel.State.Drifted"] = "注意：Windows プロキシが VELOCIX 以外により変更されています",
        ["BrowserAccel.AppliedServer"] = "適用中のプロキシ: {0}",
        ["BrowserAccel.CapturedAt"] = "元の設定の退避日時: {0}",
        ["BrowserAccel.Diagnostics"] = "現在の Windows プロキシ設定: {0}",
        ["BrowserAccel.OutOfScope"] = "対象外: QUIC / HTTP3、UDP、プロキシ非対応アプリ、TLS 復号は高速化の対象外です。これらは通常どおり直接通信します。",
        ["BrowserAccel.NoEndpoint"] = "ループバックプロキシの待受アドレスが不明なため、有効化できません。先にローカルプロキシを起動してください。",
        ["BrowserAccel.ConfirmTitle"] = "ブラウザ高速化の有効化",
        ["BrowserAccel.ConfirmMessage"] = "Windows の「ユーザー単位」プロキシ設定を一時的に VELOCIX（{0}）へ変更します。\n\n・変更前に現在の設定を退避し、停止・アプリ終了・アンインストール時に元へ戻します。\n・変更するのは WinINET のプロキシ設定のみで、ルート / DNS / アダプター / Firewall は変更しません。管理者権限も使用しません。\n・通常起動の Chrome / Edge は新規接続からこのプロキシを経由します。\n・既存のプロキシ / PAC / 組織ポリシーがある場合は上書きせず停止します。\n・対象外: QUIC / HTTP3、UDP、プロキシ非対応アプリ、TLS 復号。\n\n有効化しますか？",
        ["BrowserAccel.ConfirmUnavailable"] = "確認ダイアログを表示できないため、有効化しませんでした。",
        ["BrowserAccel.Declined"] = "ブラウザ高速化の有効化をキャンセルしました。",
        ["BrowserAccel.Result.Applied"] = "ブラウザ高速化を有効化しました。反映されない場合はブラウザを再起動してください。",
        ["BrowserAccel.Result.AlreadyApplied"] = "ブラウザ高速化は既に有効です。",
        ["BrowserAccel.Result.ConsentRequired"] = "有効化には明示的な同意が必要です。設定は変更していません。",
        ["BrowserAccel.Result.Unavailable"] = "この環境では Windows のプロキシ設定を変更できません。",
        ["BrowserAccel.Result.VerifyFailed"] = "適用を確認できませんでした（設定が反映されていません）。停止して元に戻すことができます。",
        ["BrowserAccel.Result.Failed"] = "ブラウザ高速化を有効化できませんでした。元の設定のままです。",
        ["BrowserAccel.Result.Conflict"] = "{0} 上書きせず停止しました（現在の設定: {1}）。",
        ["BrowserAccel.Result.Restored"] = "元のプロキシ設定に復元しました。",
        ["BrowserAccel.Result.NothingToRestore"] = "復元する設定はありません。",
        ["BrowserAccel.Result.RestoreVerifyFailed"] = "復元結果が元の設定と一致しませんでした。退避した設定は保持しています。再試行してください。",
        ["BrowserAccel.Result.RestoreFailed"] = "復元に失敗しました。退避した設定は保持しています。再試行してください。",
        ["BrowserAccel.Conflict.ExistingProxy"] = "既に別のプロキシが設定されています。",
        ["BrowserAccel.Conflict.AutoConfigScript"] = "自動構成スクリプト（PAC）が設定されています。",
        ["BrowserAccel.Conflict.AutoDetect"] = "プロキシの自動検出が有効です。",
        ["BrowserAccel.Conflict.OrganizationPolicy"] = "プロキシ設定が組織のポリシーで管理されています。",
        ["BrowserAccel.Conflict.Generic"] = "プロキシ設定に競合があります。",
        ["BrowserAccel.GateBlocked"] = "VELOCIX ローカルプロキシが実行されていないため、ブラウザ高速化を有効化できません。先に「ローカルプロキシ」カードからプロキシを有効にしてください。",
        ["BrowserAccel.GateWarning"] = "注意: ローカルプロキシが停止しているため、ブラウザは現在 VELOCIX プロキシ経由で接続できません。プロキシを再有効化するか、ブラウザ高速化を停止してください。",

        ["Tray.Open"] = "ウィンドウを開く",
        ["Tray.StopAcceleration"] = "ブラウザ高速化を停止して元に戻す",
        ["Tray.Exit"] = "終了",

        ["Settings.Title"] = "表示設定",
        ["Settings.Interval"] = "更新間隔（秒）",
        ["Settings.Interval.Range"] = "{0}～{1} の数値を入力してください（小数点は「.」）。",
        ["Settings.Interval.State"] = "現在の更新間隔: {0} 秒",
        ["Settings.Apply"] = "適用",
        ["Settings.LoadFailed"] = "設定ファイルを読み込めないため、既定値を使用しています。次の保存時に元のファイルを .bak として残します: {0}",
        ["Settings.SaveFailed"] = "設定を保存できませんでした。変更はアプリの終了時に失われます: {0}",

        ["AppRules.Title"] = "アプリ別設定",
        ["AppRules.NotApplied"] = "この設定は保存されますが、まだ通信には適用されません。適用には、今後対応する Windows の透過制御（WFP）が必要です。",
        ["AppRules.NotConnected"] = "サービスに接続すると、表示・編集できます。",
        ["AppRules.Unsupported"] = "接続中のサービスはアプリ別設定に対応していません。",
        ["AppRules.NotPersistent"] = "接続中のサービスは設定をファイルに保存しません。サービスの停止時に失われます。",
        ["AppRules.LoadProblem"] = "保存済みの設定に読み込めないものがありました: {0}",
        ["AppRules.Conflict"] = "ほかの画面で設定が変更されたため、最新の内容を表示しました。もう一度操作してください。",
        ["AppRules.CommandFailed"] = "アプリ別設定を変更できませんでした: {0}",
        ["AppRules.Help"] = "NIC を指定したアプリは、その NIC が使えないとき通常の Windows の経路で通信します。仮想 / VPN アダプターは指定できません。",
        ["AppRules.Path"] = "実行ファイルのパス（.exe）",
        ["AppRules.Route"] = "経路",
        ["AppRules.Add"] = "追加",
        ["AppRules.Browse"] = "参照...",
        ["AppRules.Remove"] = "削除",
        ["AppRules.Empty"] = "アプリ別設定はありません。",
        ["AppRules.InvalidPath"] = "ドライブ名から始まる .exe のフルパスを入力してください。例: C:\\Apps\\browser.exe",
        ["AppRules.Duplicate"] = "このアプリは追加済みです。",
        ["AppRules.TooMany"] = "これ以上追加できません。",
        ["AppRules.Mode.Auto"] = "自動",
        ["AppRules.Mode.Excluded"] = "除外",
        ["AppRules.Mode.Nic"] = "NIC: {0}",
        ["AppRules.Mode.NicUnavailable"] = "NIC: {0}（利用不可）",
        ["AppRules.Outcome.Distributed"] = "適用時: 使用可能な NIC に分散",
        ["AppRules.Outcome.Pinned"] = "適用時: {0} のみ使用",
        ["AppRules.Outcome.WindowsRouting"] = "適用時: 通常の Windows の経路",
        ["AppRules.Outcome.NicUnavailable"] = "適用時: {0} が利用不可のため、通常の Windows の経路",

        ["Mini.Title"] = "ミニモニター",
        ["Mini.Show"] = "ミニモニターを表示",
        ["Mini.AlwaysOnTop"] = "常に最前面に表示",
        ["Mini.Opacity"] = "不透明度",
        ["Mini.ClickThrough"] = "クリックを透過する",
        ["Mini.ClickThroughHelp"] = "透過中はミニモニターをマウスで操作できません。この画面かトレイのメニューで解除してください。",
        ["Mini.Restore"] = "ミニモニターを初期状態に戻す",
        ["Mini.WindowHelp"] = "ドラッグで移動、ダブルクリックで VELOCIX を開きます。",
    };

    private static readonly IReadOnlyDictionary<string, string> English = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["App.Title"] = "VELOCIX Network Accelerator",
        ["Dashboard.Title"] = "Dashboard",
        ["Dashboard.ServiceStatus"] = "Service status",
        ["Dashboard.AccelerationState"] = "Acceleration state",
        ["Dashboard.Strategy"] = "Balancing strategy",
        ["Dashboard.CandidateNicCount"] = "Physical candidate NICs",
        ["Dashboard.Connections"] = "Connections",
        ["Dashboard.ServiceCpu"] = "CPU use (service)",
        ["Dashboard.ServiceMemory"] = "Memory use (service)",
        ["Dashboard.PerNicStats"] = "Per-NIC transfer stats",
        ["Dashboard.TotalStats"] = "Total transfer stats",
        ["Dashboard.Nics"] = "Network adapters",
        ["Dashboard.Refresh"] = "Refresh",
        ["Dashboard.NoNics"] = "No physical candidate NICs were detected.",

        ["State.Active"] = "Active",
        ["State.Inactive"] = "Inactive",
        ["State.Unknown"] = "Unknown",

        ["Service.Unavailable"] = "Unavailable",
        ["Service.Connecting"] = "Connecting",
        ["Service.Connected"] = "Connected",
        ["Service.Error"] = "Error",
        ["Service.NotImplementedDetail"] = "The Windows service is not implemented yet (Phase 4). Measured statistics are not available.",

        ["Nic.Name"] = "Name",
        ["Nic.LinkSpeed"] = "Link speed (OS-reported)",
        ["Nic.MeasuredThroughput"] = "Measured throughput",
        ["Nic.Address"] = "Address",
        ["Nic.Sent"] = "Sent",
        ["Nic.Received"] = "Received",
        ["Nic.TcpRtt"] = "RTT (TCP average)",
        ["Nic.Status"] = "Status",
        ["Nic.Candidate"] = "Candidate",
        ["Nic.Excluded"] = "Excluded",
        ["Nic.Virtual"] = "Virtual/VPN",
        ["Nic.ExclusionReason"] = "Reason: {0}",
        ["Nic.HealthReason"] = "Reason: {0}",
        ["Nic.Health.Stopped"] = "Stopped (health)",
        ["Nic.Health.Degraded"] = "Degraded (health)",
        ["Nic.Health.Revalidating"] = "Revalidating (health)",
        ["Nic.Wireless"] = "Wi-Fi (excluded by default)",
        ["Nic.Selection.Use"] = "Use for new connections",
        ["Nic.Selection.Title"] = "NIC selection (new connections)",
        ["Nic.Selection.Help"] = "Only checked NICs are used for new connections. Established connections are never migrated. After a service restart the selection returns to automatic.",
        ["Nic.Selection.StateAuto"] = "Automatic: {0} candidate NIC(s) usable for new connections",
        ["Nic.Selection.StateExplicit"] = "Explicit selection: {0}",
        ["Nic.Selection.Apply"] = "Apply selection",
        ["Nic.Selection.UseAuto"] = "Back to automatic",
        ["Nic.Selection.PendingText"] = "You have unapplied changes — use “Apply selection” to commit them.",
        ["Nic.Selection.ApplyBlocked"] = "Select at least one NIC.",
        ["Nic.Selection.CommandFailed"] = "Could not change the NIC selection: {0}",
        ["Nic.Selection.NoneActiveWarning"] = "None of the selected NICs is currently usable; they rejoin automatically when they return.",
        ["Nic.Selection.UnavailableWarning"] = "Some selected NICs are currently unavailable (disconnected/removed): {0}. They rejoin automatically when they return.",
        ["Nic.Selection.Unsupported"] = "The connected service does not support NIC selection; the selection controls are disabled.",

        ["Throughput.Title"] = "Measured speed (real time)",
        ["Throughput.Received"] = "Received",
        ["Throughput.Sent"] = "Sent",
        ["Throughput.Total"] = "Total (sum of physical NICs)",
        ["Throughput.RateFormat"] = "Received {0} / Sent {1}",
        ["Throughput.Range"] = "Time range",
        ["Throughput.Range.30s"] = "30 seconds",
        ["Throughput.Range.1m"] = "1 minute",
        ["Throughput.Range.5m"] = "5 minutes",
        ["Throughput.Range.10m"] = "10 minutes",
        ["Throughput.Range.1h"] = "1 hour",
        ["Throughput.Range.6h"] = "6 hours",
        ["Throughput.Range.24h"] = "24 hours",
        ["Throughput.Resolution"] = "In this range, each point is an average over {0} seconds. The history is cleared when the app exits.",
        ["Throughput.Ago"] = "{0} ago",
        ["Throughput.Now"] = "Now",
        ["Throughput.NoData"] = "No measured data in this range.",
        ["Throughput.Note"] = "Calculated from the bytes VELOCIX transferred on each physical NIC; this is not the link speed. A break in a line is an interval that was not measured. Direct proxy traffic that is not pinned to a NIC is not included.",

        ["Stats.Sent"] = "Sent",
        ["Stats.Received"] = "Received",
        ["Stats.Established"] = "Established",
        ["Stats.Unavailable"] = "— (service not connected)",
        ["Value.NotMeasured"] = "Not measured",
        ["Value.Unknown"] = "Unknown",

        ["Toolbar.Theme"] = "Theme",
        ["Toolbar.Language"] = "Language",
        ["Theme.Light"] = "Light",
        ["Theme.Dark"] = "Dark",

        ["Proxy.Title"] = "Local proxy (for browsers)",
        ["Proxy.State"] = "State",
        ["Proxy.Endpoint"] = "Listen address",
        ["Proxy.Enable"] = "Enable proxy",
        ["Proxy.Disable"] = "Stop proxy",
        ["Proxy.Unsupported"] = "This service does not support proxy control",
        ["Proxy.State.Disabled"] = "Stopped",
        ["Proxy.State.Running"] = "Listening",
        ["Proxy.State.WaitingForNics"] = "Waiting for a candidate NIC (not listening)",
        ["Proxy.State.Faulted"] = "Restart failed (retrying automatically)",
        ["Proxy.Counters"] = "Accepted {0} / active {1} / NIC-distributed {2} / direct {3} / direct fallback {4} / failed {5}",
        ["Proxy.UsageHint"] = "Only apps explicitly configured to use SOCKS5 or HTTP proxy 127.0.0.1:{0} (e.g. a browser) are affected. No Windows proxy, route, DNS or adapter setting is changed.",
        ["Proxy.ConfirmTitle"] = "Enable local proxy",
        ["Proxy.ConfirmMessage"] = "The VELOCIX service will start listening on loopback 127.0.0.1:{0}.\n\n- Only traffic from apps explicitly configured to use this proxy is distributed across NICs.\n- The Windows system proxy, default route, DNS and adapter settings are never changed.\n- LAN / VPN / Tailscale destinations go direct via normal Windows routing.\n- Stopping releases the port; configured apps can then no longer connect through it.\n\nEnable the proxy?",
        ["Proxy.ConfirmUnavailable"] = "The proxy was not enabled because no confirmation dialog is available.",
        ["Proxy.Declined"] = "Enabling the proxy was cancelled.",
        ["Proxy.CommandFailed"] = "Proxy command failed: {0}",

        ["Disclaimer.Measured"] = "Link speeds shown are OS-reported values, not a measured aggregated-bandwidth result.",

        ["BrowserAccel.Title"] = "Browser acceleration (Windows proxy integration)",
        ["BrowserAccel.Description"] = "Routes normally-launched Chrome / Edge through the VELOCIX loopback proxy with no launch flag. Your current proxy configuration is backed up before any change and restored on stop, exit or uninstall. If an existing proxy / PAC / organization policy is present, VELOCIX stops instead of overwriting it.",
        ["BrowserAccel.Enable"] = "Enable browser acceleration",
        ["BrowserAccel.Disable"] = "Stop and restore original settings",
        ["BrowserAccel.State.Unavailable"] = "Unavailable (only in a Windows user context)",
        ["BrowserAccel.State.On"] = "On (Windows proxy set to VELOCIX)",
        ["BrowserAccel.State.Off"] = "Off (the Windows proxy is unchanged)",
        ["BrowserAccel.State.Drifted"] = "Warning: the Windows proxy was changed by something other than VELOCIX",
        ["BrowserAccel.AppliedServer"] = "Applied proxy: {0}",
        ["BrowserAccel.CapturedAt"] = "Original captured at: {0}",
        ["BrowserAccel.Diagnostics"] = "Current Windows proxy configuration: {0}",
        ["BrowserAccel.OutOfScope"] = "Out of scope: QUIC / HTTP3, UDP, apps that ignore the proxy, and TLS decryption are NOT accelerated — they continue to connect directly.",
        ["BrowserAccel.NoEndpoint"] = "Cannot enable: the loopback proxy listen address is unknown. Start the local proxy first.",
        ["BrowserAccel.ConfirmTitle"] = "Enable browser acceleration",
        ["BrowserAccel.ConfirmMessage"] = "This temporarily changes the Windows per-user proxy setting to VELOCIX ({0}).\n\n- Your current settings are backed up first and restored on stop, app exit or uninstall.\n- Only the WinINET proxy setting changes; routes, DNS, adapters and the firewall are not touched, and no administrator rights are used.\n- Normally-launched Chrome / Edge use this proxy from new connections.\n- If an existing proxy / PAC / organization policy is present, VELOCIX stops instead of overwriting it.\n- Out of scope: QUIC / HTTP3, UDP, non-proxy apps, TLS decryption.\n\nEnable it?",
        ["BrowserAccel.ConfirmUnavailable"] = "Not enabled because no confirmation dialog is available.",
        ["BrowserAccel.Declined"] = "Enabling browser acceleration was cancelled.",
        ["BrowserAccel.Result.Applied"] = "Browser acceleration is on. Restart the browser if it is not picked up.",
        ["BrowserAccel.Result.AlreadyApplied"] = "Browser acceleration is already on.",
        ["BrowserAccel.Result.ConsentRequired"] = "Enabling requires explicit consent; nothing was changed.",
        ["BrowserAccel.Result.Unavailable"] = "The Windows proxy cannot be changed in this environment.",
        ["BrowserAccel.Result.VerifyFailed"] = "Could not confirm the change took effect. You can stop and restore.",
        ["BrowserAccel.Result.Failed"] = "Could not enable browser acceleration; your original settings are intact.",
        ["BrowserAccel.Result.Conflict"] = "{0} Stopped without overwriting (current configuration: {1}).",
        ["BrowserAccel.Result.Restored"] = "Your original proxy configuration was restored.",
        ["BrowserAccel.Result.NothingToRestore"] = "There is nothing to restore.",
        ["BrowserAccel.Result.RestoreVerifyFailed"] = "The restore did not match your original settings. The backup is kept; please retry.",
        ["BrowserAccel.Result.RestoreFailed"] = "Restore failed. The backup is kept; please retry.",
        ["BrowserAccel.Conflict.ExistingProxy"] = "Another proxy is already configured.",
        ["BrowserAccel.Conflict.AutoConfigScript"] = "An auto-config script (PAC) is configured.",
        ["BrowserAccel.Conflict.AutoDetect"] = "Proxy auto-detect is enabled.",
        ["BrowserAccel.Conflict.OrganizationPolicy"] = "The proxy is managed by an organization policy.",
        ["BrowserAccel.Conflict.Generic"] = "There is a proxy configuration conflict.",
        ["BrowserAccel.GateBlocked"] = "Browser acceleration cannot be enabled while the VELOCIX local proxy is not running. Enable the local proxy first (see the Local proxy card).",
        ["BrowserAccel.GateWarning"] = "Warning: the local proxy is not running, so browsers pointed at the VELOCIX proxy cannot connect. Re-enable the proxy or stop browser acceleration.",

        ["Tray.Open"] = "Open window",
        ["Tray.StopAcceleration"] = "Stop browser acceleration and restore",
        ["Tray.Exit"] = "Exit",

        ["Settings.Title"] = "Display settings",
        ["Settings.Interval"] = "Update interval (seconds)",
        ["Settings.Interval.Range"] = "Enter a number from {0} to {1}, with “.” as the decimal separator.",
        ["Settings.Interval.State"] = "Current update interval: {0} s",
        ["Settings.Apply"] = "Apply",
        ["Settings.LoadFailed"] = "The settings file could not be read, so the defaults are in use. The original file is kept as .bak at the next save: {0}",
        ["Settings.SaveFailed"] = "The settings could not be saved. Changes are lost when the app exits: {0}",

        ["AppRules.Title"] = "Per-app settings",
        ["AppRules.NotApplied"] = "These settings are saved but do not affect any traffic yet. Applying them needs Windows transparent redirection (WFP), which is planned.",
        ["AppRules.NotConnected"] = "Connect to the service to view and edit these settings.",
        ["AppRules.Unsupported"] = "The connected service does not support per-app settings.",
        ["AppRules.NotPersistent"] = "The connected service does not save these settings to a file. They are lost when it stops.",
        ["AppRules.LoadProblem"] = "Some saved settings could not be read: {0}",
        ["AppRules.Conflict"] = "The settings were changed elsewhere, and the latest version is now shown. Please try again.",
        ["AppRules.CommandFailed"] = "Could not change the per-app settings: {0}",
        ["AppRules.Help"] = "An app set to a specific NIC uses normal Windows routing while that NIC is unavailable. Virtual / VPN adapters cannot be chosen.",
        ["AppRules.Path"] = "Path of the executable (.exe)",
        ["AppRules.Route"] = "Route",
        ["AppRules.Add"] = "Add",
        ["AppRules.Browse"] = "Browse...",
        ["AppRules.Remove"] = "Remove",
        ["AppRules.Empty"] = "There are no per-app settings.",
        ["AppRules.InvalidPath"] = "Enter the full path of an .exe file, starting with a drive letter. Example: C:\\Apps\\browser.exe",
        ["AppRules.Duplicate"] = "This app has already been added.",
        ["AppRules.TooMany"] = "No more apps can be added.",
        ["AppRules.Mode.Auto"] = "Automatic",
        ["AppRules.Mode.Excluded"] = "Excluded",
        ["AppRules.Mode.Nic"] = "NIC: {0}",
        ["AppRules.Mode.NicUnavailable"] = "NIC: {0} (unavailable)",
        ["AppRules.Outcome.Distributed"] = "When applied: distributed over the usable NICs",
        ["AppRules.Outcome.Pinned"] = "When applied: {0} only",
        ["AppRules.Outcome.WindowsRouting"] = "When applied: normal Windows routing",
        ["AppRules.Outcome.NicUnavailable"] = "When applied: normal Windows routing, because {0} is unavailable",

        ["Mini.Title"] = "Mini monitor",
        ["Mini.Show"] = "Show the mini monitor",
        ["Mini.AlwaysOnTop"] = "Always on top",
        ["Mini.Opacity"] = "Opacity",
        ["Mini.ClickThrough"] = "Let clicks pass through",
        ["Mini.ClickThroughHelp"] = "While clicks pass through, the mini monitor does not respond to the mouse. Turn this off here or in the tray menu.",
        ["Mini.Restore"] = "Reset the mini monitor",
        ["Mini.WindowHelp"] = "Drag to move. Double-click to open VELOCIX.",
    };

    private AppLanguage _language = AppLanguage.Japanese;

    public LocalizationManager(AppLanguage language = AppLanguage.Japanese) => _language = language;

    public event PropertyChangedEventHandler? PropertyChanged;

    public AppLanguage Language
    {
        get => _language;
        set
        {
            if (_language == value) return;
            _language = value;
            // "Item[]" is the WPF convention for "every indexer value changed"; also notify
            // Language itself for direct bindings/tests.
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Language)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        }
    }

    public string this[string key] => Get(key);

    public string Get(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        IReadOnlyDictionary<string, string> table = _language == AppLanguage.English ? English : Japanese;
        return table.TryGetValue(key, out string? value) ? value : key;
    }

    /// <summary>All string keys known to the catalogue (used by tests to assert parity).</summary>
    public static IReadOnlyCollection<string> Keys => (IReadOnlyCollection<string>)Japanese.Keys;

    /// <summary>Resolves a key directly against one language (used by tests).</summary>
    public static string Get(AppLanguage language, string key)
    {
        IReadOnlyDictionary<string, string> table = language == AppLanguage.English ? English : Japanese;
        return table.TryGetValue(key, out string? value) ? value : key;
    }
}
