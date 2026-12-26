using System.Globalization;
using System.Windows;
using System.Windows.Media;
using DiskWatcher.Core.Charting;

namespace DiskWatcher.App.Controls.Chart;

/// <summary>按当前显示缩放与主题颜色排版图表文字。</summary>
internal sealed class ChartText(double pixelsPerDip, Brush primary, Brush secondary)
{
    private const int MaxCachedLabels = 64;

    private static readonly FontFamily Font = new("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI");
    private static readonly Typeface Regular = new(Font, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface Strong = new(Font, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    private readonly Dictionary<string, FormattedText> _labels = [];

    public double PixelsPerDip { get; } = pixelsPerDip;

    /// <summary>坐标轴刻度等每秒都会重复绘制的文字，排版结果会被缓存。</summary>
    public FormattedText GetLabel(string text)
    {
        if (_labels.TryGetValue(text, out var label))
        {
            return label;
        }

        if (_labels.Count >= MaxCachedLabels)
        {
            _labels.Clear();
        }

        return _labels[text] = CreateCaption(text);
    }

    public FormattedText CreateCaption(string text) => Create(text, Regular, 11, secondary);

    public FormattedText CreateValue(string text) => Create(text, Strong, 12, primary);

    /// <summary>长时间范围内的采样是一段时间的平均值，精确到分钟即可；不是今天的则带上日期。</summary>
    public static string FormatTime(DateTimeOffset timestamp, HistoryWindow window)
    {
        var local = timestamp.ToLocalTime();
        string format = window.Seconds < HistoryWindow.Day.Seconds ? "HH:mm:ss" : local.Date == DateTime.Today ? "HH:mm" : "M 月 d 日 HH:mm";
        return local.ToString(format, CultureInfo.InvariantCulture);
    }

    private FormattedText Create(string text, Typeface typeface, double size, Brush brush) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface, size, brush, PixelsPerDip);
}
