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
