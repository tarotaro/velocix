using System.ComponentModel;

namespace MultiLAN.Presentation.Localization;

/// <summary>
/// Resolves UI string keys for the currently selected <see cref="Language"/>. Implements
/// <see cref="INotifyPropertyChanged"/> so WPF bindings to the <c>[key]</c> indexer refresh
/// when the language changes at runtime.
/// </summary>
public interface ILocalizer : INotifyPropertyChanged
{
    AppLanguage Language { get; set; }

    /// <summary>Localized string for <paramref name="key"/>; returns the key itself when unknown.</summary>
    string this[string key] { get; }

    /// <summary>Localized string for <paramref name="key"/>; returns the key itself when unknown.</summary>
    string Get(string key);
}
