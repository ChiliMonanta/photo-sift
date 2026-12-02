using PhotoSift.Core;
using PhotoSift.Desktop.Services;

namespace PhotoSift.Tests;

/// <summary>Help tips: shown until closed, closed ones remembered, and shown again one by one or all at once.</summary>
public sealed class TipsTests
{
    [Fact]
    public void A_tip_is_shown_until_it_is_closed_and_stays_closed_after_a_restart()
    {
        var settings = new Settings();
        var tips = new Tips();
        tips.Remember(settings);
        Assert.True(tips.IsShown("sort.photos"));
        Assert.False(tips.AnyHidden);

        tips.Hide("sort.photos");

        Assert.False(tips.IsShown("sort.photos"));
        Assert.True(tips.IsShown("sort.tree"));
        Assert.True(tips.AnyHidden);

        var again = new Tips();
        again.Remember(settings);
        Assert.False(again.IsShown("sort.photos"));
    }

    [Fact]
    public void The_info_button_shows_a_closed_tip_again_and_Show_tips_shows_them_all()
    {
        var settings = new Settings();
        var tips = new Tips();
        tips.Remember(settings);
        var changes = 0;
        tips.Changed += () => changes++;
        tips.Hide("sort.photos");
        tips.Hide("upload.drive");

        tips.Toggle("sort.photos");
        Assert.True(tips.IsShown("sort.photos"));
        Assert.False(tips.IsShown("upload.drive"));

        tips.ShowAll();
        Assert.True(tips.IsShown("upload.drive"));
        Assert.False(tips.AnyHidden);
        Assert.Equal(4, changes);

        var again = new Tips();
        again.Remember(settings);
        Assert.False(again.AnyHidden);
    }

    [Fact]
    public void A_damaged_setting_shows_all_tips()
    {
        var settings = new Settings();
        settings.SetSetting("tips.hidden", "{not json");
        var tips = new Tips();

        tips.Remember(settings);

        Assert.True(tips.IsShown("sort.photos"));
        Assert.False(tips.AnyHidden);
    }

    private sealed class Settings : ISettingsStore
    {
        private readonly Dictionary<string, string> _values = [];

        public string? GetSetting(string key) => _values.GetValueOrDefault(key);

        public void SetSetting(string key, string value) => _values[key] = value;
    }
}
