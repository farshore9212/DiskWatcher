using System.Collections.ObjectModel;
using System.Collections.Specialized;
using DiskWatcher.Presentation.ViewModels;
using Xunit;

namespace DiskWatcher.Presentation.Tests;

public sealed class ObservableCollectionSyncTests
{
    [Fact]
    public void RandomChanges_AlwaysEndInTheDesiredOrder_WithoutRemovingSurvivors()
    {
        var random = new Random(20260101);
        var pool = Enumerable.Range(0, 40).Select(_ => new object()).ToArray();
        var rows = new ObservableCollection<object>();
        for (int round = 0; round < 500; round++)
        {
            var desired = pool.OrderBy(_ => random.Next()).Take(random.Next(pool.Length)).ToArray();
            var survivors = rows.Intersect(desired).ToHashSet();
            var removed = new List<object>();
            void OnChanged(object? sender, NotifyCollectionChangedEventArgs e)
            {
                if (e.Action == NotifyCollectionChangedAction.Remove)
                {
                    removed.AddRange(e.OldItems!.Cast<object>());
                }
            }

            rows.CollectionChanged += OnChanged;
            rows.SyncTo(desired);
            rows.CollectionChanged -= OnChanged;

            Assert.Equal(desired, rows);
            Assert.Empty(survivors.Intersect(removed));
        }
    }

    [Fact]
    public void IdenticalContent_CausesNoChangeNotifications()
    {
        object[] items = [new(), new(), new()];
        var rows = new ObservableCollection<object>(items);
        rows.CollectionChanged += (_, _) => Assert.Fail("内容没有变化");
        rows.SyncTo(items);
    }
}
