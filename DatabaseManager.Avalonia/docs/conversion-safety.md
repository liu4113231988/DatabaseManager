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
- PostgreSQL PL/pgSQL 的反向转换只支持验证过的小范围（例如无参数的简单数值返回和单一整型局部变量赋值）；其他正文、属性和调用契约必须重写，不生成空正文占位。
- SQLite 的数值亲和性不保证定点小数精确存储，且没有原生 SQL 定义的函数/过程。涉及高精度数值和此类对象时，先确认表示方式或换用支持原生定点小数/例程的目标。
- 跨库会拒绝缺少映射的类型、无法保证精度的值域和缺少原生表示的 PostgreSQL 数组。金仓、达梦及 DuckDB 的连接和管理功能保留；跨引擎迁移入口暂禁，等待对应真实实例验收。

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
