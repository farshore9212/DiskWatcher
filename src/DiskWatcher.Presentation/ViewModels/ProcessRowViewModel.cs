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
    private readonly Dictionary<string, FileActivityRowViewModel> _fileLookup = new(StringComparer.OrdinalIgnoreCase);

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
    private string _primaryFileOwnerHint = string.Empty;

    [ObservableProperty]
    private DateTimeOffset _lastActiveUtc;

    [ObservableProperty]
    private bool _isActiveInCurrentWindow;

    public ObservableCollection<FileActivityRowViewModel> ActiveFiles { get; } = [];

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

    public string? SharedHostServices => Identity.SharedHostServices;

    public bool CanTerminateProcess => Identity.CanBeTerminated && ProcessId != Environment.ProcessId;
    public bool CanControlService => Category == ProcessCategory.WindowsService && !string.IsNullOrWhiteSpace(ServiceName);
    public bool HasExecutablePath => !string.IsNullOrWhiteSpace(ExecutablePath);
    public bool HasPrimaryFilePath => !string.IsNullOrWhiteSpace(PrimaryFilePath) && !PrimaryFilePath.Contains('<');

    public string HostSubtitle
    {
        get
        {
            if (Category == ProcessCategory.WindowsService)
            {
                return Identity.IsSharedServiceHost
                    ? $"共享宿主：{ProcessName} (PID {ProcessId})"
                    : $"宿主进程：{ProcessName} (PID {ProcessId})";
            }

            if (ProcessId == 4 && !string.IsNullOrWhiteSpace(PrimaryFileOwnerHint))
            {
                return $"关联进程：{PrimaryFileOwnerHint}";
            }

            return !string.IsNullOrWhiteSpace(FileDescription) ? FileDescription! : ProcessName;
        }
    }

    public ProcessActivitySummary LastSummary { get; private set; }

    public ProcessRowViewModel(ProcessActivitySummary initial)
    {
        Key = initial.Key;
        _identity = initial.Identity;
        LastSummary = initial;
        Apply(initial, syncFiles: false);
    }

    public void Apply(ProcessActivitySummary summary, bool syncFiles)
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
            OnPropertyChanged(nameof(SharedHostServices));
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

        string ownerHint = summary.PrimaryFileOwnerHint ?? string.Empty;
        if (!string.Equals(PrimaryFileOwnerHint, ownerHint, StringComparison.Ordinal))
        {
            PrimaryFileOwnerHint = ownerHint;
            OnPropertyChanged(nameof(HostSubtitle));
        }

        if (syncFiles)
        {
            SyncActiveFilesInPlace();
        }
    }

    /// <summary>
    /// 原地增量更新 ActiveFiles，保留用户选中行和右键上下文菜单。
    /// </summary>
    public void SyncActiveFilesInPlace()
    {
        var incoming = LastSummary.ActiveFiles;
        var desiredPaths = new HashSet<string>(incoming.Count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < incoming.Count; i++)
        {
            desiredPaths.Add(incoming[i].FilePath);
        }

        for (int i = ActiveFiles.Count - 1; i >= 0; i--)
        {
            if (!desiredPaths.Contains(ActiveFiles[i].FilePath))
            {
                _fileLookup.Remove(ActiveFiles[i].FilePath);
                ActiveFiles.RemoveAt(i);
            }
        }

        for (int targetIndex = 0; targetIndex < incoming.Count; targetIndex++)
        {
            var entry = incoming[targetIndex];
            if (!_fileLookup.TryGetValue(entry.FilePath, out var fileVm))
            {
                fileVm = new FileActivityRowViewModel(entry);
                _fileLookup[entry.FilePath] = fileVm;
            }
            else
            {
                fileVm.Apply(entry);
            }

            int currentIndex = ActiveFiles.IndexOf(fileVm);
            if (currentIndex < 0)
            {
                ActiveFiles.Insert(targetIndex, fileVm);
            }
            else if (currentIndex != targetIndex)
            {
                ActiveFiles.Move(currentIndex, targetIndex);
            }
        }
    }
}
