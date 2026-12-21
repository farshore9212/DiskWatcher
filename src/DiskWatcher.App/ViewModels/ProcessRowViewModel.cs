using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DiskWatcher.Core.Models;

namespace DiskWatcher.App.ViewModels;

/// <summary>
/// 主监控表格中的单行（应用 / Windows 服务 / 系统内核），支持每秒原地增量更新，
/// 避免替换集合导致用户选中状态、滚轮位置和右键菜单跳动。
/// </summary>
public sealed partial class ProcessRowViewModel : ObservableObject
{
    public ProcessKey Key { get; }

    [ObservableProperty]
    private ProcessIdentity _identity;

    [ObservableProperty]
    private double _readBytesPerSec;

    [ObservableProperty]
    private double _writeBytesPerSec;

    [ObservableProperty]
    private double _totalBytesPerSec;

    [ObservableProperty]
    private double _readIops;

    [ObservableProperty]
    private double _writeIops;

    [ObservableProperty]
    private double _totalIops;

    [ObservableProperty]
    private long _cumulativeReadBytes;

    [ObservableProperty]
    private long _cumulativeWriteBytes;

    [ObservableProperty]
    private long _cumulativeTotalBytes;

    [ObservableProperty]
    private long _cumulativeOperations;

    [ObservableProperty]
    private double _averageLatencyMs;

    [ObservableProperty]
    private string _primaryFilePath = string.Empty;

    [ObservableProperty]
    private DateTimeOffset _lastActiveUtc;

    [ObservableProperty]
    private bool _isActiveInCurrentWindow;

    public ObservableCollection<FileActivityEntry> ActiveFiles { get; } = [];

    public int ProcessId => Identity.ProcessId;
    public string DisplayName => Identity.DisplayName;
    public string ProcessName => Identity.ProcessName;
    public ProcessCategory Category => Identity.Category;
    public string CategoryLabel => Identity.CategoryLabel;
    public string? ServiceName => Identity.ServiceName;
    public string? ServiceDisplayName => Identity.ServiceDisplayName;
    public string? ExecutablePath => Identity.ExecutablePath;
    public string? CommandLine => Identity.CommandLine;
    public string? FileDescription => Identity.FileDescription;
    public bool IsCriticalSystemProcess => Identity.IsCriticalSystemProcess;

    public bool CanTerminateProcess => ProcessId > 4 && !IsCriticalSystemProcess && ProcessId != Environment.ProcessId;
    public bool CanControlService => Category == ProcessCategory.WindowsService && !string.IsNullOrWhiteSpace(ServiceName);
    public bool HasExecutablePath => !string.IsNullOrWhiteSpace(ExecutablePath);
    public bool HasPrimaryFilePath => !string.IsNullOrWhiteSpace(PrimaryFilePath) && !PrimaryFilePath.Contains('<');

    public string HostSubtitle =>
        Category == ProcessCategory.WindowsService
            ? $"宿主进程：{ProcessName} (PID {ProcessId})"
            : !string.IsNullOrWhiteSpace(FileDescription)
                ? FileDescription!
                : ProcessName;

    public ProcessActivitySummary LastSummary { get; private set; }

    public ProcessRowViewModel(ProcessActivitySummary initial)
    {
        Key = initial.Key;
        _identity = initial.Identity;
        LastSummary = initial;
        Apply(initial);
    }

    public void Apply(ProcessActivitySummary summary)
    {
        LastSummary = summary;

        if (!ReferenceEquals(Identity, summary.Identity) && Identity != summary.Identity)
        {
            Identity = summary.Identity;
            OnPropertyChanged(nameof(DisplayName));
            OnPropertyChanged(nameof(ProcessName));
            OnPropertyChanged(nameof(Category));
            OnPropertyChanged(nameof(CategoryLabel));
            OnPropertyChanged(nameof(ServiceName));
            OnPropertyChanged(nameof(ServiceDisplayName));
            OnPropertyChanged(nameof(ExecutablePath));
            OnPropertyChanged(nameof(CommandLine));
            OnPropertyChanged(nameof(FileDescription));
            OnPropertyChanged(nameof(IsCriticalSystemProcess));
            OnPropertyChanged(nameof(CanTerminateProcess));
            OnPropertyChanged(nameof(CanControlService));
            OnPropertyChanged(nameof(HasExecutablePath));
            OnPropertyChanged(nameof(HostSubtitle));
        }

        ReadBytesPerSec = summary.ReadBytesPerSec;
        WriteBytesPerSec = summary.WriteBytesPerSec;
        TotalBytesPerSec = summary.TotalBytesPerSec;
        ReadIops = summary.ReadIops;
        WriteIops = summary.WriteIops;
        TotalIops = summary.TotalIops;
        CumulativeReadBytes = summary.CumulativeReadBytes;
        CumulativeWriteBytes = summary.CumulativeWriteBytes;
        CumulativeTotalBytes = summary.CumulativeTotalBytes;
        CumulativeOperations = summary.CumulativeOperations;
        AverageLatencyMs = summary.AverageLatencyMs;
        LastActiveUtc = summary.LastActiveUtc;
        IsActiveInCurrentWindow = summary.IsActiveInCurrentWindow;

        if (!string.Equals(PrimaryFilePath, summary.PrimaryFilePath, StringComparison.Ordinal))
        {
            PrimaryFilePath = summary.PrimaryFilePath;
            OnPropertyChanged(nameof(HasPrimaryFilePath));
        }

        SyncFiles(summary.ActiveFiles);
    }

    private void SyncFiles(IReadOnlyList<FileActivityEntry> incoming)
    {
        ActiveFiles.Clear();
        for (int i = 0; i < incoming.Count; i++)
        {
            ActiveFiles.Add(incoming[i]);
        }
    }
}
