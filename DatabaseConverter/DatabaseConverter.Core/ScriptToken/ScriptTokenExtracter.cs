using SqlAnalyser.Model;
using System.Collections.Generic;

namespace DatabaseConverter.Core
{
    public class ScriptTokenExtracter
    {
        public Statement Statement { get; set; }

        private readonly List<TokenInfo> tokens = new List<TokenInfo>();

        public ScriptTokenExtracter(Statement statement) => this.Statement = statement;

        public IEnumerable<TokenInfo> Extract()
        {
            this.tokens.Clear();
            Visit(this.Statement);
            return this.tokens;
        }

        private void VisitAll<T>(IEnumerable<T> nodes)
        {
            if (nodes == null) return;
            foreach (T node in nodes) Visit(node);
        }

        // Walk the AST through real property accesses. Reflection over node.GetType()
        // loses members in the Native AOT build, leaving raw ANTLR GetText() tokens
        // (without spaces, type mappings, or translated function arguments).
        private void Visit(object node)
        {
            if (node is TokenInfo token)
            {
                this.tokens.Add(token);
                if (token is ColumnName c)
                {
                    Visit(c.DataType);
                    Visit(c.TableName);
                }
                if (token is NameToken name) Visit(name.Alias);
                VisitAll(token.Children);
                return;
            }

            switch (node)
            {
                case SelectStatement select:
                    VisitAll(select.Columns); VisitAll(select.Intos); Visit(select.TableName);
                    Visit(select.Where); VisitAll(select.GroupBy); Visit(select.Having);
                    VisitAll(select.UnionStatements); VisitAll(select.WithStatements);
                    VisitAll(select.FromItems); VisitAll(select.OrderBy); Visit(select.Option);
                    Visit(select.TopInfo); Visit(select.LimitInfo);
                    break;
                case FromItem from: Visit(from.TableName); Visit(from.Alias); Visit(from.SubSelectStatement); VisitAll(from.JoinItems); break;
                case JoinItem join: Visit(join.TableName); Visit(join.Condition); Visit(join.PivotItem); Visit(join.UnPivotItem); Visit(join.Alias); break;
                case PivotItem pivot: Visit(pivot.AggregationFunctionName); Visit(pivot.AggregatedColumnName); Visit(pivot.ColumnName); VisitAll(pivot.Values); break;
                case UnPivotItem unpivot: Visit(unpivot.ValueColumnName); Visit(unpivot.ForColumnName); VisitAll(unpivot.InColumnNames); break;
                case SelectTopInfo top: Visit(top.TopCount); break;
                case SelectLimitInfo limit: Visit(limit.StartRowIndex); Visit(limit.RowCount); break;
                case WithStatement with: Visit(with.CTE); Visit(with.Name); VisitAll(with.Columns); VisitAll(with.SelectStatements); break;
                case UnionStatement union: Visit(union.SelectStatement); break;
                case InsertStatement insert: Visit(insert.TableName); VisitAll(insert.Columns); VisitAll(insert.Values); VisitAll(insert.SelectStatements); break;
                case UpdateStatement update: VisitAll(update.TableNames); VisitAll(update.SetItems); VisitAll(update.FromItems); Visit(update.Condition); Visit(update.Option); break;
                case NameValueItem item: Visit(item.Name); Visit(item.Value); Visit(item.ValueStatement); break;
                case DeleteStatement delete: Visit(delete.TableName); VisitAll(delete.FromItems); Visit(delete.Condition); break;
                case TruncateStatement truncate: Visit(truncate.TableName); break;
                case CreateTableStatement createTable: Visit(createTable.TableInfo); Visit(createTable.ObjectName); break;
                case CreateStatement create: Visit(create.ObjectName); break;
                case DropStatement drop: Visit(drop.ObjectName); break;
                case DeclareTableStatement declareTable: Visit(declareTable.TableInfo); break;
                case TableInfo table: Visit(table.Name); VisitAll(table.Columns); VisitAll(table.Constraints); Visit(table.SelectStatement); break;
                case ColumnInfo column: Visit(column.Name); Visit(column.DataType); Visit(column.DefaultValue); Visit(column.ComputeExp); VisitAll(column.Constraints); break;
                case ConstraintInfo constraint: Visit(constraint.Name); VisitAll(constraint.ColumnNames); Visit(constraint.ForeignKey); Visit(constraint.Definition); break;
                case ForeignKeyInfo fk: Visit(fk.TableName); VisitAll(fk.ColumnNames); Visit(fk.RefTableName); VisitAll(fk.RefColumNames); break;
                case DeclareVariableStatement declare: Visit(declare.Name); Visit(declare.DefaultValue); Visit(declare.DataType); break;
                case SetStatement set: Visit(set.Key); Visit(set.Value); Visit(set.ValueStatement); break;
                case IfStatement ifStatement: VisitAll(ifStatement.Items); break;
                case IfStatementItem arm: Visit(arm.Condition); Visit(arm.CondtionStatement); VisitAll(arm.Statements); break;
                case CaseStatement caseStatement: Visit(caseStatement.VariableName); VisitAll(caseStatement.Items); break;
                case LoopStatement loop: Visit(loop.Name); Visit(loop.LoopCursorInfo); Visit(loop.Condition); VisitAll(loop.Statements); break;
                case LoopCursorInfo cursorInfo: Visit(cursorInfo.IteratorName); Visit(cursorInfo.StartValue); Visit(cursorInfo.StopValue); Visit(cursorInfo.SelectStatement); break;
                case WhileStatement whileStatement: Visit(whileStatement.Condition); VisitAll(whileStatement.Statements); break;
                case LoopExitStatement exit: Visit(exit.Condition); break;
                case IterateStatement iterate: Visit(iterate.Content); break;
                case LeaveStatement leave: Visit(leave.Content); break;
                case GotoStatement jump: Visit(jump.Label); VisitAll(jump.Statements); break;
                case ExceptionStatement exception: VisitAll(exception.Items); break;
                case ExceptionItem handler: Visit(handler.Name); VisitAll(handler.Statements); break;
                case TryCatchStatement tryCatch: VisitAll(tryCatch.TryStatements); VisitAll(tryCatch.CatchStatements); break;
                case CallStatement call: Visit(call.Name); VisitAll(call.Parameters); break;
                case CallParameter parameter: Visit(parameter.Name); Visit(parameter.Value); break;
                case PreparedStatement prepared: Visit(prepared.Id); Visit(prepared.FromSqlOrVariable); VisitAll(prepared.ExecuteVariables); break;
                case ReturnStatement returnStatement: Visit(returnStatement.Value); Visit(returnStatement.Query); break;
                case PrintStatement print:
                    Visit(print.Content);
                    if (print.FormatParts != null) foreach (var part in print.FormatParts) Visit(part.Argument);
                    break;
                case RaiseErrorStatement raise:
                    Visit(raise.ErrorCode); Visit(raise.Content);
                    if (raise.FormatParts != null) foreach (var part in raise.FormatParts) Visit(part.Argument);
                    break;
                case TransactionStatement transaction: Visit(transaction.Content); break;
                case DeclareCursorStatement declareCursor: Visit(declareCursor.CursorName); Visit(declareCursor.SelectStatement); break;
                case DeclareCursorHandlerStatement handler: VisitAll(handler.Conditions); VisitAll(handler.Statements); break;
                case OpenCursorStatement open: Visit(open.CursorName); break;
                case FetchCursorStatement fetch: Visit(fetch.CursorName); VisitAll(fetch.Variables); break;
                case CloseCursorStatement close: Visit(close.CursorName); break;
                case DeallocateCursorStatement deallocate: Visit(deallocate.CursorName); break;
            }
        }
    }
}
