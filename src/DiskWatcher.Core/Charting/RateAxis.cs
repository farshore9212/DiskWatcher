namespace DiskWatcher.Core.Charting;

/// <summary>速率纵轴的量程与刻度，只取整齐好读的数值。</summary>
public static class RateAxis
{
    private const double MinCeiling = 64 * 1024;
    private static readonly double[] NiceSteps = [1, 2, 5, 10, 20, 50, 100, 200, 500, 1024];

    /// <summary>能容纳 <paramref name="maxObserved"/> 并留出少许余量的整齐上限。</summary>
    public static double GetCeiling(double maxObserved)
    {
        if (!(maxObserved > MinCeiling))
        {
            return MinCeiling;
        }

        double target = maxObserved * 1.1;
        double unit = Math.Pow(1024.0, Math.Floor(Math.Log(target, 1024.0)));
        double normalized = target / unit;
        foreach (double step in NiceSteps)
        {
            if (normalized <= step)
            {
                return step * unit;
            }
        }

        return 1024 * unit;
    }

    /// <summary>数值在轴上的位置：0 为底部，1 为上限；超出上限时大于 1。</summary>
    public static double GetPosition(double value, double ceiling, bool logScale)
    {
        if (!(value > 0) || !(ceiling > 0))
        {
            return 0;
        }

        return logScale ? Math.Log(value + 1.0) / Math.Log(ceiling + 1.0) : value / ceiling;
    }

    /// <summary>需要标注的刻度：线性轴为 0、一半、上限；对数轴为 0、各数量级（KB、MB、GB）和上限。</summary>
    public static IReadOnlyList<double> GetTicks(double ceiling, bool logScale)
    {
        if (!logScale)
        {
            return [0, ceiling / 2, ceiling];
        }

        var ticks = new List<double> { 0 };
        for (double value = 1024; GetPosition(value, ceiling, logScale: true) < 0.88; value *= 1024)
        {
            ticks.Add(value);
        }

        ticks.Add(ceiling);
        return ticks;
    }
}
