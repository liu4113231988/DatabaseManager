# 人大金仓 KingbaseES 支持计划

> 状态：A–D 已实现（2026 阶段 D 收尾）。A 的本地驱动核验、B 的连接骨架、C 的 PG 兼容对象树入口及 D 的查询/编辑/DDL/数据工具已完成代码级接入并通过回归；真实 KingbaseES V8 实例验证仍是上线前置条件，阶段 E/F 待启动。未完成与待验收事项统一登记在 [backlog.md](./backlog.md) 第二节。
> 目标：在 Avalonia 数据库管理工具中把 KingbaseES 作为独立数据库类型接入，覆盖连接、对象浏览、查询、编辑、导入导出、DDL、诊断与管理功能，并允许按实例兼容模式进行能力降级。

## 1. 结论与建议

**结论：可行，推荐独立方言实现。**

KingbaseES 官方提供 ADO.NET 数据提供程序 `Kdbndp`，包含 `KdbndpConnection`、`KdbndpCommand`、`KdbndpDataReader`、参数和事务对象；官方文档还说明提供覆盖 .NET 8 适用范围的 Kdbndp V9 NuGet 包。因此，本项目现有基于 `DbConnection`/`DbCommand` 的抽象可以复用。

不建议仅把 KingbaseES 标记为 `Postgres` 后直接上线。项目中的 PostgreSQL 解释器、Npgsql 驱动、系统目录查询、备份工具名、会话管理 SQL、EXPLAIN 输出和权限视图都含有 PostgreSQL 特定假设；而 KingbaseES 还存在 PG、Oracle、MySQL、SQL Server 等兼容模式。正确做法是新增 `KingbaseES` 方言，并在首期以 **PG 兼容模式** 为支持边界。

### 当前实现记录（A–D）

- 已引入并实际编译官方 `Kdbndp_V9 10.0.1.1011` 驱动，新增 `KingbaseES`、`KingbaseProvider`、`KingbaseConnectionBuilder` 和独立解释器；默认端口为 `54321`，仍允许用户按实例配置覆盖。Native AOT 已包含该驱动，真实实例验收仍待补。
- 连接窗口已提供 `Auto / Postgres / Oracle / SqlServer` 模式标记，并随连接侧车信息持久化。该值只描述目标服务端，**不会**试图在客户端切换兼容模式。
- `Auto` 与 `Postgres` 当前复用已接入的 PG catalog 路径；Oracle、SQL Server 模式在保存、测试和加载数据库前被拦截，且连接服务也会执行相同拦截，避免其他调用路径错误执行 PG 系统目录 SQL。
- 对象树 Schema 枚举、执行计划与只读查询剖析已接入 PG 兼容路径。表、视图、列、索引、约束、触发器、序列、函数和过程仍须用真实 V8 基准库逐项验证，未验证前不可标记为已完全支持。

官方资料：

- [KingbaseES ADO.NET 概述与版本适用范围](https://bbs.kingbase.com.cn/kingbase-doc/v9.4.12/development/application-develop-guide/application_development/client-interfaces/ado-net/ado-net-1.html)
- [Kdbndp 连接示例](https://help.kingbase.com.cn/v9.4.12/development/application-develop-guide/application_development/client-interfaces/ado-net/ado-net-13.html)
- [KingbaseES SQL 标准与词法约定](https://help.kingbase.com.cn/v9.3.11/admin/general/specification/data-access.html)

## 2. 支持边界

### 首期（MVP）

- KingbaseES V9、PG 兼容模式。
- 使用供应商提供、与目标运行环境匹配的 `Kdbndp` 驱动包。
- Windows 与 Linux 各验证一套实例；连接 TLS 由驱动连接串参数透传。
- 支持：连接测试、库/Schema/表/视图/列/索引/约束/触发器浏览、SQL 执行、结果编辑、导入导出、基础 DDL、查询历史、对象搜索。

### 第二期

- 会话和锁监控、用户与权限、执行计划、备份/恢复、结构/数据比较。
- 类型、函数、序列、分区、注释、权限及大对象等高级元数据。

### 非目标（首期明确不承诺）

- 同时完整支持 PG/Oracle/MySQL/SQL Server 全部兼容模式。
- 利用 PostgreSQL 驱动 `Npgsql` 直连替代金仓官方驱动。
- 未获得测试实例和相应权限时，对系统视图或管理命令做“猜测性兼容”。

## 3. 现有架构影响面

| 层级 | 现状 | KingbaseES 改动 |
|---|---|---|
| 模型 | `DatabaseType` 仅含 SQL Server/MySQL/Oracle/Postgres/SQLite | 新增 `KingbaseES` 枚举值及显示名、默认端口和连接表单行为 |
| 驱动 | `DatabaseInterpreter.Core` 依赖 `Npgsql` 实现 PostgreSQL | 引入审核后的 `Kdbndp` 包，新增 provider、connection builder、interpreter |
| 元数据 | `PostgresInterpreter` 查询 PostgreSQL catalog | 为 KingbaseES 编写或提炼独立 catalog 查询；不得直接复制后不验证 |
| SQL 生成 | Postgres script generator、关键字/类型配置 | 新增 KingbaseES 数据类型、函数、关键字、建表选项与脚本生成配置 |
| Avalonia 服务 | 多处用 `DatabaseType` 分支生成 SQL | 补齐全库搜索、会话、用户权限、剖析、DDL、备份和导出分支 |
| UI | 连接窗口、树结构、帮助说明列出五种数据库 | 加入金仓选项、端口/连接串提示、能力不足时的明确提示 |
| 测试 | 轻量回归项目 + 解决方案构建 | 增加无数据库单元测试、容器/测试实例集成测试及人工验收矩阵 |

## 4. 实施阶段

### 阶段 A：技术预研与决策（2–4 人日）　✅ 代码级已完成 / 🔲 实例验证待补
1. 获取目标客户实际使用的 KingbaseES 版本、兼容模式、部署 OS、字符集、TLS、认证方式和管理员权限模型。　🔲 待客户确认
2. 从官方渠道取得与 .NET 8 匹配的 `Kdbndp` NuGet 包或离线包；核验许可证、发布源、签名、依赖及 Linux 运行兼容性。　⚠️ 部分完成（已切换到官方 `Kdbndp_V9 10.0.1.1011`，并通过 Native AOT 发布与 SQLite 烟测；许可证、签名与 Linux 运行兼容性仍待核验）
3. 建立两套隔离实例：普通业务账号与 DBA/监控账号；准备含 Schema、表、视图、函数、触发器、序列、注释、中文标识符和大字段的基准库。　🔲 待实例
4. 执行最小驱动探针：打开连接、参数化 SELECT、事务提交回滚、异步 reader、多结果集、取消、超时、TLS。　🔲 待 V8 实例验证
5. 输出“PG 兼容模式首期”ADR；若关键 catalog 或驱动异步行为不满足，暂停后续开发。　✅ 已完成（本计划即 ADR）

**通过标准**：Kdbndp 在目标 .NET 8 与目标 OS 上可稳定完成连接、异步查询、参数、事务、取消和超时验证。

### 阶段 B：核心方言与连接（3–5 人日）　✅ 已完成
1. 在 `DatabaseInterpreter.Model/Enum/DatabaseType.cs` 新增 `KingbaseES`。　✅ 已完成
2. 新增 `KingbaseProvider`、`KingbaseConnectionBuilder`、`KingbaseInterpreter`，在 `DbInterpreterHelper` 注册。　✅ 已完成
3. 在核心项目添加 Kdbndp 包引用；禁止把驱动 DLL 直接散落到 UI 输出目录。　✅ 已完成
4. 在连接窗口/管理窗口加入 KingbaseES，默认端口以**实际部署配置**为准；连接表单提示 `Server`、`Port`、`Database`、`User Id`、`Password` 与可选 SSL 参数。　✅ 已完成
5. 在连接配置 JSON 版本兼容、导入导出、显示说明、连接测试和重连链路中补齐新类型。　✅ 已完成

**自动化测试**：数据库类型解析、连接串构建、驱动工厂选择、未知类型拒绝。

### 阶段 C：元数据与对象树（5–8 人日）　✅ 代码级已完成 / 🔲 实例验证待补
1. 以金仓 PG 兼容模式的官方系统目录为准实现数据库、Schema、表、视图、列、主键、外键、索引、约束、触发器、序列、函数和存储过程读取。　✅ 代码级（复用 PG catalog） / 🔲 对象类别逐项待 V8 验证
2. 处理系统 Schema/扩展对象过滤、大小写和双引号标识符，保留用户可配置的系统对象显示开关。　✅ 已完成
3. 为对象树懒加载、搜索、列智能提示、对象定义读取与对象依赖关系接入 KingbaseES。　✅ 已完成
4. 对每个 catalog 查询设置短超时和权限错误解释，不因一个对象类别不可读而阻断整棵树。　✅ 已完成

**验收数据**：至少 3 个 Schema、50 张表、跨 Schema 外键、中文/引号标识符、视图/函数/触发器各不少于 2 个。

### 阶段 D：查询、编辑、DDL 与数据工具　✅ 代码级已完成 / 🔲 实例验证待补

**已完成（代码级接入）：**
- ✅ 复用 PG 方言：标识符、分页（`LIMIT/OFFSET`）、列序号排序、服务端排序、查询剖析与执行计划路径均接入 KingbaseES。
- ✅ 脚本生成器：`DbScriptGeneratorHelper` 选择 `PostgresScriptGenerator`；同步脚本默认 Schema 接入金仓。
- ✅ 代码生成类型映射：`CodeGenerator` 的 C#/Java 数据类型映射与 PG 一致接入。
- ✅ 转换能力标记：`DbConverter.CreateSchemaIfNotExists` 放行金仓；`DefaultConvertService` 将金仓列入未验证转换集合，转换/预览/加载 Schema 映射三入口均拦截，不再静默套用 PG 翻译规则。
- ✅ 批量导入回退：PostgreSQL 二进制 COPY 绑定 `NpgsqlConnection`，金仓明确禁用并退回参数化批量插入，避免 Kdbndp 连接上类型转换/运行时失败。
- ✅ 代码级核查收尾：逐项核查所有 `DatabaseType.Postgres` 分支与金仓入口；修复 `Optimizer.cs` 中注释已声明、但分支漏加 KingbaseES 的 VACUUM 分支。

**阶段 D 五项任务状态：**
1. 验证参数符号、分页、列序号排序、标识符引用、`RETURNING`、事务与锁行为；实现专属 SQL 方言帮助器。　✅ 参数/分页/列序号排序/标识符/方言帮助器已接入；🔲 `RETURNING`/事务/锁待真实实例验证
2. 适配 `SimpleSelectParser`、数据编辑主键定位、插入/更新/删除模板及默认值/序列行为。　✅ 代码级已接入（走 PG 方言）；🔲 待集成验证
3. 新增 KingbaseES 关键字、数据类型、函数和 CREATE TABLE 选项配置；实现脚本生成器并确保输出可回放。　✅ 脚本生成器与类型映射已完成；⚠️ 关键字/建表选项等配置待 V8 验证回放
4. 验证 CSV/Excel/JSON/XML/SQL 导入导出、二进制/JSON/时间类型、批量写入和错误行报告。　🔲 代码路径已就位、批量回退已做；五种格式实际导入导出待实例验证
5. 结构/数据比较、数据库转换按能力标记显示；未验证类型转换必须禁用而非静默使用 PostgreSQL 规则。　✅ 能力标记与转换门控已落地；🔲 结构/数据比较待实例验证

**验收标准**：CRUD、分页、服务端排序、事务回滚、DDL 回放和五种导入导出在基准库通过。

### 阶段 E：运维与高级功能（5–10 人日）　✅ 代码级已完成 / 🔲 真实 V8 实例验收待补

> 2026-11-13 状态：阶段 E 的代码级路径已全部接入 KingbaseES PG 兼容模式，并通过确定性回归。Oracle / SQL Server 兼容模式仍通过 `KingbaseCompatibilityModes.GetAdminFeatureBlockReason` 明确拦截。所有运维 SQL 与客户端工具参数仍必须在目标实例上验收，不能据此声称已验证发布。

1. **会话/锁**：已按金仓 PG 兼容模式的 `sys_stat_activity`、`sys_locks`、`sys_blocking_pids()` 与 `sys_terminate_backend(pid)` 完成代码级接入；运行时探测 `sys_catalog.stat_activity`，未暴露时自动回退到 `pg_stat_activity`、`pg_blocking_pids()`、`pg_terminate_backend(pid)`；权限不足时展示所需角色/权限。　✅ 代码级 / 🔲 待 V8 实例验证
2. **用户/权限**：`sys_catalog.sys_roles` 优先、`pg_catalog.pg_roles` 回退；`information_schema` 读取表/例程授权与角色成员；CREATE/DROP USER 与 GRANT 复用 PG 兼容语法，写操作仍走现有二次确认。　✅ 代码级 / 🔲 待 V8 权限实例验证
3. **查询剖析**：只读 `EXPLAIN ANALYZE` 输入点、能力门控与错误提示。　✅ 代码级 / 🔲 计划与实际统计展示待实例验证
4. **备份恢复**：`KingbaseBackup` 调用用户显式选择的 `sys_dump`；`.sql` 用 `ksql`、归档格式用 `sys_restore` 恢复；密码经 `KBPASSWORD` / `PGPASSWORD` 环境变量传递。　✅ 代码级 / 🔲 客户端工具名、参数、编码与取消/覆盖确认待实例验证
5. **全库搜索与定时任务**：显式接入双引号标识符、LIKE 反斜杠转义与 `LIMIT`；备份能力白名单放开后定时任务可调用。　✅ 代码级 / 🔲 真实搜索结果与定时备份回放待验证

**重点风险**：运维 SQL 与工具路径强依赖版本、兼容模式和权限，必须按具体环境验收，不与核心 CRUD 一起作为上线阻塞。

### 阶段 F：质量门禁与发布（3–5 人日）　✅ 代码级门禁已完成 / 🔲 实例与 UI 验收待补

1. 增加单元测试：SQL 生成、标识符引用、分页、会话/权限 SQL、能力矩阵和错误提示。　✅ `KingbaseStageEFChecks` 覆盖能力矩阵、用户/权限 SQL、备份适配器、模式门控、全库搜索方言与发布状态
2. 增加真实数据库集成测试：基础用户与管理员用户各一套；覆盖连接中断、权限不足、取消、超时与 Unicode。　✅ 可选探针已接入（`DBSMOKE_KINGBASE_CONNSTR` / `DBSMOKE_KINGBASE_ADMIN_CONNSTR`）；🔲 未配置实例时跳过，仍需实际执行
3. 在 Windows/Linux 的目标版本上完成 UI 冒烟，记录版本、驱动包版本、实例参数、权限、日志、截图与回滚步骤。　🔲 待实例
4. 发布时标注“已验证兼容模式/版本”；其他兼容模式显示实验性或不可用。　✅ `KingbaseSupportStatus` 已给出标注数据源并锁定 `IsInstanceVerified = false`；🔲 真实验收通过后才能改为已验证

## 5. 能力矩阵（首期目标）

| 能力 | 首期状态 | 当前进度 | 说明 |
|---|---|---|---|
| 连接、查询、事务、取消、超时 | 必须 | ✅ 代码级已接入 / 🔲 待实例探针 | Kdbndp 驱动探针先行 |
| 对象树与元数据 | 必须 | ✅ 代码级已接入 / 🔲 类别逐项待 V8 验证 | 独立 catalog 验证 |
| 查询结果编辑 | 必须 | ✅ 代码级已接入 / 🔲 待集成验证 | 单表简单 SELECT + 主键 |
| DDL / 脚本 / 导入导出 | 必须 | ✅ 脚本/类型映射完成；🔲 五种格式导入导出待实例回放验证 | 按实际方言回放验证 |
| 执行计划 | 建议 | ✅ 只读 `EXPLAIN ANALYZE` 输入点已接入 / 🔲 计划展示待实例验证 | 仅只读 SELECT |
| 会话、锁、用户、权限 | 第二期 | ✅ 代码级已接入 / 🔲 待 V8 实例与权限验证 | `sys_catalog.sys_roles` 优先、`pg_catalog.pg_roles` 回退；非 PG 模式明确拦截 |
| 备份恢复 | 第二期 | ✅ 代码级已接入 / 🔲 待金仓客户端工具验证 | `sys_dump` / `ksql` / `sys_restore`，密码不进入命令行 |
| 其他兼容模式 | 后续 | 🔲 待单独计划与矩阵 | 单独计划与矩阵 |

## 6. 风险与缓解

- **驱动版本/授权风险**：Kdbndp 包按 .NET 与数据库版本选择；锁定版本、校验来源和许可证，离线部署纳入发布清单。
- **兼容模式风险**：连接时探测 `version()`、兼容模式和关键 catalog；将模式写入连接能力缓存，非 PG 模式不复用 PG 元数据 SQL。
- **系统视图差异**：每条管理 SQL 在普通账号和 DBA 账号都测试；失败返回可操作提示。
- **类型差异**：以 round-trip 测试覆盖 numeric、timestamp with time zone、json/jsonb、数组、bytea、UUID、几何和中文标识符。
- **备份恢复风险**：不假设 `pg_dump`/`pg_restore` 可用；仅使用已验证的金仓客户端工具和参数。
- **供应商升级风险**：将驱动/实例版本写入诊断信息和 CI 测试矩阵，避免升级后无感回归。

## 7. 资源与排期

在已具备可用测试实例、驱动包和 DBA 配合的前提下：

- MVP（阶段 A–D）：约 **15–25 人日**。
- 运维与高级能力（阶段 E）：约 **5–10 人日**。
- 跨平台验收与发布（阶段 F）：约 **3–5 人日**。

总计约 **23–40 人日**；若要覆盖四种兼容模式，应按每种模式额外建立独立验证与适配工作包，不能简单按比例缩减。

## 8. 启动前需要确认

1. 目标 KingbaseES 的完整版本、补丁级别和兼容模式。
2. 目标客户端 OS/.NET 版本及 Kdbndp 的获取与许可方式。
3. 测试实例连接信息、TLS/证书要求、普通账号与 DBA 账号。
4. 必须上线的运维功能范围（会话、用户权限、备份恢复是否进入首期）。
5. 是否需要 Oracle/MySQL/SQL Server 兼容模式；若需要，按独立里程碑估算。
