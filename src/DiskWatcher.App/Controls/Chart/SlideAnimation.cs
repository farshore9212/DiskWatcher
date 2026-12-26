using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace DiskWatcher.App.Controls.Chart;

/// <summary>新采样到达时曲线左移一格的动画。</summary>
internal static class SlideAnimation
{
    private const int Milliseconds = 400;
    private const int FrameRate = 30;

    /// <summary>
    /// 把“进度 → 数值”的函数转成关键帧。进度按三次缓出推进；曲线平移与端点圆点用同一组时刻，圆点因此始终贴在曲线上。
    /// </summary>
    public static DoubleAnimationUsingKeyFrames Create<TState>(Func<double, TState, double> getValue, TState state)
    {
        const int steps = 10;
        var animation = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(Milliseconds) };
        for (int i = 0; i <= steps; i++)
        {
            double progress = (double)i / steps;
            double time = 1 - Math.Cbrt(1 - progress);
            animation.KeyFrames.Add(new LinearDoubleKeyFrame(getValue(progress, state), KeyTime.FromPercent(time)));
        }

        Timeline.SetDesiredFrameRate(animation, FrameRate);
        return animation;
    }

    public static void Apply(TranslateTransform target, DependencyProperty property, DoubleAnimationUsingKeyFrames? animation, double value)
    {
        // 动画从下一帧才开始生效，先把基准值设为起点，避免终点画面闪现一帧
        target.SetValue(property, animation is null ? value : animation.KeyFrames[0].Value);
        target.BeginAnimation(property, animation);
    }
}
