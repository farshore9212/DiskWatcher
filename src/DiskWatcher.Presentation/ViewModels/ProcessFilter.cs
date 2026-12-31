using System.Globalization;
using DiskWatcher.Core.Models;

namespace DiskWatcher.Presentation.ViewModels;

/// <summary>应用与服务列表的筛选条件。</summary>
/// <param name="Category">只显示该分类；null 表示不限。</param>
/// <param name="ActiveOnly">只显示此刻正在读写的条目。</param>
/// <param name="SearchText">在名称、PID、服务、路径、命令行与文件明细中查找；空字符串表示不限。</param>
internal readonly record struct ProcessFilter(ProcessCategory? Category, bool ActiveOnly, string SearchText)
{
    public bool IsActive => Category is not null || ActiveOnly || SearchText.Length > 0;

    public bool Matches(ProcessActivitySummary summary) =>
        (!ActiveOnly || summary.IsActiveInCurrentWindow) &&
        (Category is null || summary.Identity.Category == Category) &&
        (SearchText.Length == 0 || MatchesIdentity(summary.Identity) || MatchesFiles(summary));

    private bool MatchesIdentity(ProcessIdentity identity) =>
        Contains(identity.DisplayName) ||
        Contains(identity.ProcessName) ||
        (identity.ProcessId >= 0 && Contains(identity.ProcessId.ToString(CultureInfo.InvariantCulture))) ||
        Contains(identity.ServiceName) ||
        Contains(identity.ServiceDisplayName) ||
        Contains(identity.ExecutablePath) ||
        Contains(identity.CommandLine);

    private bool MatchesFiles(ProcessActivitySummary summary)
    {
        if (Contains(summary.PrimaryFilePath) || Contains(summary.PrimaryFileOwnerHint))
        {
            return true;
        }

        foreach (var file in summary.ActiveFiles)
        {
            if (Contains(file.FilePath) || Contains(file.AttributedOwnerHint))
            {
                return true;
            }
        }

        return false;
    }

    private bool Contains(string? text) => text is not null && text.Contains(SearchText, StringComparison.OrdinalIgnoreCase);
}
