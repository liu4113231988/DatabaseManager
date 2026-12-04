using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Threading;

namespace DatabaseManager.UiEval.Pages;

public partial class TreeViewPage : UserControl
{
    private readonly List<TreeRow> _roots = new(20_000);

    public int NodeCount { get; private set; }

    public TreeViewPage()
    {
        InitializeComponent();
        Generate(20_000);
        Tree.ItemsSource = _roots;
        TxtSummary.Text = $"{_roots.Count:N0} 个根节点（共 {NodeCount:N0} 个节点），折叠状态";
    }

    private void Generate(int rootCount)
    {
        var databases = new[] { "master", "sales", "inventory", "audit", "reporting" };
        var kinds = new[] { "表", "视图", "存储过程" };

        for (int i = 0; i < rootCount; i++)
        {
            var root = new TreeRow
            {
                Name = $"dbo.Object_{i + 1:00000}",
                Kind = kinds[i % kinds.Length],
                Rows = i * 37,
            };

            for (int c = 0; c < 3; c++)
            {
                root.Children.Add(new TreeRow
                {
                    Name = $"Column_{c + 1}",
                    Kind = c == 0 ? "int" : "nvarchar(128)",
                    Rows = 0,
                });
            }

            _roots.Add(root);
        }

        NodeCount = _roots.Count + _roots.Sum(r => r.Children.Count);
    }

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // 展开前三个根节点，让截图能同时展示层级与虚拟化。
        Dispatcher.UIThread.Post(ExpandFirstRoots, DispatcherPriority.Loaded);
    }

    private void ExpandFirstRoots()
    {
        foreach (var root in _roots.Take(3))
        {
            if (Tree.ContainerFromItem(root) is TreeViewItem item)
                item.IsExpanded = true;
        }
    }
}

public sealed class TreeRow
{
    public string Name { get; set; } = string.Empty;

    public string Kind { get; set; } = string.Empty;

    public long Rows { get; set; }

    public ObservableCollection<TreeRow> Children { get; } = new();
}
