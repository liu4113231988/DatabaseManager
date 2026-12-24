using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.CodeCompletion;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Highlighting;
using AvaloniaEdit.Highlighting.Xshd;
using AvaloniaEdit.Search;
using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Common;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;

namespace DatabaseManager.Avalonia.Controls;

/// <summary>Presentation metadata used by the virtualized SQL completion rows.</summary>
public interface ISqlCompletionPresentation : ICompletionData
{
    string Kind { get; }
    string Detail { get; }
}


/// <summary>
/// SQL 编辑器用户控件：基于 AvaloniaEdit，SQL 语法高亮 + 行号 + 关键字补全。
/// 修复：初始化时机改为附加到可视树时加载，避免构造时 FindControl 为 null 导致高亮/补全失效；
/// 高亮加载双路径容错；按当前查询数据库和 SQL 上下文提供对象与字段补全。
/// </summary>
public partial class SqlEditor : UserControl
{
    public static readonly StyledProperty<string> SqlTextProperty =
        AvaloniaProperty.Register<SqlEditor, string>(
            nameof(SqlText),
            defaultValue: string.Empty);

    /// <summary>SQL 文本内容（与内部编辑器文档双向同步）。</summary>
    public string SqlText
    {
        get => GetValue(SqlTextProperty) as string ?? string.Empty;
        set => SetValue(SqlTextProperty, value);
    }

    /// <summary>对象浏览器根节点；补全时直接读取已加载的表、视图和列。</summary>
    public static readonly StyledProperty<IEnumerable<DbObjectTreeNode>?> ObjectTreeRootsProperty =
        AvaloniaProperty.Register<SqlEditor, IEnumerable<DbObjectTreeNode>?>(nameof(ObjectTreeRoots));

    public IEnumerable<DbObjectTreeNode>? ObjectTreeRoots
    {
        get => GetValue(ObjectTreeRootsProperty);
        set => SetValue(ObjectTreeRootsProperty, value);
    }

    /// <summary>当前查询所属连接，用于从多个连接的对象树中筛选补全候选。</summary>
    public static readonly StyledProperty<string> ConnectionNameProperty =
        AvaloniaProperty.Register<SqlEditor, string>(nameof(ConnectionName), string.Empty);

    public string ConnectionName
    {
        get => GetValue(ConnectionNameProperty);
        set => SetValue(ConnectionNameProperty, value);
    }

    public static readonly StyledProperty<string> DatabaseNameProperty =
        AvaloniaProperty.Register<SqlEditor, string>(nameof(DatabaseName), string.Empty);

    public string DatabaseName
    {
        get => GetValue(DatabaseNameProperty);
        set => SetValue(DatabaseNameProperty, value);
    }

    private TextEditor? _editor;
    private SearchPanel? _searchPanel;
    private bool _syncing;
    private bool _initialized;
    private CompletionWindow? _completionWindow;
    private DispatcherTimer? _functionHintTimer;
    private Border? _functionHintPanel;
    private TextBlock? _functionHintText;
    private int _completionContextVersion;
    private bool _completionRequested;
    private readonly Dictionary<(string Connection, string? Database, string? Schema, string Table,DatabaseObjectType Kind), IReadOnlyList<string>> _columnCompletionCache = new();
    private readonly HashSet<(string Connection, string? Database, string? Schema, string Table,DatabaseObjectType Kind)> _loadingColumnCompletions = new();
    private readonly Dictionary<SqlCompletionLookup,DbObjectTreeNode[]> _completionObjects = new();
    private readonly HashSet<SqlCompletionLookup> _loadingObjects = new();
    private CancellationTokenSource _completionMetadataLifetime = new();
    private AppSettings? CompletionSettings => ((Application.Current as global::DatabaseManager.Avalonia.App)?.Services?
        .GetService(typeof(IAppSettingsService)) as IAppSettingsService)?.Settings;
    private string CompletionMode => CompletionSettings?.SqlCompletionMode ?? SqlCompletionModes.Automatic;
    private bool CanReadCompletionMetadata => CompletionMode!=SqlCompletionModes.Disabled &&
        CompletionSettings?.SqlCompletionReadMetadata!=false && _completionRequested;
    private SqlCompletionContext? _activeCompletionContext;
    private SqlCompletionCatalog? _completionCatalog;
    private int _completionCatalogVersion = -1;
    private readonly Dictionary<string, SqlCompletionData[]> _completionCandidateCache = new(StringComparer.Ordinal);
    private HashSet<string> _dbObjectNames = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _dbColumnNames = new(StringComparer.OrdinalIgnoreCase);
    private static readonly string[] ReservedKeywords = new[]
    {
        // 关键字（与 Sql.xshd Keywords/Datatypes/Functions 取并集）
        "SELECT","FROM","WHERE","AND","OR","NOT","IN","IS","LIKE","BETWEEN","INTO","VALUES",
        "INSERT","UPDATE","DELETE","SET","CREATE","ALTER","DROP","TABLE","VIEW","INDEX","PROCEDURE",
        "FUNCTION","TRIGGER","SCHEMA","DATABASE","IF","EXISTS","USE","GO","BEGIN","END","DECLARE",
        "EXEC","EXECUTE","RETURN","WHILE","BREAK","CONTINUE","COMMIT","ROLLBACK","SAVEPOINT",
        "TRANSACTION","WORK","GRANT","REVOKE","WITH","RECURSIVE","UNION","ALL","DISTINCT","INTERSECT",
        "EXCEPT","JOIN","INNER","OUTER","FULL","CROSS","ON","USING","GROUP","BY","HAVING","ORDER",
        "ASC","DESC","LIMIT","OFFSET","FETCH","FIRST","NEXT","ONLY","ROWS","RANGE","UNBOUNDED",
        "PRECEDING","FOLLOWING","CURRENT","ROW","PARTITION","OVER","WINDOW","CASE","WHEN","THEN",
        "ELSE","PRIMARY","FOREIGN","KEY","REFERENCES","CONSTRAINT","UNIQUE","CHECK","DEFAULT",
        "AUTO_INCREMENT","AUTOINCREMENT","IDENTITY","COMMENT","COLUMN","ADD","MODIFY","CHANGE",
        "RENAME","TO","CASCADE","RESTRICT","TRUNCATE","MERGE","MATCHED","SOURCE","TARGET","OUTPUT",
        "LOCK","SHARE","MODE","EXPLAIN","ANALYZE","VACUUM","SHOW","DESCRIBE","PRAGMA","ATTACH",
        "DETACH","RETURNING","TOP","PERCENT","TIES","COLLATE","CAST","CONVERT","CHARSET","ENGINE",
        "UNSIGNED","SIGNED","ZEROFILL","LOCAL","TEMP","TEMPORARY","GLOBAL","SESSION","ISOLATION",
        "LEVEL","READ","WRITE","SNAPSHOT","SERIALIZABLE","REPEATABLE","COMMITTED","UNCOMMITTED",
        "ACTION","NOWAIT","WAIT","STORED","GENERATED","VIRTUAL","ALWAYS","START","CACHE","INCREMENT",
        "MINVALUE","MAXVALUE","CYCLE","OWNED","SEQUENCE","PIVOT","UNPIVOT","APPLY","BULK","FOR",
        "EACH","NULL","AS",
        // 常用数据类型
        "INT","INTEGER","SMALLINT","BIGINT","TINYINT","MEDIUMINT","DECIMAL","NUMERIC","DEC",
        "FLOAT","REAL","DOUBLE","PRECISION","BIT","BOOLEAN","BOOL","CHAR","CHARACTER","VARCHAR",
        "VARCHAR2","NCHAR","NVARCHAR","TEXT","NTEXT","TINYTEXT","MEDIUMTEXT","LONGTEXT","CLOB",
        "NCLOB","BLOB","TINYBLOB","MEDIUMBLOB","LONGBLOB","BINARY","VARBINARY","IMAGE","RAW",
        "ROWID","BFILE","DATE","TIME","DATETIME","DATETIME2","SMALLDATETIME","TIMESTAMP",
        "INTERVAL","YEAR","ENUM","SET","JSON","JSONB","XML","UUID","MONEY","SMALLMONEY",
        "SERIAL","BIGSERIAL","UNIQUEIDENTIFIER","SQL_VARIANT","HIERARCHYID","GEOMETRY",
        "GEOGRAPHY","NUMBER",
    };

    private static IHighlightingDefinition? _cachedHighlighting;

    /// <summary>
    /// 当前进程内已初始化的所有 SqlEditor 实例列表（弱引用），供主窗口在对象树展开后群发刷新通知。
    /// 主窗口的 NotifySqlEditorsObjectTreeChanged 会枚举这个列表。
    /// </summary>
    private static readonly List<WeakReference<SqlEditor>> _liveInstances = new();

    public static IReadOnlyList<SqlEditor> LiveInstances
    {
        get
        {
            // 清理已被 GC 的弱引用并返回强引用快照
            var alive = new List<SqlEditor>(_liveInstances.Count);
            var dead = new List<int>();
            for (int i = 0; i < _liveInstances.Count; i++)
            {
                if (_liveInstances[i].TryGetTarget(out var editor))
                    alive.Add(editor);
                else
                    dead.Add(i);
            }
            for (int i = dead.Count - 1; i >= 0; i--)
                _liveInstances.RemoveAt(dead[i]);
            return alive;
        }
    }

    public SqlEditor()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        EnsureInitialized();
        ScheduleFunctionHint();
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        EnsureInitialized();
    }

    private void EnsureInitialized()
    {
        if (_initialized) return;
        _editor = this.FindControl<TextEditor>("PART_TextEditor");
        if (_editor is null) return;
        _initialized = true;
        _functionHintPanel=this.FindControl<Border>("PART_FunctionHintPanel");
        _functionHintText=this.FindControl<TextBlock>("PART_FunctionHintText");
        _functionHintTimer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(100)};
        _functionHintTimer.Tick+=(_,_)=>{_functionHintTimer.Stop();RefreshFunctionHint();};
        _editor.TextArea.Caret.PositionChanged+=(_,_)=>ScheduleFunctionHint();

        // 浅色主题细节：光标与选区颜色固定，避免任何主题态下不可见
        _editor.TextArea.Caret.CaretBrush = Brushes.Black;
        _editor.TextArea.SelectionBrush = new SolidColorBrush(Color.FromRgb(0xAD, 0xD6, 0xFF));
        _editor.TextArea.SelectionForeground = null;
        _editor.Options.EnableHyperlinks = false;
        _editor.Options.HighlightCurrentLine = false;

        // 加载内置 SQL 高亮定义（失败时自动降级为纯文本）
        var highlighting = LoadSqlHighlighting();
        if (highlighting != null)
        {
            _editor.SyntaxHighlighting = highlighting;
        }

        // 注入动态着色器：把已加载的"数据库对象"用另一种颜色区分于关键字。
        // 每次 TextChanged 都会触发 Colorize，扫描开销取决于标识符数量，可接受。
        _editor.TextArea.TextView.LineTransformers.Add(new DbObjectColorizingTransformer(
            objectNamesProvider: () => _dbObjectNames.Count == 0 ? null : _dbObjectNames,
            columnNamesProvider: () => _dbColumnNames.Count == 0 ? null : _dbColumnNames,
            reservedKeywords: ReservedKeywords));

        // 同步初始文本（可能在初始化前已通过属性设置）
        if (!string.IsNullOrEmpty(SqlText) && _editor.Document.Text != SqlText)
        {
            _editor.Document.Text = SqlText;
        }

        // 编辑器文本变化 → 写回 SqlText 属性（经 TwoWay 绑定同步到 ViewModel）
        _editor.Document.TextChanged += (_, _) =>
        {
            ScheduleFunctionHint();
            if (_syncing)
                return;
            SetCurrentValue(SqlTextProperty, _editor.Document.Text);
        };

        _editor.TextArea.TextEntered += OnTextEntered;
        _editor.TextArea.TextEntering += OnTextEntering;
        _editor.TextArea.AddHandler(InputElement.KeyDownEvent, OnDocumentShortcut, RoutingStrategies.Tunnel);
        _editor.TextArea.LostFocus += (_, _) => _chordUntil = 0;
        _editor.TextArea.KeyDown += OnKeyDown;
        _editor.ContextRequested += OnEditorContextRequested;

        // 注册拖拽放置事件（对象树拖表名/列名到编辑器）
        DragDrop.SetAllowDrop(_editor, true);
        DragDrop.AddDragOverHandler(_editor, OnEditorDragOver);
        DragDrop.AddDropHandler(_editor, OnEditorDrop);

        // 安装 AvaloniaEdit 自带的查找/替换面板（Ctrl+F 打开、Esc 关闭）。
        _searchPanel = SearchPanel.Install(_editor);

        // 初始化时若对象树已绑定，立刻构建一次对象名缓存，避免首次显示无高亮。
        RefreshDbObjectCache();

        // 注册到活动实例列表（弱引用，自动 GC 失效的实例）
        lock (_liveInstances) { _liveInstances.Add(new WeakReference<SqlEditor>(this)); }
    }

    private void ScheduleFunctionHint()
    {
        if(_functionHintTimer is null||!this.IsAttachedToVisualTree())return;
        if(CompletionMode!=SqlCompletionModes.Automatic){ClearFunctionHint();return;}
        _functionHintTimer.Stop();
        _functionHintTimer.Start();
    }

    private void ClearFunctionHint()
    {
        _functionHintTimer?.Stop();
        if(_functionHintPanel is not null)_functionHintPanel.IsVisible=false;
        if(_functionHintText is not null)_functionHintText.Text=string.Empty;
    }

    private void RefreshFunctionHint()
    {
        if(_editor is null||_functionHintPanel is null||_functionHintText is null||!this.IsAttachedToVisualTree())return;
        if(CompletionMode==SqlCompletionModes.Disabled){ClearFunctionHint();return;}
        var help=_editor.SelectionLength==0?SqlCompletion.AnalyzeFunctionHelp(_editor.Text,_editor.CaretOffset,CompletionDialect()):null;
        if(help is null){ClearFunctionHint();return;}
        _functionHintText.Text=help.Text;
        ToolTip.SetTip(_functionHintPanel,help.Text);
        _functionHintPanel.IsVisible=true;
    }

    private void OnTextEntering(object? sender, TextInputEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.Text) && !IsIdentifierCharacter(e.Text[0]))
        {
            _completionRequested=false;
            _completionWindow?.Close();
        }
    }

    private void OnTextEntered(object? sender, TextInputEventArgs e)
    {
        if (e.Text is null || e.Text.Length == 0)
            return;
        char c = e.Text[0];
        // 标识符触发关键字/对象补全；点号触发表字段补全，不会展示全量关键字。
        if (IsIdentifierCharacter(c) || c is '.' or '(' or ',' or '=' or '<' or '>' or '[' or '"' or '`' || char.IsWhiteSpace(c))
        {
            ShowCompletion(autoTriggered: true);
        }
    }

    private long _chordUntil;
    private void OnDocumentShortcut(object? sender, KeyEventArgs e)
    {
        if (IsFromSearchPanel(e) || e.Handled) { _chordUntil = 0; return; }
        if(e.Key==Key.Escape){ClearFunctionHint();CancelPendingCompletion();}
        bool primary = e.KeyModifiers == KeyModifiers.Control ||
            (OperatingSystem.IsMacOS() && e.KeyModifiers == KeyModifiers.Meta);
        bool pending = _chordUntil > Environment.TickCount64;
        if (e.Key is Key.LeftCtrl or Key.RightCtrl or Key.LWin or Key.RWin) return;
        _chordUntil = 0;
        if (primary && e.Key == Key.K)
        {
            _completionRequested = false; _completionWindow?.Close();
            _chordUntil = Environment.TickCount64 + 2500;
        }
        else if (primary && e.Key is Key.OemQuestion or Key.Divide) ChangeLineComments(null);
        else if (pending && primary && e.Key == Key.C) ChangeLineComments(true);
        else if (pending && primary && e.Key == Key.U) ChangeLineComments(false);
        else if (pending && primary && e.Key == Key.D) FormatCore(documentOnly: true);
        else if (pending && primary && e.Key == Key.F)
        {
            if (_editor?.TextArea.Selection.IsEmpty == false) Format();
        }
        else if (!(pending && e.Key == Key.Escape)) return;
        e.Handled = true;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        // 查找/替换面板打开时是 TextArea 的可视子元素，其搜索框的按键同样会冒泡到这里；
        // 面板自己的 Enter / Esc / F3 由 AvaloniaEdit 处理，其余按键不应触发编辑器命令。
        if (IsFromSearchPanel(e))
        {
            return;
        }

        if (e.Key == Key.Space && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            if(CompletionMode==SqlCompletionModes.Disabled)return;
            ShowCompletion(autoTriggered: false);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            ClearFunctionHint();
            _completionRequested = false;
            if (_completionWindow is not null)
            {
                _completionWindow.Close();
                return;
            }
        }

        if (TryHandleEditShortcut(e))
        {
            e.Handled = true;
        }
    }

    /// <summary>
    /// 编辑器快捷键（对齐 SSMS / DBeaver / DataGrip 的常用键位）。
    /// 返回 true 表示已消费该按键；Ctrl+F 等由 SearchPanel 自身处理，此处不再接管。
    /// </summary>
    private bool TryHandleEditShortcut(KeyEventArgs e)
    {
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        bool alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);

        switch (e.Key)
        {
            case Key.Enter when ctrl && !shift:  // Ctrl+Enter：执行选中 SQL（DBeaver）
                RaiseCommand(SqlEditorCommandKind.Execute);
                return true;
            case Key.Enter when ctrl && shift:   // Ctrl+Shift+Enter：在新标签执行选中 SQL
                RaiseCommand(SqlEditorCommandKind.ExecuteInNewTab);
                return true;
            case Key.L when ctrl && !shift:      // Ctrl+L：显示执行计划（SSMS）
                RaiseCommand(SqlEditorCommandKind.Explain);
                return true;
            case Key.L when ctrl && shift:       // Ctrl+Shift+L：转小写（SSMS）
                ChangeSelectionCase(upper: false);
                return true;
            case Key.S when ctrl && shift:       // Ctrl+Shift+S：保存到脚本库
                RaiseCommand(SqlEditorCommandKind.SaveToLibrary);
                return true;
            case Key.F when ctrl && shift:       // Ctrl+Shift+F：美化 SQL（选区优先）
                Format();
                return true;
            case Key.R when ctrl && !shift:      // Ctrl+R：打开查找/替换面板（展开替换行）
                OpenSearchPanel(replaceMode: true);
                return true;
            case Key.C when ctrl && shift:       // Ctrl+Shift+C：注释 / 取消注释行
                ChangeLineComments(null);
                return true;
            case Key.U when ctrl && shift:       // Ctrl+Shift+U：转大写（SSMS）
                ChangeSelectionCase(upper: true);
                return true;
            case Key.D when ctrl && !shift:      // Ctrl+D：复制当前行 / 选区（DataGrip）
                DuplicateLineOrSelection();
                return true;
            case Key.K when ctrl && shift:       // Ctrl+Shift+K：删除行（VS Code）
                DeleteLines();
                return true;
            case Key.Up when alt:                // Alt+↑：行上移
                MoveSelectedLines(up: true);
                return true;
            case Key.Down when alt:              // Alt+↓：行下移
                MoveSelectedLines(up: false);
                return true;
        }

        return false;
    }

    private void ShowCompletion(bool autoTriggered, bool refresh = false)
    {
        if (_editor is null || _editor.SelectionLength>0 || !this.IsAttachedToVisualTree() || CompletionMode==SqlCompletionModes.Disabled) return;
        if(autoTriggered&&CompletionMode==SqlCompletionModes.Manual&&(!refresh||!_completionRequested))return;
        if(!autoTriggered)
        {
            // Explicit retry can recover from transient timeout or queue
            // pressure; normal typing does not repeatedly retry denials.
            bool cleared=false;
            foreach(var key in _completionObjects.Where(kv=>kv.Value.Length==0).Select(kv=>kv.Key).ToArray())
                cleared|=_completionObjects.Remove(key);
            foreach(var key in _columnCompletionCache.Where(kv=>kv.Value.Count==0).Select(kv=>kv.Key).ToArray())
                cleared|=_columnCompletionCache.Remove(key);
            if(cleared)_completionCandidateCache.Clear();
            RefreshFunctionHint();
        }
        if (_completionWindow is not null && autoTriggered && !refresh) return;
        var context = AnalyzeCompletion();
        if (context is null)
        {
            _completionWindow?.Close();
            _completionRequested = false;
            return;
        }
        if (autoTriggered && !refresh && context.Prefix.Length == 0 && !context.AfterDot && !context.TriggerAtBoundary) return;
        _activeCompletionContext=context;
        _completionRequested = true;
        _completionWindow?.Close();
        _completionRequested = true;

        var catalog = GetCompletionCatalog();
        // 候选对象与上下文绑定且不可变；同一上下文（同一表引用/前缀方向）下复用，
        // 避免无匹配标识符逐字输入时反复构造全部候选与描述字符串。
        string candidateKey = BuildCompletionCandidateKey(context);
        if (!_completionCandidateCache.TryGetValue(candidateKey, out var candidates))
        {
            candidates = GetCompletionCandidates(context, catalog)
                .DistinctBy(c => (c.Text, c.Qualifier, c.IsAlias,c.IsFunction)).ToArray();
            PutBounded(_completionCandidateCache,candidateKey,candidates,value=>value.Length,32);
        }

        int matchCount = 0;
        bool exactMatch = false;
        foreach (var candidate in candidates)
        {
            if (!candidate.Text.StartsWith(context.Prefix, StringComparison.OrdinalIgnoreCase)) continue;
            matchCount++;
            if (string.Equals(candidate.Text, context.Prefix, StringComparison.OrdinalIgnoreCase))
                exactMatch = true;
        }
        if (matchCount == 0 || (autoTriggered && matchCount == 1 && exactMatch &&
            !candidates.Any(c=>(c.IsAlias||c.IsFunction) && string.Equals(c.Text,context.Prefix,StringComparison.OrdinalIgnoreCase)))) return;

        var window = new CompletionWindow(_editor.TextArea)
        {
            MinWidth = 280, MaxWidth = 400, MaxHeight = 236,
            StartOffset = context.StartOffset,
            CloseWhenCaretAtBeginning = !context.AfterDot && context.Prefix.Length > 0,
        };
        window.CompletionList.Classes.Add("sql-completion");
        // 让原生过滤器读取引号内的前缀；接受补全时仍替换整个标识符。
        if (context.StartOffset < _editor.Document.TextLength && _editor.Document.GetCharAt(context.StartOffset) is '[' or '"' or '`')
            window.StartOffset++;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_completionWindow, window))
            {
                _completionWindow = null;
                _completionRequested = false;
            }
        };
        foreach (var candidate in candidates) window.CompletionList.CompletionData.Add(candidate);
        _completionWindow = window;
        window.Show();
        window.CompletionList.SelectItem(context.Prefix);
        if (context.Prefix.Length == 0) window.CompletionList.SelectedItem = candidates[0];
    }

    private string BuildCompletionCandidateKey(SqlCompletionContext context)
    {
        var sb = new StringBuilder(96);
        sb.Append(_completionContextVersion).Append('\u001d')
          .Append(ConnectionName).Append('\u001d')
          .Append(DatabaseName).Append('\u001d')
          .Append(context.AfterDot ? '1' : '0')
          .Append(context.ExpectsTable ? '1' : '0')
          .Append(context.ExpectsColumn ? '1' : '0')
          .Append(context.IsUsing?'1':'0')
          .Append('\u001d');
        foreach (var qualifier in context.Qualifiers) sb.Append(qualifier).Append('\u001f');
        sb.Append('\u001d');
        if(context.CommonTableNames is not null)
            foreach(var name in context.CommonTableNames)sb.Append(name.Length).Append(':').Append(name);
        void AppendString(string? value)
        {
            if(value is null)sb.Append("-:");
            else sb.Append(value.Length).Append(':').Append(value);
        }
        int shapeBudget=256;
        void AppendReference(SqlCompletionTable table,int nesting=0)
        {
            if(nesting>16||--shapeBudget<0){sb.Append("!;");return;}
            AppendString(table.Name);AppendString(table.Schema);AppendString(table.Database);AppendString(table.Alias);
            sb.Append(table.CompleteOutput?'1':'0').Append(table.OutputColumns?.Count??-1).Append(':');
            if(table.OutputColumns is not null)foreach(var column in table.OutputColumns)AppendString(column);
            if(table.WildcardSource is not null){sb.Append('*');AppendReference(table.WildcardSource,nesting+1);}
            if(table.ProjectionParts is not null)
            {
                sb.Append('P').Append(table.ProjectionParts.Count).Append(':');
                foreach(var part in table.ProjectionParts)
                {
                    AppendString(part.Name);sb.Append(part.UsingNames?.Count??-1).Append(':');
                    if(part.UsingNames is not null)foreach(var name in part.UsingNames)AppendString(name);
                    sb.Append(part.Sources?.Count??-1).Append(':');
                    if(part.Sources is not null)foreach(var source in part.Sources)AppendReference(source,nesting+1);
                }
            }
            sb.Append(';');
        }
        sb.Append(context.RestrictUnboundQualifier?'1':'0');
        sb.Append(context.Tables.Count).Append(':');
        foreach(var table in context.Tables)AppendReference(table);
        if(context.OuterScopes is not null)
            foreach(var scope in context.OuterScopes)
            {
                sb.Append('^').Append(scope.Count).Append(':');
                foreach(var table in scope)AppendReference(table);
            }
        sb.Append('O');
        if(context.OrderOutputNames is not null)foreach(var column in context.OrderOutputNames)AppendString(column);
        if(context.OrderProjection is not null){sb.Append('S');AppendReference(context.OrderProjection);}
        sb.Append('F').Append(context.CanSuggestFunctions?'1':'0').Append(context.QuotedPrefix?'1':'0')
            .Append((int)context.PredicateHint).Append(':');
        AppendString(context.ActiveFunction);sb.Append(context.ActiveArgument).Append(':');
        sb.Append('D').Append(context.TargetColumnsOnly?'1':'0');
        if(context.UsedTargetColumns is not null)foreach(var column in context.UsedTargetColumns)AppendString(column);
        sb.Append('U');
        if(context.UsedUsingColumns is not null)foreach(var column in context.UsedUsingColumns)AppendString(column);
        return shapeBudget<0?Guid.NewGuid().ToString("N"):sb.ToString();
    }

    /// <summary>按对象树版本号惰性构建补全目录，树变更时自动失效。</summary>
    private SqlCompletionCatalog? GetCompletionCatalog()
    {
        if (_completionCatalogVersion != _completionContextVersion)
        {
            _completionCatalog = SqlCompletionCatalog.Build(ObjectTreeRoots, ConnectionName);
            _completionCatalogVersion = _completionContextVersion;
            _completionCandidateCache.Clear();
        }
        return _completionCatalog;
    }

    private DatabaseType CompletionDialect()
    {
        Enum.TryParse<DatabaseType>(SqlCompletion.Connection(ObjectTreeRoots,ConnectionName)?.Connection?.DatabaseType,true,out var type);
        return type;
    }

    private SqlCompletionContext? AnalyzeCompletion() => _editor is null ? null :
        SqlCompletion.Analyze(_editor.Text,_editor.CaretOffset,CompletionDialect());

    private DbObjectTreeNode? ResolveReference(SqlCompletionTable reference,SqlCompletionContext context,SqlCompletionCatalog? catalog,DatabaseType type)
    {
        var loaded=SqlCompletion.ResolveTable(ObjectTreeRoots,ConnectionName,DatabaseName,reference,catalog);
        var profile=catalog?.Connection.Connection??SqlCompletion.Connection(ObjectTreeRoots,ConnectionName)?.Connection;
        var key=SqlCompletion.Lookup(DatabaseName,profile?.Database,type,reference);
        if(key is null)return null;
        var broad=new SqlCompletionLookup(key.Database,key.Schema,null);
        if(_completionObjects.TryGetValue(key,out var exact)||
            _completionObjects.TryGetValue(broad,out exact)&&exact.Length>0)
        {
            var found=exact.Where(n=>SqlCompletion.IdentifierEquals(n.Name,reference.Name,type) &&
                (key.Schema is null||string.Equals(n.Schema,key.Schema,type is DatabaseType.Postgres or DatabaseType.KingbaseES or DatabaseType.Oracle or DatabaseType.DM?StringComparison.Ordinal:StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
            if(found.Length!=1)return null;
            // Prefer the actual already-expanded tree columns if the confirmed identity matches.
            return loaded is not null && GetColumnCacheKey(loaded)==GetColumnCacheKey(found[0])?loaded:found[0];
        }
        if(loaded is not null && (key.Schema is not null || catalog?.IsScopeComplete(key.Database,null,type)!=false))return loaded;
        if(profile is not null) RequestObjects(key,profile,context);
        return null;
    }

    private void RequestObjects(SqlCompletionLookup key,ConnectionItem profile,SqlCompletionContext context)
    {
        if(!CanReadCompletionMetadata||_loadingObjects.Count>=16||_completionObjects.ContainsKey(key)||!_loadingObjects.Add(key))return;
        _=LoadObjectsAsync(key,profile.Clone(),_completionContextVersion,_completionMetadataLifetime.Token);
    }

    private static Task<IReadOnlyList<DbObjectTreeNode>> ReadCompletionMetadataAsync(
        Func<CancellationToken,Task<IReadOnlyList<DbObjectTreeNode>>> read,CancellationToken token)
        => SqlCompletionMetadataBudget.Shared.ReadAsync(read,token);

    private void CacheObjects(SqlCompletionLookup key,DbObjectTreeNode[] nodes)
    {
        PutBounded(_completionObjects,key,nodes,value=>value.Length,128);
    }

    private void CacheColumns((string Connection,string? Database,string? Schema,string Table,DatabaseObjectType Kind) key,IReadOnlyList<string> columns)
    {
        PutBounded(_columnCompletionCache,key,columns,value=>value.Count,128);
    }

    private static void PutBounded<TKey,TValue>(Dictionary<TKey,TValue> cache,TKey key,TValue value,Func<TValue,int> size,int maxKeys) where TKey:notnull
    {
        const int maxItems=10000;
        cache.Remove(key);
        int count=size(value);
        if(count>maxItems)return;
        int items=cache.Values.Sum(size);
        while(cache.Count>0&&(cache.Count>=maxKeys||items+count>maxItems))
        {
            var oldest=cache.First();
            items-=size(oldest.Value);
            cache.Remove(oldest.Key);
        }
        cache[key]=value;
    }

    private async Task LoadObjectsAsync(SqlCompletionLookup key,ConnectionItem expected,int version,CancellationToken token)
    {
        try
        {
            var service=(Application.Current as global::DatabaseManager.Avalonia.App)?.Services?.GetService(typeof(IDbSchemaService)) as IDbSchemaService;
            if(service is null)return;
            var nodes=await ReadCompletionMetadataAsync(ct=>service.GetCompletionObjectsAsync(expected,key.Database,key.Schema,key.Name,ct),token);
            if(version!=_completionContextVersion||token.IsCancellationRequested)return;
            CacheObjects(key,nodes.Count>5000?Array.Empty<DbObjectTreeNode>():nodes.Where(n=>!n.IsPlaceholder&&n.DatabaseObjectType is DatabaseObjectType.Table or DatabaseObjectType.View
                && string.Equals(n.DatabaseName,key.Database,StringComparison.Ordinal)).ToArray());
            _completionCandidateCache.Clear();
            RefreshActiveCompletion();
        }
        catch
        {
            // Avoid retry storms on an unavailable/denied metadata source. Refreshing
            // the tree or changing the connection clears negative results.
            if(version==_completionContextVersion&&!token.IsCancellationRequested)CacheObjects(key,Array.Empty<DbObjectTreeNode>());
        }
        finally{if(version==_completionContextVersion)_loadingObjects.Remove(key);}
    }

    private void RefreshActiveCompletion()
    {
        if(!_completionRequested||_editor is null||_activeCompletionContext is not { } active)return;
        var current=AnalyzeCompletion();
        if(current is null||current.StartOffset!=active.StartOffset||
            !current.Qualifiers.SequenceEqual(active.Qualifiers,StringComparer.Ordinal))return;
        ShowCompletion(autoTriggered:true,refresh:true);
    }

    private IReadOnlyList<string>? TryReferenceColumns(SqlCompletionTable reference,SqlCompletionContext context,SqlCompletionCatalog? catalog,DatabaseType type)
        => SqlCompletionProjection.ResolveColumns(reference,physical=>
        {
            var table=ResolveReference(physical,context,catalog,type);
            if(table is null)return null;
            _=GetColumnCandidates(table,context,catalog);
            return _columnCompletionCache.TryGetValue(GetColumnCacheKey(table),out var columns)&&columns.Count>0?columns:null;
        },type);

    private IEnumerable<string> ReferenceColumns(SqlCompletionTable reference,SqlCompletionContext context,SqlCompletionCatalog? catalog,DatabaseType type)
        => TryReferenceColumns(reference,context,catalog,type)??Array.Empty<string>();

    private static IEnumerable<IReadOnlyList<SqlCompletionTable>> CompletionScopes(SqlCompletionContext context)
    {
        yield return context.Tables;
        if(context.OuterScopes is not null)
            foreach(var scope in context.OuterScopes)yield return scope;
    }

    private IEnumerable<SqlCompletionData> GetCompletionCandidates(SqlCompletionContext context, SqlCompletionCatalog? catalog)
    {
        var connection = catalog?.Connection ?? SqlCompletion.Connection(ObjectTreeRoots, ConnectionName);
        var profile=connection?.Connection;
        var databaseType=CompletionDialect();
        if(context.TargetColumnsOnly)
        {
            // An INSERT/SET target position must never insert a source
            // qualifier or an alias. SQLite RETURNING is target-only too.
            if(!context.AfterDot&&context.Tables.Count==1)
                foreach(var column in ReferenceColumns(context.Tables[0],context,catalog,databaseType))
                    if(context.UsedTargetColumns?.Any(c=>SqlCompletion.IdentifierEquals(column,c,databaseType))!=true)
                        yield return new(column,"字段：DML 目标列",databaseType);
            yield break;
        }
        if(context.ActiveFunction=="CAST"&&context.ActiveArgument==1&&!context.TargetColumnsOnly)
        {
            // CAST's AS position is a type, not a source field or another
            // routine. Do not scan or guess schema-qualified user types.
            if(!context.AfterDot&&!context.QuotedPrefix)
                foreach(var type in SqlCompletionFunctions.CastTypes(databaseType))
                    yield return new(type,"类型：CAST 目标类型",databaseType,keyword:true,typeName:true);
            yield break;
        }
        if(context.PredicateHint!=SqlPredicateHint.None&&!context.AfterDot&&!context.ExpectsTable)
        {
            foreach(var choice in SqlCompletionFunctions.PredicateChoices(context.PredicateHint,databaseType))
                yield return new(choice,"条件：SQL 谓词",databaseType,keyword:true,predicate:true);
            // An IS [NOT], infix NOT or completed operand position is not
            // a new field name. Keep this list precise.
            yield break;
        }
        if (context.AfterDot && !context.ExpectsTable)
        {
            if(context.Qualifiers.Count==1)
            {
                var references=SqlCompletion.ReferencesForQualifier(context,context.Qualifiers[0],databaseType);
                if(references.Count>0)
                {
                    if(references.Count==1)
                        foreach(var column in ReferenceColumns(references[0],context,catalog,databaseType))
                            yield return new(column,$"字段：{references[0].Alias??references[0].Name}.{column}",databaseType);
                    yield break;
                }
                if(context.Tables.Count>0||context.OuterScopes?.Count>0||context.RestrictUnboundQualifier)yield break;
            }
            if(context.Qualifiers.Count is >0 and <=3)
            {
                var parts=context.Qualifiers;
                var reference=new SqlCompletionTable(parts[^1],parts.Count>=2?parts[^2]:null,parts.Count==3?parts[0]:null,null);
                if(!SqlCompletion.QualifiedSourceVisible(context,reference,DatabaseName,profile?.Database,databaseType))yield break;
                var table=ResolveReference(reference,context,catalog,databaseType);
                if(table is not null)
                    foreach(var column in GetColumnCandidates(table,context,catalog))
                        yield return new(column,$"字段：{table.Schema}.{table.Name}.{column}",databaseType);
                yield break;
            }
        }
        if (context.ExpectsColumn && !context.AfterDot)
        {
            if(context.IsUsing)
            {
                // For a joined left side, only names that occur once in its
                // fully known physical sources can be proven unambiguous.
                // Previously merged USING names are intentionally not guessed.
                if(context.Tables.Count>=2&&(context.Tables.Count==2||
                    context.Tables.All(t=>t.OutputColumns is null&&t.WildcardSource is null&&t.Name.Length>0)))
                {
                    var columns=context.Tables.Select(t=>TryReferenceColumns(t,context,catalog,databaseType)).ToArray();
                    if(columns.All(c=>c is not null))
                    {
                        var comparer=databaseType is DatabaseType.Postgres or DatabaseType.KingbaseES or DatabaseType.Oracle or DatabaseType.DM
                            ?StringComparer.Ordinal:StringComparer.OrdinalIgnoreCase;
                        var left=columns.Take(columns.Length-1).SelectMany(c=>c!).GroupBy(n=>n,comparer)
                            .Where(g=>g.Count()==1).Select(g=>g.Key);
                        foreach(var name in left.Intersect(columns[^1]!,comparer))
                            if(context.UsedUsingColumns?.Any(c=>SqlCompletion.IdentifierEquals(name,c,databaseType))!=true)
                                yield return new(name,"字段：JOIN USING 公共字段",databaseType);
                    }
                }
                yield break;
            }
            if(context.OrderOutputNames is not null)
                foreach(var output in context.OrderOutputNames)
                    yield return new(SqlCompletion.NormalizeIdentifier(output,databaseType),"字段：SELECT 输出别名",databaseType);
            if(context.OrderProjection is not null)
                foreach(var output in ReferenceColumns(context.OrderProjection,context,catalog,databaseType))
                    yield return new(output,"字段：集合查询首分支输出",databaseType);
            var shadowed=new List<string>();
            bool outer=false;
            foreach(var scope in CompletionScopes(context))
            {
                foreach(var reference in scope)
                {
                    var alias=reference.Alias??reference.Name;
                    if(string.IsNullOrEmpty(alias)||shadowed.Any(a=>SqlCompletion.AliasEquals(a,alias,databaseType)))continue;
                    var same=scope.Where(t=>SqlCompletion.AliasEquals(t.Alias??t.Name,alias,databaseType)).ToArray();
                    if(same.Length==1)
                        yield return new(SqlCompletion.NormalizeIdentifier(alias,databaseType),$"别名：{alias} → {reference.Name}",databaseType,
                            aliasToken:alias,afterAlias:()=>Dispatcher.UIThread.Post(()=>ShowCompletion(autoTriggered:true,refresh:true)));
                    // Repeated explicit aliases and duplicate physical
                    // references do not form valid qualified field candidates.
                    if(same.Length>1&&(outer||same.Any(t=>t.Alias is not null)||
                        same.Count(t=>string.Equals(t.Schema,reference.Schema,StringComparison.Ordinal)&&string.Equals(t.Database,reference.Database,StringComparison.Ordinal))>1))continue;
                    string? qualifier=outer||scope.Count>1?reference.Alias??string.Join('.',
                        new[]{reference.Database,reference.Schema,reference.Name}.Where(n=>!string.IsNullOrEmpty(n))):null;
                    foreach(var column in ReferenceColumns(reference,context,catalog,databaseType))
                        yield return new(column,$"字段：{(outer?"外层 ":"")}{alias}.{column}",databaseType,qualifier,qualifierIsSql:true);
                }
                shadowed.AddRange(scope.Select(t=>t.Alias??t.Name).Where(n=>!string.IsNullOrEmpty(n)));
                outer=true;
            }
        }

        if(context.CanSuggestFunctions&&!context.ExpectsTable&&!context.AfterDot&&!context.QuotedPrefix)
        {
            if(context.ActiveFunction=="COUNT"&&context.ActiveArgument==0)
                yield return new("*","函数参数：全部行",databaseType,keyword:true);
            foreach(var function in SqlCompletionFunctions.For(databaseType))
                yield return new(function.Name,$"函数：{function.Signature} · {function.Description}",databaseType,function:function,
                    afterFunction:()=>Dispatcher.UIThread.Post(()=>ShowCompletion(autoTriggered:true,refresh:true)));
        }
        if (!context.ExpectsTable && !context.AfterDot)
            foreach (var keyword in GetSqlKeywords()) yield return new(keyword, "SQL 关键字", databaseType, keyword: true);

        if (context.ExpectsColumn && !context.AfterDot) yield break;
        if(context.ExpectsTable&&!context.AfterDot&&context.CommonTableNames is not null)
            foreach(var name in context.CommonTableNames)
                yield return new(SqlCompletion.NormalizeIdentifier(name,databaseType),$"CTE：{name}",databaseType);
        string? database = context.AfterDot && context.Qualifiers.Count >= 2
            ? SqlCompletion.NormalizeIdentifier(context.Qualifiers[0],databaseType) : DatabaseName;
        bool mysqlDatabase = databaseType == DatabaseType.MySql && context.AfterDot && context.Qualifiers.Count == 1;
        if (mysqlDatabase) database = SqlCompletion.NormalizeIdentifier(context.Qualifiers[0],databaseType);
        database=string.IsNullOrWhiteSpace(database)?profile?.Database:database;
        string? schemaName=context.AfterDot&&!mysqlDatabase&&context.Qualifiers.Count>0
            ?SqlCompletion.NormalizeIdentifier(context.Qualifiers[^1],databaseType):null;
        IEnumerable<DbObjectTreeNode> objects = catalog is not null
            ? catalog.Objects(database)
            : SqlCompletion.Objects(ObjectTreeRoots, ConnectionName, database).OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase);
        if(context.ExpectsTable && profile is not null && !string.IsNullOrWhiteSpace(database)
            && !(databaseType is DatabaseType.Postgres or DatabaseType.KingbaseES &&
                !string.Equals(database,string.IsNullOrWhiteSpace(DatabaseName)?profile.Database:DatabaseName,StringComparison.Ordinal)))
        {
            var key=new SqlCompletionLookup(database,databaseType==DatabaseType.Sqlite && string.Equals(schemaName,"main",StringComparison.OrdinalIgnoreCase)?null:schemaName,null);
            if(_completionObjects.TryGetValue(key,out var discovered)){if(discovered.Length>0)objects=discovered;}
            else if(catalog?.IsScopeComplete(database,schemaName,databaseType)!=true || !objects.Any())
                RequestObjects(key,profile,context);
        }
        foreach (var node in objects)
        {
            bool isPrimaryObject = node.DatabaseObjectType is DatabaseObjectType.Table or DatabaseObjectType.View;
            bool isSecondaryObject = !context.ExpectsTable && !context.AfterDot
                && node.DatabaseObjectType is DatabaseObjectType.Procedure or DatabaseObjectType.Function or DatabaseObjectType.Sequence;
            if (!isPrimaryObject && !isSecondaryObject) continue;
            if (context.AfterDot && !mysqlDatabase && context.Qualifiers.Count>0 &&
                !(databaseType==DatabaseType.Sqlite && string.Equals(schemaName,"main",StringComparison.OrdinalIgnoreCase)) &&
                !SqlCompletion.IdentifierEquals(node.Schema, context.Qualifiers[^1], databaseType)) continue;

            string? qualifier = context.AfterDot || databaseType is DatabaseType.Sqlite or DatabaseType.DuckDB ? null : node.Schema;
            string kind = node.DatabaseObjectType switch
            {
                DatabaseObjectType.Table => "表", DatabaseObjectType.View => "视图", DatabaseObjectType.Procedure => "存储过程",
                DatabaseObjectType.Function => "函数", DatabaseObjectType.Sequence => "序列", _ => "对象",
            };
            string fullName = string.Join('.', new[] { node.DatabaseName, node.Schema, node.Name }.Where(n => !string.IsNullOrWhiteSpace(n)));
            yield return new(node.Name, $"{kind}：{fullName}", databaseType, qualifier);
        }
    }

    private IEnumerable<string> GetColumnCandidates(DbObjectTreeNode table, SqlCompletionContext context, SqlCompletionCatalog? catalog = null)
    {
        var cacheKey = GetColumnCacheKey(table);
        if (_columnCompletionCache.TryGetValue(cacheKey, out var cached)) return cached;
        var folder = table.Children.FirstOrDefault(n => n.NodeType == DbObjectTreeNodeType.ChildFolder
            && n.Name.Equals("Columns", StringComparison.OrdinalIgnoreCase));
        if (folder?.IsLoaded == true)
        {
            var columns = folder.Children.Where(n => n.NodeType == DbObjectTreeNodeType.ChildObject && !n.IsPlaceholder)
                .Select(n => n.Name).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.Ordinal).ToArray();
            CacheColumns(cacheKey,columns);
            _completionCandidateCache.Clear();
            return columns;
        }
        if (CanReadCompletionMetadata && _loadingColumnCompletions.Count<16 && _loadingColumnCompletions.Add(cacheKey))
            _ = LoadColumnCompletionAsync(table, cacheKey, _completionContextVersion,_completionMetadataLifetime.Token);
        return Array.Empty<string>();
    }

    private (string Connection, string? Database, string? Schema, string Table,DatabaseObjectType Kind) GetColumnCacheKey(DbObjectTreeNode table)
        => (ConnectionName, table.DatabaseName, table.Schema, table.Name,table.DatabaseObjectType);

    private async Task LoadColumnCompletionAsync(DbObjectTreeNode table,
        (string Connection, string? Database, string? Schema, string Table,DatabaseObjectType Kind) cacheKey,int version,CancellationToken token)
    {
        try
        {
            var schema = (Application.Current as global::DatabaseManager.Avalonia.App)?.Services?.GetService(typeof(IDbSchemaService)) as IDbSchemaService;
            var expected=SqlCompletion.Connection(ObjectTreeRoots,ConnectionName)?.Connection?.Clone();
            if (schema is null || expected is null || table.DbObject is null || string.IsNullOrWhiteSpace(table.DatabaseName)) return;
            var nodes = await ReadCompletionMetadataAsync(ct=>schema.GetCompletionColumnsAsync(expected,table.DatabaseName,
                table.DbObject,table.DatabaseObjectType==DatabaseObjectType.View,ct),token);
            if (version != _completionContextVersion || token.IsCancellationRequested) return;
            CacheColumns(cacheKey,nodes.Count>5000?Array.Empty<string>():nodes.Where(n => !n.IsPlaceholder && !string.IsNullOrWhiteSpace(n.Name))
                .Select(n => n.Name).Distinct(StringComparer.Ordinal).ToArray());
            _completionCandidateCache.Clear();
            RefreshActiveCompletion();
        }
        catch
        {
            // Cache negative results until a tree/target refresh; do not retry
            // a denied column read for each adjacent caret position.
            if(version==_completionContextVersion&&!token.IsCancellationRequested)
                CacheColumns(cacheKey,Array.Empty<string>());
        }
        finally
        {
            if (version == _completionContextVersion) _loadingColumnCompletions.Remove(cacheKey);
        }
    }

    private static bool IsIdentifierCharacter(char value)
        => char.IsLetterOrDigit(value) || value is '_' or '$' or '#' or '[' or ']' or '"' or '`';

    private static IEnumerable<string> GetSqlKeywords() => new[]
    {
        "SELECT","FROM","WHERE","AND","OR","NOT","IN","IS","LIKE","BETWEEN","JOIN","INNER","LEFT","RIGHT","FULL","OUTER","CROSS","ON","USING","GROUP","BY","HAVING","ORDER","ASC","DESC","LIMIT","OFFSET","UNION","ALL","DISTINCT","INSERT","UPDATE","DELETE","INTO","VALUES","SET","RETURNING","MERGE","WHEN","MATCHED","CONFLICT","DO","NOTHING","CREATE","ALTER","DROP","TABLE","VIEW","INDEX","TRIGGER","PROCEDURE","FUNCTION","DATABASE","SCHEMA","IF","EXISTS","AS","CASE","WHEN","THEN","ELSE","END","PRIMARY","KEY","FOREIGN","REFERENCES","CONSTRAINT","UNIQUE","CHECK","DEFAULT","NULL","EXISTS","EXPLAIN","ANALYZE","WITH","RECURSIVE"
    };

    private sealed class SqlCompletionData(string text, string description, DatabaseType databaseType,
        string? qualifier = null, bool keyword = false, bool qualifierIsSql = false,string? aliasToken=null,Action? afterAlias=null,
        SqlBuiltinFunction? function=null,bool predicate=false,Action? afterFunction=null,bool typeName=false) : ISqlCompletionPresentation
    {
        public string Text => text;
        public string? Qualifier => qualifier;
        public bool IsAlias=>aliasToken is not null;
        public bool IsFunction=>function is not null;
        public object Content => function is not null?function.Signature:aliasToken is not null?aliasToken+".":string.IsNullOrEmpty(qualifier) ? Text : $"{qualifier}.{Text}";
        public string Kind { get; } = typeName?"类型":predicate?"条件":function is not null?"函数":keyword ? "关键字" : description.Split('：', 2)[0];
        public string Detail => description;
        // Inline kind + on-hover detail replace the native always-open side popup.
        public object? Description => null;
        public double Priority => predicate?3:IsAlias?2:IsFunction?0.5:description.StartsWith("字段", StringComparison.Ordinal)||description.StartsWith("CTE",StringComparison.Ordinal) ? 1 : 0;
        public IImage? Image => null;

        public void Complete(TextArea textArea, ISegment completionSegment, EventArgs insertionRequestEventArgs)
        {
            var context = SqlCompletion.Analyze(textArea.Document.Text, textArea.Caret.Offset,databaseType);
            if (context is null) return;
            if(function is not null)
            {
                if(!context.CanSuggestFunctions||context.AfterDot||context.QuotedPrefix||context.TargetColumnsOnly||context.ExpectsTable)return;
                int next=context.EndOffset;
                while(next<textArea.Document.TextLength&&char.IsWhiteSpace(textArea.Document.GetCharAt(next)))next++;
                bool existing=next<textArea.Document.TextLength&&textArea.Document.GetCharAt(next)=='(';
                if(existing)
                {
                    // Replace only the identifier and retain the user's
                    // whitespace, arguments and closing delimiter.
                    int distance=next-context.EndOffset;
                    textArea.Document.Replace(context.StartOffset,context.EndOffset-context.StartOffset,function.Name);
                    int position=context.StartOffset+function.Name.Length+distance+1;
                    if(!function.HasParameters&&position<textArea.Document.TextLength&&textArea.Document.GetCharAt(position)==')')position++;
                    textArea.Caret.Offset=position;
                }
                else
                {
                    textArea.Document.Replace(context.StartOffset,context.EndOffset-context.StartOffset,function.Name+"()");
                    textArea.Caret.Offset=context.StartOffset+function.Name.Length+(function.HasParameters?1:2);
                }
                if(function.HasParameters)afterFunction?.Invoke();
                return;
            }
            if(aliasToken is not null)
            {
                bool dotExists=context.EndOffset<textArea.Document.TextLength&&textArea.Document.GetCharAt(context.EndOffset)=='.';
                textArea.Document.Replace(context.StartOffset,context.EndOffset-context.StartOffset,aliasToken+(dotExists?"":"."));
                textArea.Caret.Offset=context.StartOffset+aliasToken.Length+1;
                afterAlias?.Invoke();
                return;
            }
            string replacement = keyword ? Text : FormatIdentifier(Text, context.StartOffset);
            if (!string.IsNullOrEmpty(qualifier))
                replacement = (qualifierIsSql ? qualifier : SqlDialectHelper.QuoteIdentifier(databaseType, qualifier)) + "." + replacement;
            textArea.Document.Replace(context.StartOffset, context.EndOffset - context.StartOffset, replacement);
            textArea.Caret.Offset = context.StartOffset + replacement.Length;

            string FormatIdentifier(string name, int start)
            {
                char quote = start < textArea.Document.TextLength ? textArea.Document.GetCharAt(start) : '\0';
                if (quote is '[' or '"' or '`')
                    return SqlDialectHelper.QuoteIdentifier(quote == '[' ? DatabaseType.SqlServer : quote == '`' ? DatabaseType.MySql : DatabaseType.Postgres, name);
                if (name.Length > 0 && (char.IsLetter(name[0]) || name[0] == '_')
                    && name.All(c => char.IsLetterOrDigit(c) || c is '_' or '$' or '#')
                    && !ReservedKeywords.Contains(name, StringComparer.OrdinalIgnoreCase)
                    && (databaseType is not (DatabaseType.Postgres or DatabaseType.KingbaseES) || name.All(c => !char.IsUpper(c)))
                    && (databaseType is not (DatabaseType.Oracle or DatabaseType.DM) || name.All(c => !char.IsLower(c)))) return name;
                return SqlDialectHelper.QuoteIdentifier(databaseType, name);
            }
        }
    }

    private void CancelPendingCompletion()
    {
        _completionContextVersion++;
        _completionRequested=false;
        _activeCompletionContext=null;
        _completionWindow?.Close();
        _completionMetadataLifetime.Cancel();
        _completionMetadataLifetime.Dispose();
        _completionMetadataLifetime=new CancellationTokenSource();
        _loadingColumnCompletions.Clear();
        _loadingObjects.Clear();
        _completionCandidateCache.Clear();
    }

    private void ResetCompletionMetadata()
    {
        ClearFunctionHint();
        CancelPendingCompletion();
        _columnCompletionCache.Clear();
        _completionObjects.Clear();
    }

    public void NotifyCompletionSettingsChanged()
    {
        ResetCompletionMetadata();
        if(CompletionMode==SqlCompletionModes.Automatic)ScheduleFunctionHint();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ResetCompletionMetadata();
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>SqlText 属性被外部赋值（打开文件/切换标签）时更新编辑器内容。</summary>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);

        if (e.Property == ObjectTreeRootsProperty || e.Property == ConnectionNameProperty || e.Property == DatabaseNameProperty)
        {
            ResetCompletionMetadata();
            RefreshDbObjectCache();
        }

        if (e.Property != SqlTextProperty)
            return;

        if (_editor is null)
            return;

        var newText = e.NewValue as string ?? string.Empty;
        if (_editor.Document.Text == newText)
            return;

        CancelPendingCompletion();
        _syncing = true;
        try
        {
            _editor.Document.Text = newText;
            _editor.CaretOffset = Math.Min(_editor.CaretOffset, _editor.Document.TextLength);
        }
        finally
        {
            _syncing = false;
        }
    }

    /// <summary>
    /// 重建当前连接的"已加载数据库对象名"与"已加载列名"缓存，供动态着色器命中。
    /// 仅遍历对象树已展开的节点（懒加载语义：未展开的表/列不上色），不发起任何 IO。
    /// </summary>
    private void RefreshDbObjectCache()
    {
        if (ObjectTreeRoots is null || string.IsNullOrWhiteSpace(ConnectionName))
        {
            ApplyLoadedObjectNames(LoadedObjectNameSnapshot.Empty);
            return;
        }

        var connection = ObjectTreeRoots.FirstOrDefault(node =>
            node.NodeType == DbObjectTreeNodeType.Connection &&
            string.Equals(node.Name, ConnectionName, StringComparison.OrdinalIgnoreCase));
        ApplyLoadedObjectNames(LoadedObjectNameSnapshot.Build(connection));
    }

    private void ApplyLoadedObjectNames(LoadedObjectNameSnapshot snapshot)
    {
        // 快照集合由通知方统一构建并共享，编辑器只读引用；演示注入时再写时复制。
        _dbObjectNames = snapshot.ObjectNames;
        _dbColumnNames = snapshot.ColumnNames;
        InvalidateEditorLines();
    }

    /// <summary>供主窗口一次构建、多个编辑器共享的已加载对象名快照。</summary>
    public static LoadedObjectNameSnapshot BuildLoadedObjectSnapshot(DbObjectTreeNode connection)
        => LoadedObjectNameSnapshot.Build(connection);

    private void InvalidateEditorLines()
    {
        if (_editor?.Document is null) return;
        // 触发 LineTransformers 重跑：变更文档 TextLength 不会改变内容但会通知重绘。
        _editor.TextArea.TextView.Redraw();
    }

    /// <summary>将光标定位到数据库返回的错误行，便于用户立即修正 SQL。</summary>
    public void GoToLine(int lineNumber)
    {
        if (_editor is null || lineNumber < 1 || lineNumber > _editor.Document.LineCount)
            return;

        var line = _editor.Document.GetLineByNumber(lineNumber);
        _editor.CaretOffset = line.Offset;
        _editor.TextArea.Caret.BringCaretToView();
        _editor.Focus();
    }

    /// <summary>
    /// 公开给主窗口的对象树展开事件使用：当用户在对象树里展开 Schema / 表后，
    /// 主动调一下让 SqlEditor 重建对象名缓存并重绘。
    /// 传入 connectionName 时仅刷新使用该连接的编辑器；snapshot 可让多个编辑器共享一次遍历结果。
    /// </summary>
    public void NotifyObjectTreeChanged(string? connectionName = null, LoadedObjectNameSnapshot? snapshot = null)
    {
        if (!_initialized) return;
        if (!string.IsNullOrWhiteSpace(connectionName)
            && !string.Equals(ConnectionName, connectionName, StringComparison.OrdinalIgnoreCase))
            return;
        ResetCompletionMetadata();
        if (snapshot is not null)
            ApplyLoadedObjectNames(snapshot);
        else
            RefreshDbObjectCache();
    }

    /// <summary>
    /// 测试/演示用：手动注入一组视为"已加载数据库对象"的名称，
    /// 立即让 DbObjectColorizingTransformer 用红色刷这些标识符。
    /// 生产路径不调用此方法（仅在冒烟截图脚本里使用）。
    /// </summary>
    public void SeedDemoObjectNames(IEnumerable<string> names)
    {
        if (!_initialized) return;
        // 共享快照不可修改，演示注入先写时复制到编辑器私有集合。
        _dbObjectNames = new HashSet<string>(_dbObjectNames, StringComparer.OrdinalIgnoreCase);
        _dbColumnNames = new HashSet<string>(_dbColumnNames, StringComparer.OrdinalIgnoreCase);
        foreach (var n in names ?? Array.Empty<string>())
        {
            if (!string.IsNullOrWhiteSpace(n))
                _dbObjectNames.Add(n);
        }
        // 强制 TextView 重建可见行，让 DocumentColorizingTransformer 重新跑一遍。
        _editor?.TextArea.TextView.Redraw();
    }

    /// <summary>
    /// 测试/演示用：直接把 SQL 文本写入编辑器（绕过 TwoWay 绑定回写，避免被会话恢复覆盖）。
    /// </summary>
    public void SeedDemoSqlText(string sql)
    {
        if (!_initialized || _editor is null) return;
        _syncing = true;
        try
        {
            _editor.Document.Text = sql ?? string.Empty;
            _editor.CaretOffset = 0;
        }
        finally
        {
            _syncing = false;
        }
    }

    /// <summary>从嵌入资源或 Avalonia 资源加载 SQL 高亮定义（带缓存）。</summary>
    private static IHighlightingDefinition? LoadSqlHighlighting()
    {
        if (_cachedHighlighting != null) return _cachedHighlighting;
        // 1) EmbeddedResource 路径（csproj 中 Assets/Sql.xshd 设为 EmbeddedResource）
        try
        {
            var assembly = typeof(SqlEditor).Assembly;
            // 尝试多种命名变体以兼容根命名空间差异
            string[] names = new[]
            {
                "DatabaseManager.Avalonia.Assets.Sql.xshd",
                "DatabaseManager.Avalonia.Assets.Sql.xshd",
                assembly.GetName().Name + ".Assets.Sql.xshd"
            };
            foreach (var n in names.Distinct())
            {
                using var stream = assembly.GetManifestResourceStream(n);
                if (stream != null)
                {
                    using var reader = XmlReader.Create(stream);
                    var def = HighlightingLoader.Load(reader, HighlightingManager.Instance);
                    _cachedHighlighting = def;
                    return def;
                }
            }
        }
        catch { /* ignore, fallback to AssetLoader */ }

        // 2) Avalonia AssetLoader 路径（若 csproj 改为 AvaloniaResource）
        try
        {
            if (global::Avalonia.Platform.AssetLoader.Exists(new Uri("avares://DatabaseManager/Assets/Sql.xshd")))
            {
                using var stream = global::Avalonia.Platform.AssetLoader.Open(new Uri("avares://DatabaseManager/Assets/Sql.xshd"));
                using var reader = XmlReader.Create(stream);
                var def = HighlightingLoader.Load(reader, HighlightingManager.Instance);
                _cachedHighlighting = def;
                return def;
            }
        }
        catch { /* ignore */ }

        return null;
    }

    /// <summary>追加文本到编辑器末尾。</summary>
    public void AppendText(string text)
    {
        if (_editor?.Document is not null)
        {
            _editor.Document.Insert(_editor.Document.TextLength, text ?? string.Empty);
        }
        else
        {
            // 尚未初始化时，直接累加到 SqlText 属性
            SqlText = (SqlText ?? string.Empty) + (text ?? string.Empty);
        }
    }

    /// <summary>在光标处插入文本（供脚本库/查询历史插入片段使用）。</summary>
    public void InsertAtCaret(string text)
    {
        if (_editor?.Document is not null)
        {
            var offset = _editor.CaretOffset;
            _editor.Document.Insert(offset, text ?? string.Empty);
            _editor.CaretOffset = offset + (text?.Length ?? 0);
            _editor.Focus();
        }
        else
        {
            AppendText(text ?? string.Empty);
        }
    }

    /// <summary>获取当前选中的文本。</summary>
    public string GetSelectedText()
    {
        return _editor?.TextArea.Selection.GetText() ?? string.Empty;
    }

    /// <summary>美化当前选中 SQL（无选区则美化全文）。</summary>
    public void Format() => FormatCore(documentOnly: false);

    private void FormatCore(bool documentOnly)
    {
        if (_editor?.Document is null || _editor.IsReadOnly) return;

        var selection = _editor.TextArea.Selection;
        string original;
        int offset;
        int length;

        bool useSelection = !documentOnly && !selection.IsEmpty;
        if (useSelection)
        {
            var seg = selection.SurroundingSegment;
            if (seg is null) return;
            offset = seg.Offset;
            length = seg.Length;
            original = _editor.Document.GetText(offset, length);
        }
        else
        {
            offset = 0;
            length = _editor.Document.TextLength;
            original = _editor.Document.Text;
        }

        if (string.IsNullOrWhiteSpace(original)) return;

        var connection = SqlCompletion.Connection(ObjectTreeRoots, ConnectionName);
        Enum.TryParse<DatabaseType>(connection?.Connection?.DatabaseType, true, out var databaseType);
        // Keep the exact selection boundaries: a formatter may strip the separating
        // space or newline between this fragment and the SQL outside it.
        int lead = useSelection ? original.Length - original.TrimStart().Length : 0;
        int tail = useSelection ? original.Length - original.TrimEnd().Length : 0;
        string fragment = original.Substring(lead, original.Length - lead - tail);
        var formatted = original[..lead] + DatabaseManager.AppCore.Common.SqlFormatter.Format(fragment, databaseType)
            + original[(original.Length - tail)..];
        if (formatted == original) return;

        if (useSelection)
        {
            // A standalone selection may be inside a literal or a comment in the full document.
            var before = _editor.Document.Text;
            var candidate = before[..offset] + formatted + before[(offset + length)..];
            if (!DatabaseConverter.Core.SqlFormattingHelper.HasSameTokens(before, candidate, databaseType)) return;
        }
        int caret = _editor.CaretOffset;
        _editor.Document.Replace(offset, length, formatted);
        if (useSelection) _editor.Select(offset, formatted.Length);
        else _editor.Select(Math.Min(caret, formatted.Length), 0);
    }

    #region 选中文本：右键菜单与编辑辅助

    /// <summary>编辑器抛给宿主的命令（需要连接/服务上下文，控件自身无法完成）。</summary>
    public enum SqlEditorCommandKind
    {
        Execute,
        ExecuteInNewTab,
        Explain,
        SaveToLibrary,
    }

    /// <summary>右键菜单「复制选中 SQL 为…」支持的格式。</summary>
    public enum SqlCopyAsKind
    {
        SingleLine,
        JsonString,
        CSharpString,
    }

    public sealed class SqlEditorCommandEventArgs : EventArgs
    {
        public SqlEditorCommandEventArgs(SqlEditorCommandKind kind, string sql)
        {
            Kind = kind;
            Sql = sql;
        }

        public SqlEditorCommandKind Kind { get; }

        /// <summary>选中文本；无选区时为空字符串，由宿主决定是否回退到全文。</summary>
        public string Sql { get; }
    }

    /// <summary>需要主窗口介入的命令（执行 / 执行计划 / 保存脚本库）。</summary>
    public event EventHandler<SqlEditorCommandEventArgs>? CommandRequested;

    private void RaiseCommand(SqlEditorCommandKind kind)
        => CommandRequested?.Invoke(this, new SqlEditorCommandEventArgs(kind, GetSelectedText()));

    /// <summary>打开查找/替换面板（<paramref name="replaceMode"/> 为 true 时展开替换行）。</summary>
    private void OpenSearchPanel(bool replaceMode)
    {
        if (_searchPanel is null)
        {
            return;
        }

        _searchPanel.IsReplaceMode = replaceMode;
        _searchPanel.Open();
    }

    /// <summary>
    /// 判断事件是否源自查找/替换面板。面板打开时由 AvaloniaEdit 挂到 TextArea 下，
    /// 是编辑器的可视后代，因此其搜索框的按键与右键都会冒泡到编辑器，需要显式排除。
    /// </summary>
    private bool IsFromSearchPanel(RoutedEventArgs e)
    {
        if (_searchPanel is null || e.Source is not Visual source)
        {
            return false;
        }

        for (Visual? current = source; current is not null; current = current.GetVisualParent())
        {
            if (ReferenceEquals(current, _searchPanel))
            {
                return true;
            }

            if (ReferenceEquals(current, _editor))
            {
                break;
            }
        }

        return false;
    }

    #region 拖拽放置（对象树 → SQL 编辑器）

    private void OnEditorDragOver(object? sender, DragEventArgs e)
    {
        if (_editor is null) return;

        var text = e.DataTransfer.TryGetText();
        if (string.IsNullOrEmpty(text))
        {
            e.DragEffects = DragDropEffects.None;
            return;
        }

        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;

        // 将光标定位到鼠标下的文档位置（用户可视反馈：拖到哪插到哪）
        SetCaretFromDragPoint(e.GetPosition(_editor));
    }

    private void OnEditorDrop(object? sender, DragEventArgs e)
    {
        if (_editor is null) return;

        var text = e.DataTransfer.TryGetText();
        if (string.IsNullOrEmpty(text))
            return;

        // 先定位光标到放置点
        SetCaretFromDragPoint(e.GetPosition(_editor));
        InsertAtCaret(text);

        e.Handled = true;
    }

    /// <summary>
    /// 根据拖拽鼠标位置定位光标到编辑器对应位置。
    /// AvaloniaEdit 的 TextView.GetPosition(Point) 返回 TextViewPosition（行/列/可视列），
    /// 再用 TextDocument.GetOffset 转成文档偏移。
    /// </summary>
    private void SetCaretFromDragPoint(Point position)
    {
        if (_editor is null) return;

        var textView = _editor.TextArea.TextView;
        // 将编辑器坐标转为 TextView 坐标（减去滚动偏移）
        var posInTextView = position - new Vector(textView.ScrollOffset.X, textView.ScrollOffset.Y);
        var tvPos = textView.GetPosition(posInTextView);
        if (!tvPos.HasValue) return;

        var doc = _editor.Document;
        var offset = doc.GetOffset(tvPos.Value.Line, tvPos.Value.Column);
        // 钳制到有效范围
        offset = Math.Clamp(offset, 0, doc.TextLength);
        _editor.CaretOffset = offset;
    }

    #endregion

    private void OnEditorContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (_editor is null || IsFromSearchPanel(e))
        {
            return;
        }

        // 与对象树/结果网格一致：显式 Open，避免首次右键不弹出。
        var menu = BuildContextMenu();
        menu.Open(_editor);
        e.Handled = true;
    }

    /// <summary>构建编辑器右键菜单（对齐 SSMS / DBeaver 的常用项）。</summary>
    private ContextMenu BuildContextMenu()
    {
        var menu = new ContextMenu();
        if (_editor is null)
        {
            return menu;
        }

        bool hasSelection = !_editor.TextArea.Selection.IsEmpty;

        void AddItem(string header, Action action, KeyGesture? gesture = null, bool enabled = true)
        {
            var item = new MenuItem { Header = header, IsEnabled = enabled, InputGesture = gesture };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }

        AddItem("执行选中 SQL", () => RaiseCommand(SqlEditorCommandKind.Execute), Gesture(Key.Enter, control: true), hasSelection);
        AddItem("在新标签执行选中 SQL", () => RaiseCommand(SqlEditorCommandKind.ExecuteInNewTab), Gesture(Key.Enter, control: true, shift: true), hasSelection);
        AddItem("显示执行计划", () => RaiseCommand(SqlEditorCommandKind.Explain), Gesture(Key.L, control: true));
        AddItem("保存选中到脚本库", () => RaiseCommand(SqlEditorCommandKind.SaveToLibrary), Gesture(Key.S, control: true, shift: true), hasSelection);

        menu.Items.Add(new Separator());

        AddItem("美化 SQL（选区优先）", Format, Gesture(Key.F, control: true, shift: true));
        AddItem("格式化全文  (Ctrl+K, Ctrl+D)", () => FormatCore(documentOnly: true));
        AddItem("仅格式化选区  (Ctrl+K, Ctrl+F)", Format, enabled: hasSelection);
        AddItem("查找 / 替换…", () => OpenSearchPanel(replaceMode: true), Gesture(Key.F, control: true));

        menu.Items.Add(new Separator());

        AddItem("撤销", () => _editor.Undo(), Gesture(Key.Z, control: true), _editor.CanUndo);
        AddItem("恢复", () => _editor.Redo(), Gesture(Key.Z, control: true, shift: true), _editor.CanRedo);

        menu.Items.Add(new Separator());

        AddItem("剪切", () => _editor.Cut(), Gesture(Key.X, control: true), hasSelection);
        AddItem("复制", () => _editor.Copy(), Gesture(Key.C, control: true), hasSelection);
        AddItem("粘贴", () => _editor.Paste(), Gesture(Key.V, control: true));
        AddItem("全选", () => _editor.SelectAll(), Gesture(Key.A, control: true));

        menu.Items.Add(new Separator());

        AddItem("切换行注释", () => ChangeLineComments(null), Gesture(Key.OemQuestion, control: true));
        AddItem("注释行  (Ctrl+K, Ctrl+C)", () => ChangeLineComments(true));
        AddItem("取消注释行  (Ctrl+K, Ctrl+U)", () => ChangeLineComments(false));
        AddItem("选中内容转大写", () => ChangeSelectionCase(upper: true), Gesture(Key.U, control: true, shift: true), hasSelection);
        AddItem("选中内容转小写", () => ChangeSelectionCase(upper: false), Gesture(Key.L, control: true, shift: true), hasSelection);
        AddItem("增加缩进", () => IndentSelection(indent: true));
        AddItem("减少缩进", () => IndentSelection(indent: false));

        menu.Items.Add(new Separator());

        AddItem("复制当前行 / 选区", DuplicateLineOrSelection, Gesture(Key.D, control: true));
        AddItem("删除当前行", DeleteLines, Gesture(Key.K, control: true, shift: true));
        AddItem("行上移", () => MoveSelectedLines(up: true), Gesture(Key.Up, alt: true));
        AddItem("行下移", () => MoveSelectedLines(up: false), Gesture(Key.Down, alt: true));

        menu.Items.Add(new Separator());

        var copyAsMenu = new MenuItem { Header = "复制选中 SQL 为…", IsEnabled = hasSelection };
        foreach (var (label, kind) in new[]
                 {
                     ("压缩为一行", SqlCopyAsKind.SingleLine),
                     ("JSON 字符串", SqlCopyAsKind.JsonString),
                     ("C# 字符串字面量", SqlCopyAsKind.CSharpString),
                 })
        {
            var captured = kind;
            var item = new MenuItem { Header = label };
            item.Click += async (_, _) => await CopySqlAsAsync(captured);
            copyAsMenu.Items.Add(item);
        }

        menu.Items.Add(copyAsMenu);

        return menu;
    }

    private static KeyGesture? Gesture(Key key, bool control = false, bool shift = false, bool alt = false)
    {
        var modifiers = KeyModifiers.None;
        if (control) modifiers |= KeyModifiers.Control;
        if (shift) modifiers |= KeyModifiers.Shift;
        if (alt) modifiers |= KeyModifiers.Alt;
        return modifiers == KeyModifiers.None ? null : new KeyGesture(key, modifiers);
    }

    /// <summary>把选中的 SQL 以指定形式复制到剪贴板。</summary>
    private async Task CopySqlAsAsync(SqlCopyAsKind kind)
    {
        if (!await TryCopySqlAsAsync(kind) && kind == SqlCopyAsKind.SingleLine && GetSelectedText().Length > 0 && TopLevel.GetTopLevel(this) is Window owner)
        {
            await Ursa.Controls.MessageBox.ShowAsync(owner, "无法确认压缩后仍是相同的 SQL。剪贴板未改变，请改用普通复制。", "单行复制",
                Ursa.Controls.MessageBoxIcon.Information, Ursa.Controls.MessageBoxButton.OK);
        }
    }

    internal async Task<bool> TryCopySqlAsAsync(SqlCopyAsKind kind)
    {
        var result = FormatSelectionForCopy(kind);
        if (result is null || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return false;
        await clipboard.SetTextAsync(result);
        return true;
    }

    internal string? FormatSelectionForCopy(SqlCopyAsKind kind)
    {
        var text = GetSelectedText();
        if (string.IsNullOrEmpty(text))
            return null;

        return kind switch
        {
            SqlCopyAsKind.SingleLine => TrySingleLine(text),
            SqlCopyAsKind.JsonString => $"\"{JsonEncodedText.Encode(text)}\"",
            // 逐行原样保留的 C# 逐字字符串
            SqlCopyAsKind.CSharpString => "@\"" + text.Replace("\"", "\"\"") + "\"",
            _ => text,
        };

    }

    private string? TrySingleLine(string text)
    {
        // Keep inline whitespace, including spaces in values and quoted identifiers.
        if (text.IndexOfAny(['\r','\n']) < 0) return text;
        if (text.Length > 1024 * 1024) return null;
        var trimmed = text.Trim();
        if (!Regex.IsMatch(trimmed, @"^(?:SELECT|WITH|INSERT|UPDATE|DELETE|MERGE|VALUES)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return null;
        // Client scripts, line comments, literal continuation and multiline quoted tokens
        // can depend on physical lines. Fail closed rather than produce different SQL.
        if (trimmed.TrimEnd(';').Contains(';') || text.Contains("--") || text.Contains('#') || text.Contains("/*") ||
            text.Contains('\\') || Regex.IsMatch(text, @"\$(?:[\w]+)?\$|'\s*[\r\n]\s*'|(?im:^[ \t]*(?:GO\b|/\s*$))", RegexOptions.NonBacktracking)) return null;
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        foreach (var line in lines)
            if (line.Count(c => c == '\'') % 2 != 0 || line.Count(c => c == '"') % 2 != 0 ||
                line.Count(c => c == '`') % 2 != 0 || line.Count(c => c == '[') != line.Count(c => c == ']'))
                return null;
        var candidate = string.Join(" ", lines.Select(l => l.Trim(' ', '\t')).Where(l => l.Length != 0));
        var connection = SqlCompletion.Connection(ObjectTreeRoots, ConnectionName);
        Enum.TryParse<DatabaseType>(connection?.Connection?.DatabaseType, true, out var type);
        return DatabaseConverter.Core.SqlFormattingHelper.HasSameTokens(text, candidate, type) ? candidate : null;
    }

    /// <summary>注释或取消注释选区覆盖的行（无选区则为光标所在行）。</summary>
    private void ChangeLineComments(bool? comment)
    {
        if (_editor?.Document is not { } doc || _editor.IsReadOnly) return;
        var (first, last) = GetSelectedLineRange();
        bool mysql = string.Equals(SqlCompletion.Connection(ObjectTreeRoots, ConnectionName)?.Connection?.DatabaseType,
            "MySql", StringComparison.OrdinalIgnoreCase);
        var lines = new List<(int Offset, int Prefix)>();
        for (int n = first; n <= last; n++)
        {
            var line = doc.GetLineByNumber(n); string text = doc.GetText(line);
            int indent = 0; while (indent < text.Length && text[indent] is ' ' or '\t') indent++;
            if (indent == text.Length) continue;
            string body = text[indent..];
            lines.Add((line.Offset + indent, body.StartsWith("-- ", StringComparison.Ordinal) ? 3 :
                body.StartsWith("--", StringComparison.Ordinal) && (!mysql || body.Length == 2 || char.IsWhiteSpace(body[2]) || char.IsControl(body[2])) ? 2 : 0));
        }
        bool add = comment ?? lines.Any(l => l.Prefix == 0);
        var selection = _editor.TextArea.Selection.SurroundingSegment;
        int start = selection?.Offset ?? _editor.CaretOffset, end = selection?.EndOffset ?? start;
        bool backwards = start != end && _editor.CaretOffset == start;
        static int Move(int position, int at, int remove, int insert) =>
            position < at ? position : Math.Max(at, position - remove) + insert;
        using (doc.RunUpdate())
        {
            for (int i = lines.Count - 1; i >= 0; i--)
            {
                var (offset, prefix) = lines[i];
                if (add != (prefix == 0)) continue;
                doc.Replace(offset, prefix, add ? "-- " : "");
                start = Move(start, offset, prefix, add ? 3 : 0);
                end = Move(end, offset, prefix, add ? 3 : 0);
            }
        }
        _editor.TextArea.Selection = Selection.Create(_editor.TextArea, backwards ? end : start, backwards ? start : end);
        _editor.CaretOffset = backwards ? start : end;
    }

    /// <summary>选区或光标处标识符的大小写转换。</summary>
    private void ChangeSelectionCase(bool upper)
    {
        if (_editor?.Document is null)
        {
            return;
        }

        var document = _editor.Document;
        var selection = _editor.TextArea.Selection;
        if (!selection.IsEmpty)
        {
            var segment = selection.SurroundingSegment;
            if (segment is null)
            {
                return;
            }

            var original = document.GetText(segment);
            var converted = upper ? original.ToUpperInvariant() : original.ToLowerInvariant();
            if (converted == original)
            {
                return;
            }

            document.Replace(segment.Offset, segment.Length, converted);
            _editor.Select(segment.Offset, converted.Length);
            return;
        }

        // 无选区：作用于光标处的 SQL 标识符（与补全的词边界规则一致）
        int caret = _editor.CaretOffset;
        int start = caret;
        int end = caret;
        while (start > 0 && IsIdentifierCharacter(document.GetCharAt(start - 1)))
        {
            start--;
        }

        while (end < document.TextLength && IsIdentifierCharacter(document.GetCharAt(end)))
        {
            end++;
        }

        if (end <= start)
        {
            return;
        }

        var word = document.GetText(start, end - start);
        var convertedWord = upper ? word.ToUpperInvariant() : word.ToLowerInvariant();
        document.Replace(start, end - start, convertedWord);
        _editor.CaretOffset = start + convertedWord.Length;
    }

    /// <summary>选区各行增加/减少两个空格缩进。</summary>
    private void IndentSelection(bool indent)
    {
        var (first, last) = GetSelectedLineRange();
        ModifyLines(first, last, text =>
        {
            if (indent)
            {
                return "  " + text;
            }

            if (text.StartsWith("  ", StringComparison.Ordinal))
            {
                return text[2..];
            }

            return text.StartsWith(' ') || text.StartsWith('\t') ? text[1..] : text;
        });
    }

    /// <summary>原地复制选区；无选区时整行复制插入到下一行（DataGrip Ctrl+D）。</summary>
    private void DuplicateLineOrSelection()
    {
        if (_editor?.Document is null)
        {
            return;
        }

        var document = _editor.Document;
        if (!_editor.TextArea.Selection.IsEmpty)
        {
            var segment = _editor.TextArea.Selection.SurroundingSegment;
            if (segment is not null)
            {
                document.Insert(segment.EndOffset, document.GetText(segment));
            }

            return;
        }

        var line = document.GetLineByOffset(_editor.CaretOffset);
        var newline = GetNewLine();
        var content = document.GetText(line);
        document.Insert(line.EndOffset, newline + content);
        _editor.CaretOffset = line.EndOffset + newline.Length + content.Length;
    }

    /// <summary>删除选区覆盖的行（无选区则删除光标所在行）。</summary>
    private void DeleteLines()
    {
        if (_editor?.Document is null)
        {
            return;
        }

        var document = _editor.Document;
        var (first, last) = GetSelectedLineRange();
        for (int i = last; i >= first; i--)
        {
            if (i > document.LineCount)
            {
                continue;
            }

            var line = document.GetLineByNumber(i);
            if (line.NextLine is null)
            {
                // 末行没有行尾换行符：连带删掉上一行的换行，避免留下空行
                int from = line.PreviousLine?.EndOffset ?? line.Offset;
                document.Remove(from, line.EndOffset - from);
            }
            else
            {
                document.Remove(line.Offset, line.TotalLength);
            }
        }

        _editor.TextArea.ClearSelection();
    }

    /// <summary>选区所列整块行上移/下移一行（Alt+↑ / Alt+↓）。</summary>
    private void MoveSelectedLines(bool up)
    {
        if (_editor?.Document is null)
        {
            return;
        }

        var document = _editor.Document;
        var (first, last) = GetSelectedLineRange();
        if (up ? first <= 1 : last >= document.LineCount)
        {
            return;
        }

        var lines = Enumerable.Range(1, document.LineCount)
            .Select(number => document.GetText(document.GetLineByNumber(number)))
            .ToList();

        var block = lines.GetRange(first - 1, last - first + 1);
        lines.RemoveRange(first - 1, block.Count);
        lines.InsertRange(up ? first - 2 : first, block);

        var newFirst = up ? first - 1 : first + 1;
        var newLast = up ? last - 1 : last + 1;

        document.Text = string.Join(GetNewLine(), lines);

        var startLine = document.GetLineByNumber(newFirst);
        var endLine = document.GetLineByNumber(newLast);
        _editor.Select(startLine.Offset, endLine.EndOffset - startLine.Offset);
    }

    /// <summary>当前选区覆盖的行号区间（起止行）；无选区时为光标所在行。</summary>
    private (int First, int Last) GetSelectedLineRange()
    {
        if (_editor?.Document is null)
        {
            return (1, 1);
        }

        var document = _editor.Document;
        int caretLine = document.GetLineByOffset(Math.Min(_editor.CaretOffset, document.TextLength)).LineNumber;
        if (_editor.TextArea.Selection.IsEmpty)
        {
            return (caretLine, caretLine);
        }

        var segment = _editor.TextArea.Selection.SurroundingSegment;
        if (segment is null)
        {
            return (caretLine, caretLine);
        }

        int first = document.GetLineByOffset(segment.Offset).LineNumber;
        int last = document.GetLineByOffset(segment.EndOffset).LineNumber;

        // 选区正好在换行处结束时，不把下一行算进来（避免整行操作时多选一行）
        if (last > first && document.GetLineByNumber(last).Offset == segment.EndOffset)
        {
            last--;
        }

        return (first, last);
    }

    /// <summary>从后往前逐行改写（保持 offset 有效），并合并为一次撤销步骤。</summary>
    private void ModifyLines(int first, int last, Func<string, string> transform)
    {
        if (_editor?.Document is null)
        {
            return;
        }

        var document = _editor.Document;
        document.BeginUpdate();
        try
        {
            for (int i = last; i >= first; i--)
            {
                var line = document.GetLineByNumber(i);
                var original = document.GetText(line);
                var updated = transform(original);
                if (!string.Equals(updated, original, StringComparison.Ordinal))
                {
                    document.Replace(line.Offset, line.Length, updated);
                }
            }
        }
        finally
        {
            document.EndUpdate();
        }
    }

    private static string InsertAfterIndent(string line, string insert)
    {
        int index = 0;
        while (index < line.Length && (line[index] == ' ' || line[index] == '\t'))
        {
            index++;
        }

        return string.Concat(line.AsSpan(0, index), insert, line.AsSpan(index));
    }

    private string GetNewLine()
    {
        if (_editor?.Document is null)
        {
            return "\n";
        }

        var document = _editor.Document;
        for (int i = 0; i < document.TextLength; i++)
        {
            char c = document.GetCharAt(i);
            if (c == '\r')
            {
                return "\r\n";
            }

            if (c == '\n')
            {
                return "\n";
            }
        }

        return "\n";
    }

    #endregion
}
