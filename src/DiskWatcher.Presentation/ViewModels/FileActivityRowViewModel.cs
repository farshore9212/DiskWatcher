using CommunityToolkit.Mvvm.ComponentModel;
using DiskWatcher.Core.Models;

namespace DiskWatcher.Presentation.ViewModels;

/// <summary>
/// 文件读写明细表的原地增量更新行模型，保证 1 秒刷新时选中项、滚动位置和右键菜单不闪断。
/// </summary>
public sealed partial class FileActivityRowViewModel : ObservableObject
{
    public string FilePath { get; }

    [ObservableProperty]
    private long _readBytes;

    [ObservableProperty]
    private long _writeBytes;

    [ObservableProperty]
    private long _readOps;

    [ObservableProperty]
    private long _writeOps;

    [ObservableProperty]
    private DateTimeOffset _lastActiveUtc;

    [ObservableProperty]
    private string _attributedOwnerHint = string.Empty;

    public bool HasFilePath => !string.IsNullOrWhiteSpace(FilePath) && !FilePath.Contains('<');

    public FileActivityRowViewModel(FileActivityEntry entry)
    {
        FilePath = entry.FilePath;
        Apply(entry);
    }

    public void Apply(FileActivityEntry entry)
    {
        ReadBytes = entry.ReadBytes;
        WriteBytes = entry.WriteBytes;
        ReadOps = entry.ReadOps;
        WriteOps = entry.WriteOps;
        LastActiveUtc = entry.LastActiveUtc;
        AttributedOwnerHint = entry.AttributedOwnerHint ?? string.Empty;
    }
}
