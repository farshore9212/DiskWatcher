using System.Windows;
using System.Windows.Media;
using DiskWatcher.Presentation;

namespace DiskWatcher.App.Infrastructure;

/// <summary>
/// 应用主题并维护读/写两种数据色。Fluent 主题不提供数据色，因此浅色与深色各选一组，
/// 两组都已校验过与卡片底色的对比度以及色觉障碍下的区分度。
/// </summary>
internal static class ThemePalette
{
    /// <summary>监听该属性即可得知界面实际生效的主题，包括“跟随系统”时 Windows 自行切换的情况。</summary>
    private static readonly DependencyProperty BackgroundProbeProperty = DependencyProperty.RegisterAttached(
        "BackgroundProbe",
        typeof(Brush),
        typeof(ThemePalette),
        new PropertyMetadata(null, static (_, e) => UpdateDataColors(e.NewValue as SolidColorBrush)));

    public static void Track(Window window) =>
        window.SetResourceReference(BackgroundProbeProperty, "ApplicationBackgroundBrush");

    public static void Apply(ThemePreference mode)
    {
#pragma warning disable WPF0001
        Application.Current.ThemeMode = mode switch
        {
            ThemePreference.Light => ThemeMode.Light,
            ThemePreference.Dark => ThemeMode.Dark,
            _ => ThemeMode.System
        };
#pragma warning restore WPF0001
    }

    private static void UpdateDataColors(SolidColorBrush? background)
    {
        if (background is null)
        {
            return;
        }

        var color = background.Color;
        bool isDark = 0.299 * color.R + 0.587 * color.G + 0.114 * color.B < 128;
        SetBrush("ReadBrush", isDark ? 0x338CED : 0x257DE0);
        SetBrush("WriteBrush", isDark ? 0xE76624 : 0xE8641E);
        SetBrush("ChartSurfaceBrush", isDark ? 0x2B2B2B : 0xFDFDFD);
    }

    private static void SetBrush(string key, int rgb)
    {
        var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        brush.Freeze();
        Application.Current.Resources[key] = brush;
    }
}
