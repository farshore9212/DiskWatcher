using CommunityToolkit.Mvvm.ComponentModel;
using DiskWatcher.Core.Formatting;
using DiskWatcher.Core.Models;

namespace DiskWatcher.Presentation.ViewModels;

/// <summary>
/// 左侧硬盘/逻辑卷导航项（支持实时吞吐徽章原地刷新）。
/// </summary>
public sealed partial class TargetNavItemViewModel : ObservableObject
{
    private string _awakeSubtitle = string.Empty;
    private bool _isSleeping;

    public required MonitorTarget Target { get; init; }
    public required string Title { get; init; }

    public required string Subtitle
    {
        get => _isSleeping ? $"休眠中 · {_awakeSubtitle}" : _awakeSubtitle;
        init => _awakeSubtitle = value;
    }

    /// <summary>鼠标悬停时显示的技术细节（磁盘编号、文件系统、设备路径等）。</summary>
    public string? Description { get; init; }
    public bool IsRemovable { get; init; }
    public bool IsVirtual { get; init; }
    public bool IsVolumeChild { get; init; }

    public bool IsSleeping
    {
        get => _isSleeping;
        set
        {
            if (SetProperty(ref _isSleeping, value))
            {
                OnPropertyChanged(nameof(Subtitle));
            }
        }
    }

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

        // 休眠盘一旦出现实时读写流量即已唤醒，自动清除“休眠中”前缀避免自相矛盾
        if (HasLiveTraffic && IsSleeping)
        {
            IsSleeping = false;
        }
    }
}
