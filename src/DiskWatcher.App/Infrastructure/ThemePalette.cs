using System.Windows;
using System.Windows.Media;
using DiskWatcher.Presentation;

namespace DiskWatcher.App.Infrastructure;

/// <summary>
/// 应用主题，并维护随主题变化的颜色：
/// 读/写两种数据色由 Fluent 主题之外另行提供，浅色与深色各选一组，都已校验过与卡片底色的对比度以及色觉障碍下的区分度；
/// 浅色主题的次要文字色则需要覆盖，原因见 <see cref="UpdateTextColors"/>。
/// </summary>
internal static class ThemePalette
{
    /// <summary>监听该属性即可得知界面实际生效的主题，包括“跟随系统”时 Windows 自行切换的情况。</summary>
    private static readonly DependencyProperty BackgroundProbeProperty = DependencyProperty.RegisterAttached(
        "BackgroundProbe",
        typeof(Brush),
        typeof(ThemePalette),
        new PropertyMetadata(null, static (_, e) => UpdateColors(e.NewValue as SolidColorBrush)));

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

    private static void UpdateColors(SolidColorBrush? background)
    {
        if (background is null)
        {
            return;
        }

        var color = background.Color;
        bool isDark = 0.299 * color.R + 0.587 * color.G + 0.114 * color.B < 128;
        SetBrush("ReadBrush", isDark ? 0x338CED : 0x257DE0);
        SetBrush("WriteBrush", isDark ? 0xE76624 : 0xE8641E);
        if (SystemParameters.HighContrast)
        {
            SetBrush("ChartSurfaceBrush", color);
        }
        else
        {
            SetBrush("ChartSurfaceBrush", isDark ? 0x2B2B2B : 0xFDFDFD);
        }

        UpdateTextColors(useOpaque: !isDark && !SystemParameters.HighContrast);
    }

    /// <summary>
    /// Fluent 浅色主题的次要文字是半透明的黑色，WPF 画出的小字比标称颜色淡得多，对比度只有约 3:1。
    /// 因此浅色下改用不透明的颜色，使对比度不低于 4.5:1；深色与高对比度主题没有这个问题，仍用主题自带的颜色。
    /// </summary>
    private static void UpdateTextColors(bool useOpaque)
    {
        if (useOpaque)
        {
            SetBrush("TextFillColorSecondaryBrush", 0x5D5D5D);
            SetBrush("TextFillColorTertiaryBrush", 0x6B6B6B);
        }
        else
        {
            Application.Current.Resources.Remove("TextFillColorSecondaryBrush");
            Application.Current.Resources.Remove("TextFillColorTertiaryBrush");
        }
    }

    private static void SetBrush(string key, int rgb) =>
        SetBrush(key, Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));

    private static void SetBrush(string key, Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        Application.Current.Resources[key] = brush;
    }
}
