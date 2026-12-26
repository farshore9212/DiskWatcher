using Xunit;

namespace DiskWatcher.Presentation.Tests;

public class UiPreferencesTests
{
    [Fact]
    public void Preferences_SurviveARoundTrip()
    {
        var original = new UiPreferences
        {
            Theme = ThemePreference.Dark,
            ChartWindowSeconds = 86400,
            UseLogScale = true,
            IsChartExpanded = false,
            IgnoreSelfIo = false,
            KeepRunningInBackground = true,
            Columns = new Dictionary<string, bool> { ["pid"] = false, ["iops"] = true },
            Window = new WindowPlacement(-1200, 40, 1280, 820, IsMaximized: true)
        };

        var restored = UiPreferences.Parse(original.Serialize());

        Assert.Equal(original.Columns, restored.Columns);
        Assert.Equal(original with { Columns = null }, restored with { Columns = null });
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"Theme\":\"Purple\"}")]
    [InlineData("{\"Theme\":99,\"ChartWindowSeconds\":-7}")]
    public void CorruptedPreferences_FallBackToUsableValues(string? json)
    {
        var preferences = UiPreferences.Parse(json);

        Assert.Equal(ThemePreference.System, preferences.Theme);
        Assert.Equal(60, preferences.ChartWindowSeconds);
    }
}
