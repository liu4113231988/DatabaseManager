using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using DatabaseManager.AppCore.Services;
using DatabaseManager.AppCore.ViewModels;
using DatabaseManager.UiEval.Views;

namespace DatabaseManager.UiEval.Pages;

public partial class MigratedWindowsPage : UserControl
{
    public MigratedWindowsPage()
    {
        InitializeComponent();
    }

    private void BtnOpenSettings_Click(object? sender, RoutedEventArgs e)
    {
        var window = new SettingsWindow(new DefaultAppSettingsService());
        Show(window);
    }

    private void BtnOpenHistory_Click(object? sender, RoutedEventArgs e)
    {
        var vm = new QueryHistoryViewModel(new StubQueryHistoryService());
        var window = new QueryHistoryWindow(vm);
        Show(window);
    }

    private void Show(Window window)
    {
        if (TopLevel.GetTopLevel(this) is Window owner)
            window.Show(owner);
        else
            window.Show();
    }
}

/// <summary>查询历史样例数据（不落盘，避免评估过程污染主应用配置目录）。</summary>
internal sealed class StubQueryHistoryService : IQueryHistoryService
{
    private readonly List<QueryHistoryEntry> _entries = new();

    public StubQueryHistoryService()
    {
        var start = new DateTime(2026, 12, 4, 15, 30, 0);
        var sqls = new[]
        {
            "SELECT TOP 100 * FROM dbo.Orders ORDER BY CreatedAt DESC",
            "UPDATE dbo.Customers SET Status = 1 WHERE LastLogin < '2025-01-01'",
            "SELECT COUNT(*) FROM dbo.AuditLog WHERE Level = 'Error'",
            "EXEC dbo.sp_RefreshReportingCache",
            "SELECT Name, Type FROM sys.objects WHERE is_ms_shipped = 0",
        };

        for (int i = 0; i < 40; i++)
        {
            _entries.Add(new QueryHistoryEntry
            {
                Id = i + 1,
                Time = start.AddMinutes(-i * 3),
                ConnectionName = i % 3 == 0 ? "本地 SQL Server" : "生产只读副本",
                Database = i % 2 == 0 ? "sales" : "reporting",
                SqlText = sqls[i % sqls.Length],
                IsSuccess = i % 9 != 0,
                RowCount = i % 9 != 0 ? Random.Shared.Next(0, 5000) : 0,
                ElapsedMilliseconds = Random.Shared.Next(5, 1800),
                ErrorMessage = i % 9 == 0 ? "Timeout expired" : null,
                IsFavorite = i % 7 == 0,
            });
        }
    }

    public void Add(QueryHistoryEntry entry) => _entries.Add(entry);

    public void Update(QueryHistoryEntry entry)
    {
        int index = _entries.FindIndex(e => e.Id == entry.Id);
        if (index >= 0)
            _entries[index] = entry;
    }

    public IReadOnlyList<QueryHistoryEntry> GetRecent(int maxCount = 200)
        => _entries.OrderByDescending(e => e.Time).Take(maxCount).ToList();

    public void Clear() => _entries.Clear();
}
