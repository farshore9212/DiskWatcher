using System.Windows;
using DiskWatcher.App.Infrastructure;

namespace DiskWatcher.App.Views;

/// <summary>快捷键、常见术语与版本信息。</summary>
public partial class AboutDialog : Window
{
    private static readonly KeyValuePair<string, string>[] Shortcuts =
    [
        new("Ctrl+F", "搜索"),
        new("Enter", "查看所选程序的详情"),
        new("Ctrl+P", "暂停 / 开始监控"),
        new("Ctrl+C", "复制所选行的文件路径"),
        new("Ctrl+E", "导出当前列表"),
        new("Delete", "终止所选进程（需确认）"),
        new("F5", "重新扫描硬盘 / 刷新日志"),
        new("Esc", "清除搜索 / 收起文件明细"),
        new("F1", "打开本窗口"),
        new("Shift+F10", "打开所选行的菜单")
    ];

    public AboutDialog()
    {
        InitializeComponent();
        VersionText.Text = $"版本 {AppVersion.Current} · .NET {Environment.Version}";
        ShortcutList.ItemsSource = Shortcuts;
        Loaded += (_, _) => CloseButton.Focus();
    }
}
