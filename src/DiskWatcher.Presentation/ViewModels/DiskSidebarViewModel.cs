using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DiskWatcher.Core.Formatting;
using DiskWatcher.Core.Models;

namespace DiskWatcher.Presentation.ViewModels;

/// <summary>
/// 左侧物理硬盘与逻辑卷导航栏子 ViewModel：负责构建树形列表、保持选中目标不误重置以及更新各盘实时吞吐徽章。
/// </summary>
public sealed partial class DiskSidebarViewModel : ObservableObject
{
    public ObservableCollection<TargetNavItemViewModel> Targets { get; } = [];

    [ObservableProperty]
    private TargetNavItemViewModel? _selectedItem;

    [ObservableProperty]
    private bool _isRefreshing;

    public event Action<MonitorTarget>? TargetSelected;

    private bool _suppressSelectionCallback;

    partial void OnSelectedItemChanged(TargetNavItemViewModel? value)
    {
        if (!_suppressSelectionCallback && value is not null)
        {
            TargetSelected?.Invoke(value.Target);
        }
    }

    public MonitorTarget ApplyDisks(IReadOnlyList<DiskInfo> disks)
    {
        var previousTarget = SelectedItem?.Target;

        _suppressSelectionCallback = true;
        try
        {
            Targets.Clear();

            Targets.Add(new TargetNavItemViewModel
            {
                Target = MonitorTarget.All(),
                Title = "全部硬盘",
                Subtitle = $"共 {disks.Count} 块",
                IsVolumeChild = false
            });

            foreach (var disk in disks)
            {
                var diskTarget = MonitorTarget.ForPhysicalDisk(disk);
                string diskSubtitle = $"{disk.BusType} · {ByteRateFormatter.FormatBytes(disk.SizeBytes)}";
                Targets.Add(new TargetNavItemViewModel
                {
                    Target = diskTarget,
                    Title = string.IsNullOrWhiteSpace(disk.Model) ? disk.DisplayTitle : disk.Model,
                    Description = $"{disk.DisplayTitle} · {disk.DriveSummary}",
                    Subtitle = diskSubtitle,
                    IsRemovable = disk.BusType.Contains("USB", StringComparison.OrdinalIgnoreCase),
                    IsVolumeChild = false
                });

                foreach (var vol in disk.Volumes)
                {
                    var volTarget = MonitorTarget.ForVolume(vol);
                    string fs = string.IsNullOrWhiteSpace(vol.FileSystem) ? "未知文件系统" : vol.FileSystem;
                    string volSub = vol switch
                    {
                        { TotalSizeBytes: <= 0 } => fs,
                        { MountPaths.Count: > 0 } => $"可用 {ByteRateFormatter.FormatBytes(vol.FreeSpaceBytes)}",
                        _ => $"共 {ByteRateFormatter.FormatBytes(vol.TotalSizeBytes)}"
                    };

                    Targets.Add(new TargetNavItemViewModel
                    {
                        Target = volTarget,
                        Title = vol.DisplayTitle,
                        Subtitle = volSub,
                        Description = $"{fs} · 共 {ByteRateFormatter.FormatBytes(vol.TotalSizeBytes)} · {vol.NtDevicePath}",
                        IsVolumeChild = true
                    });
                }
            }

            TargetNavItemViewModel? restore = previousTarget is not null
                ? Targets.FirstOrDefault(n => n.Target.IsSameTargetAs(previousTarget))
                : null;

            SelectedItem = restore ?? Targets.FirstOrDefault();
        }
        finally
        {
            _suppressSelectionCallback = false;
        }

        var current = SelectedItem?.Target ?? MonitorTarget.All();
        TargetSelected?.Invoke(current);
        return current;
    }

    public void UpdateBadges(MetricsSnapshot snapshot)
    {
        double allRead = 0;
        double allWrite = 0;
        foreach (var badge in snapshot.DiskBadges.Values)
        {
            allRead += badge.ReadBytesPerSec;
            allWrite += badge.WriteBytesPerSec;
        }

        foreach (var nav in Targets)
        {
            switch (nav.Target.Kind)
            {
                case MonitorTargetKind.AllDisks:
                    nav.UpdateTraffic(allRead, allWrite);
                    break;
                case MonitorTargetKind.PhysicalDisk when nav.Target.DiskNumber.HasValue:
                    if (snapshot.DiskBadges.TryGetValue(nav.Target.DiskNumber.Value, out var dBadge))
                        nav.UpdateTraffic(dBadge.ReadBytesPerSec, dBadge.WriteBytesPerSec);
                    else
                        nav.UpdateTraffic(0, 0);
                    break;
                case MonitorTargetKind.Volume when nav.Target.VolumeKey is { } volumeKey:
                    if (snapshot.VolumeBadges.TryGetValue(volumeKey, out var vBadge))
                        nav.UpdateTraffic(vBadge.ReadBytesPerSec, vBadge.WriteBytesPerSec);
                    else
                        nav.UpdateTraffic(0, 0);
                    break;
                default:
                    nav.UpdateTraffic(0, 0);
                    break;
            }
        }
    }
}
