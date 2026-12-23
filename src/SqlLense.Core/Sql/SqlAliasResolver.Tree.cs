using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlLense.Sql
{
    public static partial class SqlAliasResolver
    {
        /// <summary>Resolves aliases with T-SQL scoping: each query block sees its own FROM clause and the enclosing ones.</summary>
        private sealed class TreeCollector : TSqlFragmentVisitor
        {
            private static readonly StringComparer s_cmp = StringComparer.OrdinalIgnoreCase;

            private readonly Dictionary<TSqlFragment, int> _declared = new Dictionary<TSqlFragment, int>();
            private Dictionary<string, Source> _ctes = new Dictionary<string, Source>(s_cmp);
            private Scope? _scope;
            private int _orderBy;

            public Resolution Result { get; } = new Resolution();

            // -------------------------------------------------------------- statements and CTEs

            public override void Visit(StatementWithCtesAndXmlNamespaces node)
            {
                _ctes = new Dictionary<string, Source>(s_cmp);
                IList<CommonTableExpression>? ctes = node.WithCtesAndXmlNamespaces?.CommonTableExpressions;
                if (ctes == null)
                {
                    return;
                }

                foreach (CommonTableExpression cte in ctes)
                {
                    int symbol = Declare(SqlAliasKind.Cte, cte.ExpressionName);
                    Dictionary<string, int>? columns = cte.Columns.Count > 0 ? DeclareColumns(cte.Columns) : OutputAliases(cte.QueryExpression);
                    _ctes[cte.ExpressionName.Value] = new Source(symbol, columns, isAlias: false);
                }
            }

            // -------------------------------------------------------------- query blocks

            public override void ExplicitVisit(QuerySpecification node)
            {
                Scope scope = new Scope(_scope);
                if (node.FromClause != null)
                {
                    foreach (TableReference tableReference in node.FromClause.TableReferences)
                    {
                        AddSources(scope, tableReference);
                    }
                }

                foreach (SelectElement element in node.SelectElements)
                {
                    if (element is SelectScalarExpression { ColumnName: { } name } && !string.IsNullOrEmpty(name.Value))
                    {
                        scope.SelectAliases[name.Value] = Declare(SqlAliasKind.Column, name);
                    }
                }

                WithScope(scope, () => base.ExplicitVisit(node));
            }

            public override void ExplicitVisit(BinaryQueryExpression node)
            {
                node.FirstQueryExpression?.Accept(this);
                node.SecondQueryExpression?.Accept(this);
                if (node.OrderByClause == null)
                {
                    node.OffsetClause?.Accept(this);
                    node.ForClause?.Accept(this);
                    return;
                }

                // ORDER BY after UNION sees the column aliases of the first query.
                Scope scope = new Scope(_scope);
                foreach (KeyValuePair<string, int> alias in OutputAliases(node) ?? new Dictionary<string, int>())
                {
                    scope.SelectAliases[alias.Key] = alias.Value;
                }

                WithScope(scope, () =>
                {
                    node.OrderByClause.Accept(this);
                    node.OffsetClause?.Accept(this);
                    node.ForClause?.Accept(this);
                });
            }

            public override void ExplicitVisit(UpdateSpecification node) =>
                VisitDml(node.Target, node.FromClause, () => base.ExplicitVisit(node));

            public override void ExplicitVisit(DeleteSpecification node) =>
                VisitDml(node.Target, node.FromClause, () => base.ExplicitVisit(node));

            public override void ExplicitVisit(MergeSpecification node)
            {
                Scope scope = new Scope(_scope);
                if (node.Target is NamedTableReference target && node.TableAlias != null)
                {
                    int symbol = Declare(SqlAliasKind.Table, node.TableAlias);
                    AddAliasedObject(target.SchemaObject, symbol);
                    scope.Sources[node.TableAlias.Value] = new Source(symbol, null, isAlias: true);
                }
                else if (node.Target != null)
                {
                    AddSources(scope, node.Target);
                }

                if (node.TableReference != null)
                {
                    AddSources(scope, node.TableReference);
                }

                WithScope(scope, () => base.ExplicitVisit(node));
            }

            public override void ExplicitVisit(OrderByClause node)
            {
                _orderBy++;
                base.ExplicitVisit(node);
                _orderBy--;
            }

            /// <summary>ORDER BY in a window sorts input rows, so it cannot see select-list aliases.</summary>
            public override void ExplicitVisit(OverClause node)
            {
                int saved = _orderBy;
                _orderBy = -1;
                base.ExplicitVisit(node);
                _orderBy = saved;
            }

            /// <summary>UPDATE c SET ... FROM Customers c: the target names an alias from the FROM clause.</summary>
            private void VisitDml(TableReference? target, FromClause? from, Action visitChildren)
            {
                Scope scope = new Scope(_scope);
                if (from != null)
                {
                    foreach (TableReference tableReference in from.TableReferences)
                    {
                        AddSources(scope, tableReference);
                    }
                }

                if (target is NamedTableReference { Alias: null, SchemaObject: { Count: 1 } name } &&
                    scope.Sources.TryGetValue(name.BaseIdentifier.Value, out Source? aliased) && aliased.IsAlias)
                {
                    Result.Add(name.BaseIdentifier.StartOffset, name.BaseIdentifier.FragmentLength, aliased.Symbol!.Value, SqlAliasRole.Reference);
                }
                else if (target != null)
                {
                    AddSources(scope, target);
                }

                WithScope(scope, visitChildren);
            }

            // -------------------------------------------------------------- references

            public override void ExplicitVisit(ColumnReferenceExpression node)
            {
                IList<Identifier>? identifiers = node.MultiPartIdentifier?.Identifiers;
                if (identifiers != null && node.ColumnType == ColumnType.Regular)
                {
                    if (identifiers.Count == 2)
                    {
                        Source? source = FindSource(identifiers[0].Value);
                        if (source?.Symbol is int symbol)
                        {
                            Reference(identifiers[0], symbol);
                        }

                        if (source?.Columns != null && source.Columns.TryGetValue(identifiers[1].Value, out int column))
                        {
                            Reference(identifiers[1], column);
                        }
                    }
                    else if (identifiers.Count == 1 && FindUnqualifiedColumn(identifiers[0].Value) is int column)
                    {
                        Reference(identifiers[0], column);
                    }
                }

                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(SelectStarExpression node)
            {
                IList<Identifier>? identifiers = node.Qualifier?.Identifiers;
                if (identifiers is { Count: 1 } && FindSource(identifiers[0].Value)?.Symbol is int symbol)
                {
                    Reference(identifiers[0], symbol);
                }

                base.ExplicitVisit(node);
            }

            private Source? FindSource(string name)
            {
                for (Scope? scope = _scope; scope != null; scope = scope.Parent)
                {
                    if (scope.Sources.TryGetValue(name, out Source? source))
                    {
                        return source;
                    }
                }

                return null;
            }

            /// <summary>
            /// A bare column name is an alias reference when ORDER BY names a select-list alias, or when exactly
            /// one row source in the nearest scope that has it exposes it as a derived table / CTE column alias.
            /// </summary>
            private int? FindUnqualifiedColumn(string name)
            {
                for (Scope? scope = _scope; scope != null; scope = scope.Parent)
                {
                    if (_orderBy > 0 && scope == _scope && scope.SelectAliases.TryGetValue(name, out int selectAlias))
                    {
                        return selectAlias;
                    }

                    int? found = null;
                    int matches = 0;
                    foreach (Source source in scope.Sources.Values)
                    {
                        if (source.Columns != null && source.Columns.TryGetValue(name, out int column))
                        {
                            found = column;
                            matches++;
                        }
                    }

                    if (matches > 0)
                    {
                        return matches == 1 ? found : null;
                    }
                }

                return null;
            }

            // -------------------------------------------------------------- row sources

            private void AddSources(Scope scope, TableReference tableReference)
            {
                switch (tableReference)
                {
                    case JoinTableReference join:
                        AddSources(scope, join.FirstTableReference);
                        AddSources(scope, join.SecondTableReference);
                        return;
                    case JoinParenthesisTableReference parenthesis:
                        AddSources(scope, parenthesis.Join);
                        return;
                    case NamedTableReference named:
                        AddNamedSource(scope, named);
                        return;
                    case TableReferenceWithAlias { Alias: { } alias } aliased:
                        int symbol = Declare(SqlAliasKind.Table, alias);
                        switch (aliased)
                        {
                            case SchemaObjectFunctionTableReference function:
                                AddAliasedObject(function.SchemaObject, symbol);
                                break;
                            case VariableTableReference variable:
                                Result.Add(variable.Variable.StartOffset, variable.Variable.FragmentLength, symbol, SqlAliasRole.AliasedObject);
                                break;
                        }

                        Dictionary<string, int>? columns = aliased switch
                        {
                            TableReferenceWithAliasAndColumns { Columns.Count: > 0 } withColumns => DeclareColumns(withColumns.Columns),
                            QueryDerivedTable derived => OutputAliases(derived.QueryExpression),
                            _ => null,
                        };
                        scope.Sources[alias.Value] = new Source(symbol, columns, isAlias: true);
                        return;
                }
            }

            private void AddNamedSource(Scope scope, NamedTableReference named)
            {
                SchemaObjectName name = named.SchemaObject;
                string? baseName = name.BaseIdentifier?.Value;
                if (baseName == null)
                {
                    return;
                }

                Source? cte = null;
                if (name.Count == 1 && _ctes.TryGetValue(baseName, out cte))
                {
                    Reference(name.BaseIdentifier!, cte.Symbol!.Value);
                }

                if (named.Alias == null)
                {
                    // Unaliased: the name itself is how columns get qualified (Recent.Total, Customers.Name).
                    scope.Sources[baseName] = new Source(cte?.Symbol, cte?.Columns, isAlias: false);
                    return;
                }

                int symbol = Declare(SqlAliasKind.Table, named.Alias);
                AddAliasedObject(name, symbol);
                scope.Sources[named.Alias.Value] = new Source(symbol, cte?.Columns, isAlias: true);
            }

            private void AddAliasedObject(SchemaObjectName name, int symbol)
            {
                if (!name.Identifiers.Any(i => SqlEngine.IsPlaceholder(i.Value)))
                {
                    Result.Add(name.StartOffset, name.FragmentLength, symbol, SqlAliasRole.AliasedObject);
                }
            }

            /// <summary>Column aliases of the first query block, which name the columns of a derived table or CTE.</summary>
            private Dictionary<string, int>? OutputAliases(QueryExpression? query)
            {
                while (true)
                {
                    switch (query)
                    {
                        case BinaryQueryExpression binary:
                            query = binary.FirstQueryExpression;
                            continue;
                        case QueryParenthesisExpression parenthesis:
                            query = parenthesis.QueryExpression;
                            continue;
                    }

                    break;
                }

                if (!(query is QuerySpecification specification))
                {
                    return null;
                }

                Dictionary<string, int>? result = null;
                foreach (SelectElement element in specification.SelectElements)
                {
                    if (element is SelectScalarExpression { ColumnName: { } name } && !string.IsNullOrEmpty(name.Value))
                    {
                        (result ??= new Dictionary<string, int>(s_cmp))[name.Value] = Declare(SqlAliasKind.Column, name);
                    }
                }

                return result;
            }

            private Dictionary<string, int> DeclareColumns(IList<Identifier> columns)
            {
                Dictionary<string, int> result = new Dictionary<string, int>(s_cmp);
                foreach (Identifier column in columns)
                {
                    result[column.Value] = Declare(SqlAliasKind.Column, column);
                }

                return result;
            }

            /// <summary>Declares once per fragment: derived table columns are declared before their query is visited.</summary>
            private int Declare(SqlAliasKind kind, TSqlFragment fragment)
            {
                if (!_declared.TryGetValue(fragment, out int symbol))
                {
                    symbol = Result.Declare(kind, fragment.StartOffset, fragment.FragmentLength);
                    _declared[fragment] = symbol;
                }

                return symbol;
            }

            private void Reference(TSqlFragment fragment, int symbol) =>
                Result.Add(fragment.StartOffset, fragment.FragmentLength, symbol, SqlAliasRole.Reference);

            private void WithScope(Scope scope, Action action)
            {
                Scope? saved = _scope;
                int savedOrderBy = _orderBy;
                _scope = scope;
                _orderBy = 0;
                try
                {
                    action();
                }
                finally
                {
                    _scope = saved;
                    _orderBy = savedOrderBy;
                }
            }

            private sealed class Scope
            {
                public Scope(Scope? parent) => Parent = parent;

                public Scope? Parent { get; }

                public Dictionary<string, Source> Sources { get; } = new Dictionary<string, Source>(s_cmp);

                public Dictionary<string, int> SelectAliases { get; } = new Dictionary<string, int>(s_cmp);
            }

            private sealed class Source
            {
                public Source(int? symbol, Dictionary<string, int>? columns, bool isAlias)
                {
                    Symbol = symbol;
                    Columns = columns;
                    IsAlias = isAlias;
                }

                /// <summary>The alias (or CTE) this source is exposed as; null for a plain table name.</summary>
                public int? Symbol { get; }

                /// <summary>Column aliases this source exposes (derived tables and CTEs).</summary>
                public Dictionary<string, int>? Columns { get; }

                /// <summary>Exposed under an alias rather than its own name.</summary>
                public bool IsAlias { get; }
            }
        }
    }
}
