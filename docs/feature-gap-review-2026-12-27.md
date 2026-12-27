# 数据库管理系统功能缺口与不完善点审查报告

> 审查日期：2026-12-27
> 审查对象：`DatabaseManager.Avalonia` 主线客户端（AppCore + Avalonia UI）及共享引擎（DatabaseInterpreter / DatabaseConverter / DatabaseManager.Core）
> 依据材料：根目录 `Roadmap.md`、`DatabaseManager.Avalonia/docs/backlog.md`（2026-11-20）、`DatabaseManager/todo.md`（2026-11-17 审计，2026-12-12 回查）、README 已完成能力清单，以及对 AppCore 源码中显式「暂不支持 / NotSupportedException」分支的扫描核对。
> 状态口径：**已实现 ≠ 已验收**。本文区分「验收缺口」「功能缺口」「待决策」「工程缺口」四类；「明确不做」项单独留档，不计为缺陷。

---

## 一、总体结论

核心数据库管理链路（连接、对象浏览、SQL 开发、数据编辑、表设计、迁移转换、对比同步、备份恢复、导入导出、任务调度、监控运维）在代码层面已基本对齐主流工具。当前主要问题集中在三个方面：

1. **验收覆盖不足是最大风险**：除 SQLite 与本地 PostgreSQL 外，其余六种数据库中仅 KingbaseES V8 已完成真实实例验收（2026-12-27 更新），SQL Server、MySQL、Oracle、DuckDB、达梦 DM8 均未完成真实实例回归；SSH / SMTP / AI 三类外部服务仅完成契约级测试。2026-11 审计发现的 24 项缺陷虽已修复 22 项，但多数修复只在 SQLite 或纯 SQL 生成层验证。
2. **跨库例程 / 触发器转换存在明确的功能边界**：PL/pgSQL、T-SQL、MySQL 例程转换仅支持受限子集，十余类语法被显式拒绝（详见第三节）。
3. **表设计器与对象操作存在方言级限制**：计算列 / 自增属性变更、部分方言的注释 / 字符集 / 主键重命名，以及部分对象类型重命名仍不可用；SQLite 约束与列属性修改、分区脚本编辑已于 2026-12-27 补齐（剩余项见 §3.2）。

---

## 二、验收缺口（已实现，未经真实环境验证）

### 2.1 数据库实例回归矩阵

| 数据库 | 代码级状态 | 待验收内容 |
| --- | --- | --- |
| SQL Server / MySQL / Oracle | 已接入，部分执行计划格式解析 | 连接、对象树、查询、数据编辑、备份恢复、迁移、权限逐项真实实例验收 |
| KingbaseES V8（PG 兼容） | **真实 V8 实例验收已通过（2026-12-27）**；阶段 C–F 完成，`IsInstanceVerified = true` | 仅剩 Windows/Linux 桌面 UI 冒烟记录归档；跨库转换仍按未验证集合拦截，待结构翻译/类型映射/数据回放验证后放开 |
| DuckDB | 文件/内存/只读连接已落地，对象类型收窄 | 连接、对象树、查询、数据编辑、脚本生成主链路；跨库转换被 `UnverifiedConversionTypes` 拦截 |
| 达梦 DM8 | 官方驱动 + Oracle 兼容方言已接入 | 同上；诊断入口已禁用，跨库转换已拦截 |

### 2.2 性能改写与并发行为

- PostgreSQL / KingbaseES 对象树 Simple 模式改为 `pg_class` 直查后，需在真实实例核对表/视图清单与旧版一致（分区表、外部表、扩展对象排除开关）。
- 多查询标签共享连接事务：异步串行、断开回滚已通过本地回归，但**实库并发 / 故障压力**（慢查询期间提交/断开、网络中断、提交失败）未验证。
- 对象树并行预取在慢服务器上的交互表现仍需实机检查。
- 建库 / 删库、备份恢复目标隔离：真实服务器的权限不足、活动会话、执行失败与事务状态场景待验收。

### 2.3 外部服务联调

| 服务 | 当前验证程度 | 缺口 |
| --- | --- | --- |
| SSH 隧道 | 编译与窗口校验，认证建立 15 秒超时 | 真实 SSH 服务端认证、断线重连联调 |
| SMTP 通知 | 配置持久化与失败留日志 | 真实邮件投递 |
| AI SQL 助手 | 模拟 HTTP 接口契约测试 | 真实模型生成/解释/纠错/优化效果 |

### 2.4 UI 与跨平台手工回归

- 专注模式、收藏查询裁剪规则、`dbm://` URI 各段缺失提示、查询历史 SQLite 存储、「复制为格式」各格式转义、SQL 编辑器辅助快捷键多标签行为等，仍需系统性手工回归（backlog §1.3）。
- 表设计器分区 Tab / 列选择器的人工交互、真实数据库分区元数据回放未执行。
- 模板管理导入导出文件选择器、用户覆盖生效、代码生成结果的 Windows/Linux 手工验证未执行。
- **Linux / macOS 桌面交互与发布包实机 GUI 启动验证整体待补**（M7）。

### 2.5 审计遗留项（todo.md，2026-12-12 回查后仍未闭环）

| 编号 | 事项 | 剩余工作 |
| --- | --- | --- |
| AUDIT-03 | 同步/回滚 DML 丢失 Schema、列名引用 | 代码已修复并通过 SQLite 实测，但复选框未关闭：**非默认 Schema 的其他数据库实例验证**仍保留 |
| AUDIT-23 | 端到端与外部实例验收覆盖缺口 | 未启动。需按验收矩阵执行：查询→编辑→保存→重查；建表→改名/改列/删列→重查；对比→分页→同步→执行→回滚；预览→映射→转换→结构核对；导入导出 NULL/默认值保真；任务运行期间关闭窗口。分别记录成功/失败/取消/并发 |
| AUDIT-10 附注 | SQL Server `sp_rename` 字符串内方括号对象名与新名转义 | 仅锁定关键字段，实库确认待补 |
| AUDIT-07/08/12/13/14/21 附注 | Oracle 空字符串语义、其他方言默认值/删列/组合列变更/二进制键/注释回读 | 各方言实库回读待验 |

---

## 三、功能缺口（代码级明确限制）

### 3.1 跨库转换：例程 / 触发器 / 残留语法（backlog §2.6，2026-12-07 更新）

**MySQL 源：**
- ~~触发器中 `SET NEW.col = ...` 无法解析（第三方语法包缺陷）~~ → **2026-12-27 已修复**：解析前把 `NEW.col` / `OLD.col` 预处理为带引用符标识符，生成后还原记录名并仅引用列名；触发器行记录变量替换改为只作用于代码标识符（字符串字面量 `'old='`、注释与引用标识符不会被改写）；MySQL→SQL Server（行级记录无法映射到 inserted/deleted 集合）与 MySQL→SQLite（SQLite 触发器不能直接改写 NEW/OLD 行）在准备阶段明确拒绝。
- ~~例程生成器不输出参数默认值，带默认值的例程转 MySQL 被拒绝。~~ → **2026-12-27 已确认**：MySQL 不支持参数默认值语法，转 MySQL 保留显式拒绝（不静默丢弃）；SQL Server / Oracle / PostgreSQL 目标正常输出默认值；同时修复 Oracle 源参数默认值把 `DEFAULT` 关键字带入输出（原生成 `=DEFAULT100` / `DEFAULT DEFAULT100`）的问题。
- ~~生成 MySQL 的 `EXCEPTION` 等价块需在块首声明处理器，尚未实现。~~ → **2026-12-27 已修复**：异常处理器条件按方言映射（2026-12-27 统一处理，见下），`WHEN OTHERS` → `SQLEXCEPTION`，空处理器补 `DO 0;`；MySQL 源 `DECLARE ... HANDLER` 因生成器不保留 `EXIT/CONTINUE` 与条件，转非 MySQL 目标改为显式拒绝（不再静默丢弃）。

**PL/pgSQL 源（受限子集之外均拒绝）：**
- 不支持：具名异常条件（`WHEN unique_violation` / `SQLSTATE`，需跨方言错误码映射）、嵌套异常块、`RAISE` 格式参数与 `ERRCODE/DETAIL/HINT`、非致命 `RAISE NOTICE/WARNING`、裸 `RAISE`、`RETURN QUERY`、游标变量、动态 SQL。
- ~~`::` 后置转换显式拒绝（需按目标方言选择 `CAST` 类型写法，无实例验证前不做猜测）~~ → **2026-12-27 已修复**：解析前按 PostgreSQL 语法改写为 `CAST(expr AS type)` 并映射目标类型（Oracle `TO_CHAR` / MySQL `CONVERT` / SQL Server `CONVERT`），同步平移 token 坐标；覆盖 `LANGUAGE sql` 正文、嵌套转换与赋值/DML 场景；残留 `::` 仍由 `SourceSyntaxGuard` 兜底。
- ~~`LANGUAGE sql` 中读取表的正文（需 `RETURN (SELECT ...)` 生成能力）未支持~~ → **2026-12-27 已修复**：末条单列查询读取表时生成 `RETURN (SELECT ...)` 标量子查询（无行 NULL、多行报错，与 PostgreSQL 语义一致），覆盖 SQL Server / Oracle / MySQL 目标；多列、通配符列、CTE / 集合运算与 `SELECT ... INTO` 仍显式拒绝。
- ~~`SELECT ... INTO <变量>` 暂停转换（需实现首行取值、无结果置空语义）~~ → **2026-12-27 已修复**：PL/pgSQL 源改写成「目标变量先置 NULL + 单行查询赋值」（Oracle `FETCH NEXT 1 ROWS ONLY` / MySQL `LIMIT 0,1` / SQL Server `TOP 1`），支持多列与嵌套分支；带 OFFSET、CTE/集合运算、通配符列或非正整数字面量 LIMIT 的写法仍显式拒绝。
- PostgreSQL 触发器正文存于独立函数，触发器本身依赖函数转换结果手工改写，当前显式拒绝。

**T-SQL / Oracle 源：**
- `PRINT` 映射为 `DBMS_OUTPUT` / `RAISE INFO` 属非致命输出，与 `RAISERROR` 的语义区分仍需评估。
- 隐式游标 `FOR r IN SELECT ...` 仅支持 Oracle / PostgreSQL 目标；T-SQL / MySQL 目标需读源库元数据声明带类型变量，当前拒绝。
- Oracle `SYSTIMESTAMP` → MySQL/SQLite 精度细节、`MINUS`、外连接 `(+)` 未纳入残留语法检查，遇到时可能需人工确认。
- ~~Oracle 具名异常条件（如 `DUP_VAL_ON_INDEX`）原样输出到目标方言，`WHEN OTHERS` 转 SQL Server 生成 `IF OTHERS = ERROR_NUMBER()`，空处理器无占位~~ → **2026-12-27 已修复**：`DUP_VAL_ON_INDEX` / `ZERO_DIVIDE` / `NO_DATA_FOUND` / `TOO_MANY_ROWS` 按 `unique_violation` / `division_by_zero` / `no_data_found` / `too_many_rows` 映射到 PostgreSQL、按 `1062` / `1365` / `1329` / `1172` 映射到 MySQL；`WHEN OTHERS` 映射为 MySQL `SQLEXCEPTION`、SQL Server `TRY/CATCH` 全部捕获；空处理器按目标补 `NULL;` / `DO 0;` / `DECLARE @__dbm_noop bit;`。无对应关系的条件与 SQL Server 目标的具名条件显式拒绝。
- 生成 Oracle / SQL Server / MySQL 的 `EXCEPTION` 等价块仍需实现整块自动回滚。

**通用（2026-12-27 更新）：**
- ~~`ORDER BY` 表达式型排序键（`LOWER(a.name) DESC`、`a.x + 1`）按源码原样输出，内部标识符未走逐段引用符处理~~ → **已修复**：表达式型排序键现逐词扫描，函数名/关键字/字面量保持原样，列引用逐段加引用符（限定符保持裸名）；含 `::` 的排序键仍交由 `SourceSyntaxGuard` 拒绝。

### 3.2 表设计器限制（源码 `DefaultTableDesignService` 显式拒绝项）

- **分区脚本需手工编辑**：分区 Tab 已支持编辑可回放 DDL 并通过 `ExecuteScriptAsync` 在事务内显式执行（SQLite / Unknown 除外），但仍不自动生成新增 / 合并 / 拆分分区的 ALTER 语句，真实实例回放待验收（backlog §2.3）。
- **SQLite 已支持重建表式修改**：主键、外键、CHECK 约束及列类型 / 可空性 / 默认值修改通过单事务重建表实现（保留未命名 UNIQUE、列 COLLATE 与表选项）；自增列必须保留为单列主键，重建失败会回滚。
- 现有列不能在设计器内重命名（需走数据库重命名语句）；部分方言不支持直接重命名主键。
- 不直接修改现有计算列表达式/持久化属性、不切换现有列自增属性、不修改计算列/自增列的类型/默认值/可空性。
- 部分方言不支持修改列字符集/排序规则、表注释；MySQL 含特殊属性的列需完整 `MODIFY COLUMN` DDL。
- SQL Server 旧式绑定默认值找不到约束名时不执行修改。

### 3.3 对象操作与 DDL 限制

- 部分对象类型不支持树内重命名（`ObjectTreeContextMenuBuilder` 提示改用生成脚本）；部分数据库类型不支持重命名表/列（`DefaultDdlService`）。
- 整库删除仅部分数据库类型支持。
- 管理型目录（扩展、表空间、分区方案/函数、同义词、包、物化视图、数据库作业）**均为只读**，无新建/修改入口；Oracle 包仅列名称不展示源码。
- KingbaseES 非 PG 兼容模式的运维能力被 `GetAdminFeatureBlockReason` 明确拦截；KingbaseES / DM 目录在 Native AOT 构建中不提供。

### 3.4 导入导出与数据工具限制

- SQL 导出不支持含单引号或反斜线的架构名/对象名（明确报错，不生成脚本）。
- SQLite SQL 导出仅支持当前连接的 `main` 架构（ATTACH 的其他架构不支持）。
- DBF 直读仅支持 C/N/F/L/D 字段类型；Memo/二进制需改走 ODBC 驱动。
- 测试数据生成的有限正则不支持字符集取反（`^`）与转义（`\`）。
- 数据编辑增强存在硬上限：外键候选每组 200 个、二进制文件 1 MiB、Oracle 二进制字面量 2000 字节；结果集单次 64 个 / 100000 行 / 约 32 MiB 文本预算、每标签 3 份快照（属设计边界，超限场景需用户自行拆分）。

### 3.5 SQL 开发体验限制

- 智能提示不推断 CTE / 派生表输出列，不解析关联子查询的外层别名；候选仅来自已加载元数据（docs/sql-completion.md）。
- `dbm://` URI 的 `?rows=N` 为保留字段，**未接数据预览**；OS 级协议注册与单实例冷启动唤起已决策不做。
- 执行计划 ANALYZE 仅 MySQL / PostgreSQL / KingbaseES / DuckDB 支持，其余类型为估算计划。
- 结果网格布局记忆（跨结果的列宽/排序/显示列/筛选）暂缓，当前筛选排序随结果集重置。

### 3.6 任务与调度限制

- 定时调度支持「每天 HH:mm / 每 N 分钟 / 五段 Cron 表达式（分 时 日 月 周，支持 `*`、列表、范围、步长）」三种模式（2026-12-27 修正：此前「无 Cron」描述有误，代码与计划窗口均已支持）；不支持秒级与 Quartz 扩展（`L`/`W`/`#`/`?`），无独立调度服务，客户端必须保持运行。2026-12-27 已补服务端校验：保存时拒绝无效 Cron、未知计划类型与非法 HH:mm，手工编辑造成的无效 Cron 不再退化为每天执行。
- 计划任务绑定连接 ID：删除或同名重建连接后需手工重新绑定；旧版仅记录连接名的计划暂停执行。
- 任务运行记录写入失败时需人工到任务中心核对，无自动补偿。

### 3.7 旧 WinForms 清单中未承接的低优先级项（待决策）

以下项在旧版清单（todo.md 历史部分）中列为待实现，Avalonia 版源码中未发现对应实现，需决定是否承接：

- 对象收藏夹/书签（注意：**查询**收藏已实现，**对象树节点**收藏未实现）。
- 最近访问对象历史。
- 对象树多选批量操作（当前多选仅存在于导入导出/碎片分析等工具列表）。
- 对象树拖拽操作（排序/拖拽复制）。
- ER 图 / 数据库关系图（旧版 `frmDatabaseDiagram`，Roadmap 已列暂缓，见第四节）。

---

## 四、待评估 / 待决策项（backlog §三）

| 事项 | 当前状态 |
| --- | --- |
| 更多数据库类型 | MariaDB、ClickHouse 按需求评估；MongoDB / Redis / Snowflake 作为独立产品线评估 |
| KingbaseES 其他兼容模式（Oracle / MySQL / SQL Server） | 按独立里程碑与验证矩阵评估，不与 PG 兼容模式合并交付 |
| ER 图 / 数据库关系图 | Roadmap P0 暂缓，后续再决定范围（与主流工具对比表中唯一 ❌ 的核心项） |
| 结果网格布局记忆 | Roadmap P2 暂缓 |
| 扩展机制后续（extensibility.md §4） | 插件宿主（扫描 `Plugins\` 加载程序集）、导出 Writer 注册表（格式数超约 8 种时重构）、`DefaultDbSchemaService.TryGetSchemasAsync` 方言字符串分支下沉为解释器虚属性 |
| PDF / Word 模板外部化改造 | 改造面大，另行评估（T1–T3 已覆盖 DDL/数据字典/HTML/代码生成） |
| 每标签独立会话 | 按需评估（当前同连接标签共享事务） |
| 数据 Notebook（SQL + Markdown 混排） | Roadmap P3 列出，未启动 |

---

## 五、工程与发布缺口

### 5.1 跨平台发布（M7，backlog §2.4）

- Windows / Linux / macOS 三平台发布包与实机 GUI 启动验证未完成。
- DuckDB 等含 native 依赖的包需声明平台 RID 与版本兼容矩阵。

### 5.2 Native AOT（backlog §2.5，当前为「可发布的受限预览」）

- AOT 预览排除 DuckDB、达梦、KingbaseES/Kdbndp、ODBC（含 Access 导入）。
- 尚未建立 Oracle / Kdbndp / DM / DuckDB / SqlClient / ODBC 的 AOT 支持矩阵；Oracle 若干认证/钱包路径在 AOT 分析中判定必然抛异常。
- Linux AOT 不在范围内；其他表结构变更、文件格式边界、其他认证方式待真实实例验收。

### 5.3 基础质量（backlog §四）

- 高风险操作需统一补充预览、确认、取消、日志与可恢复策略（目前各功能覆盖程度不一）。
- 每项功能需按方言标明「已实现 / 已测试 / 受限 / 未支持」，避免单方言能力泛化为全量支持。
- 构建告警：Release 全量当前 0 警告 0 错误；未使用成员与 Avalonia 资源加载告警若在其他配置/IDE 重现需逐项处理。
- 回归项目为控制台断言程序，`dotnet test` 不能替代直接运行；验证入口已固定为独立构建 + 运行（AUDIT-22）。

---

## 六、明确不做（决策留档，不计为缺口）

以下已在 Roadmap 标记 `[-]`，不再重复评估：

1. 完整数据库建模（概念/逻辑/物理模型、正逆向工程、模型同步与差异）。
2. 存储过程调试器（依赖数据库侧调试协议与实例权限）。
3. 团队协作与云同步（需服务端、账号体系与审计存储）。
4. 企业认证（LDAP / Kerberos / MFA / SSO）与 HTTP 隧道。
5. 完整可拖拽停靠布局（保留现有结果区浮动/停靠；`Dock.Avalonia` 已引用未使用）。
6. `dbm://` 的操作系统级协议注册与单实例冷启动唤起。

---

## 七、建议处理顺序

按「数据安全 → 核心闭环 → 功能补全 → 体验扩展」排序：

1. **P0 · 验收闭环**：执行 AUDIT-23 端到端验收矩阵；优先补齐 SQL Server / MySQL / Oracle 真实实例回归（使用面最广），随后 DuckDB / DM8（解除转换拦截的前置条件）；关闭 AUDIT-03 的非默认 Schema 跨库验证。
2. **P0 · 外部服务联调**：SSH 真实服务端、SMTP 真实投递、AI 真实模型效果——三者均为已宣传能力但未验证。
3. **P1 · 转换缺口收敛**：优先处理高频场景——~~MySQL 触发器 `SET NEW.col`（已修复）~~、~~`ORDER BY` 表达式键引用符（已修复）~~、~~`SELECT ... INTO`（已修复）~~、~~`::` → `CAST` 改写（已修复）~~、~~`LANGUAGE sql` 查表正文（已修复）~~、~~参数默认值（MySQL 保留显式拒绝并修复 Oracle 源输出）~~、~~Oracle 具名异常条件映射（已修复）~~；PostgreSQL 源具名异常条件与动态 SQL 可后置。
4. **P1 · 表设计器补全**：~~分区 ALTER 编辑~~（已支持编辑 DDL 并在事务内执行，仍不自动生成合并 / 拆分分区语句）、~~SQLite 表重建式约束修改~~（已实现并有真实 SQLite 回归）均已补齐；剩余计算列 / 自增属性切换等通用限制按需评估。
5. **P2 · 调度增强**：独立调度服务 / 秒级或 Quartz 扩展表达式按需评估（Cron 五段表达式已支持，计划校验已于 2026-12-27 补齐）。
6. **P2 · 发布与 AOT**：完成 M7 三平台发布验证；建立其余驱动的 AOT 支持矩阵或明确永久排除清单。
7. **P3 · 待决策项**：ER 图（对比矩阵中唯一缺失的核心能力，建议优先重新评估）、对象收藏/最近访问、网格布局记忆、插件宿主。

---

## 附：来源索引

| 来源 | 内容 |
| --- | --- |
| `Roadmap.md` | 功能取舍与优先级决策（P0/P2/P3、明确不做清单） |
| `DatabaseManager.Avalonia/docs/backlog.md` | 待验收矩阵、转换缺口、待评估项、基础改进（2026-11-20） |
| `DatabaseManager/todo.md` | AUDIT-01～24 审计与 2026-12-12 回查状态总览 |
| `DatabaseManager.Avalonia/README.md` | 已完成能力与边界、只读目录范围 |
| AppCore 源码扫描 | `DefaultTableDesignService` / `DefaultDdlService` / `DefaultExportImportService` / `DefaultBackupService` / `DefaultExecutionPlanService` / `ExternalImportSource` / `TestDataGenerator` / `ObjectTreeContextMenuBuilder` 中的显式不支持分支 |

> 本文是审查时点的汇总快照；后续状态变化以 `backlog.md` 与 `todo.md` 的持续更新为准。