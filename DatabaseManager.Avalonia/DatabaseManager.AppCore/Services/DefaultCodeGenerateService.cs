using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseInterpreter.Utility;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Templating;
using DatabaseManager.Core;
using DatabaseManager.Core.Model;

namespace DatabaseManager.AppCore.Services;

/// <summary>
/// 代码生成服务实现（阶段 5）。接入 <c>DatabaseManager.Core.CodeGenerator</c>。
/// </summary>
public class DefaultCodeGenerateService : ICodeGenerateService
{
    private readonly ITemplateStore _templateStore;

    public DefaultCodeGenerateService(ITemplateStore templateStore)
    {
        _templateStore = templateStore;
    }

    public Task<IReadOnlyList<CodeGenerateTarget>> GetTargetsAsync(
        ConnectionItem connection,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(async () =>
        {
            var dbType = ConnectionHelper.ParseDatabaseType(connection.DatabaseType);
            if (dbType == DatabaseType.Unknown || string.IsNullOrEmpty(connection.Database))
            {
                throw new InvalidOperationException("连接或数据库无效。");
            }

            var interpreter = DbInterpreterHelper.GetDbInterpreter(
                dbType, ConnectionHelper.ToConnectionInfo(connection),
                new DbInterpreterOption { ObjectFetchMode = DatabaseObjectFetchMode.Simple });

            var schemaInfo = await interpreter.GetSchemaInfoAsync(new SchemaInfoFilter
            {
                DatabaseObjectType = DatabaseObjectType.Table | DatabaseObjectType.View,
            });

            var targets = new List<CodeGenerateTarget>();
            foreach (var table in schemaInfo.Tables.OrderBy(t => t.Name))
            {
                targets.Add(new CodeGenerateTarget("Table", table.Name, table.Schema));
            }

            foreach (var view in schemaInfo.Views.OrderBy(v => v.Name))
            {
                targets.Add(new CodeGenerateTarget("View", view.Name, view.Schema));
            }

            return (IReadOnlyList<CodeGenerateTarget>)targets;
        }, cancellationToken);
    }

    public Task<CodeGenerateResultItem> GenerateAsync(
        ConnectionItem connection,
        IReadOnlyList<CodeGenerateTarget> targets,
        string language,
        string? namespaceName,
        bool generateComments,
        string outputFolder,
        Action<string>? onFeedback = null,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(async () =>
        {
            var dbType = ConnectionHelper.ParseDatabaseType(connection.DatabaseType);
            if (dbType == DatabaseType.Unknown || string.IsNullOrEmpty(connection.Database))
            {
                throw new InvalidOperationException("连接或数据库无效。");
            }

            if (targets == null || targets.Count == 0)
            {
                throw new InvalidOperationException("请选择要生成代码的表或视图。");
            }

            var interpreter = DbInterpreterHelper.GetDbInterpreter(
                dbType, ConnectionHelper.ToConnectionInfo(connection),
                new DbInterpreterOption { ObjectFetchMode = DatabaseObjectFetchMode.Details });

            var option = new CodeGenerateOption
            {
                OutputFolder = outputFolder,
                Language = ParseLanguage(language),
                Namespace = namespaceName ?? string.Empty,
                GenerateComments = generateComments,
                Tables = new List<Table>(),
                Views = new List<View>(),
            };

            // 按 (Schema, ObjectType, Name) 精确匹配，避免同名不同 Schema 时把全部 Schema 的对象拉进来。
            var selectedKeys = new HashSet<(string Schema, string Type, string Name)>(
                targets.Select(t => (t.Schema ?? string.Empty, t.ObjectType ?? string.Empty, t.Name ?? string.Empty)));

            var schemaInfo = await interpreter.GetSchemaInfoAsync(new SchemaInfoFilter
            {
                DatabaseObjectType = DatabaseObjectType.Table | DatabaseObjectType.View,
            });

            foreach (var table in schemaInfo.Tables)
            {
                var key = (table.Schema ?? string.Empty, "Table", table.Name ?? string.Empty);
                if (selectedKeys.Contains(key))
                {
                    option.Tables.Add(table);
                }
            }

            foreach (var view in schemaInfo.Views)
            {
                var key = (view.Schema ?? string.Empty, "View", view.Name ?? string.Empty);
                if (selectedKeys.Contains(key))
                {
                    option.Views.Add(view);
                }
            }

            if (option.Tables.Count + option.Views.Count != selectedKeys.Count)
            {
                throw new InvalidOperationException("未能加载所选对象的结构。");
            }

            var generator = new CodeGenerator(interpreter, option, TemplateCodeTemplates.Create(_templateStore));
            var feedback = new FeedbackObserver(onFeedback);
            generator.Subscribe(feedback);

            onFeedback?.Invoke($"开始生成代码（{targets.Count} 个对象，输出目录：{outputFolder}）...");

            Directory.CreateDirectory(outputFolder);
            var stage = Directory.CreateDirectory(Path.Combine(outputFolder, ".dbm-code-" + Guid.NewGuid().ToString("N")));
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            generator.OutputWriter = (name, content) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(['/', '\\', ':']) >= 0 ||
                    Path.GetFileName(name) != name || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    throw new IOException("对象名不能用作输出文件名；请修改命名或分开生成。");
                if (!names.Add(name)) throw new IOException($"多个对象生成同名文件 {name}，请分开生成。");
                File.WriteAllText(Path.Combine(stage.FullName, name), content, System.Text.Encoding.UTF8);
            };
            try
            {
                var result = await generator.Generate(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (result.IsOK)
                {
                    // Never replace existing source files. Detect all known collisions before publishing any new one.
                    foreach (var name in names)
                        if (File.Exists(Path.Combine(outputFolder, name)) || Directory.Exists(Path.Combine(outputFolder, name)))
                            throw new IOException($"输出已存在：{name}。未覆盖原文件，请选择新目录。");
                    cancellationToken.ThrowIfCancellationRequested();
                    int published = 0;
                    try
                    {
                        foreach (var name in names)
                        {
                            File.Move(Path.Combine(stage.FullName, name), Path.Combine(outputFolder, name), overwrite: false);
                            published++;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { throw new IOException($"发布失败，已新建 {published}/{names.Count} 个文件；未覆盖已有文件。{ex.Message}", ex); }
                }
                if (result.IsOK)
                {
                    onFeedback?.Invoke("代码生成完成。");
                    return new CodeGenerateResultItem(true, string.Empty);
                }
                onFeedback?.Invoke($"代码生成失败：{result.Message}");
                return new CodeGenerateResultItem(false, result.Message ?? string.Empty);
            }
            finally
            {
                try { stage.Delete(recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { onFeedback?.Invoke($"临时目录未清理：{stage.FullName}（{ex.Message}）"); }
            }
        }, cancellationToken);
    }

    private static ProgrammingLanguage ParseLanguage(string language)
        => language switch
        {
            "CSharp" => ProgrammingLanguage.CSharp,
            "Java" => ProgrammingLanguage.Java,
            _ => ProgrammingLanguage.CSharp,
        };

    /// <summary>反馈观察者：将 <see cref="FeedbackInfo"/> 消息转发到回调。</summary>
    private sealed class FeedbackObserver : IObserver<FeedbackInfo>
    {
        private readonly Action<string>? _onFeedback;

        public FeedbackObserver(Action<string>? onFeedback)
        {
            _onFeedback = onFeedback;
        }

        public void OnNext(FeedbackInfo value)
        {
            if (!string.IsNullOrWhiteSpace(value.Message))
            {
                _onFeedback?.Invoke(value.Message);
            }
        }

        public void OnError(Exception error)
        {
            _onFeedback?.Invoke(error?.Message ?? string.Empty);
        }

        public void OnCompleted()
        {
        }
    }
}
