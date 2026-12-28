# 数据库管理系统功能缺口与不完善点审查报告

> 审查日期：2026-12-27
> 审查对象：`DatabaseManager.Avalonia` 主线客户端（AppCore + Avalonia UI）及共享引擎（DatabaseInterpreter / DatabaseConverter / DatabaseManager.Core）
> 依据材料：根目录 `Roadmap.md`、`DatabaseManager.Avalonia/docs/backlog.md`（2026-11-20）、`DatabaseManager/todo.md`（2026-11-17 审计，2026-12-12 回查）、README 已完成能力清单，以及对 AppCore 源码中显式「暂不支持 / NotSupportedException」分支的扫描核对。
> 状态口径：**已实现 ≠ 已验收**。本文区分「验收缺口」「功能缺口」「待决策」「工程缺口」四类；「明确不做」项单独留档，不计为缺陷。
> 更新口径：2026-12-27 已修复的缺口从本文清单移除，仅保留仍未闭环项；修复记录见 git 提交历史。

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

### 3.1 跨库转换：例程 / 触发器 / 残留语法（backlog §2.6，2026-12-27 清理）

**PL/pgSQL 源（受限子集之外均拒绝）：**
- 不支持：具名异常条件（`WHEN unique_violation` / `SQLSTATE`）、嵌套异常块、`RAISE` 的 `ERRCODE/DETAIL/HINT` 选项、`RAISE LOG/DEBUG`、裸 `RAISE`、`RETURN QUERY` / `RETURN NEXT`（以及 `SETOF` 返回类型）、游标变量、动态 SQL。
- 含 `EXCEPTION` 的块仅转 PostgreSQL：Oracle / SQL Server 的处理器不会自动回滚受保护块，MySQL 要求 `DECLARE ... HANDLER` 声明在块首，因此这三个目标显式拒绝。
- PostgreSQL 触发器正文存于独立函数，触发器本身依赖函数转换结果手工改写，当前显式拒绝。

**T-SQL / Oracle / MySQL 源：**
- `PRINT` 映射为 `DBMS_OUTPUT` / `RAISE INFO` 属非致命输出，与 `RAISERROR` 的语义区分仍需评估。
- 隐式游标 `FOR r IN SELECT ...` 仅支持 Oracle / PostgreSQL 目标；T-SQL / MySQL 目标需读源库元数据声明带类型变量，当前拒绝。
- MySQL 源 `DECLARE ... HANDLER` 转非 MySQL 目标显式拒绝（生成器不保留 `EXIT/CONTINUE` 与条件）。
- Oracle `FROM` 派生表已递归转换；`JOIN (SELECT ...)` 与 `WHERE`/`IN` 子查询里的集合运算按子 token 转换，嵌套 `MINUS` 改写为 `EXCEPT`，`DECODE`/`NVL2` 展开为 `CASE`、Oracle `TO_CHAR` 与 MySQL `DATE_FORMAT` 的日期格式串按目标转换、`STRING_AGG`/`GROUP_CONCAT`/`LISTAGG` 字符串聚合按目标重写，PostgreSQL 源 `JOIN (SELECT ...)`、`AS` 表别名、CTE 正文与 `OFFSET`/`FETCH FIRST` 行限制、Oracle `EXISTS` 表限定列、SQL Server `TOP (n)` 括号均已修正；Oracle 旧式外连接 `col(+)` 已改写为 ANSI `LEFT/RIGHT JOIN ... ON (...)`（可空侧过滤进 `ON`，未标记条件留 `WHERE`，未参与表 `CROSS JOIN`；`OR` 组合、双侧 `(+)`、未限定列、无连接条件、混合 ANSI JOIN、子查询里的 `(+)` 显式拒绝），Oracle 非保留关键字列名（`a.id`/`b.pid`）不再被误判为函数而破坏同级表达式；PostgreSQL `DISTINCT ON` / `ILIKE` / `LIMIT ALL` / `WITH TIES`、SQL Server `CROSS/OUTER APPLY` / `TOP ... WITH TIES` 仍由源/残留语法检查显式拒绝，MySQL 源语法包不识别 `INTERSECT` / `EXCEPT`（以语法错误失败）。顶层集合运算与 `ORDER BY`/`LIMIT` 位置、Oracle `SYSDATE`/`SYSTIMESTAMP`/`CURRENT_DATE` 映射均已修复（`TranslationChecks`、`ScriptFidelityChecks` 回归）。

### 3.2 表设计器限制（源码 `DefaultTableDesignService` 显式拒绝项）

- **分区脚本需手工编辑**：分区 Tab 可编辑可回放 DDL 并通过 `ExecuteScriptAsync` 在事务内显式执行（SQLite / Unknown 除外），但不自动生成新增 / 合并 / 拆分分区的 ALTER 语句；真实实例回放待验收（backlog §2.3）。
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
3. **P1 · 转换缺口收敛**：本轮已完成 MySQL 触发器行记录引用、`ORDER BY` 表达式键、`SELECT ... INTO`、`::` → `CAST`、`LANGUAGE sql` 查表正文、参数默认值、`RAISE` 格式参数与非致命 `RAISE NOTICE/WARNING/INFO` 消息映射、Oracle 具名异常条件映射、集合运算/`ORDER BY`/`LIMIT` 保留、Oracle 裸时间函数映射与派生表/嵌套 `MINUS` 转换、Oracle `DECODE`/`NVL2`、日期格式与字符串聚合转换、`TOP (n)`、PostgreSQL CTE/行限制与 MySQL/PostgreSQL 限定列/别名修复、Oracle `(+)` 外连接改写；剩余的 PostgreSQL 源具名异常条件、`RAISE` 其它选项与动态 SQL 可后置。
4. **P1 · 表设计器补全**：已完成分区脚本编辑与事务内执行、SQLite 重建表式约束修改（均有回归）；剩余计算列 / 自增属性切换等通用限制按需评估。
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
## 2026-12-28 v1.5.2 发布前复审

以正式 v1.5.1 至 master ee9d0ba 的 31 个提交、85 个文件为范围，使用 GPT-6.2-Astra 分工验收。已确认并修复：

- 跨库转换：Oracle 日期时分秒、引号标识符与文本残留检查、不可可靠映射的日期算术；PostgreSQL RAISE 的 SQLSTATE、NULL、百分号与 Unicode 消息语义。真实 PostgreSQL 17.12 和 SQLite 视图执行，SQL Server/Oracle/MySQL 为生成级回归。
- SQLite 表重建：保留 AUTOINCREMENT 高水位、隐藏 rowid、部分/表达式索引及原始结构；重建计划陈旧或无法无损保留的生成列/冲突策略明确拒绝。真实 SQLite 保存和回滚通过；SQL Server 分区依赖顺序、标识符/值转义与类型化目录读取为生成级验证。
- 定时任务：已处理时点作为游标，下一次间隔不会跳过；长停机按原频率合并错过的执行，陈旧编辑不恢复旧游标。计划文件冲突/持久化失败暂停自动提交并提示。实际 SQLite SQL 任务、连续到期与存储冲突通过。

- 查询参数与 DML 模板：区分真实参数、::/@@/dollar 字符串及注释，按目标方言处理反斜杠、Unicode 和显式 NULL/空串；DDL 模板防止元数据注释破坏语句并排除不可写列。真实 SQLite 查询/写入与 PostgreSQL 17.12 两种字符串设置已验证。

- 合并后的 Avalonia Release 零警告/错误；在隔离 PostgreSQL 17.12（临时数据库，完整 P0/P2/对象范围/目标与源守卫/定时迁移同步）和 SQLite 环境执行 AppCore 全套回归，末行 All regression checks passed。首次临时实例连接上限 100 不够长套件多数据库连接池，使用新隔离实例 300 连接完成复验；非生产配置建议。

- 首次发行 Linux 包级 P0 冒烟发现 SQL Server 分区目录模拟数据仍为旧 sys.types 列且 SQLite 无法执行 T-SQL 转换表达式。改用直接读取 sql_variant 的 provider-specific typed mapper（decimal(38) 精度、NULL、100ns 时间、时区、二进制与不受区域设置影响的数值），同步升级 P0 模拟目录，保留实际元数据读取路径与 AOT 行映射校验；使用独立重试标记重新执行正式发布门槛。

以上不意味着所有真实商业数据库、复杂转换或 UI 现场验收均完成；未验收边界依旧保留。

## 2026-12-28 v1.5.3 发布前复审

以 v1.5.2 至 master 46980f2 的 10 个提交、24 个文件为范围。使用三个 GPT-6.2-Astra 原生子代理分工复审函数/聚合/日期格式、Oracle 外连接/Unicode 坐标、例程消息；主验收另覆盖分页、CTE 与残留语法。优先修复会静默改变业务数据或结果集的问题，不把不支持的转换标记为完成。

- SQLite 与 PostgreSQL 17.12 实际回放了多表外连接的行数及 NULL 扩展、字符串聚合与日期格式、DECODE 等价比较；SQLite 真实执行多 CTE 列别名及分页。
- PostgreSQL 17.12 与 MySQL 8.4.7 隔离实例实际执行并比较例程消息、NULL、Unicode BMP、引号、反斜线和严格 SQL 模式。SQL Server、Oracle 仍为生成/拒绝级验证；KingbaseES、达梦真实实例及生产流程不在本轮测试范围。
- 上一轮 Linux CI #229 因分号换行断言失败，后续未执行；修复断言并要求完整回归和正式发行门禁通过，不能只依据 Windows 编译成功发布。
- 集成 AppCore Release 构建成功（0 警告、0 错误），真实 SQLite + PostgreSQL 17.12 全量回归末行 All regression checks passed（包括 P0/P2、迁移守卫、定时迁移/同步等）。此项不等同商业数据库或现场 GUI 的全面验收。
