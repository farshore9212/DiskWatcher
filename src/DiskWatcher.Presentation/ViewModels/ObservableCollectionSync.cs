using System.Collections.ObjectModel;

namespace DiskWatcher.Presentation.ViewModels;

internal static class ObservableCollectionSync
{
    /// <summary>
    /// 以最少的增删移动把列表调整为目标内容与次序。仍在列表中的行不会被移除再加回，因此选中项、滚动位置与已打开的右键菜单都得以保留。
    /// </summary>
    public static void SyncTo<T>(this ObservableCollection<T> rows, IReadOnlyList<T> desired)
        where T : class
    {
        var keep = new HashSet<T>(desired, ReferenceEqualityComparer.Instance);
        for (int i = rows.Count - 1; i >= 0; i--)
        {
            if (!keep.Contains(rows[i]))
            {
                rows.RemoveAt(i);
            }
        }

        for (int target = 0; target < desired.Count; target++)
        {
            if (target < rows.Count && ReferenceEquals(rows[target], desired[target]))
            {
                continue;
            }

            int current = rows.IndexOf(desired[target]);
            if (current < 0)
            {
                rows.Insert(target, desired[target]);
            }
            else
            {
                rows.Move(current, target);
            }
        }
    }
}
