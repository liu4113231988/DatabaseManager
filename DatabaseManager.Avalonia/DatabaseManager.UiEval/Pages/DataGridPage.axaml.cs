using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace DatabaseManager.UiEval.Pages;

public partial class DataGridPage : UserControl
{
    private readonly List<GridRow> _rows = new(100_000);

    public int RowCount => _rows.Count;

    public DataGridPage()
    {
        InitializeComponent();
        Generate(100_000);
        Grid.ItemsSource = _rows;
        UpdateSummary();
    }

    private void Generate(int count)
    {
        var random = new Random(20261204);
        var kinds = new[] { "表", "视图", "存储过程", "函数", "索引" };
        var databases = new[] { "master", "sales", "inventory", "audit", "reporting" };
        var start = new DateTime(2026, 12, 4, 10, 0, 0);

        for (int i = 0; i < count; i++)
        {
            _rows.Add(new GridRow
            {
                Index = i + 1,
                Name = $"dbo.Table_{i + 1:000000}",
                Kind = kinds[i % kinds.Length],
                Database = databases[i % databases.Length],
                Rows = random.Next(0, 5_000_000),
                SizeMb = Math.Round(random.NextDouble() * 4096, 2),
                Updated = start.AddMinutes(-i),
                Status = i % 17 == 0 ? "需重建索引" : "正常",
            });
        }
    }

    private void BtnAppend_Click(object? sender, RoutedEventArgs e)
    {
        int begin = _rows.Count;
        var start = new DateTime(2026, 12, 4, 10, 0, 0);
        for (int i = 0; i < 10_000; i++)
        {
            _rows.Add(new GridRow
            {
                Index = begin + i + 1,
                Name = $"dbo.Table_{begin + i + 1:000000}",
                Kind = "表",
                Database = "sales",
                Rows = i * 3,
                SizeMb = i / 10.0,
                Updated = start,
                Status = "正常",
            });
        }

        UpdateSummary();
    }

    private void BtnScrollEnd_Click(object? sender, RoutedEventArgs e)
    {
        var scrollViewer = Grid.FindDescendantOfType<ScrollViewer>();
        if (scrollViewer is not null)
            scrollViewer.Offset = new Avalonia.Vector(scrollViewer.Offset.X, scrollViewer.Extent.Height);
    }

    private void UpdateSummary()
    {
        TxtSummary.Text = $"{_rows.Count:N0} 行 · 虚拟化渲染（仅可视行进入视觉树）";
    }
}

public sealed class GridRow
{
    public int Index { get; set; }

    public string Name { get; set; } = string.Empty;

    public string Kind { get; set; } = string.Empty;

    public string Database { get; set; } = string.Empty;

    public long Rows { get; set; }

    public double SizeMb { get; set; }

    public DateTime Updated { get; set; }

    public string Status { get; set; } = string.Empty;
}
