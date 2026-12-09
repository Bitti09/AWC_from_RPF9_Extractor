using System.ComponentModel;
using Awc.Core.Localization;

namespace Awc.UI.Common.Services;

/// <summary>
/// Reactive localization proxy for Avalonia bindings (<c>{Binding Loc[btn_play]}</c>).
/// Automatically refreshes all bound strings when <see cref="I18n.CurrentLanguage"/> changes.
/// </summary>
public sealed class LocalizationProxy : INotifyPropertyChanged
{
    public static LocalizationProxy Instance { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    private LocalizationProxy()
    {
        I18n.LanguageChanged += (_, _) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
    }

    public string this[string key] => I18n.Tr(key);
}
