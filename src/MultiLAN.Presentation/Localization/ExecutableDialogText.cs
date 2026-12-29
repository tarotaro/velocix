namespace MultiLAN.Presentation.Localization;

/// <summary>
/// Texts of the file dialog that picks an application's executable, in the localizer's current
/// language. Create one each time the dialog opens so that a language change is picked up.
/// </summary>
public sealed record ExecutableDialogText(string Title, string Filter)
{
    public static ExecutableDialogText For(ILocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        return new(localizer.Get("AppRules.PickTitle"), localizer.Get("AppRules.PickFileType") + "|*.exe");
    }
}
