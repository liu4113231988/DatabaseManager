# 数据库菜单逐项审核（2026-12-24）

范围：MainWindow.axaml →「数据库」的 11 个子菜单，从真实入口、窗口、ViewModel、服务及底层 SQL/文件操作检查；不将仅打开窗口等同于真实服务器验证。

| 子菜单 | 本轮重点检查/处理 | 验证入口与已知边界 |
|---|---|---|
| 数据库转换 | 独立连接→数据库→Schema、选择范围、预览代次、源/目标漂移探测、失败原 DDL 与取消路径。保持既有精确范围和保护，未重复改动。 | MainWindow 子菜单进入；ConvertObjectSelectionChecks、MigrationPreviewDriftChecks、PostgresSource/TargetGuardChecks、转换验证。未实测全部方言。 |
| 结构对比 | 核对差异生成→脚本预览→只执行选中项、目标及选择代次、确认后变更阻断。保留已修复的范围和回滚保护；显式禁用 SQL Server 目标库不可用时回落默认数据库。 | MainWindow 入口；WriteSafetyChecks、P2 SQLite 子集同步及回滚；隔离 PG 结构同步。 |
| 数据对比 | 核对目标快照、比较方式、取消、差异选择、同步 SQL、失败/未完成比较不能生成写操作；禁用 SQL Server 默认数据库回落。 | MainWindow 入口；DataCompareContextChecks、DataCompareSqlChecks、PG 数据同步；未验证所有类型和方言。 |
| 数据库诊断 | 修复长目录的 SQLite 联合查询上限、对象/架构引用、安全名称、真正 NULL 与空字符串区分、SQL Server 尾部空格处理、跨架构同名外键误判、64 位计数；切换连接/诊断类型清空旧结果、关闭取消。 | 508 张 SQLite 表、含单引号的表、真实非空/允许 NULL 列的异常记录。SQL Server 表达式依据源代码确认，未连接 SQL Server 实例；TRIM 依目标数据库规则，不保证识别所有 Unicode 空白。 |
| 数据库优化 | 需确认具体目标，配置被更改拒绝；传递取消令牌、说明前序已提交操作；Oracle/DM 不再擅自启用 ROW MOVEMENT；MySQL 目标限定当前库、SQLServer 统计失败不静默成功。 | SQLite VACUUM；其他方言的在线锁定、权限和维护语法仍需真实服务器验证。 |
| 依赖分析 | 修正引用方向映射，SQLite 补齐反向外键查询；按准确对象、Schema 检查存在性/歧义，防止同名混并；切换条件清旧结果，正则对象名转义。 | SQLite 父子 FK；PG 目录/FK/视图。动态 SQL 和脚本文本依赖仍为推断；SQLite 视图/脚本依赖没有完整原生目录，不宣称全面识别。 |
| 统计 | 去掉超长 UNION ALL，逐表实际 COUNT（SQL Server COUNT_BIG），64 位计数；失败不显示成功；命令取消，窗口新增取消按钮、任务中心同步状态、连接/统计类型改变不显示旧结果。 | 508 表 SQLite 实际计数/列长度及取消；逐表扫描真实数据可能较耗时且不代表并发写入时整个库的一致快照。 |
| 索引碎片 | 修复默认全选且无勾选列造成批量误重建；勾选/当前行明确，切换目标后结果失效，确认作用范围；SQLite VACUUM、MySQL 表级操作去重且校验处理状态；PG pgstattuple 缺失提示、按索引 OID 准确定位，排除非 B-tree；SQLServer 排除 heap、引用索引名。 | P0 真实界面选中/确认/切换连接；SQLite 实际空闲页和 VACUUM，PG 同名 B-tree 及哈希排除。MySQL、Oracle/DM、SQL Server 碎片率是不同指标，未实机验证；Oracle/DM 先确认锁风险，逐个验证后立即读取 INDEX_STATS（Oracle 官方 [INDEX_STATS](https://docs.oracle.com/en/database/oracle/oracle-database/19/refrn/INDEX_STATS.html) 仅保留最后验证索引），不再按连接库名过滤。该路径未实机验证。 |
| 数据库备份 | 保留最近的 SQLite 在线备份、WAL、一致性、加密、临时文件发布/错误回滚、恢复来源/目标确认与变化验证。 | MainWindow 入口、WriteSafetyChecks、SQLite WAL snapshot checks、P0 备份/恢复；外部 pg_dump/mysqldump 和 Oracle/DM 客户端依赖现场环境。 |
| 数据导出 | 源文件/sidecar 标准化路径保护、覆盖确认、目标文件变化保留、不覆盖已存在的续页文件；普通菜单核对所选连接与对象；明确续页仅另存剩余数据。 | SQLite 源库保护、旧导出文件保护、P2 CSV/Excel/SQL/JSON/XML 等实际文件回归。当前多页导出仍会累积 DataTable；超大数据的流式序列化另行评估，不等同于无限内存可扩展。 |
| 数据导入 | 普通菜单也重新核对已保存连接，导入导出/对比/同步等明确目标操作禁用 SQL Server 默认数据库回落；列映射必须来自仍有效的文件预览，文件长度和更新时间变化时拒绝，关闭前未开始的请求不执行；保留既有事务、错误行和取消保护。 | P2 真实导入列映射、事务失败/失败行、对象树指定目标；文件长度/mtime 是变化检测，不是内容完整性或防并发篡改的强锁。 |

验证边界：本轮仅使用隔离 SQLite、PostgreSQL 和安全测试替身；不连接实际生产库，不修改实际配置或外部服务。桌面原生 Native AOT 及 Windows 平台验证以 CI 为准。旧版协议/数据库类型/外部客户端工具的功能不因打开菜单成功而视作通过实机验证。
