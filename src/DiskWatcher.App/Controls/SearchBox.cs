using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace DiskWatcher.App.Controls;

/// <summary>带占位提示与清除按钮的搜索框；按 Esc 清空，按 Enter 或 ↓ 前往结果列表。</summary>
[TemplatePart(Name = "PART_Clear", Type = typeof(ButtonBase))]
public sealed class SearchBox : TextBox
{
    public static readonly DependencyProperty PlaceholderProperty = DependencyProperty.Register(
        nameof(Placeholder), typeof(string), typeof(SearchBox), new PropertyMetadata(string.Empty));

    /// <summary>用户输入完毕，准备查看结果。</summary>
    public event RoutedEventHandler? Submitted;

    public string Placeholder
    {
        get => (string)GetValue(PlaceholderProperty);
        set => SetValue(PlaceholderProperty, value);
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_Clear") is ButtonBase clear)
        {
            clear.Click += (_, _) =>
            {
                Clear();
                Focus();
            };
        }
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && Text.Length > 0)
        {
            Clear();
            e.Handled = true;
        }
        else if (e.Key is Key.Enter or Key.Down)
        {
            Submitted?.Invoke(this, new RoutedEventArgs());
            e.Handled = true;
        }

        base.OnPreviewKeyDown(e);
    }
}
