using CommunityToolkit.Mvvm.ComponentModel;
using DiskWatcher.Core.Formatting;
using DiskWatcher.Core.Models;

namespace DiskWatcher.Presentation.ViewModels;

/// <summary>
/// 左侧硬盘/逻辑卷导航项（支持实时吞吐徽章原地刷新）。
/// </summary>
public sealed partial class TargetNavItemViewModel : ObservableObject
{
    public required MonitorTarget Target { get; init; }
    public required string Title { get; init; }
    public required string Subtitle { get; init; }

    /// <summary>鼠标悬停时显示的技术细节（磁盘编号、文件系统、设备路径等）。</summary>
    public string? Description { get; init; }
    public bool IsRemovable { get; init; }
    public bool IsVolumeChild { get; init; }

    [ObservableProperty]
    private double _liveTotalBytesPerSec;

    [ObservableProperty]
    private string _liveRateLabel = string.Empty;

    [ObservableProperty]
    private bool _hasLiveTraffic;

    public void UpdateTraffic(double readBps, double writeBps)
    {
        double total = readBps + writeBps;
        LiveTotalBytesPerSec = total;
        HasLiveTraffic = total >= 1;
        LiveRateLabel = HasLiveTraffic ? ByteRateFormatter.FormatBytesPerSec(total) : string.Empty;
    }
}
