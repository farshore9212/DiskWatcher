using DiskWatcher.Core.Charting;
using DiskWatcher.Core.Formatting;
using DiskWatcher.Core.Models;
using Xunit;

namespace DiskWatcher.Core.Tests;

public class ChartingAndPathTests
{
    [Theory]
    [InlineData(new double[] { 0, 0, 100, 0, 0 })] // 孤立尖峰：普通样条会在两侧画出负速率
    [InlineData(new double[] { 5, 90, 95, 20, 21, 0, 60 })]
    [InlineData(new double[] { 10, 10, 10 })]
    public void Curve_NeverLeavesTheRangeOfNeighbouringSamples(double[] y)
    {
        double[] x = [.. Enumerable.Range(0, y.Length).Select(i => i * 1.5)];
        var tangents = new double[y.Length];
        MonotoneCurve.ComputeTangents(x, y, tangents);

        for (int i = 0; i < y.Length - 1; i++)
        {
            double width = x[i + 1] - x[i];
            for (double t = 0; t <= 1; t += 0.02)
            {
                double value = MonotoneCurve.Interpolate(t, y[i], y[i + 1], tangents[i] * width, tangents[i + 1] * width);
                Assert.InRange(value, Math.Min(y[i], y[i + 1]) - 1e-9, Math.Max(y[i], y[i + 1]) + 1e-9);
            }
        }
    }

    [Fact]
    public void Curve_HandlesTooFewPoints_AndRejectsMismatchedLengths()
    {
        double[] single = [7];
        MonotoneCurve.ComputeTangents([1], [5], single);
        Assert.Equal(0, single[0]);

        double[] pair = new double[2];
        MonotoneCurve.ComputeTangents([0, 2], [0, 10], pair);
        Assert.Equal([5, 5], pair);

        Assert.Throws<ArgumentException>(() => MonotoneCurve.ComputeTangents([0, 1], [0], new double[2]));
    }

    [Theory]
    [InlineData(0, "64 KB/s")]
    [InlineData(double.NaN, "64 KB/s")]
    [InlineData(1.5 * 1024 * 1024, "2 MB/s")]
    [InlineData(30.0 * 1024 * 1024, "50 MB/s")]
    [InlineData(600.0 * 1024 * 1024, "1 GB/s")]
    public void AxisCeiling_IsRoundAndLeavesHeadroom(double maxObserved, string expected)
    {
        double ceiling = RateAxis.GetCeiling(maxObserved);

        Assert.Equal(expected, ByteRateFormatter.FormatAxisRate(ceiling));
        Assert.False(ceiling < maxObserved);
    }

    [Fact]
    public void AxisTicks_AreAscendingAndStayWithinTheAxis()
    {
        const double ceiling = 2.0 * 1024 * 1024 * 1024;

        Assert.Equal([0, ceiling / 2, ceiling], RateAxis.GetTicks(ceiling, logScale: false));

        var ticks = RateAxis.GetTicks(ceiling, logScale: true);
        Assert.Equal(["0 B/s", "1 KB/s", "1 MB/s", "2 GB/s"], ticks.Select(ByteRateFormatter.FormatAxisRate));
        Assert.Equal(ticks.Order(), ticks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AxisPosition_MapsZeroToBottomAndCeilingToTop(bool logScale)
    {
        Assert.Equal(0, RateAxis.GetPosition(0, 1024, logScale));
        Assert.Equal(0, RateAxis.GetPosition(-5, 1024, logScale));
        Assert.Equal(0, RateAxis.GetPosition(5, 0, logScale));
        Assert.Equal(1, RateAxis.GetPosition(1024, 1024, logScale), 6);
    }

    [Theory]
    [InlineData(@"C:\Users\me\a.txt", "a.txt", @"C:\Users\me")]
    [InlineData(@"\Device\HarddiskVolume3\", @"\Device\HarddiskVolume3\", "")]
    [InlineData(@"<物理磁盘 0 \ 未知文件>", @"<物理磁盘 0 \ 未知文件>", "")]
    [InlineData("pagefile.sys", "pagefile.sys", "")]
    [InlineData("", "", "")]
    [InlineData(null, "", "")]
    public void Path_IsSplitIntoNameAndDirectory(string? path, string name, string directory)
    {
        Assert.Equal(name, PathDisplay.GetName(path));
        Assert.Equal(directory, PathDisplay.GetDirectory(path));
    }

    [Theory]
    [InlineData("", @"\Device\HarddiskVolume1", "无盘符 (HarddiskVolume1)")]
    [InlineData("恢复", @"\Device\HarddiskVolume1", "无盘符 (恢复)")]
    public void VolumeWithoutDriveLetter_HasReadableTitle(string label, string devicePath, string expected)
    {
        var volume = new VolumeInfo { DriveLetter = "", VolumeLabel = label, NtDevicePath = devicePath };

        Assert.Equal(expected, volume.DisplayTitle);
    }

    [Theory]
    [InlineData(@"C:\Windows\notepad.exe", true)]
    [InlineData(@"D:\dir\file with spaces.txt", true)]
    [InlineData(@"\\fileserver\share\report.csv", false)]
    [InlineData(@"\\.\pipe\malicious", false)]
    [InlineData(@"\\?\Volume{11111111-2222-3333-4444-555555555555}\file.txt", false)]
    [InlineData(@"\Device\HarddiskVolume3\Windows\notepad.exe", false)]
    [InlineData(@"\??\C:\Windows\notepad.exe", false)]
    [InlineData(@"C:\data\file.txt:Zone.Identifier", false)]
    [InlineData(@"D:\<原始扇区 / 文件系统元数据>", false)]
    [InlineData("C:\\foo\" /c calc.exe", false)]
    [InlineData("C:\\foo\nbar.txt", false)]
    [InlineData("C:\\foo\0bar.txt", false)]
    [InlineData("C:relative.txt", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsNavigableFileSystemPath_AllowsOnlySafeLocalDrivePaths(string? path, bool expected) =>
        Assert.Equal(expected, PathDisplay.IsNavigableFileSystemPath(path));
}
