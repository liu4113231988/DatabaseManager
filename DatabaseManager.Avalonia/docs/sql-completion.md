# SQL 智能提示的上下文匹配

SQL 智能提示优先提高候选准确性，不新增依赖。支持全局自动、仅手动、关闭三档和独立目录读取开关，详见「上线控制及降级」。

| 输入位置 | 提示行为 |
| --- | --- |
| `FROM` / `JOIN` / `UPDATE` / `INTO` 后 | 当前查询数据库的表、视图、可识别的 CTE；不要求提前展开对象树，不混入 SQL 关键字 |
| `FROM public.us` | 按 Schema 筛选表；接受后保留原有 `public.` 前缀 |
| `SELECT u.na FROM public.users AS u` | 将 `u` 解析到对应物理表，提示其字段 |
| `SELECT na FROM public.users`、`WHERE`、`ON`、`GROUP BY`、`ORDER BY`、`HAVING`、`UPDATE SET`、`RETURNING` | 提示当前查询引用表的字段，并保留关键字候选 |
| `WHERE u.`、`JOIN ... ON t.` | 按当前作用域的别名解析字段；选中别名候选可自动插入点号后继续提示字段 |
| `JOIN ... USING (` | 公共字段，不添加限定词；对全部已知物理表的显式多 JOIN 链，只提示左侧出现一次且右表共有的字段，并排除已经使用的名字 |
| `WITH r AS (SELECT id, name AS label ...)`、`FROM (SELECT id AS item_id ...) d` | 提示已知输出列，不把逻辑表误识别成物理同名表 |
| `WITH a AS (SELECT t.* FROM public.items t), b AS (SELECT * FROM a) SELECT b.` | 对确认来源的完整通配符推导列，复用底层表/视图元数据 |
| `SELECT d. FROM (SELECT u.*, o.amount AS total FROM users u JOIN orders o ON ...) d` | 按投影顺序展开明确别名/多表通配符和显式输出名；隐藏重复、不可确认的列名 |
| `SELECT d. FROM (SELECT * FROM users JOIN orders USING (id)) d` | 简单双表 USING 合并字段；PostgreSQL 与 SQLite 依各自规则处理顺序 |
| `SELECT id AS first_id FROM a UNION SELECT id AS other_id FROM b ORDER BY first_` | 集合结果使用首分支输出名；递归 CTE 采用明确列或可确认锚点 |
| `SELECT ... FROM users u CROSS JOIN LATERAL (SELECT u.) d` | PostgreSQL 明确 LATERAL 可见左侧已出现来源；SQL Server/Oracle APPLY 同类处理，非 LATERAL 不继承 |
| `SELECT ... FROM users u WHERE EXISTS (SELECT ... FROM orders o WHERE u.)` | 表达式子查询可访问可见外层别名；同名内层别名遮蔽外层，外层字段插入限定名 |
| `SELECT id AS total_id FROM items ORDER BY total_` | 提示明确 SELECT 输出别名；WHERE 不暴露该别名 |
| `SELECT LOW` / `WHERE LOWER(u.name) = ...` | 当前方言稳定内建函数候选（显示签名和中文说明），Tab/Enter 接受后保留已有括号/参数，缺少括号时一次插入并在参数内定位 |
| `CAST(u.value AS NU` | 明确 AS 类型位置提供当前方言常用内置类型，不猜测用户类型 |
| `COALESCE(u.name, ROUND(u.value, ` | 编辑器底部轻量签名栏显示最近已知函数及当前参数位置；嵌套调用、字面量中的逗号和注释不会串参数 |
| `WHERE id IS ` / `IS NOT ` / `value NOT ` | 仅提示可确认的谓词关键词（如 NULL、NOT NULL、LIKE、IN、BETWEEN；布尔值、ILIKE 随方言），不混入列名 |
| `WHERE id ` / `id BETWEEN 1 ` / `name LIKE 'a%' ` | 已确认操作数提示关系/逻辑谓词，BETWEEN 首值提示 AND，简单已完成条件提示 AND/OR（LIKE 也提示 ESCAPE） |
| `INSERT INTO public.items (id, ` | 只提示目标表尚未选中的列；接受后无表别名，不将括号误识别为表值函数 |
| `UPDATE items i SET value = s.` / `SET id=1, ` | 赋值左侧仅目标列且不限定；右侧/WHERE 可提示已确认 FROM 来源与目标别名 |
| `INSERT ... ON CONFLICT (id, ` / `DO UPDATE SET value=excluded.` | PostgreSQL/SQLite 冲突列及 excluded 虚拟行使用固定目标元数据，冲突索引谓词不会看到 excluded |
| `DELETE FROM items i USING source s WHERE s.` | PostgreSQL USING 是来源关系而非 JOIN USING 字段清单 |
| `INSERT/UPDATE/DELETE ... RETURNING ` | PostgreSQL 目标/已确认来源字段；SQLite 仅未限定的目标字段 |
| `MERGE INTO target t USING source s ON s.` | 单个明确来源的 ON 上下文；WHEN 动作可见性未经证明时不提示字段 |
| 多表字段 | 显示并插入别名或完整表限定名，如 `u.name`、`sales.users.id`，区分同名字段 |
| 注释、单引号字符串、PostgreSQL dollar 字符串 | 不弹出补全，不将其中的 FROM/JOIN 误认作表引用 |

候选范围跟随查询标签的连接和数据库，支持对象浏览器的分组连接。不同语句、UNION 分支和嵌套 SELECT 分开解析；表达式子查询按最近作用域向外查找，内层同名绑定（即便字段还未加载）不退回外层。当前 ON/USING 不暴露后续 JOIN 的表。MySQL 的 `database.table` 与 SQL Server 的 `database.schema.table` 按各自语义定位；PostgreSQL 不为其他数据库的三段引用加载字段。PostgreSQL/Oracle 的标识符大小写与引号区别参与解析。

字段直接复用对象树中已加载的列；未展开表/视图目录时，按名称、数据库和 Schema 精确定位物理对象，再异步读取列；FROM 的目录候选只读取当前目标数据库或明确指定的跨库范围。连接配置快照与已保存 ID/配置不符时拒绝读取。全进程后台最多 4 个真实目录读取、含排队最多 32 个；读取等待总预算 12 秒，支持的目录命令超时为 8 秒。驱动若不响应取消，继续占用并发槽直到实际读取结束，不释放后累积后台任务。不执行编辑器 SQL。请求按连接、数据库、Schema、表名去重，类型化缓存键避免标识符含分隔符时发生冲突。切换数据库、连接或刷新对象树会使旧请求失效；按 Esc、切换设置/目标、外部替换 SQL 或关闭编辑器时取消等待；迟到的数据不得覆盖当前缓存或重新弹窗，已完成的独立缓存可继续复用。对象/列目录缓存各最多 128 个键及 10000 个条目，候选缓存最多 32 键及 10000 项（大候选列表仍可显示而不缓存）；单次超过 5000 个元数据条目的形状保守不使用，避免不完整通配符。

输入标识符、点号、适合补全的空格或表达式边界（例如 WHERE 后空格、ON 后空格、比较符号、USING 左括号）自动触发；Ctrl+Space 手动触发。普通输入交给 AvaloniaEdit 原生过滤，保留完整候选集，取消原有前 80 项限制。输入点号会切换到新的上下文，不会误接受旧关键字。Tab/Enter 接受时替换完整标识符，包含光标后已存在的后缀；保留已输入的引号，并为特殊字符、保留字或区分大小写的对象添加必要引号。

候选描述区分关键字、表、视图和字段，不再将所有项目标成“SQL 关键字”。

## 上线控制及降级

在「设置 → SQL 编辑器」中选择：
- 自动提示（默认）：输入时提供候选；允许目录读取时按需加载表/列。
- 仅手动（Ctrl+Space）：普通输入不自动触发或读取目录，显式手动请求可按需读取。
- 关闭：不弹出候选或函数签名，Ctrl+Space 不触发补全。
- 独立关闭「允许智能提示读取数据库目录」：自动或手动均只使用当前已展开的对象树、关键字、内建函数和可确认的逻辑字段；正常显式展开对象树或执行查询不受影响。手动 Ctrl+Space 可重试当前被拒绝或超时的目录读取，自动输入不持续重试失败请求。

设置持久化至现有 app-settings.json，旧配置默认自动/允许，保存成功后立即作用于现有和新开的编辑器，取消或保存失败不变更。目录读取统一安全引用 SQL 字面量（MySQL 使用与反斜杠模式无关的 UTF-8 十六进制表达式），严格核验真实表/视图和 schema 的列归属。Oracle/DM 严格过滤区分引号 owner 的大小写。目录库名始终按实际名称精确匹配，无已确认当前库时不猜测；MySQL 大小写不明确时采用精确匹配。连接构造器会裁剪首尾空白的数据库名称，补全拒绝此种目标而非连接其他库。

词法定位与候选/签名使用同一规则：PG/Kingbase E 转义字符串、dollar 字符串、MySQL # 注释、Oracle/DM q 引用、SQL Server 独立 GO 行（含计数和行注释）与连续顶层 SELECT 与可确认 DML 边界隔离。未知 MySQL NO_BACKSLASH_ESCAPES/ANSI_QUOTES、SQL Server QUOTED_IDENTIFIER、PG 标准字符串模式以及 MySQL 自定义 DELIMITER/执行型注释等存在歧义时保守不提示；不猜测程序化批次的变量/运行状态。未确认字符串或脚本边界会抑制候选，正常编辑和显式执行不受影响。

## 边界

- 不遍历所有服务器数据库。物理对象按目标数据库/Schema/名称读取；可见对象受当前连接的元数据权限限制。
- 这是针对编辑中不完整 SQL 的轻量分析，不是完整 SQL 语言服务器。CTE、派生表支持可确认的有序投影段（显式列、直接字段、完整 `*` / `alias.*`），多表/混合通配符要等所有来源字段齐全；重复输出名不作为唯一字段提示，不猜测某些数据库自动生成的重名后缀。普通多表及简单双表 USING 补全已知形状，复杂 NATURAL/多次合并/混合逗号 JOIN、未知表达式、无法确认的表函数、无法证明完整宽度的部分列别名列表仍保守（可提示声明前缀，已知剩余列名则保留，但不把未知形状展开为完整通配符）；复合 USING 候选不猜测此前已合并的重复列。集合查询的首个明确 SELECT 确定输出名，不用最后一支；嵌套 WITH/括号集合分支未知时不展开。递归 CTE 声明列优先，否则依靠确定锚点输出，不递归展开自引用。非 LATERAL 派生表、CTE 声明及不确定的 LATERAL/APPLY 不继承外层；明确 PostgreSQL LATERAL 和 SQL Server/Oracle APPLY 只允许左侧已经出现的来源，复杂连接绑定不猜。
- 未指定 Schema 且存在多个同名对象时，不猜测搜索路径；指定 Schema 后再提示字段。PostgreSQL 查询会话可能执行 SET search_path，独立元数据连接不能证明当前会话路径，所以暂不自动选择同名对象。
- DML 目标语法采用保守识别：已验证 PostgreSQL/SQLite 的普通 INSERT/UPDATE/DELETE、UPSERT、RETURNING，PG 单来源 MERGE ON；SQL Server UPDATE 别名通过 FROM 定位（仅语法回归）。复杂多目标 UPDATE/DELETE、MERGE WHEN、SQL Server OUTPUT、其他方言特殊 DML、DML 内复杂关联边界暂不推断。INSERT SELECT 不泄漏目标字段，VALUES 不把目标行当作表达式来源。
- 函数目录为常见稳定内建语法参考，不判断服务器版本、用户同名例程、实际重载及参数类型；不扫描用户函数或执行 SQL。SQL Server/MySQL/Oracle/DM/KingbaseES/DuckDB 仅方言目录与语法检查，实际 PostgreSQL/SQLite 临时实例验证。签名栏不占空间直到有可识别调用，Esc 清除，切库清除；用户自定义函数和查询绑定参数值不猜测。谓词分析不是完整表达式语法（复杂 CASE、特殊操作符等不推断；IS [NOT] DISTINCT FROM 保持表达式上下文，不将 FROM 当作新表）。
- 元数据请求失败不影响 SQL 编辑或执行，不会自动执行编辑器中的 SQL。

## 验证

`SqlCompletionChecks` 在 AppCore 回归执行器中覆盖作用域、别名、分组连接、数据库隔离、跨库语义、引号、注释/字符串和替换区间。

P0 隔离 UI 冒烟使用合成元数据，验证真实 Ctrl+Space/输入事件、超过 80 项的列表过滤、点号切换、Tab 接受、JOIN 同名字段限定、异步字段刷新、缓存复用、WHERE/ON/USING、空格触发、别名插入后字段弹窗、CTE/派生表输出、未展开对象的两级异步获取、关联及遮蔽作用域、通配符链/混合投影复用缓存、ORDER BY 首分支别名、递归锚点、多 JOIN USING、明确 LATERAL 左来源、DML 目标列/赋值左右侧/冲突行/DELETE USING/MERGE ON、内建函数接受与保留括号、嵌套参数签名、谓词边界、切库时丢弃旧结果及 Esc 取消。AppCore 另外使用隔离 SQLite 和 PostgreSQL，验证实际元数据读取、特殊字符对象名、关联子查询、混合通配符、双表 USING（不同方言的列序）、集合分支、递归 CTE 和 PostgreSQL LATERAL 实际查询输出与元数据一致。SQL Server/Oracle APPLY 仅上下文回归，尚未真实实例验证。DML 实际 PostgreSQL/SQLite 临时表测试核对 INSERT/UPDATE FROM/UPSERT/DELETE RETURNING，PG MERGE 和 DELETE USING；在临时数据库验证代表性函数签名和谓词语法；不运行用户编辑器中的 SQL。截图输出为 `artifacts/p0-ui/sql-completion.png`。

```powershell
dotnet build DatabaseManager.Avalonia/DatabaseManager.Avalonia.sln -c Release
dotnet run --project DatabaseManager.Avalonia/DatabaseManager.AppCore.RegressionTests -c Release
dotnet run --project DatabaseManager.Avalonia/DatabaseManager.Avalonia -c Release --no-build -- --smoke --p0
```

上线回归包括真实设置窗口保存后三档模式/目录开关和两个编辑器、Esc/迟到结果、忽略取消的 provider 的全局预算、生成目录 SQL 的特殊字符契约，以及隔离 PG 的同名不同大小写 quoted schema 和实际 DISTINCT FROM。UI 冒烟不连接真实服务器；实际 SQL Server/KingbaseES/MySQL/Oracle/DM/DuckDB 服务器版本、目录权限、会话模式、网络取消行为以及 Windows IME/DPI 等桌面交互仍需对应环境验收。

## 大脚本解析测量

分析前用线性扫描定位光标所在语句，仅对该语句创建词法标记。语句边界跳过引号、行注释、嵌套块注释及 dollar 字符串中的分号，替换区间保持文档绝对偏移。对象树遍历不再为叶节点创建空递归迭代器。

2026-11-02 本机 Release 合成测量（15 次取中位数，不含 UI 绘制/网络）：光标位于末尾 395 字符查询，前面分别放置 1000/10000 条语句。49395 字符脚本解析从 49.01 ms 降到 0.30 ms；490395 字符从 476.32 ms 降到 1.28 ms。490395 字符场景的单次分配由约 137 MB 降到 138 KB。5000 个对象中解析 10 个表引用的分配由约 3.6 MB 降到 14 KB，最终中位数约 4.6–4.9 ms。计时仅用于同机比较，不作为通过阈值；单条很长的 SQL 仍完整解析。

可选测量入口（只运行测量，不运行完整回归）：

```powershell
$env:DBM_TEST_SQL_COMPLETION_PERF = '1'
dotnet run --project DatabaseManager.Avalonia/DatabaseManager.AppCore.RegressionTests -c Release --no-build --no-restore
Remove-Item Env:DBM_TEST_SQL_COMPLETION_PERF
```
