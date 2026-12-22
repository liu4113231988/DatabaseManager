using System.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using DatabaseManager.AppCore.Models;

namespace DatabaseManager.Avalonia.Views;

public sealed class ResultCompareWindow : Window
{
    public ResultCompareWindow(IReadOnlyList<ResultSnapshot> snapshots)
    {
        Title = "结果快照对照（只读，按显示值比较）"; Width = 1150; Height = 700;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), Margin = new global::Avalonia.Thickness(10) };
        for (int side = 0; side < 2; side++)
        {
            var panel = new DockPanel { Margin = new global::Avalonia.Thickness(4) };
            var picker = new ComboBox { ItemsSource = snapshots, HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Stretch };
            DockPanel.SetDock(picker, global::Avalonia.Controls.Dock.Top); panel.Children.Add(picker);
            var grid = new DataGrid { IsReadOnly = true, AutoGenerateColumns = false, CanUserResizeColumns = true };
            panel.Children.Add(grid);
            picker.SelectionChanged += (_, _) =>
            {
                if (picker.SelectedItem is not ResultSnapshot snapshot) return;
                grid.Columns.Clear();
                for (int i = 0; i < snapshot.Result.Columns.Count; i++)
                {
                    int column = i;
                    grid.Columns.Add(new DataGridTemplateColumn
                    {
                        Header = snapshot.Result.Columns[column],
                        IsReadOnly = true,
                        CellTemplate = new FuncDataTemplate<QueryResultRow>((row, _) => new TextBlock { Text = row?[column] }),
                    });
                }
                // 按需构造行对象：DataGrid 只为已实现的可见行读取索引，避免一次性分配全量行。
                grid.ItemsSource = new ResultSnapshotRowSource(snapshot.Result);
            };
            picker.SelectedIndex = Math.Min(side, snapshots.Count - 1);
            Grid.SetColumn(panel, side); layout.Children.Add(panel);
        }
        Content = layout;
    }

    /// <summary>只读快照行的按需索引视图（O(1) 构造，不预先分配全量 QueryResultRow）。</summary>
    private sealed class ResultSnapshotRowSource(QueryResult result) : IList<QueryResultRow>, IList
    {
        private readonly IReadOnlyList<string> _columns = result.Columns;
        private readonly IReadOnlyList<IReadOnlyList<string>> _rows = result.Rows;

        public int Count => _rows.Count;
        public bool IsReadOnly => true;

        public QueryResultRow this[int index]
        {
            get => new(_columns, _rows[index]);
            set => throw new NotSupportedException();
        }

        public int IndexOf(QueryResultRow item) => throw new NotSupportedException();
        public void Insert(int index, QueryResultRow item) => throw new NotSupportedException();
        public void RemoveAt(int index) => throw new NotSupportedException();
        public void Add(QueryResultRow item) => throw new NotSupportedException();
        public void Clear() => throw new NotSupportedException();
        public bool Contains(QueryResultRow item) => throw new NotSupportedException();
        public void CopyTo(QueryResultRow[] array, int arrayIndex) => throw new NotSupportedException();
        public bool Remove(QueryResultRow item) => throw new NotSupportedException();
        public IEnumerator<QueryResultRow> GetEnumerator()
        {
            for (int i = 0; i < _rows.Count; i++)
                yield return new QueryResultRow(_columns, _rows[i]);
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        object? IList.this[int index]
        {
            get => this[index];
            set => throw new NotSupportedException();
        }
        bool IList.IsFixedSize => true;
        bool ICollection.IsSynchronized => false;
        object ICollection.SyncRoot => this;
        int IList.Add(object? value) => throw new NotSupportedException();
        bool IList.Contains(object? value) => throw new NotSupportedException();
        int IList.IndexOf(object? value) => throw new NotSupportedException();
        void IList.Insert(int index, object? value) => throw new NotSupportedException();
        void IList.Remove(object? value) => throw new NotSupportedException();
        void IList.RemoveAt(int index) => throw new NotSupportedException();
        void ICollection.CopyTo(Array array, int index) => throw new NotSupportedException();
    }
}
