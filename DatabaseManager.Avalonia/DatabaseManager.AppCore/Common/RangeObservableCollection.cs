using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;

namespace DatabaseManager.AppCore.Common;

/// <summary>
/// 支持批量替换的 ObservableCollection：一次修改只发出一次 Reset 通知，
/// 避免逐项 Add/Remove 引发 DataGrid 重复布局与列宽测量。
/// </summary>
public class RangeObservableCollection<T> : ObservableCollection<T>
{
    /// <summary>批量追加：一次修改只发出一次 Reset 通知。</summary>
    public void AddRange(IEnumerable<T> items)
    {
        CheckReentrancy();
        // 始终复制快照，避免传入自身集合时迭代被修改。
        var snapshot = items.ToList();
        if (snapshot.Count == 0) return;

        using (BlockReentrancy())
        {
            for (int i = 0; i < snapshot.Count; i++)
                Items.Add(snapshot[i]);
        }

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    public void ReplaceRange(IEnumerable<T> items)
    {
        CheckReentrancy();
        // Read before clearing: items can be this collection or a read-only wrapper over it.
        var snapshot = items.ToList();

        using (BlockReentrancy())
        {
            Items.Clear();
            for (int i = 0; i < snapshot.Count; i++)
                Items.Add(snapshot[i]);
        }

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    /// <summary>内容（按引用的顺序）未变化时不触发任何通知，避免无谓的 UI 重建。</summary>
    public bool ReplaceRangeIfChanged(IEnumerable<T> items)
    {
        var snapshot = items as IList<T> ?? items.ToList();
        if (ReferenceEquals(snapshot, Items))
            return false;

        if (Items.Count == snapshot.Count)
        {
            bool unchanged = true;
            for (int i = 0; i < snapshot.Count; i++)
            {
                if (!EqualityComparer<T>.Default.Equals(Items[i], snapshot[i]))
                {
                    unchanged = false;
                    break;
                }
            }
            if (unchanged) return false;
        }

        ReplaceRange(snapshot);
        return true;
    }
}
