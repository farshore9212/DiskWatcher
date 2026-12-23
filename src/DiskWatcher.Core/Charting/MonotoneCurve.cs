namespace DiskWatcher.Core.Charting;

/// <summary>
/// 单调三次插值（Fritsch–Carlson）：曲线平滑、经过每个采样点，且相邻两点之间绝不越过它们的取值范围。
/// 普通样条在速率骤降时会画出并不存在的尖峰，甚至降到 0 以下，对监控曲线来说是错误的读数。
/// </summary>
public static class MonotoneCurve
{
    /// <summary>计算各点切线斜率。<paramref name="x"/> 必须严格递增，三个区间长度相同。</summary>
    public static void ComputeTangents(ReadOnlySpan<double> x, ReadOnlySpan<double> y, Span<double> tangents)
    {
        int count = x.Length;
        if (y.Length != count || tangents.Length != count)
        {
            throw new ArgumentException("坐标与切线的数量必须一致。");
        }

        if (count < 2)
        {
            tangents.Clear();
            return;
        }

        double previousSlope = (y[1] - y[0]) / (x[1] - x[0]);
        tangents[0] = previousSlope;
        for (int i = 1; i < count - 1; i++)
        {
            double slope = (y[i + 1] - y[i]) / (x[i + 1] - x[i]);

            // 局部极值处切线取水平；其余位置限制在两侧较小斜率的 3 倍以内，这是保证单调的充分条件
            tangents[i] = previousSlope * slope <= 0
                ? 0
                : Math.CopySign(
                    Math.Min(Math.Abs(previousSlope + slope) / 2, 3 * Math.Min(Math.Abs(previousSlope), Math.Abs(slope))),
                    slope);
            previousSlope = slope;
        }

        tangents[count - 1] = previousSlope;
    }

    /// <summary>
    /// 相邻两点之间的插值，<paramref name="t"/> 从 0 到 1。两个增量是切线斜率乘以两点的横向间距。
    /// </summary>
    public static double Interpolate(double t, double start, double end, double startDelta, double endDelta)
    {
        double t2 = t * t;
        double t3 = t2 * t;
        return (2 * t3 - 3 * t2 + 1) * start + (t3 - 2 * t2 + t) * startDelta + (3 * t2 - 2 * t3) * end + (t3 - t2) * endDelta;
    }
}
