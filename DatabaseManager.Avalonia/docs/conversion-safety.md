# 跨数据库转换：类型与对象验收

跨库预览或转换遇到不能安全转换的类型或对象时，会在目标库写入前报错。日志给出表、列或对象名及原因；不能把不支持当成成功，也不会把源数据库的原始 SQL 交给目标库执行。转换后仍建议开启内容校验，同时实际查询视图、执行函数和调用存储过程。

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
| 触发器 | 正文引用 `inserted` / `deleted` 伪表的语句级触发器会被拒绝：PostgreSQL/MySQL 只能表达单行 `NEW`/`OLD`。可安全表达时生成「触发器函数 + `CREATE TRIGGER`」，正文为空则报错，不生成空触发器。 |

## 其他转换方向

- PostgreSQL 作为源库时，查询对象的 `::` 转换通过 SQL 语法树改写，不会修改字符串、注释或引号中的标识符。复杂默认值、计算列及约束中的显式类型转换仍可能要求人工给出目标表达式。
- PostgreSQL PL/pgSQL 的正文不受语法解析支持，转换器按「直筒式子集」逐条翻译整段正文（详见下表）；子集之外的正文、属性与调用契约必须重写，不生成空正文占位。
- SQLite 的数值亲和性不保证定点小数精确存储，且没有原生 SQL 定义的函数/过程。涉及高精度数值和此类对象时，先确认表示方式或换用支持原生定点小数/例程的目标。
- 跨库会拒绝缺少映射的类型、无法保证精度的值域和缺少原生表示的 PostgreSQL 数组。金仓、达梦及 DuckDB 的连接和管理功能保留；跨引擎迁移入口暂禁，等待对应真实实例验收。

## PostgreSQL 例程（PL/pgSQL / LANGUAGE sql）

| 场景 | 处理方式 |
| --- | --- |
| 带 `IN` 参数的例程 | 支持。参数与返回类型走类型映射，正文中的参数引用改写为目标变量写法（`@p_name` / `p_name`），不会退化成带引用符的列名。 |
| 正文为 `[DECLARE ...] BEGIN ... END`，语句是 DML / 赋值 / `RETURN` | 支持。字符串字面量里的 `;`、`CASE` 表达式与注释按原文保留。 |
| 正文为 `LANGUAGE sql` 的**单列且不读表** `SELECT` | 支持，等价改写为 `RETURN <表达式>`。读取表的查询（带 `FROM`/`WHERE`）不在此子集内，需改写为 `RETURN (SELECT ...)` 或 PL/pgSQL 正文。 |
| 参数默认值 | 目标为 SQL Server / Oracle 时保留；目标为 MySQL 时拒绝，因为生成器不输出参数默认值，静默丢弃会改变调用方的可选参数契约。 |
| `SELECT ... INTO <变量>` | 仅目标为 SQL Server 时转换；其他目标的生成器会把 `INTO` 当作建表名。 |
| 标量函数正文含 DML / 查询 | 目标为 SQL Server 时拒绝（T-SQL 标量函数不允许），请把逻辑拆到过程。 |
| `RETURNS SETOF` / `RETURNS TABLE` / `OUT` `INOUT` `VARIADIC` / 带引号的参数名 | 拒绝：签名契约无法在各目标间保持一致。 |
| `IF ... THEN ... [ELSIF ...] [ELSE ...] END IF` | 支持。按块结构翻译，条件里的参数改写为目标变量；`ELSIF` 在 T-SQL 目标输出为 `ELSE IF`，Oracle / MySQL / PostgreSQL 输出 `ELSIF`。分支内可继续嵌套 `IF` 或 `BEGIN ... END` 块。 |
| 函数在 `IF` 分支里 `RETURN` | 仅当 `IF` 带 `ELSE` 且每个分支都以 `RETURN` 结束时，才认为整条 `IF` 覆盖了返回路径；否则拒绝，避免生成可能没有返回值的函数。 |
| `WHILE <条件> LOOP ... END LOOP` | 支持。条件按目标变量改写；T-SQL 输出 `WHILE ... BEGIN ... END`，MySQL 输出 `WHILE ... DO ... END WHILE`，Oracle / PostgreSQL 输出 `WHILE ... LOOP ... END LOOP`。 |
| `FOR <变量> IN [REVERSE] a..b LOOP` | 支持整数区间。Oracle 保留原生 `FOR ... IN REVERSE a..b LOOP`；T-SQL / MySQL / PostgreSQL 展开成 `WHILE` 加显式迭代变量声明与自增步进（迭代变量不能与已有参数或变量同名，否则拒绝）。 |
| `FOR <记录> IN SELECT ... LOOP`（隐式游标） | 仅目标为 Oracle / PostgreSQL 时转换：Oracle 输出 `FOR r IN (SELECT ...) LOOP`，PostgreSQL 输出 `FOR r IN SELECT ... LOOP`，正文 `r.col` 里的记录名保持裸名字（加引用符会找不到隐式记录），字段名按目标加引用符。目标为 T-SQL / MySQL 时拒绝：它们没有隐式记录循环，必须按结果列逐个声明带类型的变量，而列类型不在例程定义里。`SELECT *`、没有别名的表达式列、`FOR ... IN EXECUTE` 一律拒绝（记录字段无从对应）。 |
| `SELECT` 的 `ORDER BY` | 保留。PostgreSQL 源以前被解析器静默丢弃（行序变成未定义），现在按排序项保留 `ASC`/`DESC`/`NULLS FIRST\|LAST`/`USING`；只给列名加引用符，限定符（表别名）与方向关键字保持裸文本，避免生成 `ORDER BY "id DESC"` 这种非法写法。表达式型排序键（函数调用、算术）原样输出。 |
| 裸 `LOOP ... END LOOP` + `EXIT` / `EXIT WHEN <条件>` | 支持。T-SQL 生成 `WHILE 1=1` + `BREAK`，MySQL 给循环加标签并生成 `LEAVE <标签>`，Oracle / PostgreSQL 生成 `EXIT WHEN`。带标签的 `EXIT <label>`（跳到外层循环）拒绝。 |
| `CASE <操作数> WHEN <值> THEN ... [ELSE ...] END CASE`（简单式） | 支持。Oracle / MySQL / PostgreSQL 输出原生 `CASE`，T-SQL 没有该语句形态，展开成 `IF <操作数>=<值> ... ELSE IF ... ELSE`。一个 `WHEN` 带多个值（`WHEN 1, 2 THEN`）拒绝，需拆成分支。 |
| `CASE WHEN <条件> THEN ... END CASE`（搜索式） | 支持。四个目标都输出 `CASE`（T-SQL 展开成 `IF`）；搜索式没有操作数，`WHEN` 后面直接是条件。 |
| 函数在 `CASE` 分支里 `RETURN` | 仅当 `CASE` 带 `ELSE` 且所有分支都以 `RETURN` 结束时才算覆盖返回路径；否则拒绝。 |
| 函数体最后一条是 `IF` / `CASE`（分支里返回） | 目标为 SQL Server 时补一条不可达的 `RETURN NULL`：T-SQL 要求标量函数最后一条语句字面上是 `RETURN`（Msg 455），不做控制流分析。 |
| `RAISE EXCEPTION '<字面量>'` | 支持。PG 保留 `RAISE EXCEPTION`，Oracle 输出 `RAISE_APPLICATION_ERROR(-20000, …)`，MySQL 输出 `SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT=…`，T-SQL 输出 `RAISERROR(…,16,1)`（severity 16 才会中断；生成器默认的 -1 既非法又只是警告）。消息字面量按原文保留，里面的参数名不会被改写成目标变量。 |
| `RAISE EXCEPTION USING MESSAGE = <表达式>` | 支持，表达式作为消息值传给各目标（T-SQL 用 `RAISERROR(@msg,16,1)`）。其它 `USING` 选项（`ERRCODE` / `DETAIL` / `HINT` / `COLUMN`）没有跨方言对应物，拒绝。 |
| 目标为 SQL Server 的**标量函数**里 `RAISE` | 拒绝：T-SQL 函数内不允许 `RAISERROR`（side-effecting operator），需把校验移到调用方或过程。Oracle / MySQL / PostgreSQL 的函数里正常转换。 |
| `RAISE NOTICE` / `WARNING` / `INFO` / `LOG` / `DEBUG`、裸 `RAISE`、`RAISE EXCEPTION '<格式>', 参数`、`RAISE ... SQLSTATE` | 拒绝。前三类不中断且各目标呈现方式不同（PRINT / DBMS_OUTPUT / notice），格式参数（`%`）与错误码没有可移植语义；裸 `RAISE` 重抛当前异常，语句里没有消息，暂不转换。 |
| `BEGIN ... EXCEPTION WHEN OTHERS THEN ... END`（例程最外层） | 目标为 Oracle / PostgreSQL 时支持：Oracle 输出「受保护语句 + `EXCEPTION WHEN OTHERS THEN` + 处理器」，PostgreSQL 输出 `EXCEPTION WHEN OTHERS THEN` 段。两者都在异常时回滚被保护语句的改动，与原语义一致。空处理器补一条 `NULL;`（Oracle 不允许空块）。 |
| 目标为 SQL Server / MySQL 的异常块 | 拒绝。T-SQL 的 `TRY/CATCH` 不会回滚被保护语句的改动（生成出来是"出错后数据不一致"的脚本）；MySQL 的 `DECLARE ... HANDLER` 必须声明在块首，生成器按原位置输出会放错位置。 |
| 嵌套的异常块、具名条件（`WHEN unique_violation` / `SQLSTATE 'xxxxx'`）、多个处理器 | 拒绝。嵌套块会改变处理器包住哪些语句；具名条件需要跨方言错误码映射（PG `unique_violation` ↔ Oracle `DUP_VAL_ON_INDEX`），PostgreSQL 还要求 `WHEN OTHERS` 是最后一个处理器。 |
| 函数在 `EXCEPTION` 块里 `RETURN` | 仅当被保护语句与处理器两条路径都以 `RETURN`（或 `RAISE`）结束时才转换，否则拒绝。 |
| 正文表达式里的 `a \|\| b`（拼接） | 支持。目标为 SQL Server 时换成 `+`（`\|\|` 在 T-SQL 里是语法错误）；目标为 MySQL 时改写成 `CONCAT(a, b, …)`（MySQL 里 `\|\|` 是逻辑或，会静默改变语义）；目标是 Oracle / PostgreSQL 时原样保留。字符串字面量里的 `\|\|` 是普通文本，不改写。 |
| 正文表达式里的 `::` 后置转换 | 拒绝并提示改写为 `CAST(<表达式> AS <类型>)`。目标为 PostgreSQL 时保留原生写法。各目标的 `CAST` 目标类型表不同（MySQL 只接受 `SIGNED`/`CHAR`/`DECIMAL` 等，Oracle 的 `VARCHAR2` 需要长度），自动改写无法保证可执行。 |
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

- `SYSDATE` / `SYSTIMESTAMP` / `CURRENT_DATE` 这类无括号函数按 `FunctionMapping.xml` 换成目标写法（`CURRENT_TIMESTAMP`、`GETDATE()` 等），不再被当成列名加引号。
- `ROWNUM`、`CONNECT BY` 在目标库没有等价语义，转换会被拒绝并提示改用 `LIMIT/OFFSET`、`ROW_NUMBER()` 或递归 CTE。
- 触发器中对 `:NEW` / `:OLD` 的赋值可正常解析（此前会抛出 `Sequence contains no elements`）。
- 仅数据转换到已有表时，先核对目标列的实际类型；宽度、精度等不一致时，应先对齐目标结构。对较复杂的目标结构，请用隔离数据库重新回放，也不要以 DDL 创建成功代替对象行为验收。
