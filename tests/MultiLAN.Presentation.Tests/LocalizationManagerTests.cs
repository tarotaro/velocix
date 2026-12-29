using System.ComponentModel;
using MultiLAN.Presentation.Localization;
using Xunit;

namespace MultiLAN.Presentation.Tests;

public sealed class LocalizationManagerTests
{
    [Fact]
    public void DefaultLanguage_IsJapanese()
        => Assert.Equal(AppLanguage.Japanese, new LocalizationManager().Language);

    [Fact]
    public void Get_ResolvesPerLanguage()
    {
        var loc = new LocalizationManager(AppLanguage.Japanese);
        Assert.Equal("ダッシュボード", loc.Get("Dashboard.Title"));
        loc.Language = AppLanguage.English;
        Assert.Equal("Dashboard", loc.Get("Dashboard.Title"));
    }

    [Fact]
    public void Indexer_MatchesGet()
    {
        var loc = new LocalizationManager(AppLanguage.English);
        Assert.Equal(loc.Get("Service.Unavailable"), loc["Service.Unavailable"]);
    }

    [Fact]
    public void UnknownKey_ReturnsKey()
        => Assert.Equal("No.Such.Key", new LocalizationManager().Get("No.Such.Key"));

    [Fact]
    public void ChangingLanguage_RaisesIndexerPropertyChanged()
    {
        var loc = new LocalizationManager(AppLanguage.Japanese);
        var changed = new List<string?>();
        ((INotifyPropertyChanged)loc).PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        loc.Language = AppLanguage.English;

        Assert.Contains("Item[]", changed);
        Assert.Contains(nameof(LocalizationManager.Language), changed);
    }

    [Fact]
    public void SettingSameLanguage_DoesNotNotify()
    {
        var loc = new LocalizationManager(AppLanguage.Japanese);
        bool raised = false;
        ((INotifyPropertyChanged)loc).PropertyChanged += (_, _) => raised = true;

        loc.Language = AppLanguage.Japanese;

        Assert.False(raised);
    }

    [Fact]
    public void EveryKey_HasBothLanguages()
    {
        foreach (string key in LocalizationManager.Keys)
        {
            Assert.NotEqual(key, LocalizationManager.Get(AppLanguage.Japanese, key));
            Assert.NotEqual(key, LocalizationManager.Get(AppLanguage.English, key));
        }
    }

    [Fact]
    public void EveryKey_HasTheSamePlaceholdersInBothLanguages()
    {
        static string Placeholders(AppLanguage language, string key) => string.Join(",",
            System.Text.RegularExpressions.Regex.Matches(LocalizationManager.Get(language, key), @"\{\d+\}")
                .Select(m => m.Value).Distinct().Order());
        foreach (string key in LocalizationManager.Keys)
            Assert.Equal(key + Placeholders(AppLanguage.Japanese, key), key + Placeholders(AppLanguage.English, key));
    }
}
