using System.Windows.Media;
using DiskWatcher.Core.Charting;

namespace DiskWatcher.App.Controls.Chart;

/// <summary>曲线的最后一小段：末端位置，以及从倒数第二个采样到最新采样的走势。</summary>
internal readonly record struct CurveEnd(double X, double PreviousY, double Y, double StartDelta, double EndDelta, double Width)
{
    public static CurveEnd None { get; } = new(double.NaN, 0, 0, 0, 0, 0);

    public double GetY(double progress) => MonotoneCurve.Interpolate(progress, PreviousY, Y, StartDelta, EndDelta);
}

/// <summary>标出最新采样的圆点。横向固定在曲线末端，纵向随曲线移动。</summary>
internal sealed class HeadMarker : DrawingVisual
{
    private readonly TranslateTransform _position = new();

    public HeadMarker() => Transform = _position;

    public void Update(CurveEnd end, Brush brush, Brush surface, bool animate)
    {
        using (var dc = RenderOpen())
        {
            if (double.IsNaN(end.X))
            {
                return;
            }

            dc.DrawEllipse(surface, null, default, 5, 5);
            dc.DrawEllipse(brush, null, default, 3, 3);
        }

        _position.X = end.X;
        SlideAnimation.Apply(_position, TranslateTransform.YProperty, animate ? SlideAnimation.Create(static (p, e) => e.GetY(p), end) : null, end.Y);
    }
}
