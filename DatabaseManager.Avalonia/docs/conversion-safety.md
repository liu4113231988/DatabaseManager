# 跨数据库转换：类型与对象验收

跨库预览或转换遇到不能安全转换的类型或对象时，会在目标库写入前报错。日志给出表、列或对象名及原因；不能把不支持当成成功，也不会把源数据库的原始 SQL 交给目标库执行。转换后仍建议开启内容校验，同时实际查询视图、执行函数和调用存储过程。

## 选择连接、数据库与 Schema

源端和目标端分别选择已保存连接、实际数据库和 Schema。读取对象、预览、执行、校验均基于本次选择，不修改已保存连接；更换源库或源 Schema 会清空旧对象清单和预览，更换目标库或目标 Schema 会清空旧映射和预览。普通模式只转换所选源 Schema，写入所选目标 Schema。只有一个 Schema 时自动采用该项。MySQL 的数据库就是 Schema；SQLite 以数据库文件为单位。

需要一次迁移多个 Schema 时，可显式打开「高级：按 Schema 映射迁移多个架构」，继续使用原有的映射和对象勾选。在普通模式，选择现有目标 Schema；要创建自定义目标 Schema，请使用高级映射并勾选「自动建 Schema」。

## 选择迁移对象

打开「数据库转换 → 转换对象」。先勾选对象类型；不加载清单时，所选类型中的全部对象参与本次转换。需要只迁移几个对象时，点击「加载 / 刷新源对象」，按 Schema、名称或类型搜索，再勾选具体对象。全选和取消当前列表只作用于可见结果；搜索隐藏的已勾选对象会单独计数，仍在迁移范围内。「清空全部勾选」会同时清空不可见对象。仅数据模式只接受表，不转换视图、例程或触发器。

预览、执行和逐表数据校验使用同一个选择范围。跨 Schema 的同名对象分别选择，PostgreSQL 例程按参数签名区分。选中的表仍带列、主键、外键、索引和约束；触发器需单独勾选。不会自动加入依赖的表、视图或例程，未选的依赖必须事先存在于目标库。同引擎迁移选中的视图、函数、存储过程或触发器时，请保留其 Schema；当前不会自动重写这些对象 DDL 中的 Schema 引用。

## 预览目标结构和检查重名

「Schema 预览」可以直接打开，点击「生成预览」只生成目标结构，不写库。「表结构」可以编辑列；「目标 SQL」随有效的目标列编辑重新生成，不可直接编辑；无效输入会阻止执行。预览是只读检查，不会创建或修改数据库对象。只选视图、函数或存储过程时，没有表列可编辑，但仍可查看目标 SQL。变更对象范围或 Schema 映射后需重新生成；「仅数据」模式不生成结构预览。

应用预览前会重新读所选源对象。选中表的列、键、索引、约束，或所选视图、例程、触发器等定义若发生变化，或者预览连接和映射已变，旧预览会失效并在写入前停止。单纯的数据行变化和未勾选对象变化不应使预览失效。

转换窗口可收起上方配置区，也可拖动分隔条给预览和日志更多空间。只有点击「执行转换」才写入目标。仅结构模式不启用批量复制与数据校验；使用事务时不启用出错继续。日志可选取复制，也可复制全部。若只取消了转换后的校验，已执行的目标变更不会因此撤销。

PostgreSQL 预览会只读检查目标表、视图和序列重名，并在日志列出对象。执行时会在用于写入的连接上再次按实际库名、Schema 和大小写核对。此外会检查迁入 PostgreSQL 的外键父表，以及 PostgreSQL → PostgreSQL 视图在系统目录中记录的直接关系依赖；已勾选的视图按依赖创建。缺依赖时正式转换会在写入前停止，不会自动扩大对象范围。预检不涵盖所有例程、动态 SQL、列签名、权限或执行行为。真重名仍停止，日志区分表、视图、序列等对象。失败或取消时日志区分「本次未向目标发出写入」「目标事务已确认回滚」（PostgreSQL、SQLite）及「可能已有变更或结果无法确认」。未确认时可能留下表或部分行，请先核对，勿直接重跑或自动删除。结构与数据一起迁移到 PostgreSQL 时建议勾选「使用事务」。

结构迁移只创建对象，不用 `OR REPLACE` / `OR ALTER` 改写已有的视图、函数、过程或触发器。预检后的同名冲突仍由数据库拒绝；需要更新旧定义时应显式走结构同步或手工审阅 DDL。

数据迁移使用分批读取，普通表不再用多次 `OFFSET` 读取不断变化的数据。PostgreSQL 源端的读取使用同一事务快照；其他引擎不承诺跨表快照。「转换后全表校验」在写入结束后重新读取两端的整个表，不会单独定位本次新增的行。原有目标数据或并发写入均可能导致全表不一致；这不等于写入失败或回滚。请先看写入状态和逐表差异，按导入键核对目标数据，勿直接重跑。正式切换建议在受控写入窗口将数据写入空目标表，再做全表内容校验。

**PostgreSQL 源库的数据迁移**在写目标前用 `ACCESS SHARE NOWAIT` 保护所选源表，并在同一个只读快照内复核列和读取数据。拿不到锁或源列已变时不写目标。普通插入、更新、删除与这个锁兼容；后来的独占 DDL 可能排队，因此不要同时发布结构变更。此保护不覆盖仅结构迁移、其他源引擎，或不需要独占锁的全部元数据变更。取消或转换结束后由事务释放锁。

## SQL Server → PostgreSQL

| 源类型或对象 | 转换 / 使用边界 |
| --- | --- |
| `money` / `smallmoney` | 使用 `numeric(19,4)` / `numeric(10,4)`，保留 4 位小数，不使用受目标货币设置影响的 `money`。 |
| `uniqueidentifier` | 使用原生 `uuid`。 |
| `datetime` | 使用 `timestamp(3) without time zone`；原有日期样式 102 的 SQL Server 例程修复保留。 |
| `datetime2(n)` / `time(n)` | 目标最多 6 位小数。源已明确定义 0～6 位时可映射；精度 7（含省略时的默认）不静默舍入。 |
| `datetimeoffset` | `timestamptz` 不能保留每条记录原始 UTC 偏移。需单独保留偏移列或按业务确认转换方式。 |
| 视图 | 保留输出列名及显式 Schema 引用。不自动删除 `SCHEMABINDING` 等影响合同的属性，需调整目标定义。 |
| 内联表值函数 | 支持简单单查询，列需要可确定的类型和名字（例如 `CAST(expr AS INT) AS answer`）。多语句表值函数、不能确定返回列类型的函数需手动确认。 |
| `OUTPUT` 参数 | 作为可读写的 `INOUT` 参数。 |
| 结果集 / 整数返回码 | PostgreSQL 的 `CALL` 不等价于 T-SQL 过程直接 SELECT 结果集或 `RETURN n`。请分别改成表函数/显式游标、或显式输出参数，并调整调用方。 |
| T-SQL 顺序游标 | 支持单个游标、单表单列、首读与循环尾均为 `FETCH NEXT ... INTO` 同一局部变量、以 `WHILE @@FETCH_STATUS = 0` 循环，并显式关闭和释放。生成 PostgreSQL `NO SCROLL` 游标，逐行执行，不改成批量更新。动态、可滚动、全局、定位更新、嵌套调用及其他状态读取需人工处理。 |
| 触发器 | 正文引用 `inserted` / `deleted` 伪表的语句级触发器会被拒绝：PostgreSQL/MySQL 只能表达单行 `NEW`/`OLD`。可安全表达时生成「触发器函数 + `CREATE TRIGGER`」，正文为空则报错，不生成空触发器。 |

默认未写选项的游标仅在过程不直接修改游标投影、筛选或排序列时才转换。PostgreSQL 游标使用快照；如果业务依赖并发写入或触发器、计算列改变游标结果，请先人工核验，或在源库确认可改成显式 `LOCAL FORWARD_ONLY STATIC READ_ONLY`。此类转换会逐次执行 `GETDATE()` 的目标表达式；请使 PostgreSQL 会话时区与源业务一致。

## 其他转换方向

- PostgreSQL 作为源库时，查询对象的 `::` 转换通过 SQL 语法树改写，不会修改字符串、注释或引号中的标识符。复杂默认值、计算列及约束中的显式类型转换仍可能要求人工给出目标表达式。
- PostgreSQL PL/pgSQL 的正文不受语法解析支持，转换器按「直筒式子集」逐条翻译整段正文（详见下表）；子集之外的正文、属性与调用契约必须重写，不生成空正文占位。
- SQLite 的数值亲和性不保证定点小数精确存储，且没有原生 SQL 定义的函数/过程。涉及高精度数值和此类对象时，先确认表示方式或换用支持原生定点小数/例程的目标。
- 跨库会拒绝缺少映射的类型、无法保证精度的值域和缺少原生表示的 PostgreSQL 数组。达梦及 DuckDB 的连接和管理功能保留，跨引擎迁移入口暂禁，等待对应真实实例验收；金仓虽已通过 V8 实例验收，跨库转换仍需完成结构翻译/类型映射验证后才放开。

### 集合运算与行限制

- 集合运算（`UNION` / `UNION ALL` / `INTERSECT` / `EXCEPT`）按全部分支保留。Oracle 源的 `MINUS` 在 PostgreSQL / MySQL / SQLite 目标输出 `EXCEPT`，Oracle 目标保留 `MINUS`。此前 Oracle 源只输出第一个分支、SQLite 源把后续分支解析成表别名、MySQL 源多段 `UNION` 丢失中间分支且 `UNION DISTINCT` 被转成 `UNION ALL`，均已修复并有 `TranslationChecks` 回归。
- `ORDER BY` / `LIMIT` / `OFFSET` 属于整个查询表达式，带集合运算时写在所有分支之后（此前各目标的 `ORDER BY` 会被插到分支之间）。MySQL 源的 `ORDER BY` 不再被解析器丢弃；`LIMIT count`、`LIMIT offset, count`、`LIMIT count OFFSET offset` 按各自参数顺序解析。SQL Server 的 `TOP (5)` 现在会去掉括号内层，不再向 MySQL / SQLite 输出非法的 `LIMIT 0,(5)`。
- PostgreSQL 源的 `WITH cte [(列清单)] AS (...)` 会递归解析正文并按目标方言输出（此前只登记名称、不解析正文，生成时抛 `ArgumentNullException`）；`LIMIT n OFFSET m`、`OFFSET m ROWS FETCH NEXT n ROWS ONLY` 与 `FETCH FIRST n ROWS ONLY` 的偏移量与行数不再丢失（`OFFSET` 可能位于 `offset_clause`，行数可能位于 `select_fetch_first_value`）。
- PostgreSQL 的 `DISTINCT ON (keys)`、`ILIKE`、`LIMIT ALL`、`WITH TIES`，以及 SQL Server 的 `CROSS` / `OUTER APPLY`、`TOP ... WITH TIES` 在非同方言转换时显式拒绝（分别需要 `ROW_NUMBER()`、`LOWER(...)` 比较、目标特有上限、`RANK()` 或 `LATERAL` 改写），避免静默丢失语义或生成非法 SQL。
- SQLite 源语句列表之后若还有多余文本（如 `CREATE VIEW ...; garbage`）会被拒绝，不再静默吞掉尾随内容。
- Oracle `FROM` 列表里的派生表 `(SELECT ...) t` 已递归转换（集合运算、排序、列引用符按目标方言生成）；`JOIN (SELECT ...)` 与 `WHERE` / `IN` 子查询里的集合运算按子 token 转换，嵌套子查询中残留的 `MINUS` 会在字面量/注释之外改写为 `EXCEPT`（Oracle 目标保持 `MINUS`）。PostgreSQL 源 `JOIN (SELECT ...) [AS] b` 与 `FROM acc AS a` 的别名不再把 `AS` 或整个子查询包进引用符。
- Oracle 外连接 `(+)` 会在分析前改写为 ANSI `LEFT/RIGHT JOIN ... ON (...)`（细则见下节）；MySQL 源因语法包限制不识别 `INTERSECT` / `EXCEPT`（转换以语法错误失败，不会静默改写）。

### Oracle 旧式外连接 `(+)`

- 改写发生在分析前的 SQL 文本层，之后仍走正常解析、函数翻译与引用符处理；`(+)` 条件里的函数（如 `NVL(b.flag(+), 'N')`）会继续按目标方言转换。
- 归属规则：`a.id = b.id(+)` 改写为 `LEFT JOIN b ON a.id = b.id`；`a.id(+) = b.id` 改写为 `RIGHT JOIN b ON ...`（保留 `FROM` 原顺序，不改变 `SELECT *` 的列顺序）。同一可空表的多个条件合并进同一个 `ON`；链式（`a → b → c`）与星型（`a` 连接多个 `(+)` 表）生成连续的 `LEFT JOIN`。
- 语义规则：带 `(+)` 的可空侧过滤条件（如 `b.flag(+) = 'Y'`）进入 `ON`，避免被 `WHERE` 过滤成内连接；未标记 `(+)` 的条件原样留在 `WHERE`（含 `OR` 分组）；未参与外连接的表生成 `CROSS JOIN`，条件仍留在 `WHERE`；字符串字面量里的 `(+)` 不改写。Oracle→Oracle 保留原写法。
- 以下形态无法可靠等价改写，显式拒绝并提示改写为 ANSI `LEFT/RIGHT JOIN ... ON (...)`：`(+)` 条件与 `OR` 组合；同一条件对两张表加 `(+)`；加 `(+)` 的列未带表限定；只有 `(+)` 过滤条件而没有连接条件；与既有 ANSI `JOIN` / `PIVOT` 混用；`(+)` 位于子查询中；可空表位于前置表且需与多张后置表外连接。`UPDATE` / `DELETE` 的 `WHERE` 等其他位置的 `(+)` 仍由残留语法检查拒绝。

### MySQL 源查询的限定列与别名

- 未加引号的限定列 `t.id`、表达式列（`a.amount * 2`、`COALESCE(a.name, 'x')`、`CASE WHEN a.amount > 0 ...`）与 `t.*` 都按目标方言引用：此前词法器把 `.id` 并进标识符，输出成「列 `t` + 别名 `.id`」，表达式里的限定列也不会加目标引用符。
- `FROM acc AS t` 与 `FROM (SELECT ...) AS x` 的表别名只取标识符本身，不再把 `AS` 一起加引用符（此前输出 `"AS x"`）；PostgreSQL 源的 `AS` 表别名同样修正。
- Oracle 源 `EXISTS (SELECT ... FROM log WHERE log.id = ...)` 里作为非保留关键字的表限定符（如 `log`）不再被误判为函数调用，避免输出 `"log"()`。

### Oracle / MySQL 空值与日期格式函数

- Oracle `NVL2(expr, not_null, is_null)` 展开为 `(CASE WHEN expr IS NOT NULL THEN not_null ELSE is_null END)`，并与 `DECODE` 一样递归展开嵌套调用，内层函数继续走目标映射；字面量与 Oracle→Oracle 保持原样。
- Oracle `TO_CHAR(date, 'YYYY-MM-DD HH24:MI:SS')` 与 MySQL `DATE_FORMAT(date, '%Y-%m-%d %H:%i:%s')` 的常见日期格式符按目标转换：SQL Server `FORMAT`（字面量中的格式字母会转义）、PostgreSQL / Oracle `TO_CHAR`、MySQL `DATE_FORMAT`、SQLite `STRFTIME`。Oracle→PostgreSQL 的 `TO_CHAR` 保持兼容写法。
- 没有等价格式符时（如 Oracle `FM` 填模式转 MySQL/SQLite、MySQL `%c`/`%e` 转 SQLite、Oracle `TO_CHAR` 数字格式、微秒转 Oracle）显式拒绝并提示重写格式串，不再把源方言函数原样输出到目标库。

### 字符串聚合

- PostgreSQL `STRING_AGG(expr, delim [ORDER BY ...])`、MySQL `GROUP_CONCAT([DISTINCT] expr [ORDER BY ...] [SEPARATOR delim])`、Oracle `LISTAGG(expr, delim) [WITHIN GROUP (ORDER BY ...)]` 按目标方言重写名称、分隔符与排序位置：SQL Server `STRING_AGG ... WITHIN GROUP`、PostgreSQL `STRING_AGG ... ORDER BY`、MySQL `GROUP_CONCAT ... ORDER BY ... SEPARATOR`、Oracle `LISTAGG ... WITHIN GROUP`、SQLite `GROUP_CONCAT(expr, delim)`。
- MySQL 表达式列现在保留原文空格（ANTLR `GetText()` 会去掉空格），并将 `GROUP_CONCAT` 的聚合表达式登记为函数 token，使其能进入函数转换链路。
- SQLite 无 `ORDER BY` / `DISTINCT` 字符串聚合等价写法、SQL Server 2017/2019 无 `DISTINCT` 字符串聚合时显式拒绝并提示重写，不再输出目标库无法执行的 `GROUP_CONCAT` / `LISTAGG`。

## PostgreSQL 例程（PL/pgSQL / LANGUAGE sql）

| 场景 | 处理方式 |
| --- | --- |
| 带 `IN` 参数的例程 | 支持。参数与返回类型走类型映射，正文中的参数引用改写为目标变量写法（`@p_name` / `p_name`），不会退化成带引用符的列名。 |
| 正文为 `[DECLARE ...] BEGIN ... END`，语句是 DML / 赋值 / `RETURN` | 支持。字符串字面量里的 `;`、`CASE` 表达式与注释按原文保留。 |
| 正文为 `LANGUAGE sql` 的 `SELECT` | 末条为单列 `SELECT` 时支持：不读表改写为 `RETURN <表达式>`；读取表时生成 `RETURN (SELECT ...)` 标量子查询（无行返回 NULL、多行报错，与 PostgreSQL 一致）。多列、通配符列、CTE / 集合运算与 `SELECT ... INTO` 拒绝。 |
| 参数默认值 | 目标为 SQL Server / Oracle / PostgreSQL 时保留；目标为 MySQL 时拒绝，因为 MySQL 不支持参数默认值语法，静默丢弃会改变调用方的可选参数契约。 |
| `SELECT ... INTO <变量>` | 支持。改写为「目标变量先置 NULL + 单行查询赋值」（Oracle `FETCH NEXT 1 ROWS ONLY` / MySQL `LIMIT 0,1` / SQL Server `TOP 1`），保留首行赋值与无结果时置空；带 OFFSET、CTE / 集合运算、通配符列或非正整数字面量 LIMIT 的写法拒绝。 |
| 标量函数正文含 DML / 查询 | 目标为 SQL Server 时拒绝（T-SQL 标量函数不允许），请把逻辑拆到过程。 |
| `RETURNS SETOF` / `RETURNS TABLE` / `OUT` `INOUT` `VARIADIC` / 带引号的参数名 | 拒绝：签名契约无法在各目标间保持一致。 |
| `IF ... THEN ... [ELSIF ...] [ELSE ...] END IF` | 支持。按块结构翻译，条件里的参数改写为目标变量；`ELSIF` 在 T-SQL 目标输出为 `ELSE IF`，Oracle / MySQL / PostgreSQL 输出 `ELSIF`。分支内可继续嵌套 `IF` 或 `BEGIN ... END` 块。 |
| 函数在 `IF` 分支里 `RETURN` | 仅当 `IF` 带 `ELSE` 且每个分支都以 `RETURN` 结束时，才认为整条 `IF` 覆盖了返回路径；否则拒绝，避免生成可能没有返回值的函数。 |
| `WHILE <条件> LOOP ... END LOOP` | 支持。条件按目标变量改写；T-SQL 输出 `WHILE ... BEGIN ... END`，MySQL 输出 `WHILE ... DO ... END WHILE`，Oracle / PostgreSQL 输出 `WHILE ... LOOP ... END LOOP`。 |
| `FOR <变量> IN [REVERSE] a..b LOOP` | PostgreSQL 和 Oracle 使用原生循环。`REVERSE` 在 PostgreSQL 中写上界到下界，在 Oracle 中写下界到上界。T-SQL / MySQL 展开成 `WHILE`，进入循环前计算边界，最后一次迭代结束后直接退出。SQL Server 标量函数不能抛出空边界所需的错误，需手动改写。转换为 T-SQL / MySQL 时各循环的迭代变量需使用不同名字。 |
| `FOR <记录> IN SELECT ... LOOP`（隐式游标） | 仅目标为 Oracle / PostgreSQL 时转换：Oracle 输出 `FOR r IN (SELECT ...) LOOP`，PostgreSQL 输出 `FOR r IN SELECT ... LOOP`，正文 `r.col` 里的记录名保持裸名字（加引用符会找不到隐式记录），字段名按目标加引用符。目标为 T-SQL / MySQL 时拒绝：它们没有隐式记录循环，必须按结果列逐个声明带类型的变量，而列类型不在例程定义里。`SELECT *`、没有别名的表达式列、`FOR ... IN EXECUTE` 一律拒绝（记录字段无从对应）。 |
| `SELECT` 的 `ORDER BY` | 保留。PostgreSQL 源以前被解析器静默丢弃（行序变成未定义），现在按排序项保留 `ASC`/`DESC`/`NULLS FIRST\|LAST`/`USING`；只给列名加引用符，限定符（表别名）与方向关键字保持裸文本，避免生成 `ORDER BY "id DESC"` 这种非法写法。表达式型排序键逐词扫描：函数名、关键字与字面量保持原样，列引用逐段加引用符。 |
| 裸 `LOOP ... END LOOP` + `EXIT` / `EXIT WHEN <条件>` | 支持。T-SQL 生成 `WHILE 1=1` + `BREAK`，MySQL 给循环加标签并生成 `LEAVE <标签>`，Oracle / PostgreSQL 生成 `EXIT WHEN`。带标签的 `EXIT <label>`（跳到外层循环）拒绝。 |
| `CASE <操作数> WHEN <值> THEN ... [ELSE ...] END CASE`（简单式） | 支持。Oracle / MySQL / PostgreSQL 输出原生 `CASE`，T-SQL 没有该语句形态，展开成 `IF <操作数>=<值> ... ELSE IF ... ELSE`。一个 `WHEN` 带多个值（`WHEN 1, 2 THEN`）拒绝，需拆成分支。 |
| `CASE WHEN <条件> THEN ... END CASE`（搜索式） | 支持。搜索式的 `WHEN` 后面直接是条件。SQL Server 将简单式和搜索式展开成 `IF` 时要求有显式 `ELSE`，以免无匹配分支时丢失 PostgreSQL 的 `CASE_NOT_FOUND` 错误。 |
| 函数在 `CASE` 分支里 `RETURN` | 仅当 `CASE` 带 `ELSE` 且所有分支都以 `RETURN` 结束时才算覆盖返回路径；否则拒绝。 |
| 函数体最后一条是 `IF` / `CASE`（分支里返回） | 目标为 SQL Server 时补一条不可达的 `RETURN NULL`：T-SQL 要求标量函数最后一条语句字面上是 `RETURN`（Msg 455），不做控制流分析。 |
| `RAISE EXCEPTION '<字面量>'` | 支持。PostgreSQL 保留 `RAISE EXCEPTION`，Oracle 输出 `RAISE_APPLICATION_ERROR`，MySQL 输出 `SIGNAL`，SQL Server 输出 `THROW`。字面量中的参数名按原文保留；字面百分号与格式占位符按源语义区分，具名异常或 SQLSTATE 未有可靠映射时拒绝。 |
| `RAISE EXCEPTION USING MESSAGE = <表达式>` | 支持。SQL Server 和 MySQL 先把表达式求值到局部变量，再将变量传给 `THROW` 或 `SIGNAL`。其它 `USING` 选项（`ERRCODE` / `DETAIL` / `HINT` / `COLUMN`）没有跨方言对应物，拒绝。 |
| `RAISE EXCEPTION '<格式>', 参数...` | 支持。格式串与参数拼成二元嵌套的 `CONCAT(...)` 消息表达式（Oracle `CONCAT` 只接受两个参数），`%%` 还原为字面量 `%`；占位符数量必须与参数数量一致，否则拒绝。参数里的 `::` 先归一化为 `CAST` 再映射目标类型；NULL 格式参数按 PostgreSQL 的 `<NULL>` 提示处理，保留空字符串和 Unicode，不让 MySQL SIGNAL 产生 NULL 消息。 |
| 目标为 SQL Server 的**标量函数**里 `RAISE` | 拒绝。需把校验移到调用方或过程。Oracle / MySQL / PostgreSQL 的函数里正常转换。 |
| `RAISE NOTICE` / `WARNING` / `INFO` | PostgreSQL 保留原级别；Oracle 输出 `DBMS_OUTPUT.PUT_LINE`，SQL Server 输出 Unicode `PRINT`；MySQL 过程用 SQLSTATE `01000` 警告，不会增加结果集。诊断通道按目标配置显示，严重性及可见范围不保证与源端完全一致。支持普通字面量和格式串；MySQL 的 `MESSAGE_TEXT` 只支持 utf8mb3、最多 128 字符，格式参数接受字面文本、NULL 和可静态证明长度的整数输入参数，超界或不可证明则拒绝。非致命消息的 `USING MESSAGE` 支持字面量、整数入参及其 `||` 拼接，NULL 入参会报错，而格式参数 NULL 显示为 `<NULL>`。复杂表达式不猜测隐式转换。SQL Server / MySQL 标量函数中的客户端消息不转换。 |
| `RAISE LOG` / `DEBUG`、裸 `RAISE`、`RAISE ... SQLSTATE` | 拒绝。`LOG` / `DEBUG` 只写 PostgreSQL 服务器日志，各目标没有等价的客户端消息通道；裸 `RAISE` 重抛当前异常，语句里没有消息；错误码没有可移植语义。 |
| `BEGIN ... EXCEPTION WHEN OTHERS THEN ... END`（例程最外层） | PostgreSQL 目标支持，保留该块的自动回滚。空处理器按目标补 `NULL;` / `DO 0;` / `DECLARE @__dbm_noop bit;`。 |
| 目标为 Oracle / SQL Server / MySQL 的异常块 | 拒绝。Oracle 和 SQL Server 的处理器不会自动回滚整个受保护块。MySQL 的 `DECLARE ... HANDLER` 必须声明在块首，当前生成器无法保持其位置和回滚语义。 |
| 嵌套的异常块、PostgreSQL 源的具名条件（`WHEN unique_violation` / `SQLSTATE 'xxxxx'`）、多个处理器 | 拒绝。嵌套块会改变处理器包住哪些语句；PostgreSQL 要求 `WHEN OTHERS` 是最后一个处理器。Oracle 源的具名条件按 `ExceptionCompatibility` 映射（`DUP_VAL_ON_INDEX` 等 → PostgreSQL 条件名 / MySQL 错误码），`WHEN OTHERS` → MySQL `SQLEXCEPTION` / SQL Server `TRY/CATCH`；无映射条件与 SQL Server 目标的具名条件拒绝。 |
| 函数在 `EXCEPTION` 块里 `RETURN` | 仅当被保护语句与处理器两条路径都以 `RETURN`（或 `RAISE`）结束时才转换，否则拒绝。 |
| 正文表达式里的 `a \|\| b`（拼接） | 支持。目标为 SQL Server 时换成 `+`（`\|\|` 在 T-SQL 里是语法错误）；目标为 MySQL 时改写成 `CONCAT(a, b, …)`（MySQL 里 `\|\|` 是逻辑或，会静默改变语义）；目标是 Oracle / PostgreSQL 时原样保留。字符串字面量里的 `\|\|` 是普通文本，不改写。 |
| 正文表达式里的 `::` 后置转换 | 支持。解析前按 PostgreSQL 语法改写为 `CAST(<表达式> AS <类型>)`，再按目标映射类型（Oracle `TO_CHAR` / MySQL `CONVERT` / SQL Server `CONVERT`），tokens 坐标同步平移；残留 `::` 仍由 `SourceSyntaxGuard` 拒绝。 |
| `RETURN QUERY` / `PERFORM` / 游标变量（`DECLARE ... CURSOR` + `FETCH`） / 动态 SQL（`EXECUTE`） / `GET DIAGNOSTICS` | 拒绝并给出具体语句位置，需人工改写。 |
| `IMMUTABLE` / `STABLE` / `STRICT` / `SECURITY DEFINER` / `PARALLEL` / `COST` / `ROWS` 等属性 | 拒绝：目标库没有对应声明，静默丢弃会改变函数的可用范围。 |

## 触发器

| 场景 | 处理方式 |
| --- | --- |
| 正文引用 `inserted` / `deleted`（T-SQL） | 拒绝并提示改写：这两个伪表是整批行，目标库的行级触发器无法保持同一行集。 |
| 源为 PostgreSQL，触发器只 `EXECUTE FUNCTION` | 拒绝并提示先转换函数再手工改写触发器，避免生成空正文。 |
| 目标为 SQL Server 且源为 `BEFORE` 触发器 | 拒绝：SQL Server 没有 `BEFORE`，改成 `INSTEAD OF` 会改变触发时机与是否取消原操作。 |
| 目标为 PostgreSQL 且源为表上的 `INSTEAD OF` | 拒绝：PostgreSQL 的 `INSTEAD OF` 只适用于视图。 |
| 其余可表达场景 | 生成触发器函数与 `CREATE TRIGGER`，保留事件、时机与正文；正文翻译失败时报错而不是输出空 `BEGIN END`。 |

## Oracle 作为源库

- `DECODE(expr, search, result, ..., [default])` 展开为目标方言的 `CASE expr WHEN ... THEN ... [ELSE ...] END`，支持嵌套调用与内部函数（如 `NVL` → `IFNULL` / `COALESCE`），字符串字面量保持原样，Oracle→Oracle 保留原文。
- `SYSDATE` / `SYSTIMESTAMP` / `CURRENT_DATE` 这类无括号函数不再被当成列名加引号：列、条件与表达式里都按词替换为目标写法——`SYSDATE` → `GETDATE()` / `CURRENT_TIMESTAMP` / `CURRENT_TIMESTAMP` / `DATETIME('NOW', 'LOCALTIME')`（SQL Server / MySQL / PostgreSQL / SQLite），`SYSTIMESTAMP` → `SYSDATETIMEOFFSET()` / `CURRENT_TIMESTAMP(6)` / `CURRENT_TIMESTAMP` / `DATETIME('NOW', 'LOCALTIME')`，`CURRENT_DATE` → `CAST(GETDATE() AS DATE)` / `CURRENT_DATE`（其余目标同名）。SQLite 无时区与小数秒类型（精度到秒），MySQL 的 `CURRENT_TIMESTAMP(6)` 无时区偏移，需要严格保留时区语义时应改用目标库的原生类型并手工核对。字符串字面量与注释里的同名文本保持原样。
- 旧式外连接 `(+)` 改写为 ANSI `LEFT/RIGHT JOIN ... ON (...)`（可空侧过滤进入 `ON`，未标记条件留在 `WHERE`；`OR` 组合、双侧 `(+)`、未限定列、无连接条件、混合 ANSI JOIN、子查询里的 `(+)` 等显式拒绝，见「Oracle 旧式外连接」）。`ROWNUM`、`CONNECT BY` 在目标库没有等价语义，仍由残留语法检查显式拒绝并提示改写为 `LIMIT/OFFSET`、`ROW_NUMBER()` 或递归 CTE。顶层、`FROM` 派生表与嵌套子查询里的 `MINUS` 均转换为 `EXCEPT`（Oracle 目标保留原写法）。
- 以非保留关键字命名的限定列（`a.id`、`a.name`、`b.pid`、`a.user_id`）不再被误判为函数调用：此前 `id` 被当成函数并在父表达式里做子串替换，导致 `b.pid` 被改坏成 `b.p"id"`。未知函数名仍按普通标识符加目标引用符。
- 触发器中对 `:NEW` / `:OLD` 的赋值可正常解析（此前会抛出 `Sequence contains no elements`）。
- 仅数据转换到已有表时，先核对目标列的实际类型；宽度、精度等不一致时，应先对齐目标结构。对较复杂的目标结构，请用隔离数据库重新回放，也不要以 DDL 创建成功代替对象行为验收。


### PostgreSQL 已有时间列

复制前从 PostgreSQL 读取真实的小数秒精度。若目标列的时间类型及有无时区语义相同，
且小数秒精度不低于所需精度，可直接写入（例如 timestamp(3) 写入 timestamp(6)）。
真实的 timestamp(0) 不会被自动修改或放行；根据业务需要手动扩列或重建目标表后再复制。
扩列不能恢复已在目标库中丢失的小数秒。

回归程序可通过 DBM_TEST_POSTGRES_CONNECTION 指向隔离测试库，实测 catalog 读取及毫秒写入。


### 列映射与复制

- 写入前按已映射的 Schema、表名和精确列名匹配，不回退到其他 Schema 的同名表。引用标识符保留大小写。目标缺列、映射冲突、目标必填列缺少来源或默认值、把普通源列写入生成列，均报出对象名。
- “仅数据”使用已有目标表的真实属性。“不重复创建”只从建表脚本剔除目标已存在的表，不从源端读取计划中删除相同的表或列。普通 INSERT 配对的列名和值使用相同的目标列顺序；批量方式只传已映射的可写列。校验缺列不会只比较交集后报告成功。
- PostgreSQL 已有 IDENTITY ALWAYS 的普通 INSERT 用 OVERRIDING SYSTEM VALUE 保留源键值；生成列由目标计算。对无默认值、无源映射的目标新增必填列，须调整结构后再复制。
- 对照测试包含 SQLite 列重排、缺列以及 PostgreSQL 跨 Schema 同名表、表名重映射、大小写不同列、普通及批量复制、生成列和 identity。SQL Server/MySQL/Oracle 等其余引擎走相同映射逻辑，并覆盖配置和脚本回归，不等于所有引擎均做了真实实例联调。
- SQL Server 目标若要保留 identity，选批量复制（显式保留源键）；普通 INSERT/脚本模式会拒绝静默重生成。Oracle 新建 BY DEFAULT identity 不再丢弃源键；已有 GENERATED ALWAYS identity 会在预检明确提示，不自动修改原表。

### 2026-12-28 发布验收
- Oracle 裸 `CURRENT_DATE` / `SYSDATE` 的时间语义保留时分秒；引号标识符及字符串中关键字不作为函数/残留语法处理。无法可靠转换的数字日期偏移明确拒绝，不生成无效目标 SQL。
- PostgreSQL 17.12 / SQLite 实际执行了新生成视图；SQL Server、Oracle、MySQL 本轮仍为生成级检查，未将未验证语义标记为实例验收。

### 2026-12-28 v1.5.3 独立复审

- 多个 CTE 的显式列清单逐项保留；仅 OFFSET、无行数 FETCH 的默认 1、TOP PERCENT 与 LIMIT 0 边界分别处理或拒绝；递归/物化 CTE、非 SELECT CTE 正文、派生表显式列别名和不支持的排序操作明确拒绝。PostgreSQL/Oracle 转 SQLite 时排序显式保留源库默认 NULL 顺序；SQL Server/MySQL 不支持显式 NULLS FIRST/LAST，需要目标专用排序表达式。对于普通跨库排序仍须核对各库默认 NULL 排序及排序规则。
- Oracle (+) 改写防止把无关前置表与可空表一起变为 NULL；多可空表依赖无法保持时显式拒绝。解析器补充平面 Unicode 坐标归一，避免后续语句字符串、列名和运算符被截断。
- DECODE 不忽略 NULL 等价关系；复杂/可能重复求值表达式仅在能证明安全的情况下映射。聚合排序位置及默认 NULL 排序按目标方言处理，复杂动态参数和不可保真的日期格式显式拒绝。
- 例程非致命消息不能额外产生业务行集。MySQL 使用有界 SQLSTATE 01000，并检查 MESSAGE_TEXT 的字符集/长度；无法可靠转换为消息通道的来源形态明确拒绝。隔离 PostgreSQL 17.12 与 MySQL 8.4.7 实际运行消息例程对照，含 NULL、Unicode BMP 字符、引号、反斜线、严格模式和 NO_BACKSLASH_ESCAPES；SQL Server/Oracle 仍为生成级。MySQL SIGNAL 的补充平面字符需拒绝，真实引擎返回转换错误。
