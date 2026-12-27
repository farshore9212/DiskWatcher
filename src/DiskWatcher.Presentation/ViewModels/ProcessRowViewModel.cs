using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DiskWatcher.Core.Models;

namespace DiskWatcher.Presentation.ViewModels;

/// <summary>
/// 主监控表格中的单行（应用 / Windows 服务 / 系统内核）：
/// - 每秒原地增量更新标量字段；
/// - ActiveFiles 仅在当前行被选中或详情弹窗打开时才执行原地差分同步，既消除 100 行无谓 UI 通知，又杜绝明细表右键菜单闪断。
/// </summary>
public sealed partial class ProcessRowViewModel : ObservableObject
{
    private Dictionary<string, FileActivityRowViewModel> _fileLookup = new(StringComparer.OrdinalIgnoreCase);

    public ProcessKey Key { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    [NotifyPropertyChangedFor(nameof(ProcessName))]
    [NotifyPropertyChangedFor(nameof(ProcessNameLabel))]
    [NotifyPropertyChangedFor(nameof(Category))]
    [NotifyPropertyChangedFor(nameof(CategoryLabel))]
    [NotifyPropertyChangedFor(nameof(ServiceName))]
    [NotifyPropertyChangedFor(nameof(ServiceDisplayName))]
    [NotifyPropertyChangedFor(nameof(ExecutablePath))]
    [NotifyPropertyChangedFor(nameof(CommandLine))]
    [NotifyPropertyChangedFor(nameof(FileDescription))]
    [NotifyPropertyChangedFor(nameof(IsCriticalSystemProcess))]
    [NotifyPropertyChangedFor(nameof(SharedHostServices))]
    [NotifyPropertyChangedFor(nameof(CanTerminateProcess))]
    [NotifyPropertyChangedFor(nameof(CanControlService))]
    [NotifyPropertyChangedFor(nameof(HasExecutablePath))]
    [NotifyPropertyChangedFor(nameof(HostSubtitle))]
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
    [NotifyPropertyChangedFor(nameof(HasPrimaryFilePath))]
    private string _primaryFilePath = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HostSubtitle))]
    private string _primaryFileOwnerHint = string.Empty;

    [ObservableProperty]
    private DateTimeOffset _lastActiveUtc;

    [ObservableProperty]
    private bool _isActiveInCurrentWindow;

    public ObservableCollection<FileActivityRowViewModel> ActiveFiles { get; } = [];

    public int ProcessId => Identity.ProcessId;
    public string DisplayName => Identity.DisplayName;
    public string ProcessName => Identity.ProcessName;

    /// <summary>与 PID 并排显示的进程名；查不到时不用 PID 代称，否则同一个 PID 会出现两次。</summary>
    public string ProcessNameLabel => Identity.HasKnownName ? ProcessName : "名称未知";

    public ProcessCategory Category => Identity.Category;
    public string CategoryLabel => Identity.CategoryLabel;
    public string? ServiceName => Identity.ServiceName;
    public string? ServiceDisplayName => Identity.ServiceDisplayName;
    public string? ExecutablePath => Identity.ExecutablePath;
    public string? CommandLine => Identity.CommandLine;
    public string? FileDescription => Identity.FileDescription;
    public bool IsCriticalSystemProcess => Identity.IsCriticalSystemProcess;

    public string? SharedHostServices => Identity.SharedHostServices;

    public bool CanTerminateProcess => Identity.CanBeTerminated && ProcessId != Environment.ProcessId;
    public bool CanControlService => Category == ProcessCategory.WindowsService && !string.IsNullOrWhiteSpace(ServiceName);
    public bool HasExecutablePath => !string.IsNullOrWhiteSpace(ExecutablePath);
    public bool HasPrimaryFilePath => !string.IsNullOrWhiteSpace(PrimaryFilePath) && !PrimaryFilePath.Contains('<');

    /// <summary>名称旁的补充说明；没有比名称更多的信息时为空。</summary>
    public string HostSubtitle
    {
        get
        {
            if (Category == ProcessCategory.WindowsService)
            {
                return Identity.IsSharedServiceHost
                    ? $"{ProcessName}（多服务共享）"
                    : ProcessName;
            }

            if (ProcessId == 4 && !string.IsNullOrWhiteSpace(PrimaryFileOwnerHint))
            {
                return $"关联：{PrimaryFileOwnerHint}";
            }

            return FileDescription ?? string.Empty;
        }
    }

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

        Identity = summary.Identity;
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

        PrimaryFilePath = summary.PrimaryFilePath;
        PrimaryFileOwnerHint = summary.PrimaryFileOwnerHint ?? string.Empty;
    }

    /// <summary>更新 ActiveFiles，仍在读写的文件保留原来的行。</summary>
    public void SyncActiveFilesInPlace()
    {
        var incoming = LastSummary.ActiveFiles;
        var rows = new FileActivityRowViewModel[incoming.Count];
        for (int i = 0; i < rows.Length; i++)
        {
            if (_fileLookup.TryGetValue(incoming[i].FilePath, out var row))
            {
                row.Apply(incoming[i]);
            }
            else
            {
                _fileLookup[incoming[i].FilePath] = row = new FileActivityRowViewModel(incoming[i]);
            }

            rows[i] = row;
        }

        ActiveFiles.SyncTo(rows);
        if (_fileLookup.Count > rows.Length)
        {
            _fileLookup = rows.ToDictionary(static row => row.FilePath, StringComparer.OrdinalIgnoreCase);
        }
    }
}
