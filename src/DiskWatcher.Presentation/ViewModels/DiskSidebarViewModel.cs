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

    /// <summary>用最新的拓扑重建列表并恢复原来的选中项；原目标已拔出时改选“全部硬盘”。</summary>
    public MonitorTarget ApplyDisks(IReadOnlyList<DiskInfo> disks)
    {
        var previousTarget = SelectedItem?.Target;

        _suppressSelectionCallback = true;
        try
        {
            Targets.Clear();
            int physicalDiskCount = disks.Count(static d => !d.IsVirtualGroup);
            Targets.Add(new TargetNavItemViewModel { Target = MonitorTarget.All(), Title = "全部硬盘", Subtitle = $"共 {physicalDiskCount} 块" });
            foreach (var disk in disks)
            {
                Targets.Add(CreateDiskItem(disk));
                foreach (var volume in disk.Volumes)
                {
                    Targets.Add(CreateVolumeItem(volume, disk.IsSleeping));
                }
            }

            SelectedItem = Targets.FirstOrDefault(item => previousTarget is not null && item.Target.IsSameTargetAs(previousTarget)) ?? Targets[0];
        }
        finally
        {
            _suppressSelectionCallback = false;
        }

        // 目标没变也要通知：卷的区段可能已经不同
        TargetSelected?.Invoke(SelectedItem.Target);
        return SelectedItem.Target;
    }

    private static TargetNavItemViewModel CreateDiskItem(DiskInfo disk)
    {
        string busLabel = disk.IsVirtualGroup ? "虚拟磁盘" : disk.BusType;
        string baseSubtitle = disk.SizeBytes > 0
            ? $"{busLabel} · {ByteRateFormatter.FormatBytes(disk.SizeBytes)}"
            : busLabel;
        string description = disk.IsSleeping
            ? $"{disk.DisplayTitle} · {disk.DriveSummary} · 休眠中"
            : $"{disk.DisplayTitle} · {disk.DriveSummary}";

        return new TargetNavItemViewModel
        {
            Target = MonitorTarget.ForPhysicalDisk(disk),
            Title = string.IsNullOrWhiteSpace(disk.Model) ? disk.DisplayTitle : disk.Model,
            Description = description,
            Subtitle = baseSubtitle,
            IsRemovable = disk.BusType.Contains("USB", StringComparison.OrdinalIgnoreCase),
            IsVirtual = disk.IsVirtualGroup,
            IsSleeping = disk.IsSleeping
        };
    }

    private static TargetNavItemViewModel CreateVolumeItem(VolumeInfo volume, bool diskIsSleeping)
    {
        string totalSize = ByteRateFormatter.FormatBytes(volume.TotalSizeBytes);
        bool hasFileSystem = !string.IsNullOrWhiteSpace(volume.FileSystem);
        string fileSystem = hasFileSystem ? volume.FileSystem : "未知文件系统";

        string subtitle;
        if (diskIsSleeping || !volume.IsSpaceKnown)
        {
            subtitle = volume.TotalSizeBytes > 0 ? $"共 {totalSize}" : "休眠中";
        }
        else if (volume.TotalSizeBytes <= 0)
        {
            subtitle = fileSystem;
        }
        else if (volume.MountPaths.Count > 0)
        {
            subtitle = $"可用 {ByteRateFormatter.FormatBytes(volume.FreeSpaceBytes)}";
        }
        else
        {
            subtitle = $"共 {totalSize}";
        }

        string description = diskIsSleeping && !hasFileSystem
            ? $"休眠中 · 共 {totalSize} · {volume.NtDevicePath}"
            : $"{fileSystem} · 共 {totalSize} · {volume.NtDevicePath}";

        return new TargetNavItemViewModel
        {
            Target = MonitorTarget.ForVolume(volume),
            Title = volume.DisplayTitle,
            Subtitle = subtitle,
            Description = description,
            IsVolumeChild = true
        };
    }

    public void UpdateBadges(MetricsSnapshot snapshot)
    {
        var all = snapshot.AllDisksBadge;
        foreach (var item in Targets)
        {
            // 没有记录说明从监控开始到现在一直空闲，取默认值 0
            var badge = item.Target switch
            {
                { Kind: MonitorTargetKind.AllDisks } => all,
                { Kind: MonitorTargetKind.PhysicalDisk, DiskNumber: { } disk } => snapshot.DiskBadges.GetValueOrDefault(disk),
                { Kind: MonitorTargetKind.Volume, VolumeKey: { } volume } => snapshot.VolumeBadges.GetValueOrDefault(volume),
                _ => default
            };
            item.UpdateTraffic(badge.ReadBytesPerSec, badge.WriteBytesPerSec);
        }
    }
}
