# DatabaseManager

最新的已完成能力见 [Avalonia 版 README](DatabaseManager.Avalonia/README.md)，未完成与待验收边界见 [docs/backlog.md](DatabaseManager.Avalonia/docs/backlog.md)。

一个基于 **.NET 10** 的多数据库管理与迁移工具，提供对象浏览、SQL 开发、数据编辑、表设计、结构/数据转换、差异对比与同步、导入导出、诊断优化、备份恢复等一站式数据库运维能力。

当前产品客户端为 **DatabaseManager.Avalonia**：基于 Avalonia UI + Semi.Avalonia / Ursa，支持 Windows / Linux / macOS。它通过 `DatabaseManager.AppCore` 承载 UI 无关的业务服务和 ViewModel，并复用 `DatabaseInterpreter`、`DatabaseConverter` 与 `DatabaseManager.Core` 等核心引擎。

---

## 解决方案结构

推荐使用 `DatabaseManager.Avalonia/DatabaseManager.Avalonia.sln`，其中包含 Avalonia 客户端及其所需核心项目。根目录 `DatabaseManager.sln` 保留完整历史解决方案与共享核心项目。

| 项目 | 说明 |
| --- | --- |
| **DatabaseInterpreter.Core** | 核心数据访问与 Schema 解析引擎，内含各数据库方言实现（连接构建、批量复制、脚本生成、数据类型/函数规格配置等） |
| **DatabaseInterpreter.Model / .Utility** | 引擎模型与工具库 |
| **DatabaseInterpreter.Geometry** | 空间/几何类型支持 |
| **DatabaseConverter.Core** | 数据库结构与数据迁移（转换）核心引擎 |
| **SqlAnalyser.Core** | SQL 解析/分析库（多方言语法解析） |
| **DatabaseManager.Core** | 客户端共享的核心模型、配置、通用逻辑 |
| **DatabaseManager.AppCore** | Avalonia 客户端的 UI 无关业务层（服务、ViewModel、配置与 DI） |
| **DatabaseManager.Avalonia** | 推荐使用的 Avalonia 跨平台 UI 客户端 |
| **DatabaseManager.FileUtility** | 文件/导出辅助工具库 |
| **DatabaseManager.Profile** | 连接配置（Profile）持久化与管理 |

## 支持的数据库

- Microsoft SQL Server
- MySQL
- Oracle
- PostgreSQL
- SQLite
- 人大金仓 KingbaseES（当前以 PG 兼容模式为支持边界，**V8 真实实例已验证**；会话、锁监控和终止会话已接入）
- DuckDB（文件/内存连接，对象类型收窄：表/视图/序列/函数；未经真实实例回归验收）
- 达梦 DM8（官方驱动 `DM.DmProvider`，Oracle 兼容方言；未经真实实例回归验收，跨库转换已拦截）

---

## 功能总览（Avalonia 版）

以下说明以当前 `master` 源码为准；发布包行为以对应版本的发布说明为准。

### 1. 连接与配置管理
- 连接的新建、编辑、重命名、删除、测试、连接/重连/断开/断开全部；Profile 持久化。
- 支持 SSL、集成认证、记住密码、优先级；按数据库类型过滤连接列表。
- 启动时升级本地连接配置前，先在 `Profiles/` 创建独立 SQLite 备份 `profiles.db3.before-upgrade-*.bak`，然后在事务内更新原库；失败不覆盖原配置。该备份可能含旧版本保存的凭据，请勿公开分享。
- SQLite 支持普通文件与 SQLCipher 4 默认参数加密文件，连接窗口提供数据库密码输入；依赖及限制见 [SQLite 加密说明](DatabaseManager.Avalonia/docs/sqlite-encryption.md)。
- 连接分组（对象树按「📁 分组」归档）与颜色标签（连接色点标识，便于区分生产/测试环境）。

### 2. 对象浏览
- 多级懒加载对象树：连接 → 数据库 → Schema → 表/视图/存储过程/函数/序列 → 列/索引/键/约束/触发器；类型文件夹按方言能力（`SupportDbObjectType`）动态裁剪，系统对象自动过滤。
- 对象一次全量加载（无分页截断）；展开类型文件夹后并行预取同层其余类型，再次展开零等待；多库实例连接时并行枚举 Schema。
- 树内就地过滤：搜索框输入即时隐藏不匹配节点并自动展开匹配父级，清空恢复；Enter 仍为深度搜索。
- 应用内 URI 直达：搜索框输入 `dbm://<连接>/<库>/<schema>/<类型>/<对象名>` 直接展开并定位节点。
- 树内搜索：元数据模糊匹配并定位到树节点；加载指示与取消。
- 右键菜单：查看详情、Generate SQL（SELECT / TOP N / INSERT / UPDATE / DELETE / CREATE / ALTER / DROP，基于真实元数据与方言生成）、新建对象、删除/重命名、过滤数据（生成 WHERE 模板）、比较与迁移入口、复制名称/完整路径/连接串。
- 元数据搜索窗口：跨表/视图/过程/函数/序列（含列名）搜索。编辑关键字、切换范围或关闭窗口会取消旧搜索，不再显示旧命中；不支持中途取消的驱动会在当前目录查询返回后停止。如果部分目录读取失败，保留可用结果并提示不完整。
- 搜索结果可按父表和列名定位；表/视图可直接在命中连接和数据库中新建 SELECT 草稿，不自动执行。
- 全库数据搜索：跨表/视图搜索**数据内容**（按方言 LIKE 匹配文本列、每表限量、单表错误不中断），结果可生成带条件的 SELECT 打开到新查询标签。
- 对象树菜单扩展点（`IObjectTreeMenuContributor`），支持第三方菜单贡献。

### 3. SQL 开发
- 多标签查询编辑器：标签独立保存连接和数据库，打开其他连接不覆盖已有标签；事务工具栏与执行计划跟随当前标签，断开后保留绑定。
- 智能提示：按 SQL 上下文匹配表、字段与别名，限定当前连接/数据库；字段异步加载，支持 Ctrl+Space、Tab/Enter 接受及引号标识符。表候选来自已加载元数据，暂不推断 CTE/派生表输出列，详见 [智能提示说明](DatabaseManager.Avalonia/docs/sql-completion.md)。
- 执行：全部执行、选区执行（F5）、单次超时、随时取消；常见驱动错误行号解析并自动定位光标。
- 安全：危险 DDL/DML 二次确认（可按标签开关）、关闭含未保存修改标签时的确认提示。
- 事务：关闭自动提交后，下一次查询按标签数据库开启事务；提交/回滚后保留手动模式，启用自动提交会异步提交已有事务。同一连接的标签共享事务，查询与事务操作串行；不同连接可并行。“断开全部”覆盖分组内连接，详见 [查询连接与事务说明](DatabaseManager.Avalonia/docs/query-database-selection.md)。
- 工作台：查询历史（最近 500 条未收藏记录，另保留全部收藏；先筛选再每页加载 100 条）、脚本库收藏 + 内置代码片段、最近脚本、参数化执行（占位符替换，支持显式 NULL 标记以区分空字符串与数据库 NULL）、SQL 格式化、执行计划（EXPLAIN / SHOWPLAN）、Schema 快速切换。
- 结果区：分页浏览、消息输出、结果导出、内联编辑（见下）；右键"复制为"单元格/选中行/全部结果（CSV / 制表符 / JSON / Markdown / INSERT）。
- 行编辑按原始主键与已读取的原始值检查冲突，区分 NULL 和空字符串；查询结果只显示部分列时，请先查询完整行再删除。
- 编辑辅助（选中文本右键菜单 / 快捷键）：执行选中与新标签执行选中（`Ctrl+Enter` / `Ctrl+Shift+Enter`）、执行计划（`Ctrl+L`）、保存选中到脚本库（`Ctrl+Shift+S`）、美化选区（`Ctrl+Shift+F`）、查找替换（`Ctrl+F` / `Ctrl+R`）、注释切换（`Ctrl+Shift+C`）、大小写转换（`Ctrl+Shift+U` / `Ctrl+Shift+L`）、缩进调整、行复制/删除/上下移动（`Ctrl+D` / `Ctrl+Shift+K` / `Alt+↑↓`）、复制选中 SQL 为一行 / JSON / C# 字符串。

### 4. 数据查看与编辑
- 查询结果内联编辑：单表简单 SELECT 自动判定可编辑性（JOIN/GROUP BY/DISTINCT/UNION/子查询等自动只读并说明原因），网格内新增/删除/修改，保存走事务 + 乐观锁冲突检测，改动跨页保留；自增/计算/二进制列只读。
- 数据网格内交互式筛选与排序：按列/运算符（包含、等于、比较、为空等）筛选当前结果集，数值优先的列排序，与分页/内联编辑兼容（未保存新增行始终可见）。
- 分页浏览（50–1000 行/页）、单元格图片与 JSON 内容查看器。
- 结果区浮动：结果区可浮动为独立窗口（与主窗口实时同步），停靠回主窗口一键恢复。

### 5. 表设计器
- 表、列、主键、索引、外键、约束的可视化设计与保存，DDL 预览；新建表/视图/过程/函数模板（方言感知）；对象 DDL 生成、删除与重命名（预览 + 执行）。

### 6. 数据库转换（结构与数据迁移）
- 跨库结构转换（表、索引、约束等）与数据迁移（按表/分页批量），Schema 映射，目标结构预览与列编辑，任务可取消。
- [转换类型与对象验收](DatabaseManager.Avalonia/docs/conversion-safety.md)：列出 SQL Server → PostgreSQL 的原生类型映射和需要人工处理的范围。

### 7. 结构与数据对比 + 同步发布
- 对象结构对比（表/列/索引差异）与数据对比（值级差异）。
- 在对比结果上生成可审阅的同步脚本：选择性应用、执行前预览、执行日志、可选回滚脚本。

### 8. 诊断、优化与统计
- 连接/对象/脚本诊断；优化建议；索引碎片分析与重建；表记录数统计、列内容最大长度分析；表/对象外键与引用依赖分析。均支持取消。

### 9. 备份与恢复
- 按数据库类型适配的备份与恢复：SQL Server 原生 RESTORE，MySQL/PostgreSQL/Oracle 使用客户端工具，SQLite 替换前自动创建安全副本；支持压缩、文件校验、取消与日志。

### 10. 导入 / 导出
- 导出 CSV / Excel / SQL / JSON / XML：可选表/列、是否含列名、文本编码、起始页续传、进度与取消。
- 导入：文件预览、列映射、错误行报告、可恢复的批处理进度；查询结果网格亦可导出。
- 导入开启列映射后只写入所选列；删除映射行或将目标留空可跳过。无表头文件可按 `column1`、`column2` 等源列位置映射。
- SQL 文件保留对象架构；同名对象无法唯一确定时需明确架构。无法生成可独立执行的值（例如需绑定参数的二进制值）会报错，不覆盖原文件。
- 表/视图导出成功后才替换目标文件。导入在事务提交前取消会回滚；若无法确认提交或回滚结果，先核对目标表再重试。

### 11. 交付辅助
- 代码生成：C# / Java 实体类；文档生成：Word 列结构文档。

### 12. 任务中心与定时调度
- 后台任务运行/取消（转换、导出、导入、备份恢复、统计、脚本执行已接入）、状态分级、任务日志、跨会话历史（task-history.json）、完成 Toast 通知、主窗口关闭保护。
- 任务中心打开时，新增任务、进度、最终状态与选中任务日志自动更新，无需手动刷新；历史记录可手动刷新。
- 任务定时调度：计划（每天 HH:mm / 每 N 分钟 / 五段 Cron 表达式）驱动 SQL 脚本执行、备份、数据导出，到期检查经任务中心执行（可见/可取消/有历史），支持立即运行与启用开关。
- 计划任务绑定已保存连接的 ID 与目标配置：仅改连接名不会中断计划；删除、同名重建或调整目标配置后，需在计划中重新选定连接。仅记录连接名的旧计划暂停执行，单步重新选择连接，批量计划逐步使用「重新绑定步骤连接」，最后保存。
- 新建、修改或删除计划成功写入本地文件后才生效。若保存失败，已启用的旧计划仍按原设置运行；若启动时无法读取计划文件，原文件保留，修复后需重启应用。任务已执行但运行记录写入失败时，请先在任务中心核对结果，不要直接重跑。

### 13. 工作区与外观
- 亮 / 暗 / 高对比三套主题（颜色令牌层）、跟随系统切换、状态栏字体缩放（90–125%）。
- 专注模式（F11 / 视图菜单）：折叠菜单/工具栏/状态栏与对象浏览器，仅保留查询编辑区，状态持久化。
- 布局持久化：窗口大小/位置/最大化、对象树栏宽、未保存 SQL 草稿随会话恢复；多显示器位置钳制。

### 14. 数据可视化与监控运维（2026-09 新增）
- 图表与仪表盘：查询结果一键绘制柱状/折线/饼图（X/Y 列选择、计数/求和/平均分组聚合），可保存为仪表盘图表（SQL 定义持久化、卡片网格展示、重新执行刷新）。
- 会话与锁监控：按数据库类型查看活动会话（来源、状态、等待、当前 SQL）与阻塞链，支持自动刷新与终止会话（二次确认）。
- 用户与权限管理：用户列表、权限查看、模板化创建/授权/删除用户（生成方言 SQL、确认后执行）。
- 查询性能剖析：重复执行 SQL 并分阶段计时（执行/取数/合计、平均/最快/最慢），MySQL/PostgreSQL 支持 EXPLAIN ANALYZE 输出。

### 15. 模板与方言扩展（2026-09-18 新增）
- 收藏查询：脚本库与查询历史支持收藏（置顶/筛选），收藏的历史记录不参与 500 条裁剪。清理未收藏和清空全部是两项独立操作，均需确认。
- 模板外部化（T1–T3）：统一 `{name}` 占位符契约（兼容 `$TOKEN$`），用户模板放 `Profiles/Templates/<类别>/<id>.tpl`，内置同名可覆盖；模板上下文、多类别管理、信封导入导出，以及 DDL / 数据字典 / HTML / C#-Java 内置模板均已接入。
- 按方言生成新建模板：对象树新建视图/过程/函数按当前数据库类型生成可编辑 SQL；SQLite / DuckDB 的例程模板给出明确不支持提示。
- 新方言：DuckDB（`DuckDB.NET.Data`，文件/内存/只读）、达梦 DM8（官方 `DM.DmProvider`，默认端口 5236）；未经真实实例验收，跨库转换明确拦截。
- SQLite 批量导入：`SqliteInterpreter.BulkCopyAsync` 使用参数化多值 INSERT，支持事务、取消、超时、计算列排除、SQLCipher 加密文件与变量上限分块。
- KingbaseES 阶段 E/F 能力：用户/权限、备份恢复、全库搜索、定时任务门控、确定性回归与发布状态标注；**真实 V8 实例验收已通过（2026-12-27）**；Windows/Linux 桌面 UI 冒烟记录待归档；跨库转换仍保持拦截。
- 表设计器：分区元数据与可编辑 DDL 脚本（事务内显式执行）Tab；SQLite 通过重建表修改约束与列属性；主键、索引、外键列选择器与内联编辑。

> WinForms 原版额外提供：**数据库关系图（frmDatabaseDiagram）**，该功能已列入 Avalonia 版待实现清单。

---

## 与主流数据库管理平台对比

参考平台：[DBeaver](https://dbeaver.com/docs/dbeaver/)、[Navicat Premium](https://www.navicat.com/en/products/navicat-premium)、[JetBrains DataGrip](https://www.jetbrains.com/datagrip/)、[TablePlus](https://tableplus.com/)、HeidiSQL、Beekeeper Studio、Azure Data Studio。

图例：✅ 支持　⚠️ 部分支持　❌ 不支持

| 功能 | 本工具 | DBeaver | Navicat | DataGrip | TablePlus |
| --- | :-: | :-: | :-: | :-: | :-: |
| 多数据库支持（≥5 种关系库） | ✅ | ✅ | ✅ | ✅ | ⚠️ |
| 连接 Profile / 测试 / SSL | ✅ | ✅ | ✅ | ✅ | ✅ |
| SSH 隧道连接 | ✅ | ✅ | ✅ | ✅ | ✅ |
| 连接分组 / 颜色标签 | ✅ | ✅ | ✅ | ✅ | ✅ |
| 对象浏览 + 元数据搜索 | ✅ | ✅ | ✅ | ✅ | ⚠️ |
| SQL 编辑（高亮/补全/格式化） | ✅ | ✅ | ✅ | ✅ | ✅ |
| 执行计划 | ✅ | ✅ | ✅ | ✅ | ⚠️ |
| 查询历史 / 脚本库 / 片段 | ✅ | ✅ | ✅ | ✅ | ⚠️ |
| 数据网格分页与内联编辑 | ✅ | ✅ | ✅ | ✅ | ✅ |
| 网格内交互式筛选/排序 | ✅ | ✅ | ✅ | ✅ | ✅ |
| 全库数据搜索（跨表全文） | ✅ | ✅ | ⚠️ | ✅ | ❌ |
| 导入导出 CSV/Excel/SQL/JSON/XML | ✅ | ✅ | ✅ | ✅ | ✅ |
| 结构/数据对比 + 同步脚本 | ✅ | ⚠️ | ✅ | ⚠️ | ❌ |
| 跨库结构 + 数据迁移 | ✅ | ✅ | ✅ | ⚠️ | ❌ |
| 表设计器 | ✅ | ✅ | ✅ | ✅ | ✅ |
| 备份 / 恢复 | ✅ | ✅ | ✅ | ⚠️ | ⚠️ |
| 诊断 / 优化建议 / 碎片分析 | ✅ | ⚠️ | ✅ | ⚠️ | ❌ |
| 代码生成 / 文档生成 | ✅ | ⚠️ | ✅ | ⚠️ | ❌ |
| 任务中心（运行/取消/历史/定时调度） | ✅ | ⚠️ PRO | ✅ | ⚠️ | ❌ |
| 查询性能剖析（分阶段计时） | ✅ | ⚠️ | ✅ | ⚠️ | ❌ |
| ER 图 / 数据库关系图 | ❌ | ✅ | ✅ | ✅ | ❌ |
| 图表 / 仪表盘（数据可视化） | ✅ | ✅ | ✅ | ⚠️ 绘图 | ❌ |
| 用户 / 角色 / 权限管理 | ✅ | ✅ | ✅ | ✅ | ⚠️ |
| 会话 / 锁监控 | ✅ | ⚠️ PRO | ✅ | ⚠️ | ❌ |
| Mock 数据生成 / 数据脱敏 | ✅ | ⚠️ PRO | ✅ | ❌ | ❌ |
| AI 助手（自然语言 → SQL） | ✅ | ⚠️ PRO | ✅ v17 | ✅ | ⚠️ |

结论：**核心数据库管理链路（连接、浏览、SQL 开发、编辑、设计、迁移、对比、备份、导入导出、任务）已基本对齐主流工具**；功能取舍与后续方向以 [Roadmap.md](./Roadmap.md) 为准，已实现能力的具体边界见 [Avalonia 版 README](DatabaseManager.Avalonia/README.md)，待验收项见 [docs/backlog.md](DatabaseManager.Avalonia/docs/backlog.md)。

---

## 功能路线图（Roadmap）

2026-09-12 已实现多结果集与快照、增强数据编辑、执行计划树、SSH 隧道和多步骤任务。范围见 [Roadmap.md](./Roadmap.md)，已完成能力与限制见 [Avalonia 版 README](./DatabaseManager.Avalonia/README.md)，待验收项见 [docs/backlog.md](./DatabaseManager.Avalonia/docs/backlog.md)。

> 依据与主流平台的差距分析整理。**2026-09 批次已实现**：全库数据搜索、数据网格内交互式筛选/排序、连接分组与颜色标签、图表/仪表盘、用户/权限管理 UI、会话与锁监控、任务定时调度、查询性能剖析、结果区浮动/停靠（实施情况见 [Avalonia 版 README](./DatabaseManager.Avalonia/README.md)，验收边界见 [docs/backlog.md](./DatabaseManager.Avalonia/docs/backlog.md)）。

### P0 · 本批次交付与暂缓

| # | 功能 | 说明 | 参考 |
| --- | --- | --- | --- |
| 1 | **SSH 隧道连接（已实现）** | 密码/密钥认证、主机指纹校验与连接复用；真实 SSH 环境验收待补 | DBeaver / Navicat / TablePlus |
| 2 | **ER 图（数据库关系图，暂缓）** | 库/Schema/表级右键生成 ER 图：表节点 + 外键关系连线，自动布局、缩放、导出图片；WinForms 版曾有 `frmDatabaseDiagram` | DBeaver / DataGrip / Navicat |

### P2 · 进阶能力（2026-09-13 已交付）

九项 P2 已接入「工具 → 数据工作台」及仪表盘：查询/视图构建、测试数据、质量剖析、数据字典、AI SQL、连接迁移、ODBC/Access/DBF 导入、仪表盘深化、数据脱敏。结果网格布局记忆暂缓，图片工具入口已移除；使用边界与待验收见 [docs/backlog.md](./DatabaseManager.Avalonia/docs/backlog.md)。

| # | 功能 | 说明 | 参考 |
| --- | --- | --- | --- |
| 3 | **测试数据生成（Mock Data）** | 按列类型/规则批量生成测试数据（随机、区间、枚举、正则、引用表） | DBeaver Mock Data / Navicat |
| 4 | **数据脱敏** | 导出与查询结果的敏感列脱敏（手机号/证件/银行卡等规则），规则可配置 | DBeaver PRO / dbForge |
| 5 | **网格排序记忆与列宽持久化（暂缓）** | 结果网格的列宽/排序/布局按标签页记忆（当前筛选排序随结果集重置） | DBeaver |

### P3 · 长期 / 差异化方向

| # | 功能 | 说明 | 参考 |
| --- | --- | --- | --- |
| 8 | **存储过程调试器（已决策不做）** | 需数据库侧调试协议（pldbgapi / DBMS_DEBUG）与实例权限，无环境可验证 | DBeaver PRO / DataGrip |
| 9 | **NoSQL 支持** | MongoDB / Redis 的连接与文档浏览、查询（作为独立产品线评估） | DBeaver / Navicat / DbGate |
| 10 | **数据 Notebook** | 交互式 SQL + Markdown + 结果混排的笔记本（类 Jupyter / Azure Data Studio） | Azure Data Studio |
| 11 | **团队协作与云同步（已决策不做）** | 需服务端、账号体系与审计存储，超出单机桌面产品范围 | Beekeeper / Navicat Cloud |
| 12 | **更多数据库类型（DuckDB / 达梦已实现）** | DuckDB 与达梦 DM8 已接入（未经真实实例验收，转换拦截）；KingbaseES V8 已通过真实实例验收（PG 兼容模式）；ClickHouse 等其余类型与 KingbaseES 其余兼容模式按需求评估 | DBeaver |
| 13 | **完整 Dock 拖拽布局（已决策不做）** | 评估结论为回归面过大、投入产出比不足；保留现有结果区浮动/停靠 | DBeaver / DataGrip |
| 14 | **对象树右键菜单图标补全（已实现）** | 菜单项图标按动作关键词统一自动分配（删除/刷新/连接/复制/导入导出/新建/编辑/过滤/对比/统计/SQL 生成等），PNG 显式图标优先 | — |
| 15 | **代码模板外部化（T1 已落地）** | 模板契约/引擎/目录已实现（`Profiles/Templates/`），T2 管理与导入导出、T3 内置模板分批迁移待推进 | — |

---

## 构建与运行

### 环境要求
- 源码构建需要 .NET 10 SDK；从 v1.1.3 起，Windows/Linux x64 发布包自带 .NET 运行时，解压即可运行，无需另行安装 .NET。
- Windows / Linux / macOS（需 GUI 环境）
- 对应数据库的客户端驱动（随 NuGet 包引入）；备份/恢复功能需对应数据库客户端工具（mysqldump、pg_dump 等）

### 构建
```powershell
# 构建推荐的 Avalonia 跨平台解决方案
dotnet build DatabaseManager.Avalonia\DatabaseManager.Avalonia.sln
```

### 运行
```powershell
# 运行 Avalonia 跨平台客户端
dotnet run --project DatabaseManager.Avalonia\DatabaseManager.Avalonia\DatabaseManager.Avalonia.csproj
```

### 回归验证

回归项目已包含在 Avalonia 解决方案中，但属于控制台断言程序，仍需直接运行；`dotnet test` 不会代替这些检查：

```powershell
dotnet run --project DatabaseManager.Avalonia/DatabaseManager.AppCore.RegressionTests -c Release
```

成功输出 `All regression checks passed.`；未设置 `DBSMOKE_CONNSTR` 时跳过 PostgreSQL 集成检查。隔离 UI 冒烟、数据库环境要求与截图入口见 [验证与冒烟说明](docs/smoke/verification.md)。

---

## 目录说明

- `DatabaseInterpreter/`：核心数据访问与 Schema 解析引擎及各数据库适配器。
- `DatabaseConverter/`：结构与数据迁移引擎及各数据库适配器。
- `DatabaseManager/`：共享客户端核心（`Core`）、工具（`FileUtility`、`Profile`）。
- `DatabaseManager.Avalonia/`：主线 Avalonia 跨平台客户端（`AppCore` 业务层 + `Avalonia` UI 层 + 技术与测试文档）。

---

## 相关文档

- [Roadmap.md](./Roadmap.md)：功能决策与优先级（含明确不做清单）。
- [DatabaseManager.Avalonia/README.md](./DatabaseManager.Avalonia/README.md)：Avalonia 版架构、技术选型与已完成能力。
- [DatabaseManager.Avalonia/docs/backlog.md](./DatabaseManager.Avalonia/docs/backlog.md)：未完成事项与待验收清单。
- [DatabaseManager.Avalonia/docs/query-database-selection.md](./DatabaseManager.Avalonia/docs/query-database-selection.md)：标签连接、数据库选择与共享事务规则。
- [DatabaseManager.Avalonia/docs/sql-completion.md](./DatabaseManager.Avalonia/docs/sql-completion.md)：智能提示范围、限制与大脚本测量。
- [DatabaseManager.Avalonia/docs/kingbasees-support-plan.md](./DatabaseManager.Avalonia/docs/kingbasees-support-plan.md)：KingbaseES 支持计划与兼容性边界。
