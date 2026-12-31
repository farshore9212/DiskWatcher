using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using DiskWatcher.App.Infrastructure;
using DiskWatcher.Presentation;

namespace DiskWatcher.App.Views;

/// <summary>操作反馈的浮层提示：自动消失，鼠标停留时保持显示，单击立即关闭。</summary>
public partial class ToastView : UserControl
{
    private readonly DispatcherTimer _hideTimer = new();
    private int _version;

    public ToastView()
    {
        InitializeComponent();
        _hideTimer.Tick += (_, _) => Hide();
        MouseEnter += (_, _) => _hideTimer.Stop();
        MouseLeave += (_, _) =>
        {
            if (Visibility == Visibility.Visible)
            {
                _hideTimer.Start();
            }
        };
        MouseLeftButtonUp += (_, _) => Hide();
    }

    public void Show(Notification notification)
    {
        _version++;
        MessageText.Text = notification.Message;
        var (glyph, brushKey, seconds) = notification.Kind switch
        {
            NotificationKind.Success => ("\uE73E", "SystemFillColorSuccessBrush", 2.5),
            NotificationKind.Error => ("\uE783", "SystemFillColorCriticalBrush", 7.0),
            _ => ("\uE946", "TextFillColorSecondaryBrush", 3.0)
        };
        Icon.Text = glyph;
        Icon.SetResourceReference(TextBlock.ForegroundProperty, brushKey);

        BeginAnimation(OpacityProperty, null);
        Visibility = Visibility.Visible;
        Motion.SlideIn(this, offsetY: 12);
        UIElementAutomationPeer.CreatePeerForElement(MessageText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);

        _hideTimer.Interval = TimeSpan.FromSeconds(seconds);
        _hideTimer.Stop();
        if (!IsMouseOver)
        {
            _hideTimer.Start();
        }
    }

    private void Hide()
    {
        _hideTimer.Stop();
        int version = _version;
        Motion.FadeOut(this, () =>
        {
            // 淡出期间可能又来了一条新提示
            if (version == _version)
            {
                Visibility = Visibility.Collapsed;
            }
        });
    }
}
