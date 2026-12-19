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
        ["Nic.Status"] = "状態",
        ["Nic.Candidate"] = "候補",
        ["Nic.Excluded"] = "除外",
        ["Nic.Virtual"] = "仮想/VPN",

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

        // VELO-54: one-click Windows system proxy (WinINET)
        ["SysProxy.Title"] = "システムプロキシ（ワンクリック）",
        ["SysProxy.State"] = "状態",
        ["SysProxy.NotApplied"] = "未適用",
        ["SysProxy.Applied"] = "適用済み（{0} 経由）",
        ["SysProxy.Conflict"] = "適用できません（競合を検出）",
        ["SysProxy.MismatchedBackup"] = "設定が外部で変更されています（復元ポイント保持）",
        ["SysProxy.ReadError"] = "プロキシ設定を読み取れません",
        ["SysProxy.Unsupported"] = "この環境ではシステムプロキシ制御を利用できません",
        ["SysProxy.Enable"] = "システムプロキシを有効化（ワンクリック）",
        ["SysProxy.Restore"] = "元の設定に戻す",
        ["SysProxy.UsageHint"] = "対象: システムプロキシを使うアプリ（Chrome / Edge など）の HTTP/HTTPS 通信。LAN / VPN / Tailscale 宛ては VELOCIX ローカルプロキシが直接接続するため、通常どおり直接接続のままです（既存の例外リストはそのまま保持します）。QUIC/HTTP3、UDP、システムプロキシを使わないアプリは対象外です。Windows のルート・DNS・アダプター・ファイアウォール設定は変更しません。管理者権限は不要です。",
        ["SysProxy.ConsentTitle"] = "Windows システムプロキシの有効化（ワンクリック）",
        ["SysProxy.ConsentMessage"] = "VELOCIX は Windows のユーザープロキシ（WinINET）を 127.0.0.1:{0}（VELOCIX ローカルプロキシ）に設定します。\n\n【影響範囲】\n・システムプロキシを使うアプリ（Chrome、Edge など）の HTTP/HTTPS 通信が対象です。\n・LAN / VPN / Tailscale 宛ての通信は、VELOCIX ローカルプロキシが直接接続するため、通常どおり直接接続のままです（既存の例外リストはそのまま保持します）。\n・QUIC/HTTP3、UDP、システムプロキシを使わないアプリは対象外で、通常通信のままです。\n\n【変更内容】\n・変更するのはユーザー単位の Windows プロキシ設定（プロキシサーバー、例外リスト、PAC、自動検出）だけです。\n・Windows のルート、DNS、アダプター、ファイアウォール設定は変更しません。管理者権限も不要です。\n\n【復元】\n・変更前の設定はバックアップし、「高速化を停止」または「元の設定に戻す」（サービス停止時を含む）で完全に復元します。\n\n有効化しますか？",
        ["SysProxy.ConfirmUnavailable"] = "確認ダイアログを表示できないため、システムプロキシは変更しませんでした。",
        ["SysProxy.Declined"] = "システムプロキシの有効化をキャンセルしました。",
        ["SysProxy.OperationFailed"] = "システムプロキシ操作に失敗しました: {0}",
        ["SysProxy.PendingRestoreMessage"] = "前回の復元が完了していません（バックアップ保持中）。先に「元の設定に戻す」を実行してください。",
        ["SysProxy.ServiceNotRunning"] = "VELOCIX サービスが実行されていないため、システムプロキシは有効化しませんでした。VELOCIX サービスを開始してから再試行してください。",
        ["SysProxy.ServiceStartFailed"] = "ローカルプロキシを開始できないため、システムプロキシは変更しませんでした: {0}",
        ["SysProxy.Warning.NotServing"] = "VELOCIX プロキシサービスは現在プロキシ接続を受け付けていませんが、システムプロキシはVELOCIXを向いたままです。ブラウザの通信が失敗する可能性があります。「高速化を停止」または「元の設定に戻す」を実行してください。",
        ["SysProxy.AutoRestoredOnStop"] = "高速化を停止し、元のプロキシ設定に戻しました。",
        ["SysProxy.AutoRestoredOnServiceStop"] = "サービスの停止を検出したため、元のプロキシ設定に戻しました。",
        ["SysProxy.CurrentLabel"] = "現在の設定",
        ["SysProxy.BackupLabel"] = "復元ポイント",
        ["SysProxy.NoBackup"] = "なし",
        ["SysProxy.BackupSummary"] = "{0}（{1} を適用）",
        ["SysProxy.BackupFileLabel"] = "バックアップファイル",
        ["SysProxy.LogFileLabel"] = "ログファイル",
        ["SysProxy.Conflict.Detail"] = "（現在: {0}）",
        ["SysProxy.Conflict.ExistingProxy"] = "既にプロキシが設定されています。VELOCIX は上書きしません。Windows 設定で既存のプロキシを無効にしてから再試行してください。",
        ["SysProxy.Conflict.PacScript"] = "PAC スクリプトが設定されています。固定プロキシより優先されるため上書きすると無効になります。PAC 設定を解除してから再試行してください。",
        ["SysProxy.Conflict.AutoDetectEnabled"] = "自動検出（WPAD）が有効です。上書きすると無効になるため、自動検出を無効にしてから再試行してください。",
        ["SysProxy.Conflict.OrganizationPolicy"] = "組織の方針がプロキシ設定を管理しています。VELOCIX は管理下の設定は変更しません。管理者にご確認ください。",
        ["SysProxy.Conflict.PerMachineProxyPolicy"] = "方針によりプロキシ設定がマシン全体で強制されています（ProxySettingsPerUser=0）。ユーザー単位の適用はできません。管理者にご確認ください。",
        ["SysProxy.ReadErrorMessage"] = "プロキシ設定を読み取れませんでした: {0}",
        ["SysProxy.StartupAppliedTitle"] = "システムプロキシが適用されたままです",
        ["SysProxy.StartupAppliedMessage"] = "前回のセッションから VELOCIX のシステムプロキシ（{0}）が適用されたまま残っています（バックアップ取得: {1}）。\n\n元の設定に戻しますか？\n「いいえ」の場合は適用されたまま残ります（後から GUI またはトレイから復元できます）。",
        ["SysProxy.StartupAppliedNoDialog"] = "前回のセッションのシステムプロキシが適用されたままです。「元の設定に戻す」で復元できます。",
        ["SysProxy.MismatchedBackupMessage"] = "Windows のプロキシ設定が VELOCIX 外部で変更されました。元の設定のバックアップは保持されています。「元の設定に戻す」で復元できます（VELOCIX は現在の設定を上書きしません）。",
        ["SysProxy.Diagnostics.Policy"] = "組織ポリシー",
        ["SysProxy.Diagnostics.PolicyNone"] = "検出されませんでした",
        ["SysProxy.Diagnostics.PolicyValues"] = "検出された値名: {0}",
        ["SysProxy.Diagnostics.Service"] = "サービス状態",
        ["Diagnostics.Title"] = "システムプロキシ 診断",

        // VELO-54 tray menu
        ["Tray.Acceleration"] = "高速化",
        ["Tray.On"] = "オン",
        ["Tray.Off"] = "オフ",
        ["Tray.SystemProxy"] = "システムプロキシ",
        ["Tray.Stop"] = "高速化を停止",
        ["Tray.Enable"] = "ワンクリックで高速化（システムプロキシ有効化）",
        ["Tray.Restore"] = "元の設定に戻す",
        ["Tray.Diagnostics"] = "診断",
        ["Tray.Open"] = "VELOCIX を開く",
        ["Tray.Exit"] = "終了",
        ["Tray.Hidden"] = "VELOCIX はトレイで実行中です",
        ["Tray.ExitConfirmTitle"] = "VELOCIX を終了",
        ["Tray.ExitConfirmMessage"] = "システムプロキシが適用されたまま終了します。\n\n元の設定に戻してから終了しますか？\n「いいえ」の場合は適用されたまま終了します（後から GUI またはトレイから復元できます）。",

        ["Disclaimer.Measured"] = "表示のリンク速度は OS 報告値であり、実測の帯域合算結果ではありません。",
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
        ["Nic.Status"] = "Status",
        ["Nic.Candidate"] = "Candidate",
        ["Nic.Excluded"] = "Excluded",
        ["Nic.Virtual"] = "Virtual/VPN",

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

        // VELO-54: one-click Windows system proxy (WinINET)
        ["SysProxy.Title"] = "System proxy (one-click)",
        ["SysProxy.State"] = "State",
        ["SysProxy.NotApplied"] = "Not applied",
        ["SysProxy.Applied"] = "Applied (via {0})",
        ["SysProxy.Conflict"] = "Cannot apply (conflict detected)",
        ["SysProxy.MismatchedBackup"] = "Settings changed outside VELOCIX (restore point kept)",
        ["SysProxy.ReadError"] = "Proxy settings could not be read",
        ["SysProxy.Unsupported"] = "System proxy control is unavailable in this environment",
        ["SysProxy.Enable"] = "Enable system proxy (one-click)",
        ["SysProxy.Restore"] = "Restore original settings",
        ["SysProxy.UsageHint"] = "Covers HTTP/HTTPS traffic of apps that use the system proxy (Chrome / Edge, etc.). LAN / VPN / Tailscale destinations stay on the normal direct connection: the VELOCIX local proxy connects to them directly, and your existing exception list is preserved unchanged. QUIC/HTTP3, UDP and apps that ignore the system proxy are out of scope. No Windows route, DNS, adapter or firewall setting is changed. No administrator rights required.",
        ["SysProxy.ConsentTitle"] = "Enable the Windows system proxy (one-click)",
        ["SysProxy.ConsentMessage"] = "VELOCIX will set the Windows user proxy (WinINET) to 127.0.0.1:{0} (the VELOCIX local proxy).\n\nScope\n- Covers HTTP/HTTPS traffic of apps that use the system proxy (Chrome, Edge, etc.).\n- LAN / VPN / Tailscale destinations stay on the normal direct connection: the VELOCIX local proxy connects to them directly, and your existing exception list is preserved unchanged.\n- QUIC/HTTP3, UDP and apps that ignore the system proxy are out of scope and keep working normally.\n\nChanges\n- Only the per-user Windows proxy settings (proxy server, exception list, PAC, auto-detect) are changed.\n- Windows routes, DNS, adapters and firewall settings are not changed, and no administrator rights are required.\n\nRestore\n- Your current settings are backed up first and fully restored when you stop acceleration or choose 'Restore original settings' (including when the service stops).\n\nEnable it?",
        ["SysProxy.ConfirmUnavailable"] = "The system proxy was not changed because no confirmation dialog is available.",
        ["SysProxy.Declined"] = "Enabling the system proxy was cancelled.",
        ["SysProxy.OperationFailed"] = "System proxy operation failed: {0}",
        ["SysProxy.PendingRestoreMessage"] = "A previous restore has not completed (backup kept). Run 'Restore original settings' first.",
        ["SysProxy.ServiceNotRunning"] = "The system proxy was not enabled because the VELOCIX service is not running. Start the VELOCIX service and try again.",
        ["SysProxy.ServiceStartFailed"] = "The system proxy was not changed because the local proxy could not be started: {0}",
        ["SysProxy.Warning.NotServing"] = "The VELOCIX proxy service is not currently accepting proxy connections, but the system proxy still points at VELOCIX. Browser traffic may fail. Run 'Stop acceleration' or 'Restore original settings'.",
        ["SysProxy.AutoRestoredOnStop"] = "Acceleration stopped; the original proxy settings were restored.",
        ["SysProxy.AutoRestoredOnServiceStop"] = "The service stopped; the original proxy settings were restored.",
        ["SysProxy.CurrentLabel"] = "Current values",
        ["SysProxy.BackupLabel"] = "Restore point",
        ["SysProxy.NoBackup"] = "none",
        ["SysProxy.BackupSummary"] = "{0} (applied {1})",
        ["SysProxy.BackupFileLabel"] = "Backup file",
        ["SysProxy.LogFileLabel"] = "Log file",
        ["SysProxy.Conflict.Detail"] = "(current: {0})",
        ["SysProxy.Conflict.ExistingProxy"] = "A proxy is already configured. VELOCIX will not overwrite it. Disable the existing proxy in Windows settings and try again.",
        ["SysProxy.Conflict.PacScript"] = "A PAC script is configured. It takes precedence over a fixed proxy, so overwriting it would disable the script. Remove the PAC setting and try again.",
        ["SysProxy.Conflict.AutoDetectEnabled"] = "Automatic detection (WPAD) is enabled. Overwriting it would disable auto-detect; turn auto-detect off and try again.",
        ["SysProxy.Conflict.OrganizationPolicy"] = "An organization policy manages proxy settings. VELOCIX never changes managed settings. Contact your administrator.",
        ["SysProxy.Conflict.PerMachineProxyPolicy"] = "A policy forces machine-wide proxy settings (ProxySettingsPerUser=0), so a per-user application is not possible. Contact your administrator.",
        ["SysProxy.ReadErrorMessage"] = "Proxy settings could not be read: {0}",
        ["SysProxy.StartupAppliedTitle"] = "The system proxy is still applied",
        ["SysProxy.StartupAppliedMessage"] = "The VELOCIX system proxy ({0}) has remained applied since a previous session (backup taken: {1}).\n\nRestore the original settings?\nChoosing 'No' keeps them applied (you can restore later from the GUI or the tray).",
        ["SysProxy.StartupAppliedNoDialog"] = "The system proxy from a previous session is still applied. 'Restore original settings' can restore it.",
        ["SysProxy.MismatchedBackupMessage"] = "The Windows proxy settings were changed outside VELOCIX. The backup of the original settings is kept. 'Restore original settings' can restore them (VELOCIX never overwrites the current settings).",
        ["SysProxy.Diagnostics.Policy"] = "Organization policy",
        ["SysProxy.Diagnostics.PolicyNone"] = "none detected",
        ["SysProxy.Diagnostics.PolicyValues"] = "value names found: {0}",
        ["SysProxy.Diagnostics.Service"] = "Service state",
        ["Diagnostics.Title"] = "System proxy diagnostics",

        // VELO-54 tray menu
        ["Tray.Acceleration"] = "Acceleration",
        ["Tray.On"] = "On",
        ["Tray.Off"] = "Off",
        ["Tray.SystemProxy"] = "System proxy",
        ["Tray.Stop"] = "Stop acceleration",
        ["Tray.Enable"] = "One-click acceleration (enable system proxy)",
        ["Tray.Restore"] = "Restore original settings",
        ["Tray.Diagnostics"] = "Diagnostics",
        ["Tray.Open"] = "Open VELOCIX",
        ["Tray.Exit"] = "Exit",
        ["Tray.Hidden"] = "VELOCIX is running in the tray",
        ["Tray.ExitConfirmTitle"] = "Exit VELOCIX",
        ["Tray.ExitConfirmMessage"] = "The system proxy is applied and VELOCIX is about to exit.\n\nRestore the original settings before exiting?\nChoosing 'No' exits with the settings applied (you can restore later from the GUI or the tray).",

        ["Disclaimer.Measured"] = "Link speeds shown are OS-reported values, not a measured aggregated-bandwidth result.",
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
