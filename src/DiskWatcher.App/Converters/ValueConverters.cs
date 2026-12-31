using System.Globalization;
using System.Windows;
using System.Windows.Data;
using DiskWatcher.Core.Diagnostics;
using DiskWatcher.Core.Formatting;
using DiskWatcher.Core.Models;

namespace DiskWatcher.App.Converters;

/// <summary>只用于显示、不支持反向转换的转换器基类。</summary>
public abstract class DisplayConverter : IValueConverter
{
    public abstract object Convert(object? value, Type targetType, object? parameter, CultureInfo culture);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class BytesPerSecConverter : DisplayConverter
{
    /// <summary>数值为 0 时的替代文字；未设置则照常显示“0 B/s”。</summary>
    public string? ZeroText { get; set; }

    public override object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        double rate = value is double d ? d : 0;
        return rate <= 0 && ZeroText is not null ? ZeroText : ByteRateFormatter.FormatBytesPerSec(rate);
    }
}

public sealed class BytesSizeConverter : DisplayConverter
{
    public string? ZeroText { get; set; }

    public override object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        long bytes = value is long l ? l : 0;
        return bytes <= 0 && ZeroText is not null ? ZeroText : ByteRateFormatter.FormatBytes(bytes);
    }
}

public sealed class IopsConverter : DisplayConverter
{
    public string? ZeroText { get; set; }

    public override object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        double iops = value is double d ? d : 0;
        return iops <= 0 && ZeroText is not null ? ZeroText : ByteRateFormatter.FormatIops(iops);
    }
}

public sealed class CountConverter : DisplayConverter
{
    public override object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is long and > 0 ? ((long)value).ToString("N0", culture) : "–";
}

public sealed class LatencyConverter : DisplayConverter
{
    public override object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is double and > 0 ? ByteRateFormatter.FormatLatency((double)value) : "–";
}

public sealed class LocalTimeConverter : DisplayConverter
{
    public override object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is DateTimeOffset time
            ? time.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)
            : "–";
}

public sealed class PathPartConverter : DisplayConverter
{
    public bool UseDirectory { get; set; }

    public override object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        UseDirectory ? PathDisplay.GetDirectory(value as string) : PathDisplay.GetName(value as string);
}

public sealed class OperationLabelConverter : DisplayConverter
{
    public override object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is IoOperation.Write ? "写入" : "读取";
}

public sealed class IoSourceLabelConverter : DisplayConverter
{
    public override object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is IoEventSource.LogicalFile ? "文件" : "硬盘";
}

public sealed class DiagnosticSeverityLabelConverter : DisplayConverter
{
    public override object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            DiagnosticSeverity.Error => "错误",
            DiagnosticSeverity.Warning => "警告",
            _ => "信息"
        };
}

/// <summary>值“存在”（true、非空字符串、非 null）时可见；IsInverted 则相反。</summary>
public sealed class VisibilityConverter : DisplayConverter
{
    public bool IsInverted { get; set; }

    public override object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool isPresent = value switch
        {
            bool flag => flag,
            string text => !string.IsNullOrWhiteSpace(text),
            _ => value is not null
        };
        return isPresent != IsInverted ? Visibility.Visible : Visibility.Collapsed;
    }
}

public sealed class HasValueConverter : DisplayConverter
{
    public override object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        !string.IsNullOrWhiteSpace(value as string);
}

public sealed class IsNotNullConverter : DisplayConverter
{
    public override object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is not null;
}

/// <summary>未知负 PID（如 -1）显示为 “–”，避免与 System Idle (PID 0) 混淆。</summary>
public sealed class PidDisplayConverter : DisplayConverter
{
    public override object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is int pid and >= 0 ? pid.ToString(CultureInfo.InvariantCulture) : "–";
}

/// <summary>判断是否为可在资源管理器中定位的本地文件系统路径，与后端安全校验共用单一规则。</summary>
public sealed class HasRealFilePathConverter : DisplayConverter
{
    public override object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        PathDisplay.IsNavigableFileSystemPath(value as string);
}

/// <summary>单选项与枚举/整数属性的双向绑定：值等于 ConverterParameter 时为选中。</summary>
public sealed class ValueEqualsConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool isEqual = string.Equals(value?.ToString(), parameter?.ToString(), StringComparison.OrdinalIgnoreCase);
        return targetType == typeof(Visibility) ? isEqual ? Visibility.Visible : Visibility.Collapsed : isEqual;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not true || parameter?.ToString() is not { } text)
        {
            return Binding.DoNothing;
        }

        if (targetType.IsEnum && Enum.TryParse(targetType, text, ignoreCase: true, out var parsed))
        {
            return parsed;
        }

        return targetType == typeof(int) && int.TryParse(text, CultureInfo.InvariantCulture, out int number) ? number : Binding.DoNothing;
    }
}
