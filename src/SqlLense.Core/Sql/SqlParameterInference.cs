using System;
using System.Collections.Generic;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlLense.Schema;

namespace SqlLense.Sql
{
    /// <summary>A <c>@variable</c> that a SQL batch uses without declaring it.</summary>
    public sealed class SqlParameterUsage
    {
        internal SqlParameterUsage(string name, int offset)
        {
            Name = name;
            Offset = offset;
        }

        /// <summary>The name with its <c>@</c>.</summary>
        public string Name { get; }

        /// <summary>Where the variable is first used.</summary>
        public int Offset { get; internal set; }

        /// <summary>The SQL type, when the schema or the SQL itself tells it.</summary>
        public string? SqlType { get; internal set; }

        /// <summary>Where <see cref="SqlType"/> came from, such as <c>Orders.CustomerId</c>.</summary>
        public string? TypeSource { get; internal set; }

        /// <summary>Passed as <c>OUTPUT</c> to a procedure.</summary>
        public bool IsOutput { get; internal set; }
    }

    /// <summary>
    /// Finds the parameters a batch uses (variables it never declares) and infers their types from
    /// the columns and procedure parameters they are compared with, assigned to or passed to.
    /// </summary>
    public static class SqlParameterInference
    {
        /// <summary>
        /// Lists the undeclared variables of <paramref name="sql"/> in order of first use. Returns an
        /// empty list when the SQL does not parse. Placeholder variables are left out.
        /// </summary>
        public static IReadOnlyList<SqlParameterUsage> Infer(string sql, DatabaseSchema? schema)
        {
            SqlParseResult parse = SqlParser.Parse(sql);
            if (parse.HasErrors || parse.Fragment == null)
            {
                return Array.Empty<SqlParameterUsage>();
            }

            SqlAnalysisResult analysis = schema == null ? SqlAnalysisResult.Empty : SqlEngine.Analyze(sql, schema);
            Visitor visitor = new Visitor(schema, analysis);
            parse.Fragment.Accept(visitor);

            List<SqlParameterUsage> result = new List<SqlParameterUsage>();
            foreach (SqlParameterUsage usage in visitor.Usages)
            {
                if (!visitor.Declared.Contains(usage.Name) && !SqlEngine.IsPlaceholder(usage.Name))
                {
                    result.Add(usage);
                }
            }

            result.Sort((a, b) => a.Offset.CompareTo(b.Offset));
            return result;
        }

        private sealed class Visitor : TSqlFragmentVisitor
        {
            private readonly DatabaseSchema? _schema;
            private readonly SqlAnalysisResult _analysis;
            private readonly Dictionary<string, SqlParameterUsage> _byName = new Dictionary<string, SqlParameterUsage>(StringComparer.OrdinalIgnoreCase);

            public Visitor(DatabaseSchema? schema, SqlAnalysisResult analysis)
            {
                _schema = schema;
                _analysis = analysis;
            }

            /// <summary>The <c>@name</c> in <c>EXEC proc @name = value</c>: the procedure's parameter, not a variable.</summary>
            private readonly HashSet<VariableReference> _procedureParameterNames = new HashSet<VariableReference>();

            public List<SqlParameterUsage> Usages { get; } = new List<SqlParameterUsage>();

            public HashSet<string> Declared { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            public override void ExplicitVisit(VariableReference node)
            {
                if (!_procedureParameterNames.Contains(node))
                {
                    Get(node);
                }

                base.ExplicitVisit(node);
            }

            public override void Visit(DeclareVariableElement node) => Declared.Add(node.VariableName.Value);

            public override void Visit(DeclareTableVariableBody node)
            {
                if (node.VariableName != null)
                {
                    Declared.Add(node.VariableName.Value);
                }
            }

            public override void Visit(ProcedureParameter node) => Declared.Add(node.VariableName.Value);

            public override void Visit(BooleanComparisonExpression node) => Pair(node.FirstExpression, node.SecondExpression);

            public override void Visit(LikePredicate node) => Pair(node.FirstExpression, node.SecondExpression);

            public override void Visit(BooleanTernaryExpression node)
            {
                Pair(node.FirstExpression, node.SecondExpression);
                Pair(node.FirstExpression, node.ThirdExpression);
            }

            public override void Visit(InPredicate node)
            {
                foreach (ScalarExpression value in node.Values)
                {
                    Pair(node.Expression, value);
                }
            }

            public override void Visit(AssignmentSetClause node)
            {
                if (node.Column != null)
                {
                    Pair(node.Column, node.NewValue);
                }
            }

            public override void Visit(InsertSpecification node)
            {
                if (!(node.InsertSource is ValuesInsertSource values))
                {
                    return;
                }

                foreach (RowValue row in values.RowValues)
                {
                    for (int i = 0; i < row.ColumnValues.Count && i < node.Columns.Count; i++)
                    {
                        Pair(node.Columns[i], row.ColumnValues[i]);
                    }
                }
            }

            public override void Visit(TopRowFilter node) => SetFixed(node.Expression, "bigint", "TOP");

            public override void Visit(OffsetClause node)
            {
                SetFixed(node.OffsetExpression, "bigint", "OFFSET");
                SetFixed(node.FetchExpression, "bigint", "FETCH");
            }

            public override void Visit(ExecuteSpecification node)
            {
                if (!(node.ExecutableEntity is ExecutableProcedureReference procedure) || procedure.ProcedureReference?.ProcedureReference?.Name == null)
                {
                    return;
                }

                SchemaObjectName name = procedure.ProcedureReference.ProcedureReference.Name;
                SchemaObject? target = _schema?.Find(name.SchemaIdentifier?.Value, name.BaseIdentifier.Value);
                for (int i = 0; i < procedure.Parameters.Count; i++)
                {
                    ExecuteParameter argument = procedure.Parameters[i];
                    if (argument.Variable != null)
                    {
                        _procedureParameterNames.Add(argument.Variable);
                    }

                    if (!(Unwrap(argument.ParameterValue) is VariableReference variable))
                    {
                        continue;
                    }

                    SqlParameterUsage usage = Get(variable);
                    usage.IsOutput |= argument.IsOutput;
                    SchemaParameter? parameter = FindParameter(target, argument.Variable?.Name, i);
                    if (parameter != null && usage.SqlType == null)
                    {
                        usage.SqlType = parameter.DataType;
                        usage.TypeSource = target!.Name + " " + parameter.Name;
                    }
                }
            }

            private static SchemaParameter? FindParameter(SchemaObject? procedure, string? name, int position)
            {
                if (procedure == null)
                {
                    return null;
                }

                if (name != null)
                {
                    foreach (SchemaParameter parameter in procedure.Parameters)
                    {
                        if (string.Equals(parameter.Name, name, StringComparison.OrdinalIgnoreCase))
                        {
                            return parameter;
                        }
                    }

                    return null;
                }

                return position < procedure.Parameters.Count ? procedure.Parameters[position] : null;
            }

            /// <summary>Types the variables on one side from a column on the other, in either direction.</summary>
            private void Pair(ScalarExpression? left, ScalarExpression? right)
            {
                Assign(left, right);
                Assign(right, left);
            }

            private void Assign(ScalarExpression? columnSide, ScalarExpression? variableSide)
            {
                if (!(Unwrap(columnSide) is ColumnReferenceExpression column) || variableSide == null)
                {
                    return;
                }

                IList<Identifier>? identifiers = column.MultiPartIdentifier?.Identifiers;
                if (identifiers == null || identifiers.Count == 0)
                {
                    return;
                }

                SqlSymbol? symbol = _analysis.FindSymbolAt(identifiers[identifiers.Count - 1].StartOffset);
                if (symbol?.Kind != SqlSymbolKind.Column || symbol.Column == null)
                {
                    return;
                }

                foreach (VariableReference variable in VariablesIn(variableSide))
                {
                    SqlParameterUsage usage = Get(variable);
                    if (usage.SqlType == null)
                    {
                        usage.SqlType = symbol.Column.DataType;
                        usage.TypeSource = symbol.Object.Name + "." + symbol.Column.Name;
                    }
                }
            }

            private void SetFixed(ScalarExpression? expression, string type, string source)
            {
                if (Unwrap(expression) is VariableReference variable)
                {
                    SqlParameterUsage usage = Get(variable);
                    if (usage.SqlType == null)
                    {
                        usage.SqlType = type;
                        usage.TypeSource = source;
                    }
                }
            }

            /// <summary>The variable itself, or the variables of a string concatenation such as <c>'%' + @name + '%'</c>.</summary>
            private static IEnumerable<VariableReference> VariablesIn(ScalarExpression expression)
            {
                ScalarExpression? unwrapped = Unwrap(expression);
                if (unwrapped is VariableReference variable)
                {
                    yield return variable;
                }
                else if (unwrapped is BinaryExpression binary && binary.BinaryExpressionType == BinaryExpressionType.Add)
                {
                    foreach (VariableReference inner in VariablesIn(binary.FirstExpression))
                    {
                        yield return inner;
                    }

                    foreach (VariableReference inner in VariablesIn(binary.SecondExpression))
                    {
                        yield return inner;
                    }
                }
            }

            private static ScalarExpression? Unwrap(ScalarExpression? expression)
            {
                while (expression is ParenthesisExpression parenthesis)
                {
                    expression = parenthesis.Expression;
                }

                return expression;
            }

            private SqlParameterUsage Get(VariableReference variable)
            {
                string name = variable.Name;
                if (!_byName.TryGetValue(name, out SqlParameterUsage? usage))
                {
                    usage = new SqlParameterUsage(name, variable.StartOffset);
                    _byName.Add(name, usage);
                    Usages.Add(usage);
                }
                else if (variable.StartOffset < usage.Offset)
                {
                    usage.Offset = variable.StartOffset;
                }

                return usage;
            }
        }
    }
}
