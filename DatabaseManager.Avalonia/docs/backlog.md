# 未完成事项与待验收清单

> 本文只记录**尚未完成 / 尚未验收**的工作，是路线图（[Roadmap.md](../../Roadmap.md)）与已交付能力（[README.md](../README.md)）之间的执行跟踪文档。
> 三者各有侧重：README 记录**已经交付**的能力；Roadmap 记录**功能取舍决策**（做 / 不做 / 分期）；本文记录**尚未闭环**的事项。
> 最后更新：2026-12-27。

## 一、待验收（已实现，未经真实环境验证）

> 原则：数据库通用代码不等于全数据库实例验收。SQLite / 本地 PostgreSQL 通过不代表其他方言通过。

### 1.1 数据库实例回归矩阵

| 数据库 | 已实现范围 | 待验收内容 |
| --- | --- | --- |
| SQL Server / MySQL / Oracle | 代码接入，部分计划格式解析 | 真实实例的连接、对象树、查询、数据编辑、备份恢复、迁移、权限逐项验收 |
| KingbaseES V8（PG 兼容） | 阶段 C–F 已完成；**真实 KingbaseES V8 实例（PG 兼容模式）验收通过（2026-12-27）**，`KingbaseSupportStatus.IsInstanceVerified = true` | 仅剩 Windows/Linux 桌面 UI 冒烟记录归档；跨库转换仍按未验证集合拦截，待结构翻译 / 类型映射 / 数据回放验证后再放开 |
| DuckDB | `DuckDB = 7`；`DuckDbInterpreter : PostgresInterpreter`；文件 / 内存 / 只读连接面板；对象类型收窄（Table/View/Sequence/Function） | 真实实例的连接、对象树、查询、数据编辑、脚本生成主链路；跨库转换已被 `UnverifiedConversionTypes` 拦截 |
| 达梦 DM8 | 官方包 `DM.DmProvider 8.3.1.47463`；`DM = 8`；`DmInterpreter : OracleInterpreter`（Schema 即用户、默认端口 5236） | 同上；诊断入口已禁用，跨库转换已拦截 |

### 1.2 PostgreSQL / KingbaseES 性能改写回归

- 对象树表/视图 Simple 模式已由 `information_schema` 包装视图改为 `pg_class` 直查（`relkind r/p/f/v`，Detail 模式不变）。需在真实实例核对表/视图清单与旧版一致，覆盖分区表、外部表与扩展对象排除开关。

### 1.3 UI 手工回归

- 专注模式：F11 / 视图菜单切换，折叠与恢复列宽，状态持久化（`app-settings.json`）。
- 收藏查询：脚本库/历史「仅收藏」筛选、收藏置顶；查询历史 500 条裁剪跳过收藏项。
- 应用内 URI 直达：`dbm://<连接>/<库>/[schema/]<类型>/<对象名>[?rows=N]` 各段缺失时的提示；`?rows` 为保留字段（未接数据预览）。
- 查询历史 SQLite 存储（`Profiles/query-history.db3`）：新增 / 更新 / 最近 / 清理与裁剪规则。
- 对象树就地过滤、结果网格「复制为格式」（CSV / 制表符 / JSON / Markdown / INSERT 各格式转义与空值处理）。
- SQL 编辑器辅助：右键菜单各菜单项、查找/替换面板样式与 Esc 关闭、`Ctrl+Enter` 执行选区、`Ctrl+Shift+Enter` 新标签执行、`Ctrl+L` 执行计划、注释/大小写/缩进/行操作对多行选区的行为，以及多标签场景下命令是否作用于当前标签。
- 查询连接与事务：标签连接隔离、手动提交模式、同连接异步串行、排队取消和分组断开已通过 SQLite 确定性回归；自动提交控件及智能提示已通过 Windows P0 隔离 UI 冒烟。仍需真实服务器验证跨库事务目标、慢查询期间提交/断开、网络中断与提交失败；PostgreSQL 可选检查本轮因未设置 `DBSMOKE_CONNSTR` 而跳过。Linux/macOS 桌面交互仍待验收。
- 智能提示：真实服务器的元数据权限、网络延迟与对象刷新行为仍待验收；CTE/派生表输出列及关联子查询的外层别名尚不推断。已有合成基线只覆盖多语句脚本与已加载对象树，不代表单条超长 SQL 或服务器端性能，见 [sql-completion.md](./sql-completion.md)。
- 新增 UI 流程（2026-11-13，代码级已完成）：模板管理窗口的类别筛选、变量/方言编辑与导入导出；表设计器「分区」Tab、列选择器排序与主键/索引/外键列内联编辑；对象树新建视图/过程/函数按方言生成模板。Windows P0/P2 隔离冒烟已覆盖模板管理示例预览与数据字典最小 DI 回退；仍需表设计器分区/列选择器的人工交互、真实数据库分区元数据回放，以及 Linux 桌面冒烟与截图，见 [验证与冒烟说明](../../docs/smoke/verification.md)。

### 1.4 外部服务联调

- SSH 隧道：真实 SSH 服务端的认证、断线重连联调（当前仅编译与窗口校验，认证建立 15 秒超时）。
- SMTP 通知：真实邮件投递（当前仅配置持久化与失败留日志）。
- AI SQL 助手：真实模型效果验收（当前仅模拟 HTTP 接口契约测试）。

## 二、待启动 / 待推进

### 2.1 KingbaseES 阶段 E / F（真实 V8 实例已验收）

> 2026-11-13：**阶段 E/F 的代码级工作已完成并通过确定性回归**。
> 2026-12-27：**真实 KingbaseES V8 实例（PG 兼容模式）验收已通过**，`KingbaseSupportStatus.IsInstanceVerified` 更新为 `true`，发布标注改为「PG 兼容模式：真实 V8 实例已验证」。

- **阶段 E（已完成的代码级接入）**：
  - 会话 / 锁：`sys_stat_activity` / `sys_locks` / `sys_blocking_pids()` / `sys_terminate_backend(pid)`，缺失时回退 `pg_*`。
  - 用户 / 权限：`sys_catalog.sys_roles` 优先、`pg_catalog.pg_roles` 回退；`information_schema` 读取表/例程授权与角色成员；CREATE/DROP USER、GRANT 复用 PG 兼容语法，写操作仍走现有二次确认。
  - 查询剖析：只读 `EXPLAIN ANALYZE` 输入点、能力门控与错误提示。
  - 备份恢复：新增 `KingbaseBackup`（`sys_dump`）与 `ksql` / `sys_restore` 恢复路径，密码经 `KBPASSWORD` / `PGPASSWORD` 环境变量传递，不写入命令行。
  - 全库搜索与定时任务：显式接入 KingbaseES 双引号标识符、LIKE 转义与 LIMIT；备份白名单放开后定时任务可调用。
  - 非 PG 兼容模式的运维能力仍由 `KingbaseCompatibilityModes.GetAdminFeatureBlockReason` 明确拦截。
- **阶段 F（已完成的代码级门禁）**：
  - `KingbaseStageEFChecks`：能力矩阵、用户/权限 SQL、备份工具识别、模式门控、全库搜索方言与发布状态标注。
  - `DBSMOKE_KINGBASE_CONNSTR` / `DBSMOKE_KINGBASE_ADMIN_CONNSTR` 可选真实实例探针：连接、Unicode、角色/授权、超时；未配置时明确跳过。
  - `KingbaseSupportStatus`：锁定驱动包、默认端口、代码级支持模式与实验性模式；`IsInstanceVerified = true`（V8 实例已验收，2026-12-27）。
- **验收状态**：真实 V8 实例验收已于 2026-12-27 由用户实测确认通过（阶段 C–E 的实例侧待验收项据此关闭）。
- **仍待闭环（非实例阻塞项）**：
  - Windows / Linux 桌面 UI 冒烟记录归档（版本、实例参数、权限、日志、截图与回滚步骤）。
  - 跨库转换仍按 `UnverifiedConversionTypes` 拦截；需完成结构翻译 / 类型映射 / 数据回放验证后再放开。
  - Oracle / MySQL / SQL Server 兼容模式仍为实验性并明确拦截，另行评估。

### 2.2 模板外部化 T2 / T3

> 2026-11-13：**T2/T3 与按方言的 DDL 新建模板已完成代码级交付并通过确定性回归**；剩余是 UI 手工验收与 PDF/Word 模板改造评估。

- **T2 已完成**：`TemplateContext` 提供连接 / 库 / schema / 表 / 列 / 时间 / 方言内置变量；模板管理窗口支持多类别筛选、名称/变量/方言编辑、示例预览、恢复默认；`TemplateTransferService` 按 `{ Version = 1, Payload(Base64 JSON) }` 信封导入导出，含版本、大小、契约、变量与方言校验。
- **T3 已完成**：内置模板清单覆盖 DDL（按方言）、数据字典对象/列、HTML 导出、C#/Java 骨架与循环片段；`DefaultDdlService.GetCreateTemplate` 从模板仓库读取并按 `DatabaseType` 选择 SQL Server / MySQL / Oracle / DM / PostgreSQL / KingbaseES / DuckDB / SQLite 视图模板，SQLite/DuckDB 的例程模板明确拒绝；数据字典与代码生成读取用户覆盖模板。
- **仍待验收**：Windows/Linux 手工验证模板导入导出文件选择器、用户覆盖生效、脚本库重新打开与代码生成结果；PDF / Word 模板改造面大，另行评估。

### 2.3 表设计器遗留

> 2026-12-27：分区 Tab 的分区脚本可由用户编辑并显式执行；SQLite 的约束与列属性修改改为事务内重建表实现。

- 分区 Tab：按 MySQL / Oracle / PostgreSQL / KingbaseES / SQL Server 读取分区摘要、明细与可回放 DDL（含继承分区、分区方案与函数）。除 SQLite / Unknown 外，脚本可编辑并通过 `ExecuteScriptAsync` 在事务内显式执行（失败回滚）；仍不自动生成新增、合并、拆分分区的 ALTER 语句。真实数据库的分区元数据回放与分区 DDL 执行仍待实例验证。
- 列选择器：主键、索引、外键支持候选列选择、添加/移除/上移/下移；`ColumnsDisplay` 为可双向绑定的内联编辑文本，编辑自动标记未保存状态。
- SQLite：支持修改现有表的主键、外键、CHECK 约束及列类型、可空性、默认值，通过「建新表 → 复制同名列数据 → 删旧表 → 重命名 → 重建索引与触发器」在同一事务内完成；保留未命名 UNIQUE 约束、列 COLLATE 与 `WITHOUT ROWID` / `STRICT` 表选项，重建期间关闭外键检查并在提交前校验、结束后恢复。自增列必须保留为单列主键；现有列重命名及计算列/自增属性切换等通用限制不变。

### 2.4 跨平台发布（M7）

- Windows / Linux / macOS 三平台发布包与实机 GUI 启动验证。
- DuckDB 等含 native 依赖的包需声明平台 RID 与版本兼容矩阵。

### 2.5 Windows x64 Native AOT 预览

> 范围与已闭环项见 [native-aot.md](./native-aot.md)。当前为「可发布的受限预览」，不是无告警、全数据库支持。

- 已用 SQLite/SQLCipher 和模拟 SQL Server 目录完成 P0/P2 原生冒烟，并使用独立原生探针验证了 PostgreSQL 18 临时实例。AOT 预览仍排除 DuckDB、达梦、KingbaseES/Kdbndp 和 ODBC。现有验证覆盖及第三方裁剪诊断见 [Native AOT 验收记录](./native-aot.md#当前兼容性)。
- CI 的 `windows-aot` job 在 Windows 上发布并运行原生 P0/P2。发布工作流对解压后的 ZIP 执行同样的检查。常规控制台回归由跨平台构建 job 执行。
- 尚未建立 Oracle / Kdbndp / DM / DuckDB / SqlClient / ODBC 的 AOT 支持矩阵；Oracle 若干认证/钱包路径因可选程序集缺失在 AOT 分析中判定必然抛异常。
- 其他表结构变更、文件格式边界、其他数据库及认证方式待真实实例验收；Linux AOT 不在范围内，正式 CoreCLR 包继续保留。

### 2.6 跨库转换已识别缺口

> 2026-12-07：类型映射、引用符与 PostgreSQL 精度类型已修复并有确定性回归（`DataTypeConversionChecks` / `ScriptFidelityChecks` / `TriggerConversionChecks` / `PostgresRoutineChecks`）。带参数的 PostgreSQL 例程已纳入受限子集。以下为仍存在的缺口。

- ~~MySQL 触发器中 `SET NEW.col = ...` 无法解析（第三方 MySQL 语法包报 `extraneous input '.updated'`）~~（2026-12-27 已修复）：解析前把 `NEW.col` / `OLD.col` 预处理为带引用符标识符，生成后还原记录名并仅引用列名；触发器行记录变量替换改为跳过字符串、注释与引用标识符，避免 `'old='` 被改写成 `':OLD='`；MySQL→SQL Server 因行级记录无法映射到 inserted/deleted 集合被拒绝，MySQL→SQLite 因 SQLite 触发器不能直接改写行记录被拒绝。
- 带参数的 PL/pgSQL 例程已支持「直筒式子集 + `IF`/`ELSIF`/`ELSE` + `WHILE` / 裸 `LOOP` + `EXIT [WHEN]` / 整数 `FOR ... IN a..b` / 隐式游标 `FOR r IN SELECT ...`（仅 Oracle / PostgreSQL 目标） / 简单式与搜索式 `CASE` 语句 + 嵌套 `BEGIN ... END`」（DML / 赋值 / RETURN / DECLARE / 条件分支 / 三类循环 / 多路分支），`RAISE EXCEPTION`（字面量与 `USING MESSAGE = <表达式>`）已支持，正文表达式里的 `||` 拼接按目标改写（T-SQL `+`、MySQL `CONCAT(...)`、Oracle/PG 保留），例程最外层的 `EXCEPTION WHEN OTHERS THEN` 可在 PostgreSQL 目标保留（空处理器补 `NULL;`）；仍不支持具名异常条件（`WHEN unique_violation` / `SQLSTATE`）、嵌套异常块、`RAISE` 的格式参数与 `ERRCODE/DETAIL/HINT`、非致命 `RAISE NOTICE/WARNING`、裸 `RAISE`、`RETURN QUERY`、游标变量与动态 SQL。具名条件需要跨方言错误码映射（PG `unique_violation` ↔ Oracle `DUP_VAL_ON_INDEX`）；格式参数可先改写为消息表达式。
- 生成 Oracle / SQL Server / MySQL 的 `EXCEPTION` 等价块仍需实现整块自动回滚。MySQL 还需在块首声明处理器。
- T-SQL 源的 `BEGIN TRY ... BEGIN CATCH` 解析已修（语法包把 TRY 与 CATCH 两个块都挂在 `sql_clauses()` 上，之前两条语句序列互换并重复）；生成到 Oracle / PostgreSQL 时结构正确，但 `PRINT` 仍映射成 `DBMS_OUTPUT` / `RAISE INFO`，属于"非致命输出"，与 `RAISERROR` 的语义仍需分开评估。
- 隐式游标 `FOR r IN SELECT ...` 目前只支持 Oracle / PostgreSQL：T-SQL 与 MySQL 必须按结果列声明带类型的变量，而列类型不在例程定义里（要读源库元数据），因此拒绝。若后续接入结果集元数据，需要同时处理 `SELECT *` 的展开与 MySQL `DECLARE ... HANDLER FOR NOT FOUND` 的块首声明约束。
- ~~`ORDER BY` 列为待加固项~~（2026-12-27 已修复）：表达式型排序键（`LOWER(a.name) DESC`、`a.x + 1`、CASE 等）现逐词扫描，函数名/关键字/字面量保持原样，列引用逐段加引用符（限定符保持裸名）；含 `::` 的排序键仍保留原文交由 `SourceSyntaxGuard` 拒绝。
- ~~PL/pgSQL 正文里的 `::` 后置转换当前显式拒绝~~（2026-12-27 已修复）：解析前按 PostgreSQL 语法改写为 `CAST(expr AS type)` 并映射目标类型（Oracle `TO_CHAR` / MySQL `CONVERT` / SQL Server `CONVERT`），同步平移 token 坐标保证改写后的变量引用与字面量不被破坏；覆盖 `LANGUAGE sql` 正文、嵌套转换与赋值/INSERT 场景。残留的 `::` / `||` 仍由 `SourceSyntaxGuard` 统一拦截兜底。
- ~~`LANGUAGE sql` 中读取表的正文（`SELECT ... FROM ...`）尚未支持，需要 `RETURN (SELECT ...)` 生成能力。~~（2026-12-27 已修复）：末条单列查询读取表时生成 `RETURN (SELECT ...)` 标量子查询（无行 NULL、多行报错，与 PostgreSQL 一致）；多列、通配符列、CTE / 集合运算与 `SELECT ... INTO` 仍显式拒绝。
- ~~`SELECT ... INTO <变量>` 暂停转换，需实现取得首行、无结果时置空的赋值语义~~（2026-12-27 已修复）：PL/pgSQL 源改写成「目标变量先置 NULL + 单行查询赋值」（Oracle `FETCH NEXT 1 ROWS ONLY` / MySQL `LIMIT 0,1` / SQL Server `TOP 1`），支持多列与嵌套分支；带 OFFSET、CTE/集合运算、通配符列或非正整数字面量 LIMIT 的 `SELECT ... INTO` 仍显式拒绝。
- ~~MySQL 例程生成器不输出参数默认值，带默认值的例程转 MySQL 会被拒绝（保留调用契约优先于覆盖）。~~（2026-12-27 确认）：MySQL 本身不支持参数默认值语法，转 MySQL 时继续显式拒绝而不静默丢弃；SQL Server / Oracle / PostgreSQL 目标正常输出默认值，并修复 Oracle 源参数默认值把 `DEFAULT` 关键字带入输出的问题（原生成 `=DEFAULT100` / `DEFAULT DEFAULT100`）。
- 异常处理器条件已按方言映射（2026-12-27）：Oracle 具名异常（`DUP_VAL_ON_INDEX` / `ZERO_DIVIDE` / `NO_DATA_FOUND` / `TOO_MANY_ROWS`）按 `unique_violation` / `division_by_zero` / `no_data_found` / `too_many_rows` 映射到 PostgreSQL、按 `1062` / `1365` / `1329` / `1172` 映射到 MySQL；`WHEN OTHERS` 映射为 MySQL `SQLEXCEPTION`、SQL Server `TRY/CATCH` 全部捕获；空处理器按目标补 `NULL;` / `DO 0;` / `DECLARE @__dbm_noop bit;`。无对应关系的条件（如 `VALUE_ERROR`）与 SQL Server 目标的具名条件显式拒绝；MySQL 源 `DECLARE ... HANDLER` 因生成器不保留 `EXIT/CONTINUE` 与条件，转非 MySQL 目标显式拒绝（不再静默丢弃）。T-SQL 目标的旧占位输出 `IF OTHERS = ERROR_NUMBER()` 已移除。PostgreSQL 源具名条件仍按原样拒绝。
- PostgreSQL 触发器的正文存放在独立函数中，触发器本身必须依赖函数转换结果手工改写（当前显式拒绝）。
- Oracle `SYSTIMESTAMP` → MySQL/SQLite 的精度与类型细节、`MINUS`、外连接 `(+)` 尚未纳入残留语法检查，遇到时可能仍需人工确认。

## 三、待评估 / 待决定

- **更多数据库类型**：MariaDB、ClickHouse 按需求评估；MongoDB / Redis / Snowflake 作为独立产品线评估。
- **KingbaseES 其他兼容模式**（Oracle / MySQL / SQL Server）：按独立里程碑与验证矩阵评估，不与 PG 兼容模式合并交付。
- **ER 图 / 数据库关系图**：Roadmap P0 暂不实施，后续再决定范围。
- **结果网格布局记忆**：Roadmap P2 暂缓（跨结果的列宽 / 排序 / 显示列 / 筛选记忆）。
- **扩展机制后续**（详见 [extensibility.md](./extensibility.md) §4）：
  - 插件宿主（扫描 `Plugins\` 目录加载程序集）。
  - 导出 Writer 注册表（格式数超过约 8 种时重构）。
  - 方言分支收敛：`DefaultDbSchemaService.TryGetSchemasAsync` 字符串分支下沉为 `DbInterpreter` 虚属性。

## 四、已识别的基础改进

以下不是新增产品模块，但会影响后续功能质量，建议在启动相关大型功能前纳入对应验收：

- 多查询标签仍按连接共享事务；模式持久到断开、目标数据库传递、异步串行与断开回滚已实现并通过本地回归。剩余工作是实库并发/故障压力验证，以及按需求评估每标签独立会话，详见 [query-database-selection.md](./query-database-selection.md)。
- 构建告警：MSB3270 已通过统一根解决方案 x64 平台映射消除；`Release` 全量重新生成（Any CPU 与 x64）当前均为 0 警告、0 错误。共享核心库的生成配置已通过保留父配置与本层构建一致（见根目录 `Directory.Build.props`）；Oracle UDT 映射类型已显式初始化，不再依赖仅限 Any CPU 的 `NoWarn`。未使用成员与 Avalonia 资源加载告警若在其他配置/IDE 重现，仍逐项处理，不机械抑制。
- 数据库管理：建库 / 删库（PostgreSQL、MySQL、SQL Server）、只读数据库属性、备份恢复目标隔离已接入并有确定性回归及隔离 UI 冒烟；真实服务器的权限不足、活动会话、执行失败及事务状态仍待验收，不能视为全数据库验证通过。
- 对象树预取：共享并去重在途请求，刷新 / 断开丢弃旧请求集合；慢服务器交互仍需实机检查。
- 高风险操作统一补充预览、确认、取消、日志与可恢复策略。
- 每项功能按数据库方言标明「已实现 / 已测试 / 受限 / 未支持」，避免单方言能力泛化。

## 五、明确不做（决策留档）

以下已在 [Roadmap.md](../../Roadmap.md) 标记为 `[-]`，此处仅登记，不再重复评估：

- 完整数据库建模（概念 / 逻辑 / 物理、正逆向工程、模型同步与差异）。
- 存储过程调试器。
- 团队协作与同步。
- 企业认证（LDAP / Kerberos / MFA / SSO）与 HTTP 隧道。
- 完整可拖拽停靠布局（保留结果区浮动 / 停靠）。
- `dbm://` 的操作系统级协议注册与单实例冷启动唤起。
