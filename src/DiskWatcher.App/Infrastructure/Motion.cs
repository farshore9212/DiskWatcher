using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace DiskWatcher.App.Infrastructure;

/// <summary>
/// 界面位移类动画。统一短促、缓出，并遵循 Windows“动画效果”设置：用户关闭后直接呈现最终状态。
/// </summary>
internal static class Motion
{
    private static readonly IEasingFunction EaseOut = CreateEaseOut();

    public static bool IsEnabled => SystemParameters.ClientAreaAnimation;

    /// <summary>
    /// 是否适合播放每秒都会重复的动画。没有硬件加速时（虚拟机、远程桌面）每一帧都由 CPU 光栅化，
    /// 监控工具不应为此持续占用处理器；由用户操作触发的短暂动画不受此限制。
    /// </summary>
    public static bool IsContinuousEnabled => IsEnabled && RenderCapability.Tier >> 16 > 0;

    /// <summary>淡入，同时从 <paramref name="offsetY"/> 处滑动到原位。</summary>
    public static void SlideIn(UIElement element, double offsetY, int milliseconds = 180)
    {
        if (!IsEnabled)
        {
            return;
        }

        var transform = new TranslateTransform();
        element.RenderTransform = transform;
        transform.BeginAnimation(TranslateTransform.YProperty, CreateAnimation(offsetY, 0, milliseconds));
        element.BeginAnimation(UIElement.OpacityProperty, CreateAnimation(0, 1, milliseconds));
    }

    public static void FadeOut(UIElement element, Action completed, int milliseconds = 160)
    {
        if (!IsEnabled)
        {
            completed();
            return;
        }

        var animation = CreateAnimation(element.Opacity, 0, milliseconds);
        animation.Completed += (_, _) => completed();
        element.BeginAnimation(UIElement.OpacityProperty, animation);
    }

    public static DoubleAnimation CreateAnimation(double from, double to, int milliseconds) =>
        new(from, to, TimeSpan.FromMilliseconds(milliseconds)) { EasingFunction = EaseOut };

    private static CubicEase CreateEaseOut()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }
}
