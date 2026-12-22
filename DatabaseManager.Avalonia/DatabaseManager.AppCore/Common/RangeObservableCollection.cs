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
        // 始终复制快照，避免传入自身集合时迭代被修改。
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
}
