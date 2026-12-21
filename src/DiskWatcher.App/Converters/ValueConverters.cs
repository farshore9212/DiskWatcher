using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using DiskWatcher.Core.Diagnostics;
using DiskWatcher.Core.Formatting;
using DiskWatcher.Core.Models;

namespace DiskWatcher.App.Converters;

public sealed class BytesPerSecConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            double d => ByteRateFormatter.FormatBytesPerSec(d),
            long l => ByteRateFormatter.FormatBytesPerSec(l),
            _ => "0 B/s"
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class BytesSizeConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            long l => ByteRateFormatter.FormatBytes(l),
            double d => ByteRateFormatter.FormatBytes((long)d),
            _ => "0 B"
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class IopsConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is double d ? ByteRateFormatter.FormatIops(d) : "0";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class LatencyConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is double d ? ByteRateFormatter.FormatLatency(d) : "-";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class CategoryBadgeBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush AppBrush = Freeze(Color.FromRgb(0x00, 0x78, 0xD4));
    private static readonly SolidColorBrush ServiceBrush = Freeze(Color.FromRgb(0x7A, 0x3E, 0xC8));
    private static readonly SolidColorBrush SystemBrush = Freeze(Color.FromRgb(0x5F, 0x6B, 0x7A));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is ProcessCategory category
            ? category switch
            {
                ProcessCategory.WindowsService => ServiceBrush,
                ProcessCategory.SystemKernel => SystemBrush,
                _ => AppBrush
            }
            : AppBrush;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}

public sealed class OperationBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush ReadBrush = Freeze(Color.FromRgb(0x00, 0x78, 0xD4));
    private static readonly SolidColorBrush WriteBrush = Freeze(Color.FromRgb(0xD9, 0x6B, 0x16));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is IoOperation op && op == IoOperation.Write ? WriteBrush : ReadBrush;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}

public sealed class OperationLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is IoOperation op && op == IoOperation.Write ? "写入" : "读取";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class IoSourceLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is IoEventSource src && src == IoEventSource.LogicalFile ? "缓存/逻辑" : "物理盘";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class DiagnosticSeverityBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush InfoBrush = Freeze(Color.FromRgb(0x00, 0x78, 0xD4));
    private static readonly SolidColorBrush WarningBrush = Freeze(Color.FromRgb(0xCA, 0x50, 0x10));
    private static readonly SolidColorBrush ErrorBrush = Freeze(Color.FromRgb(0xC4, 0x2B, 0x1C));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is DiagnosticSeverity s
            ? s switch
            {
                DiagnosticSeverity.Error => ErrorBrush,
                DiagnosticSeverity.Warning => WarningBrush,
                _ => InfoBrush
            }
            : InfoBrush;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}

public sealed class DiagnosticSeverityLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is DiagnosticSeverity s
            ? s switch
            {
                DiagnosticSeverity.Error => "错误",
                DiagnosticSeverity.Warning => "警告",
                _ => "信息"
            }
            : "信息";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class LocalTimeConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is DateTimeOffset dto
            ? dto.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)
            : "-";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class BoolToOpacityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is bool b && b ? 1.0 : 0.62;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool invert = string.Equals(parameter as string, "Invert", StringComparison.OrdinalIgnoreCase);
        bool hasValue = value is string s ? !string.IsNullOrWhiteSpace(s) : value is not null;
        if (invert) hasValue = !hasValue;
        return hasValue ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool invert = string.Equals(parameter as string, "Invert", StringComparison.OrdinalIgnoreCase);
        bool flag = value is bool b && b;
        if (invert) flag = !flag;
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class EnumToIntConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Enum ? System.Convert.ToInt32(value, CultureInfo.InvariantCulture) : 0;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is int index && targetType.IsEnum)
        {
            return Enum.ToObject(targetType, index);
        }

        return Binding.DoNothing;
    }
}

public sealed class ValueEqualsConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        string.Equals(value?.ToString(), parameter?.ToString(), StringComparison.OrdinalIgnoreCase);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is bool isChecked && isChecked && parameter is not null)
        {
            if (targetType.IsEnum && Enum.TryParse(targetType, parameter.ToString(), ignoreCase: true, out var parsed))
            {
                return parsed;
            }

            if (targetType == typeof(int) && int.TryParse(parameter.ToString(), out int intVal))
            {
                return intVal;
            }
        }

        return Binding.DoNothing;
    }
}
