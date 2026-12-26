using System.Text.Json;
using System.Text.Json.Serialization;
using DiskWatcher.Core.Charting;

namespace DiskWatcher.Presentation;

public enum ThemePreference
{
    System = 0,
    Light = 1,
    Dark = 2
}

public sealed record WindowPlacement(double Left, double Top, double Width, double Height, bool IsMaximized);

/// <summary>
/// 跨次启动保留的界面偏好。监控模式、筛选条件等与“当前在查什么”相关的状态不保存，每次启动都从默认值开始。
/// </summary>
public sealed record UiPreferences
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public ThemePreference Theme { get; init; }
    public int ChartWindowSeconds { get; init; } = 60;
    public bool UseLogScale { get; init; }
    public bool IsChartExpanded { get; init; } = true;
    public bool IgnoreSelfIo { get; init; } = true;

    /// <summary>关闭窗口时不退出，而是留在通知区域继续监控。</summary>
    public bool KeepRunningInBackground { get; init; }

    /// <summary>用户主动显示或隐藏过的列（列名 → 是否显示）；未出现的列沿用默认设置。</summary>
    public IReadOnlyDictionary<string, bool>? Columns { get; init; }

    public WindowPlacement? Window { get; init; }

    public string Serialize() => JsonSerializer.Serialize(this, JsonOptions);

    /// <summary>解析已保存的偏好。内容缺失、损坏或来自不兼容的版本时返回默认值，绝不影响启动。</summary>
    public static UiPreferences Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new UiPreferences();
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<UiPreferences>(json, JsonOptions) ?? new UiPreferences();
            return parsed with
            {
                Theme = Enum.IsDefined(parsed.Theme) ? parsed.Theme : ThemePreference.System,
                ChartWindowSeconds = HistoryWindow.FromSeconds(parsed.ChartWindowSeconds).Seconds
            };
        }
        catch (JsonException)
        {
            return new UiPreferences();
        }
    }
}
