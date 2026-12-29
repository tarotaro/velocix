using MultiLAN.Presentation.Localization;
using Xunit;

namespace MultiLAN.Presentation.Tests;

public sealed class ExecutableDialogTextTests
{
    [Theory]
    [InlineData(AppLanguage.Japanese, "実行ファイルを選択", "実行ファイル (*.exe)")]
    [InlineData(AppLanguage.English, "Select an executable file", "Executable files (*.exe)")]
    public void For_UsesTheCurrentLanguageAndOffersOnlyExe(AppLanguage language, string title, string fileType)
    {
        ExecutableDialogText text = ExecutableDialogText.For(new LocalizationManager(language));

        Assert.Equal(title, text.Title);
        // OpenFileDialog.Filter is "label|pattern": exactly one entry, and the pattern is not translated.
        Assert.Equal(new[] { fileType, "*.exe" }, text.Filter.Split('|'));
    }

    [Fact]
    public void For_AfterALanguageChange_UsesTheNewLanguage()
    {
        var loc = new LocalizationManager(AppLanguage.Japanese);
        ExecutableDialogText before = ExecutableDialogText.For(loc);

        loc.Language = AppLanguage.English;
        Assert.Equal(ExecutableDialogText.For(new LocalizationManager(AppLanguage.English)), ExecutableDialogText.For(loc));

        loc.Language = AppLanguage.Japanese;
        Assert.Equal(before, ExecutableDialogText.For(loc));
    }
}
