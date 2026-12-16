using System.Windows.Data;
using System.Windows.Markup;

namespace MultiLAN.Desktop.Localization;

/// <summary>
/// XAML markup extension that binds a static label to the shared localizer's indexer, e.g.
/// <c>Text="{loc:Loc Dashboard.Title}"</c>. Because the localizer raises
/// <c>PropertyChanged("Item[]")</c> on a language change, every <c>{loc:Loc}</c> label
/// refreshes live without reloading the view.
/// </summary>
public sealed class LocExtension : MarkupExtension
{
    public LocExtension() { }

    public LocExtension(string key) => Key = key;

    [ConstructorArgument("key")]
    public string Key { get; set; } = string.Empty;

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var binding = new Binding($"[{Key}]")
        {
            Source = LocalizationProvider.Current,
            Mode = BindingMode.OneWay,
        };
        return binding.ProvideValue(serviceProvider);
    }
}
