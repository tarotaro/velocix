using MultiLAN.Presentation.Localization;

namespace MultiLAN.Desktop.Localization;

/// <summary>
/// App-wide single localizer instance shared by the view model and the <c>{loc:Loc}</c>
/// markup extension, so a language switch updates bound view-model text and static XAML
/// labels together.
/// </summary>
public static class LocalizationProvider
{
    public static LocalizationManager Current { get; } = new LocalizationManager(AppLanguage.Japanese);
}
