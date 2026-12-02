using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using PhotoSift.Core;

namespace PhotoSift.Desktop.Services;

/// <summary>
/// Which help tips are shown. Each tip is shown until the user closes it (✕); closed tips are remembered,
/// and can be shown again one by one (the ⓘ next to them) or all at once (Show tips).
/// </summary>
public sealed partial class Tips : ObservableObject
{
    private const string Setting = "tips.hidden";

    private readonly HashSet<string> _hidden = new(StringComparer.Ordinal);
    private ISettingsStore? _settings;

    /// <summary>The app's tips; the views use this one.</summary>
    public static Tips Current { get; set; } = new();

    /// <summary>Raised when a tip is shown or hidden.</summary>
    public event Action? Changed;

    /// <summary>Some tips are hidden, so Show tips has something to show.</summary>
    public bool AnyHidden => _hidden.Count > 0;

    /// <summary>Remembers closed tips in <paramref name="settings"/>, and reads the ones closed before.</summary>
    public void Remember(ISettingsStore? settings)
    {
        _settings = settings;
        _hidden.Clear();
        if (settings?.GetSetting(Setting) is { Length: > 0 } json)
        {
            try
            {
                _hidden.UnionWith(JsonSerializer.Deserialize<string[]>(json) ?? []);
            }
            catch (JsonException)
            {
                // A damaged setting: show all tips rather than fail.
            }
        }

        Notify(save: false);
    }

    public bool IsShown(string key) => !_hidden.Contains(key);

    public void Hide(string key)
    {
        if (_hidden.Add(key))
        {
            Notify();
        }
    }

    public void Show(string key)
    {
        if (_hidden.Remove(key))
        {
            Notify();
        }
    }

    public void Toggle(string key)
    {
        if (IsShown(key))
        {
            Hide(key);
        }
        else
        {
            Show(key);
        }
    }

    public void ShowAll()
    {
        if (_hidden.Count > 0)
        {
            _hidden.Clear();
            Notify();
        }
    }

    private void Notify(bool save = true)
    {
        if (save)
        {
            _settings?.SetSetting(Setting, JsonSerializer.Serialize(_hidden.Order(StringComparer.Ordinal).ToArray()));
        }

        OnPropertyChanged(nameof(AnyHidden));
        Changed?.Invoke();
    }
}
