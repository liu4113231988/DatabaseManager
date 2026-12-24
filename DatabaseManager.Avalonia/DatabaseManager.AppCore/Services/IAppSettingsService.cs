namespace DatabaseManager.AppCore.Services;

/// <summary>主题模式。</summary>
public static class ThemeModes
{
    public const string System = "System";
    public const string Light = "Light";
    public const string Dark = "Dark";
    public const string HighContrast = "HighContrast";

    /// <summary>全部可选模式（显示名 → 值由 UI 层映射）。</summary>
    public static readonly string[] All = { System, Light, Dark, HighContrast };
}

/// <summary>查询标签页会话快照（用于退出恢复未保存的 SQL 草稿与连接上下文）。</summary>
public class QueryTabState
{
    public string Title { get; set; } = string.Empty;

    public string SqlText { get; set; } = string.Empty;

    public string? ConnectionName { get; set; }

    public string? DatabaseName { get; set; }
}

/// <summary>工作区布局状态（主窗口与查询标签会话）。</summary>
public class WorkspaceState
{
    public double WindowX { get; set; } = -1;

    public double WindowY { get; set; } = -1;

    public double WindowWidth { get; set; }

    public double WindowHeight { get; set; }

    /// <summary>Normal / Maximized。</summary>
    public string WindowState { get; set; } = "Normal";

    /// <summary>左侧对象浏览器面板宽度（DIP）。</summary>
    public double LeftPanelWidth { get; set; } = 400;

    /// <summary>专注模式：折叠菜单/工具栏/状态栏与对象浏览器。</summary>
    public bool FocusMode { get; set; }

    /// <summary>退出时打开的查询标签页（含未保存草稿）。</summary>
    public List<QueryTabState> Tabs { get; set; } = new();
}

public static class SqlCompletionModes
{
    public const string Disabled = "Disabled";
    public const string Manual = "Manual";
    public const string Automatic = "Automatic";
    public static readonly string[] All = [Disabled, Manual, Automatic];
}

/// <summary>应用设置。</summary>
public class AppSettings
{
    /// <summary>主题模式（ThemeModes 常量）。</summary>
    public string ThemeMode { get; set; } = ThemeModes.System;

    /// <summary>主窗口字体缩放（0.9 / 1.0 / 1.1 / 1.25）。</summary>
    public double FontScale { get; set; } = 1.0;

    /// <summary>删除数据库/表等对象时是否要求输入对象名称确认；关闭后仅弹出提示，确认即可删除。</summary>
    public bool RequireDeleteNameConfirmation { get; set; } = true;

    /// <summary>查询结果单次返回的最大行数（1000–1000000）。</summary>
    public int QueryResultMaxRows { get; set; } = 100000;

    /// <summary>
    /// 查询命令超时秒数，默认 60。0 表示使用数据库驱动默认值（范围 0–3600）；
    /// 该值同时作为新查询标签页的初始超时。
    /// </summary>
    public int QueryCommandTimeoutSeconds { get; set; } = 60;

    /// <summary>退出时自动保存打开的查询标签与未保存 SQL 草稿。</summary>
    public bool AutoSaveSession { get; set; } = true;

    /// <summary>新建查询标签时默认启用危险 SQL 执行确认。</summary>
    public bool ConfirmDangerousSql { get; set; } = true;

    public string SqlCompletionMode { get; set; } = SqlCompletionModes.Automatic;
    public bool SqlCompletionReadMetadata { get; set; } = true;

    public WorkspaceState Workspace { get; set; } = new();

    public AppSettings Copy() => (AppSettings)MemberwiseClone();

    public void CopyPreferencesFrom(AppSettings source)
    {
        ThemeMode = source.ThemeMode; FontScale = source.FontScale;
        RequireDeleteNameConfirmation = source.RequireDeleteNameConfirmation;
        AutoSaveSession = source.AutoSaveSession; ConfirmDangerousSql = source.ConfirmDangerousSql;
        SqlCompletionMode = source.SqlCompletionMode; SqlCompletionReadMetadata = source.SqlCompletionReadMetadata;
        QueryResultMaxRows = source.QueryResultMaxRows; QueryCommandTimeoutSeconds = source.QueryCommandTimeoutSeconds;
    }

    /// <summary>把数值/枚举设置夹取到合法范围，避免手工编辑配置文件导致异常。</summary>
    public void Normalize()
    {
        if (!SqlCompletionModes.All.Contains(SqlCompletionMode))
            SqlCompletionMode = SqlCompletionModes.Automatic;
        if (!ThemeModes.All.Contains(ThemeMode))
            ThemeMode = ThemeModes.System;
        if (!double.IsFinite(FontScale) || FontScale <= 0)
            FontScale = 1.0;
        FontScale = Math.Clamp(FontScale, 0.5, 2.0);
        QueryResultMaxRows = Math.Clamp(QueryResultMaxRows, 1000, 1_000_000);
        QueryCommandTimeoutSeconds = Math.Clamp(QueryCommandTimeoutSeconds, 0, 3600);
    }
}

/// <summary>
/// 应用设置服务：主题/缩放/工作区状态，JSON 持久化（Profiles\app-settings.json）。
/// </summary>
public interface IAppSettingsService
{
    /// <summary>当前设置（启动时加载，修改后调用 Save 持久化）。</summary>
    AppSettings Settings { get; }

    /// <summary>持久化当前设置。</summary>
    void Save();

    /// <summary>Explicit user saves must report persistence errors.</summary>
    void SaveExplicit() => Save();
}
