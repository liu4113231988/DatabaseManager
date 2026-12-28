using Antlr4.Runtime;
using Antlr4.Runtime.Tree;
using SqlAnalyser.Model;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using static PlSqlParser;

namespace SqlAnalyser.Core
{
    /// <summary>
    /// Oracle 旧式外连接（列后面的 <c>(+)</c>）在分析前改写成 ANSI <c>LEFT/RIGHT JOIN ... ON (...)</c>。
    /// 只在文本层做局部替换：之后仍走正常的解析、token 翻译与生成流程，
    /// 函数映射、引用符和子查询等处理不会因为合成 token 而失效。
    /// 无法等价改写的形态（与 OR 组合、多个 (+) 表、无连接条件的过滤、子查询里的 (+) 等）
    /// 在改写阶段就抛出明确诊断，避免生成看似可执行但语义不同的脚本。
    /// </summary>
    internal static class OracleOuterJoinRewriter
    {
        private const string OrNotSupported =
            "Oracle outer join (+) cannot be combined with OR; rewrite the query with explicit LEFT/RIGHT JOIN ... ON (...) clauses.";

        private sealed class Edit
        {
            public int Start;
            public int End;
            public string Text;
        }

        private sealed class FromTable
        {
            public int Index;
            public string RawText;
            public string Key;
            public string DisplayName;
            public bool IsSimpleNamedTable;
        }

        private sealed class OuterPredicate
        {
            public int MarkedTable;
            public HashSet<int> References = new HashSet<int>();
            public string Text;
        }

        private enum JoinKind
        {
            None = 0,
            Left = 1,
            Right = 2
        }

        private sealed class JoinPlan
        {
            public JoinKind Kind;
            public List<string> Conditions = new List<string>();
        }

        /// <summary>把 <paramref name="content"/> 中可改写的 Oracle <c>(+)</c> 外连接替换为 ANSI JOIN；没有则原样返回。</summary>
        public static string Rewrite(string content, Sql_scriptContext root, Func<ParserRuleContext, List<TokenInfo>> getColumnTokens)
        {
            var blocks = new List<Query_blockContext>();
            CollectBlocks(root, 0, blocks);
            if (blocks.Count == 0)
                return content;

            var edits = new List<Edit>();
            foreach (var block in blocks)
                edits.AddRange(BuildBlockEdits(content, block, getColumnTokens));

            var builder = new StringBuilder(content);
            foreach (var edit in edits.OrderByDescending(item => item.Start))
            {
                builder.Remove(edit.Start, edit.End - edit.Start + 1);
                builder.Insert(edit.Start, edit.Text);
            }
            return builder.ToString();
        }

        private static void CollectBlocks(IParseTree node, int queryBlockDepth, List<Query_blockContext> blocks)
        {
            if (node is Query_blockContext queryBlock)
            {
                var where = queryBlock.where_clause();
                var expression = where?.expression();

                // 只统计 WHERE 自身的 (+)；子查询里的由子查询自身的 Query_block 处理。
                if (expression != null && HasOuterJoinSign(expression, stopAtSubquery: true))
                {
                    if (queryBlockDepth > 0)
                    {
                        throw new NotSupportedException(
                            "Oracle outer join (+) inside a subquery is not supported; rewrite the subquery with ANSI LEFT/RIGHT JOIN ... ON (...).");
                    }

                    blocks.Add(queryBlock);
                }

                if (queryBlock.children != null)
                {
                    foreach (var child in queryBlock.children)
                        CollectBlocks(child, queryBlockDepth + 1, blocks);
                }
                return;
            }

            if (node is ParserRuleContext context && context.children != null)
            {
                foreach (var child in context.children)
                    CollectBlocks(child, queryBlockDepth, blocks);
            }
        }

        private static List<Edit> BuildBlockEdits(string content, Query_blockContext block, Func<ParserRuleContext, List<TokenInfo>> getColumnTokens)
        {
            var where = block.where_clause();
            var expression = where.expression();
            var logical = expression.logical_expression();

            if (logical == null)
            {
                throw new NotSupportedException(
                    "Oracle outer join (+) requires a WHERE condition that can be rewritten as ANSI JOIN ... ON (...).");
            }

            var from = block.from_clause();
            if (from?.table_ref_list() == null)
            {
                throw new NotSupportedException(
                    "Oracle outer join (+) requires explicit tables in the FROM clause; rewrite the query with ANSI LEFT/RIGHT JOIN ... ON (...).");
            }

            var tableList = from.table_ref_list();
            var tableRefs = tableList.table_ref() ?? Array.Empty<Table_refContext>();

            foreach (var tableRef in tableRefs)
            {
                if ((tableRef.join_clause()?.Length ?? 0) > 0 || tableRef.pivot_clause() != null || tableRef.unpivot_clause() != null)
                {
                    throw new NotSupportedException(
                        "Oracle old-style outer join (+) cannot be combined with ANSI JOIN / PIVOT syntax; rewrite the query consistently with ANSI LEFT/RIGHT JOIN ... ON (...).");
                }
            }

            if (tableRefs.Length < 2)
            {
                throw new NotSupportedException(
                    "Oracle outer join (+) requires at least two tables in the FROM clause; rewrite the query with an explicit self join and ANSI JOIN ... ON (...).");
            }

            var tables = new List<FromTable>();
            var tableIndex = new Dictionary<string, int>(StringComparer.Ordinal);

            for (int i = 0; i < tableRefs.Length; i++)
            {
                var tableRef = tableRefs[i];
                var aux = tableRef.table_ref_aux();

                if (aux == null)
                {
                    throw new NotSupportedException(
                        "Oracle outer join (+) references a FROM item that cannot be identified; rewrite the query with ANSI LEFT/RIGHT JOIN ... ON (...).");
                }

                string rawText = Slice(content, tableRef.Start.StartIndex, tableRef.Stop.StopIndex);
                string aliasText = aux.table_alias()?.GetText();
                string key = null;

                if (!string.IsNullOrEmpty(aliasText))
                {
                    key = NormalizeIdentifier(aliasText);
                }

                if (aux.table_ref_aux_internal() is Table_ref_aux_internal_oneContext internalOne)
                {
                    var dml = internalOne.dml_table_expression_clause();

                    if (dml?.select_statement() != null)
                    {
                        // 派生表必须有别名才能被 (+) 条件引用。
                    }
                    else if (key == null && dml?.tableview_name() != null)
                    {
                        key = GetLastIdentifier(dml.tableview_name().GetText());
                    }
                }

                if (string.IsNullOrEmpty(key))
                {
                    throw new NotSupportedException(
                        "Oracle outer join (+) references a FROM item without a usable table alias; add an alias and rewrite the query with ANSI LEFT/RIGHT JOIN ... ON (...).");
                }

                // Reordering named base tables is safe for explicit projections. Derived/lateral
                // expressions and special FROM modifiers can depend on the original scope.
                string nameText = (aux.table_ref_aux_internal() as Table_ref_aux_internal_oneContext)
                    ?.dml_table_expression_clause()?.tableview_name()?.GetText();
                var table = new FromTable
                {
                    Index = i, RawText = rawText, Key = key, DisplayName = key,
                    IsSimpleNamedTable = nameText != null && tableRef.GetText() == nameText + aliasText
                };

                if (tableIndex.TryGetValue(key, out int existing))
                {
                    // 同名表/别名出现多次时引用有歧义，不能用文本改写安全判断归属。
                    tableIndex[key] = -1;
                }
                else
                {
                    tableIndex[key] = i;
                }

                tables.Add(table);
            }

            var leaves = new List<Logical_expressionContext>();
            CollectConjunctions(logical, leaves);

            var remaining = new List<string>();
            var outerPredicates = new List<OuterPredicate>();

            foreach (var leaf in leaves)
            {
                int start = leaf.Start.StartIndex;
                int stop = leaf.Stop.StopIndex;
                string raw = Slice(content, start, stop);

                var signs = Descendants(leaf).OfType<Outer_join_signContext>().ToList();

                if (signs.Count == 0)
                {
                    remaining.Add(raw);
                    continue;
                }

                if (Descendants(leaf).OfType<SubqueryContext>().Any())
                {
                    throw new NotSupportedException(
                        "Oracle outer join (+) predicate containing a subquery is not supported; rewrite the query with ANSI LEFT/RIGHT JOIN ... ON (...).");
                }

                var markedTables = new HashSet<int>();

                foreach (var sign in signs)
                {
                    var atom = sign.Parent as AtomContext;
                    var tableElement = atom?.table_element();

                    if (tableElement == null)
                    {
                        throw new NotSupportedException(
                            "Oracle outer join (+) must be applied directly to a table column such as t.col(+); rewrite the query with ANSI LEFT/RIGHT JOIN ... ON (...).");
                    }

                    var ids = tableElement.id_expression();

                    if (ids == null || ids.Length < 2)
                    {
                        throw new NotSupportedException(
                            $"Oracle outer join (+) column reference '{tableElement.GetText()}' must be qualified with its table or alias; qualify it or rewrite the query with ANSI LEFT/RIGHT JOIN ... ON (...).");
                    }

                    string qualifier = NormalizeIdentifier(ids[ids.Length - 2].GetText());
                    markedTables.Add(ResolveTable(tableIndex, qualifier));
                }

                if (markedTables.Count != 1)
                {
                    throw new NotSupportedException(
                        "Oracle outer join (+) condition references more than one outer-joined table; rewrite the query with distinct ANSI LEFT/RIGHT JOIN ... ON (...) clauses.");
                }

                int markedTable = markedTables.First();
                var predicate = new OuterPredicate
                {
                    MarkedTable = markedTable,
                    Text = RemoveOuterJoinSigns(content, start, stop, signs)
                };

                foreach (var token in getColumnTokens(leaf))
                {
                    var parts = SplitIdentifier(token.Symbol);

                    if (parts.Count == 1)
                    {
                        throw new NotSupportedException(
                            $"Oracle outer join (+) predicate contains unqualified column '{token.Symbol}'; qualify it with its table alias or rewrite the query with ANSI LEFT/RIGHT JOIN ... ON (...).");
                    }

                    string qualifier = NormalizeIdentifier(parts[parts.Count - 2]);
                    int referencedTable = ResolveTable(tableIndex, qualifier);

                    if (referencedTable != markedTable)
                        predicate.References.Add(referencedTable);
                }

                // 三段限定名（schema.table.column）在 Oracle 语法树里不是 Variable_name，而是 General_element：
                // ParseTableAndColumnNames 不会返回它们，需要单独从语法树里收集归属表。
                foreach (var qualifier in GetAtomQualifiers(leaf))
                {
                    int referencedTable = ResolveTable(tableIndex, qualifier);

                    if (referencedTable != markedTable)
                        predicate.References.Add(referencedTable);
                }

                outerPredicates.Add(predicate);
            }

            var plans = new JoinPlan[tables.Count];
            for (int i = 0; i < plans.Length; i++)
                plans[i] = new JoinPlan();

            var dependencies = new Dictionary<int, HashSet<int>>();
            var predicatesByTable = outerPredicates.GroupBy(item => item.MarkedTable)
                .ToDictionary(group => group.Key, group => group.ToList());
            foreach (var pair in predicatesByTable)
            {
                int marked = pair.Key;
                var references = pair.Value.SelectMany(item => item.References).ToHashSet();
                if (references.Count == 0)
                {
                    throw new NotSupportedException(
                        $"Oracle outer join (+) filter on table '{tables[marked].DisplayName}' has no join predicate to a preserved table; add the join condition or rewrite the query with ANSI LEFT/RIGHT JOIN ... ON (...).");
                }
                dependencies.Add(marked, references);
            }

            // A RIGHT JOIN null-extends its ENTIRE left operand, not just the marked
            // table. Only the first binary join can safely be reversed in-place.
            // A(+) = C AND B(+) = C must never become (A CROSS JOIN B) RIGHT JOIN C.
            bool reverseFirst = dependencies.TryGetValue(0, out var firstDeps)
                && firstDeps.SetEquals(new[] { 1 }) && !dependencies.ContainsKey(1);
            bool preserveOrder = dependencies.All(pair =>
                (reverseFirst && pair.Key == 0) || pair.Value.All(index => index < pair.Key));
            var order = new List<int>();
            if (preserveOrder)
            {
                order.AddRange(tables.Select(table => table.Index));
                foreach (var pair in predicatesByTable)
                {
                    if (pair.Key == 0)
                        AssignPlan(plans, 1, JoinKind.Right, pair.Value);
                    else
                        AssignPlan(plans, pair.Key, JoinKind.Left, pair.Value);
                }
            }
            else
            {
                // Preserve the SELECT * column order. Without a catalog there is no
                // safe explicit projection; do not silently reorder wildcard columns.
                if (block.selected_list()?.GetText() == "*" || tables.Any(table => !table.IsSimpleNamedTable))
                    throw new NotSupportedException(
                        "Oracle outer join (+) needs to reorder the FROM tables. Use an explicit column list and simple named tables or rewrite using explicit ANSI JOINs.");

                var emitted = new HashSet<int>();
                while (order.Count < tables.Count)
                {
                    var next = tables.FirstOrDefault(table => !emitted.Contains(table.Index)
                        && (!dependencies.TryGetValue(table.Index, out var required) || required.IsSubsetOf(emitted)));
                    if (next == null)
                        throw new NotSupportedException(
                            "Oracle outer join (+) has cyclic table dependencies; rewrite the query with explicit ANSI JOINs.");

                    order.Add(next.Index);
                    emitted.Add(next.Index);
                    if (predicatesByTable.TryGetValue(next.Index, out var conditions))
                        AssignPlan(plans, next.Index, JoinKind.Left, conditions);
                }
            }

            var fromParts = new List<string> { tables[order[0]].RawText };
            foreach (int i in order.Skip(1))
            {
                var plan = plans[i];
                if (plan.Kind == JoinKind.None)
                    fromParts.Add($"CROSS JOIN {tables[i].RawText}");
                else
                {
                    string keyword = plan.Kind == JoinKind.Left ? "LEFT JOIN" : "RIGHT JOIN";
                    fromParts.Add($"{keyword} {tables[i].RawText} ON {string.Join(" AND ", plan.Conditions)}");
                }
            }

            var edits = new List<Edit>
            {
                new Edit
                {
                    Start = tableList.Start.StartIndex,
                    End = tableList.Stop.StopIndex,
                    Text = string.Join(" ", fromParts)
                }
            };

            if (remaining.Count > 0)
            {
                edits.Add(new Edit
                {
                    Start = expression.Start.StartIndex,
                    End = expression.Stop.StopIndex,
                    Text = string.Join(" AND ", remaining)
                });
            }
            else
            {
                edits.Add(new Edit
                {
                    Start = where.Start.StartIndex,
                    End = where.Stop.StopIndex,
                    Text = string.Empty
                });
            }

            return edits;
        }

        private static void AssignPlan(JoinPlan[] plans, int step, JoinKind kind, IEnumerable<OuterPredicate> predicates)
        {
            var plan = plans[step];

            if (plan.Kind != JoinKind.None && plan.Kind != kind)
            {
                throw new NotSupportedException(
                    "Oracle outer join (+) forms a join with conflicting directions (both sides nullable); rewrite the query with explicit ANSI LEFT/RIGHT JOIN ... ON (...) clauses.");
            }

            plan.Kind = kind;

            foreach (var predicate in predicates)
                plan.Conditions.Add(predicate.Text);
        }

        private static void CollectConjunctions(Logical_expressionContext node, List<Logical_expressionContext> leaves)
        {
            bool hasPlus = HasOuterJoinSign(node, stopAtSubquery: false);
            var subs = node.logical_expression();

            if (subs == null || subs.Length == 0)
            {
                if (hasPlus && TryUnwrapParenthesized(node, out var inner))
                {
                    CollectConjunctions(inner.logical_expression(), leaves);
                    return;
                }

                leaves.Add(node);
                return;
            }

            if (node.OR() != null)
            {
                if (hasPlus)
                    throw new NotSupportedException(OrNotSupported);

                // 未涉及 (+) 的 OR 分组原样留在 WHERE 中。
                leaves.Add(node);
                return;
            }

            if (node.AND() != null)
            {
                foreach (var sub in subs)
                    CollectConjunctions(sub, leaves);
                return;
            }

            if (hasPlus)
            {
                throw new NotSupportedException(
                    "Oracle outer join (+) condition has an unsupported boolean structure; rewrite the query with ANSI LEFT/RIGHT JOIN ... ON (...).");
            }

            leaves.Add(node);
        }

        private static bool TryUnwrapParenthesized(Logical_expressionContext node, out ExpressionContext inner)
        {
            inner = null;
            var atom = FindSpanAtom(node, node.Start.StartIndex, node.Stop.StopIndex);

            if (atom == null || atom.LEFT_PAREN() == null || atom.RIGHT_PAREN() == null || atom.subquery() != null)
                return false;

            var expressions = atom.expressions();
            var items = expressions?.expression();

            if (items == null || items.Length != 1 || items[0].logical_expression() == null)
                return false;

            inner = items[0];
            return true;
        }

        private static AtomContext FindSpanAtom(IParseTree node, int start, int stop)
        {
            if (node is AtomContext atom && atom.Start.StartIndex == start && atom.Stop.StopIndex == stop)
                return atom;

            if (node is ParserRuleContext context && context.children != null)
            {
                foreach (var child in context.children)
                {
                    var found = FindSpanAtom(child, start, stop);
                    if (found != null)
                        return found;
                }
            }

            return null;
        }

        private static bool HasOuterJoinSign(IParseTree node, bool stopAtSubquery)
        {
            if (stopAtSubquery && node is SubqueryContext)
                return false;

            if (node is Outer_join_signContext)
                return true;

            if (node is ParserRuleContext context && context.children != null)
            {
                foreach (var child in context.children)
                {
                    if (HasOuterJoinSign(child, stopAtSubquery))
                        return true;
                }
            }

            return false;
        }

        private static IEnumerable<IParseTree> Descendants(IParseTree node)
        {
            yield return node;

            if (node is ParserRuleContext context && context.children != null)
            {
                foreach (var child in context.children)
                {
                    foreach (var item in Descendants(child))
                        yield return item;
                }
            }
        }

        private static IEnumerable<string> GetAtomQualifiers(Logical_expressionContext node)
        {
            foreach (var atom in Descendants(node).OfType<AtomContext>())
            {
                if (atom.outer_join_sign() != null)
                    continue;

                string raw = null;

                if (atom.table_element() is { } tableElement)
                {
                    var ids = tableElement.id_expression();
                    if (ids != null && ids.Length >= 2)
                        raw = ids[ids.Length - 2].GetText();
                }
                else if (atom.general_element() is { } generalElement)
                {
                    // 函数调用（带括号）不是列引用；schema.table.column 才会走到这里。
                    string text = generalElement.GetText();
                    if (!text.Contains('('))
                    {
                        var parts = SplitIdentifier(text);
                        if (parts.Count >= 2 && parts.Count <= 3)
                            raw = parts[parts.Count - 2];
                    }
                }

                if (!string.IsNullOrEmpty(raw))
                    yield return NormalizeIdentifier(raw);
            }
        }

        private static int ResolveTable(Dictionary<string, int> tableIndex, string qualifier)
        {
            if (tableIndex.TryGetValue(qualifier, out int index))
            {
                if (index >= 0)
                    return index;

                throw new NotSupportedException(
                    $"Oracle outer join (+) reference '{qualifier}' is ambiguous because the name is used by multiple FROM items; add distinct aliases or rewrite the query with ANSI LEFT/RIGHT JOIN ... ON (...).");
            }

            throw new NotSupportedException(
                $"Oracle outer join (+) reference '{qualifier}' does not match any table or alias in the FROM clause; qualify the column correctly or rewrite the query with ANSI LEFT/RIGHT JOIN ... ON (...).");
        }

        private static string RemoveOuterJoinSigns(string content, int start, int stop, List<Outer_join_signContext> signs)
        {
            var ranges = signs
                .Select(sign => (Start: sign.Start.StartIndex - start, End: sign.Stop.StopIndex - start + 1))
                .OrderBy(item => item.Start)
                .ToList();

            var builder = new StringBuilder(stop - start + 1);
            int position = 0;

            foreach (var range in ranges)
            {
                if (range.Start < position)
                    continue;

                builder.Append(content, start + position, range.Start - position);
                position = range.End;

                // The marker itself is a token separator: b.id(+)IS NULL must not
                // become b.idIS NULL. Existing whitespace and punctuation stay intact.
                if (start + position <= stop && char.IsLetterOrDigit(content[start + position])
                    && builder.Length > 0 && !char.IsWhiteSpace(builder[builder.Length - 1]))
                    builder.Append(' ');
            }

            builder.Append(content, start + position, (stop - start + 1) - position);
            return builder.ToString().Trim();
        }

        private static string Slice(string content, int start, int stop)
        {
            return content.Substring(start, stop - start + 1);
        }

        private static string GetLastIdentifier(string text)
        {
            var parts = SplitIdentifier(text);
            return parts.Count == 0 ? null : NormalizeIdentifier(parts[parts.Count - 1]);
        }

        private static string NormalizeIdentifier(string raw)
        {
            string text = raw?.Trim() ?? string.Empty;

            if (text.Length >= 2 && text[0] == '"' && text[text.Length - 1] == '"')
            {
                text = text.Substring(1, text.Length - 2).Replace("\"\"", "\"");
            }

            return text.ToLowerInvariant();
        }

        private static List<string> SplitIdentifier(string symbol)
        {
            var parts = new List<string>();
            if (string.IsNullOrEmpty(symbol))
                return parts;

            var current = new StringBuilder();
            bool quoted = false;

            for (int i = 0; i < symbol.Length; i++)
            {
                char c = symbol[i];

                if (c == '"')
                {
                    if (quoted && i + 1 < symbol.Length && symbol[i + 1] == '"')
                    {
                        current.Append(c);
                        i++;
                        continue;
                    }

                    quoted = !quoted;
                    current.Append(c);
                    continue;
                }

                if (c == '.' && !quoted)
                {
                    parts.Add(current.ToString());
                    current.Clear();
                    continue;
                }

                current.Append(c);
            }

            if (current.Length > 0)
                parts.Add(current.ToString());

            return parts;
        }
    }
}
