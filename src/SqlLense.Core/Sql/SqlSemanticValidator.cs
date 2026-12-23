using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlLense.Schema;
using SqlLense.Text;

namespace SqlLense.Sql
{
    /// <summary>
    /// Resolves object and column references in a parsed script against a <see cref="DatabaseSchema"/>.
    /// Resolution is deliberately conservative: whenever a row source's columns cannot be known
    /// (table-valued functions, temp tables created elsewhere, PIVOT, OPENJSON, cross-database names,
    /// interpolation placeholders...) the validator stays silent rather than risk a false positive.
    /// </summary>
    internal sealed class SqlSemanticValidator : TSqlFragmentVisitor
    {
        private static readonly HashSet<string> s_datePartFunctions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "DATEADD", "DATEDIFF", "DATEDIFF_BIG", "DATENAME", "DATEPART", "DATETRUNC", "DATE_BUCKET",
        };

        private readonly DatabaseSchema _schema;
        private readonly StringComparer _cmp;
        private readonly List<SqlDiagnostic> _diagnostics = new List<SqlDiagnostic>();
        private readonly List<SqlSymbol> _symbols = new List<SqlSymbol>();
        private readonly HashSet<TSqlFragment> _handled = new HashSet<TSqlFragment>(ReferenceComparer.Instance);
        private readonly Dictionary<TableReference, RowSource> _sources = new Dictionary<TableReference, RowSource>(ReferenceComparer.Instance);
        private readonly DeclarationCollector _declarations;
        private readonly Dictionary<string, CommonTableExpression> _ctes;
        private Scope? _scope;
        private TriggerStatementBody? _trigger;
        private int _suppressColumns;

        private SqlSemanticValidator(DatabaseSchema schema, DeclarationCollector declarations)
        {
            _schema = schema;
            _cmp = schema.Comparer;
            _declarations = declarations;
            _ctes = new Dictionary<string, CommonTableExpression>(_cmp);
        }

        public static void Validate(TSqlFragment fragment, DatabaseSchema schema, List<SqlDiagnostic> diagnostics, List<SqlSymbol> symbols)
        {
            DeclarationCollector declarations = new DeclarationCollector(schema);
            fragment.Accept(declarations);

            SqlSemanticValidator validator = new SqlSemanticValidator(schema, declarations);
            fragment.Accept(validator);

            diagnostics.AddRange(validator._diagnostics);
            symbols.AddRange(validator._symbols);
        }

        // ---------------------------------------------------------------- scopes

        public override void ExplicitVisit(SelectStatement node) => WithCtes(node, () => base.ExplicitVisit(node));

        public override void ExplicitVisit(InsertStatement node) => WithCtes(node, () => base.ExplicitVisit(node));

        public override void ExplicitVisit(UpdateStatement node) => WithCtes(node, () => base.ExplicitVisit(node));

        public override void ExplicitVisit(DeleteStatement node) => WithCtes(node, () => base.ExplicitVisit(node));

        public override void ExplicitVisit(MergeStatement node) => WithCtes(node, () => base.ExplicitVisit(node));

        private void WithCtes(StatementWithCtesAndXmlNamespaces statement, Action visit)
        {
            _ctes.Clear();
            foreach (CommonTableExpression cte in statement.WithCtesAndXmlNamespaces?.CommonTableExpressions ?? Enumerable.Empty<CommonTableExpression>())
            {
                _ctes[cte.ExpressionName.Value] = cte;
            }

            visit();
            _ctes.Clear();
        }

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
                if (element is SelectScalarExpression { ColumnName.Value: { } alias })
                {
                    scope.AddSelectAlias(alias, _cmp);
                }
            }

            foreach (ExpressionWithSortOrder element in node.OrderByClause?.OrderByElements ?? Enumerable.Empty<ExpressionWithSortOrder>())
            {
                // A bare name in ORDER BY means the output column first, even when several tables have it.
                if (GetUnqualifiedName(element.Expression) is { } name && node.SelectElements.Sum(e => CountOutputs(e, name, scope)) == 1)
                {
                    scope.OrderByOutputs.Add(element.Expression);
                }
            }

            WithScope(scope, () => base.ExplicitVisit(node));
        }

        private static string? GetUnqualifiedName(ScalarExpression expression) =>
            expression is ColumnReferenceExpression { ColumnType: ColumnType.Regular, MultiPartIdentifier: { Count: 1 } name }
                ? name.Identifiers[0].Value
                : null;

        /// <summary>How many output columns called <paramref name="name"/> a select element produces.</summary>
        private int CountOutputs(SelectElement element, string name, Scope scope)
        {
            if (element is SelectStarExpression star)
            {
                List<string>? qualifier = star.Qualifier?.Identifiers.Select(i => i.Value).ToList();
                return scope.Sources.Count(s => (qualifier == null || s.MatchesQualifier(qualifier, _cmp)) && s.HasColumn(name, _cmp) == true);
            }

            return element is SelectScalarExpression scalar && OutputName(scalar) is { } output && _cmp.Equals(output, name) ? 1 : 0;
        }

        private static string? OutputName(SelectScalarExpression scalar) =>
            scalar.ColumnName?.Value
            ?? (scalar.Expression as ColumnReferenceExpression)?.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value;

        public override void ExplicitVisit(BinaryQueryExpression node)
        {
            // ORDER BY after UNION names output columns, which no table in an enclosing scope provides.
            if (node.OrderByClause != null)
            {
                HashSet<string> selected = new HashSet<string>(_cmp);
                bool allKnown = AddSelectedNames(node, selected);
                foreach (ExpressionWithSortOrder element in node.OrderByClause.OrderByElements)
                {
                    _handled.Add(element.Expression);
                    if (allKnown && GetUnqualifiedName(element.Expression) is { } name && !SqlEngine.IsPlaceholder(name) && !selected.Contains(name))
                    {
                        ReportInvalidColumn(((ColumnReferenceExpression)element.Expression).MultiPartIdentifier.Identifiers[0], selected);
                    }
                }
            }

            base.ExplicitVisit(node);
        }

        /// <summary>
        /// Adds the aliases and the column names a query selects. SQL Server accepts both: after
        /// <c>SELECT Id AS K ... UNION ...</c>, <c>ORDER BY Id</c> and <c>ORDER BY K</c> are valid. Returns false when some are not known.
        /// </summary>
        private static bool AddSelectedNames(QueryExpression? query, HashSet<string> names)
        {
            switch (query)
            {
                case QuerySpecification specification:
                    foreach (SelectElement element in specification.SelectElements)
                    {
                        if (element is not SelectScalarExpression scalar || IsPlaceholder(scalar.Expression))
                        {
                            return false;
                        }

                        if (scalar.ColumnName?.Value is { } alias)
                        {
                            names.Add(alias);
                        }

                        if ((scalar.Expression as ColumnReferenceExpression)?.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value is { } column)
                        {
                            names.Add(column);
                        }
                    }

                    return true;
                case BinaryQueryExpression binary:
                    return AddSelectedNames(binary.FirstQueryExpression, names) && AddSelectedNames(binary.SecondQueryExpression, names);
                case QueryParenthesisExpression parenthesis:
                    return AddSelectedNames(parenthesis.QueryExpression, names);
                default:
                    return false;
            }
        }

        public override void ExplicitVisit(UpdateSpecification node)
        {
            Scope scope = new Scope(_scope);
            RowSource target = BuildDmlTarget(scope, node.Target, node.FromClause);
            foreach (SetClause clause in node.SetClauses)
            {
                if (clause is AssignmentSetClause { Column: { } column })
                {
                    ValidateTargetColumn(column, target);
                }
            }

            WithScope(scope, () => base.ExplicitVisit(node));
        }

        public override void ExplicitVisit(DeleteSpecification node)
        {
            Scope scope = new Scope(_scope);
            BuildDmlTarget(scope, node.Target, node.FromClause);
            WithScope(scope, () => base.ExplicitVisit(node));
        }

        public override void ExplicitVisit(InsertSpecification node)
        {
            Scope scope = new Scope(_scope);
            RowSource target = BuildSource(node.Target);
            AddPseudoSources(scope, target);
            foreach (ColumnReferenceExpression column in node.Columns)
            {
                ValidateTargetColumn(column, target);
            }

            WithScope(scope, () => base.ExplicitVisit(node));
        }

        public override void ExplicitVisit(MergeSpecification node)
        {
            Scope scope = new Scope(_scope);
            RowSource target = BuildSource(node.Target);
            if (node.TableAlias != null)
            {
                target = target.WithAlias(node.TableAlias.Value);
            }

            scope.Sources.Add(target);
            if (node.TableReference != null)
            {
                AddSources(scope, node.TableReference);
            }

            AddPseudoSources(scope, target);
            foreach (MergeActionClause clause in node.ActionClauses)
            {
                switch (clause.Action)
                {
                    case InsertMergeAction insert:
                        foreach (ColumnReferenceExpression column in insert.Columns)
                        {
                            ValidateTargetColumn(column, target);
                        }

                        break;
                    case UpdateMergeAction update:
                        foreach (SetClause set in update.SetClauses)
                        {
                            if (set is AssignmentSetClause { Column: { } column })
                            {
                                ValidateTargetColumn(column, target);
                            }
                        }

                        break;
                }
            }

            WithScope(scope, () => base.ExplicitVisit(node));
        }

        public override void ExplicitVisit(OutputIntoClause node)
        {
            RowSource target = BuildSource(node.IntoTable);
            foreach (ColumnReferenceExpression column in node.IntoTableColumns)
            {
                ValidateTargetColumn(column, target);
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(CreateTriggerStatement node) => WithTrigger(node, () => base.ExplicitVisit(node));

        public override void ExplicitVisit(AlterTriggerStatement node) => WithTrigger(node, () => base.ExplicitVisit(node));

        public override void ExplicitVisit(CreateOrAlterTriggerStatement node) => WithTrigger(node, () => base.ExplicitVisit(node));

        private void WithTrigger(TriggerStatementBody node, Action visit)
        {
            _trigger = node;
            visit();
            _trigger = null;
        }

        private void WithScope(Scope scope, Action visit)
        {
            Scope? saved = _scope;
            _scope = scope;
            try
            {
                visit();
            }
            finally
            {
                _scope = saved;
            }
        }

        private RowSource BuildDmlTarget(Scope scope, TableReference target, FromClause? from)
        {
            if (from != null)
            {
                foreach (TableReference tableReference in from.TableReferences)
                {
                    AddSources(scope, tableReference);
                }
            }

            RowSource? resolved = null;

            // "UPDATE u SET ... FROM Users u": the target names an alias (or table) from the FROM clause.
            if (target is NamedTableReference { Alias: null } named && named.SchemaObject.Count <= 2)
            {
                List<string> qualifier = named.SchemaObject.Identifiers.Select(i => i.Value).ToList();
                resolved = scope.Sources.FirstOrDefault(s => s.MatchesQualifier(qualifier, _cmp));
                if (resolved != null)
                {
                    _sources[target] = resolved;
                }
            }

            if (resolved == null)
            {
                resolved = BuildSource(target);

                // "UPDATE Users SET ... FROM Users u": both are the same rows, so the target adds no second source.
                bool sameTable = resolved.Name != null &&
                    scope.Sources.Count(s => s.Object == resolved.Object && s.Name != null && _cmp.Equals(s.Name, resolved.Name)) == 1;
                scope.Sources.Add(sameTable ? resolved.QualifiedOnly() : resolved);
            }

            AddPseudoSources(scope, resolved);
            return resolved;
        }

        private static void AddPseudoSources(Scope scope, RowSource target)
        {
            scope.Sources.Add(target.AsPseudo("inserted"));
            scope.Sources.Add(target.AsPseudo("deleted"));
        }

        private void AddSources(Scope scope, TableReference tableReference)
        {
            switch (tableReference)
            {
                case JoinTableReference join:
                    AddSources(scope, join.FirstTableReference);
                    AddSources(scope, join.SecondTableReference);
                    break;
                case JoinParenthesisTableReference parenthesis:
                    AddSources(scope, parenthesis.Join);
                    break;
                default:
                    scope.Sources.Add(BuildSource(tableReference));
                    break;
            }
        }

        // ---------------------------------------------------------------- row sources

        public override void ExplicitVisit(NamedTableReference node)
        {
            BuildSource(node);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(SchemaObjectFunctionTableReference node)
        {
            BuildSource(node);
            base.ExplicitVisit(node);
        }

        private RowSource BuildSource(TableReference tableReference)
        {
            if (_sources.TryGetValue(tableReference, out RowSource? existing))
            {
                return existing;
            }

            string? alias = (tableReference as TableReferenceWithAlias)?.Alias?.Value;
            RowSource source = tableReference switch
            {
                NamedTableReference named => BuildNamedSource(named, alias),
                SchemaObjectFunctionTableReference function => BuildFunctionSource(function, alias),
                VariableTableReference variable => new RowSource(alias, variable.Variable.Name, null,
                    _declarations.TableVariables.TryGetValue(variable.Variable.Name, out HashSet<string>? variableColumns) ? variableColumns : null),
                QueryDerivedTable derived => new RowSource(alias, null, null,
                    derived.Columns.Count > 0 ? ToSet(derived.Columns.Select(c => c.Value)) : OutputColumns(derived.QueryExpression)),
                InlineDerivedTable inline => new RowSource(alias, null, null,
                    inline.Columns.Count > 0 ? ToSet(inline.Columns.Select(c => c.Value)) : null),
                _ => RowSource.Unknown(alias),
            };

            _sources[tableReference] = source;
            return source;
        }

        private RowSource BuildNamedSource(NamedTableReference node, string? alias)
        {
            SchemaObjectName name = node.SchemaObject;
            string baseName = name.BaseIdentifier.Value;

            if (IsExternal(name) || name.Identifiers.Any(i => SqlEngine.IsPlaceholder(i.Value)))
            {
                return new RowSource(alias, baseName, null, null);
            }

            if (baseName.StartsWith("#", StringComparison.Ordinal))
            {
                return new RowSource(alias, baseName, null,
                    _declarations.TryGetCreatedTable(name, out HashSet<string>? tempColumns) ? tempColumns : null);
            }

            if (name.SchemaIdentifier == null && _ctes.TryGetValue(baseName, out CommonTableExpression? cte))
            {
                HashSet<string>? columns = cte.Columns.Count > 0 ? ToSet(cte.Columns.Select(c => c.Value)) : OutputColumns(cte.QueryExpression);
                return new RowSource(alias, baseName, null, columns);
            }

            if (_trigger != null && name.SchemaIdentifier == null &&
                (baseName.Equals("inserted", StringComparison.OrdinalIgnoreCase) || baseName.Equals("deleted", StringComparison.OrdinalIgnoreCase)))
            {
                SchemaObjectName? table = _trigger.TriggerObject?.Name;
                return new RowSource(alias, baseName, table == null || IsExternal(table) ? null : _schema.Find(table.SchemaIdentifier?.Value, table.BaseIdentifier.Value), null);
            }

            SchemaObject? obj = _schema.Find(name.SchemaIdentifier?.Value, baseName);
            if (obj == null && _declarations.TryGetCreatedTable(name, out HashSet<string>? createdColumns))
            {
                return new RowSource(alias, baseName, null, createdColumns);
            }

            if (obj == null || !obj.IsRowSource)
            {
                ReportInvalidObject(name, o => o.IsRowSource);
                return new RowSource(alias, baseName, null, null);
            }

            AddSymbol(SqlSymbolKind.Table, name.BaseIdentifier, obj);
            return new RowSource(alias, baseName, obj, null);
        }

        private RowSource BuildFunctionSource(SchemaObjectFunctionTableReference node, string? alias)
        {
            SchemaObjectName name = node.SchemaObject;
            string baseName = name.BaseIdentifier.Value;
            if (IsExternal(name) || name.Identifiers.Any(i => SqlEngine.IsPlaceholder(i.Value)))
            {
                return new RowSource(alias, baseName, null, null);
            }

            if (baseName == "nodes" && name.SchemaIdentifier is { } xmlColumn && !_schema.HasSchema(xmlColumn.Value))
            {
                return new RowSource(alias, baseName, null, node.Columns.Count > 0 ? ToSet(node.Columns.Select(c => c.Value)) : null);
            }

            SchemaObject? obj = _schema.Find(name.SchemaIdentifier?.Value, baseName);
            if (obj == null || obj.Kind is not (SchemaObjectKind.TableFunction or SchemaObjectKind.Synonym))
            {
                ReportInvalidObject(name, o => o.Kind == SchemaObjectKind.TableFunction);
                return new RowSource(alias, baseName, null, null);
            }

            AddSymbol(SqlSymbolKind.Function, name.BaseIdentifier, obj);
            HashSet<string>? explicitColumns = node.Columns.Count > 0 ? ToSet(node.Columns.Select(c => c.Value)) : null;
            return new RowSource(alias, baseName, explicitColumns == null ? obj : null, explicitColumns);
        }

        /// <summary>
        /// Names that cannot be checked against this schema: server- or other-database-qualified names
        /// and the system catalog (sys.*, INFORMATION_SCHEMA.*), which snapshots do not capture.
        /// </summary>
        private bool IsExternal(SchemaObjectName name) =>
            name.ServerIdentifier != null ||
            (name.DatabaseIdentifier != null && !_cmp.Equals(name.DatabaseIdentifier.Value, _schema.DatabaseName)) ||
            (name.SchemaIdentifier != null &&
             (string.Equals(name.SchemaIdentifier.Value, "sys", StringComparison.OrdinalIgnoreCase) ||
              string.Equals(name.SchemaIdentifier.Value, "INFORMATION_SCHEMA", StringComparison.OrdinalIgnoreCase)));

        private HashSet<string>? OutputColumns(QueryExpression? query)
        {
            switch (query)
            {
                case QuerySpecification specification:
                    HashSet<string> result = new HashSet<string>(_cmp);
                    foreach (SelectElement element in specification.SelectElements)
                    {
                        switch (element)
                        {
                            case SelectStarExpression:
                                return null;
                            case SelectScalarExpression { ColumnName: null } hole when IsPlaceholder(hole.Expression):
                                return null; // the C# value can add any number of columns
                            case SelectScalarExpression scalar:
                                if (OutputName(scalar) is { } name)
                                {
                                    result.Add(name);
                                }

                                break;
                        }
                    }

                    return result;
                case BinaryQueryExpression binary:
                    return OutputColumns(binary.FirstQueryExpression);
                case QueryParenthesisExpression parenthesis:
                    return OutputColumns(parenthesis.QueryExpression);
                default:
                    return null;
            }
        }

        private static bool IsPlaceholder(ScalarExpression expression) => expression switch
        {
            VariableReference variable => SqlEngine.IsPlaceholder(variable.Name),
            ColumnReferenceExpression column => SqlEngine.IsPlaceholder(column.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value),
            _ => false,
        };

        private HashSet<string> ToSet(IEnumerable<string> names) => new HashSet<string>(names, _cmp);

        // ---------------------------------------------------------------- columns

        public override void ExplicitVisit(FunctionCall node)
        {
            // DATEADD(day, ...) parses "day" as a column reference; it is a date part keyword.
            if (s_datePartFunctions.Contains(node.FunctionName.Value) && node.Parameters.Count > 0 &&
                node.Parameters[0] is ColumnReferenceExpression datePart)
            {
                _handled.Add(datePart);
            }

            if (node.CallTarget is MultiPartIdentifierCallTarget { MultiPartIdentifier.Count: 1 } target)
            {
                ValidateScalarFunction(target.MultiPartIdentifier.Identifiers[0], node.FunctionName);
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(ExecuteSpecification node)
        {
            if (node.ExecutableEntity is ExecutableProcedureReference procedure)
            {
                ValidateProcedure(procedure);
            }

            _suppressColumns++;
            try
            {
                base.ExplicitVisit(node);
            }
            finally
            {
                _suppressColumns--;
            }
        }

        public override void ExplicitVisit(ColumnReferenceExpression node)
        {
            ResolveColumn(node);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(SelectStarExpression node)
        {
            if (_scope != null && _suppressColumns == 0 && node.Qualifier?.Identifiers is { Count: > 0 } qualifier &&
                !qualifier.Any(i => SqlEngine.IsPlaceholder(i.Value)))
            {
                FindSource(qualifier, "*");
            }

            base.ExplicitVisit(node);
        }

        private void ValidateTargetColumn(ColumnReferenceExpression column, RowSource target)
        {
            IList<Identifier>? identifiers = column.MultiPartIdentifier?.Identifiers;
            if (identifiers == null || identifiers.Count != 1)
            {
                // Qualified targets ("SET u.Name = ...") go through normal scope resolution.
                return;
            }

            _handled.Add(column);
            Identifier identifier = identifiers[0];
            if (SqlEngine.IsPlaceholder(identifier.Value))
            {
                return;
            }

            bool? has = target.HasColumn(identifier.Value, _cmp);
            if (has == false)
            {
                ReportInvalidColumn(identifier, target.ColumnNames);
            }
            else if (has == true && target.Object != null)
            {
                AddSymbol(SqlSymbolKind.Column, identifier, target.Object, target.Object.FindColumn(identifier.Value, _cmp));
            }
        }

        private void ResolveColumn(ColumnReferenceExpression node)
        {
            if (_scope == null || _suppressColumns > 0 || _handled.Contains(node))
            {
                return;
            }

            if (node.ColumnType != ColumnType.Regular)
            {
                return;
            }

            IList<Identifier>? identifiers = node.MultiPartIdentifier?.Identifiers;
            if (identifiers == null || identifiers.Count == 0 || identifiers.Any(i => SqlEngine.IsPlaceholder(i.Value)))
            {
                return;
            }

            Identifier column = identifiers[identifiers.Count - 1];
            if (identifiers.Count == 1)
            {
                ResolveUnqualified(node, column);
                return;
            }

            RowSource? source = FindSource(identifiers.Take(identifiers.Count - 1).ToList(), column.Value);
            if (source == null)
            {
                return;
            }

            bool? has = source.HasColumn(column.Value, _cmp);
            if (has == false)
            {
                ReportInvalidColumn(column, source.ColumnNames);
            }
            else if (has == true && source.Object != null)
            {
                AddSymbol(SqlSymbolKind.Column, column, source.Object, source.Object.FindColumn(column.Value, _cmp));
            }
        }

        /// <summary>The row source a qualifier names, or null after reporting that there is none.</summary>
        private RowSource? FindSource(IList<Identifier> identifiers, string columnText)
        {
            List<string> qualifier = identifiers.Select(i => i.Value).ToList();
            RowSource? source = null;
            for (Scope? scope = _scope; scope != null && source == null; scope = scope.Parent)
            {
                source = scope.Sources.FirstOrDefault(s => s.MatchesQualifier(qualifier, _cmp));
            }

            if (source == null)
            {
                if (qualifier.Count == 1 &&
                    (_cmp.Equals(qualifier[0], "inserted") || _cmp.Equals(qualifier[0], "deleted")))
                {
                    return null; // trigger bodies and OUTPUT clauses outside a DML scope
                }

                string text = string.Join(".", qualifier) + "." + columnText;
                Identifier first = identifiers[0];
                Identifier last = identifiers[identifiers.Count - 1];
                IReadOnlyList<string> suggestions = NameSuggester.Suggest(qualifier[qualifier.Count - 1], AllScopes().SelectMany(s => s.Sources).Where(s => !s.IsPseudo).Select(s => s.ExposedName).Where(n => n != null)!);
                _diagnostics.Add(new SqlDiagnostic(
                    SqlDiagnosticKind.UnboundIdentifier,
                    first.StartOffset,
                    last.StartOffset + last.FragmentLength - first.StartOffset,
                    $"The multi-part identifier '{text}' could not be bound.",
                    qualifier[qualifier.Count - 1],
                    suggestions));
            }

            return source;
        }

        private void ResolveUnqualified(ColumnReferenceExpression node, Identifier column)
        {
            string name = column.Value;
            for (Scope? scope = _scope; scope != null; scope = scope.Parent)
            {
                RowSource? match = null;
                int matchCount = 0;
                bool anyUnknown = false;
                foreach (RowSource source in scope.Sources)
                {
                    if (source.IsPseudo)
                    {
                        continue;
                    }

                    bool? has = source.HasColumn(name, _cmp);
                    if (has == null)
                    {
                        anyUnknown = true;
                    }
                    else if (has == true)
                    {
                        match ??= source;
                        matchCount++;
                    }
                }

                if (matchCount == 1)
                {
                    if (match!.Object != null)
                    {
                        AddSymbol(SqlSymbolKind.Column, column, match.Object, match.Object.FindColumn(name, _cmp));
                    }

                    return;
                }

                if (matchCount > 1)
                {
                    if (!anyUnknown && !scope.OrderByOutputs.Contains(node))
                    {
                        _diagnostics.Add(new SqlDiagnostic(
                            SqlDiagnosticKind.AmbiguousColumn, column.StartOffset, column.FragmentLength,
                            $"Ambiguous column name '{name}'.", name));
                    }

                    return;
                }

                if (anyUnknown || scope.HasSelectAlias(name))
                {
                    return;
                }
            }

            IEnumerable<string> candidates = AllScopes().SelectMany(s => s.Sources).Where(s => !s.IsPseudo).SelectMany(s => s.ColumnNames);
            ReportInvalidColumn(column, candidates);
        }

        private IEnumerable<Scope> AllScopes()
        {
            for (Scope? scope = _scope; scope != null; scope = scope.Parent)
            {
                yield return scope;
            }
        }

        // ---------------------------------------------------------------- procedures and functions

        private void ValidateProcedure(ExecutableProcedureReference procedure)
        {
            SchemaObjectName? name = procedure.ProcedureReference?.ProcedureReference?.Name;
            if (name == null || IsExternal(name) || name.Identifiers.Any(i => SqlEngine.IsPlaceholder(i.Value)))
            {
                return;
            }

            string baseName = name.BaseIdentifier.Value;
            SchemaObject? obj = _schema.Find(name.SchemaIdentifier?.Value, baseName);
            if (obj == null || obj.Kind is not (SchemaObjectKind.Procedure or SchemaObjectKind.Synonym))
            {
                // System procedures (sp_executesql, sp_rename, xp_...) live in master/sys and are not captured.
                if (baseName.StartsWith("sp_", StringComparison.OrdinalIgnoreCase) ||
                    baseName.StartsWith("xp_", StringComparison.OrdinalIgnoreCase) ||
                    (name.SchemaIdentifier != null && _cmp.Equals(name.SchemaIdentifier.Value, "sys")))
                {
                    return;
                }

                IReadOnlyList<string> suggestions = NameSuggester.Suggest(baseName, _schema.Objects.Where(o => o.Kind == SchemaObjectKind.Procedure).Select(o => o.Name));
                _diagnostics.Add(new SqlDiagnostic(
                    SqlDiagnosticKind.UnknownProcedure,
                    name.BaseIdentifier.StartOffset,
                    name.BaseIdentifier.FragmentLength,
                    AppendSuggestion($"Could not find stored procedure '{DisplayName(name)}'.", suggestions),
                    baseName,
                    suggestions));
                return;
            }

            AddSymbol(SqlSymbolKind.Procedure, name.BaseIdentifier, obj);
            if (obj.Parameters.Count == 0)
            {
                return;
            }

            foreach (ExecuteParameter parameter in procedure.Parameters)
            {
                VariableReference variable = parameter.Variable;
                if (variable == null || obj.Parameters.Any(p => _cmp.Equals(p.Name, variable.Name)))
                {
                    continue;
                }

                IReadOnlyList<string> suggestions = NameSuggester.Suggest(variable.Name, obj.Parameters.Select(p => p.Name));
                _diagnostics.Add(new SqlDiagnostic(
                    SqlDiagnosticKind.UnknownParameter,
                    variable.StartOffset,
                    variable.FragmentLength,
                    AppendSuggestion($"'{variable.Name}' is not a parameter for procedure '{obj.QualifiedName}'.", suggestions),
                    variable.Name,
                    suggestions));
            }
        }

        private void ValidateScalarFunction(Identifier schemaIdentifier, Identifier functionName)
        {
            // Only "schema.fn(...)" where the schema is known: this cannot be a method call on a column.
            if (!_schema.HasSchema(schemaIdentifier.Value) || SqlEngine.IsPlaceholder(functionName.Value))
            {
                return;
            }

            SchemaObject? obj = _schema.Find(schemaIdentifier.Value, functionName.Value);
            if (obj != null && obj.Kind is SchemaObjectKind.ScalarFunction or SchemaObjectKind.TableFunction or SchemaObjectKind.Synonym)
            {
                AddSymbol(SqlSymbolKind.Function, functionName, obj);
                return;
            }

            IReadOnlyList<string> suggestions = NameSuggester.Suggest(
                functionName.Value,
                _schema.Objects.Where(o => o.Kind == SchemaObjectKind.ScalarFunction && _cmp.Equals(o.Schema, schemaIdentifier.Value)).Select(o => o.Name));
            _diagnostics.Add(new SqlDiagnostic(
                SqlDiagnosticKind.InvalidObject,
                functionName.StartOffset,
                functionName.FragmentLength,
                AppendSuggestion($"Cannot find user-defined function '{schemaIdentifier.Value}.{functionName.Value}'.", suggestions),
                functionName.Value,
                suggestions));
        }

        // ---------------------------------------------------------------- reporting

        private void ReportInvalidObject(SchemaObjectName name, Func<SchemaObject, bool> isApplicable)
        {
            string baseName = name.BaseIdentifier.Value;
            List<string> suggestions = new List<string>();

            // Exact name in another schema: suggest the qualified name.
            if (name.SchemaIdentifier == null)
            {
                foreach (SchemaObject candidate in _schema.FindAnySchema(baseName))
                {
                    if (isApplicable(candidate))
                    {
                        suggestions.Add(candidate.QualifiedName);
                    }
                }
            }

            string? schemaFilter = name.SchemaIdentifier?.Value;
            IEnumerable<SchemaObject> pool = _schema.Objects.Where(o => isApplicable(o) &&
                (schemaFilter != null
                    ? _cmp.Equals(o.Schema, schemaFilter)
                    : _cmp.Equals(o.Schema, _schema.DefaultSchema) || _cmp.Equals(o.Schema, "dbo")));
            foreach (string suggestion in NameSuggester.Suggest(baseName, pool.Select(o => o.Name)))
            {
                if (!suggestions.Contains(suggestion))
                {
                    suggestions.Add(suggestion);
                }
            }

            _diagnostics.Add(new SqlDiagnostic(
                SqlDiagnosticKind.InvalidObject,
                name.BaseIdentifier.StartOffset,
                name.BaseIdentifier.FragmentLength,
                AppendSuggestion($"Invalid object name '{DisplayName(name)}'.", suggestions),
                baseName,
                suggestions));
        }

        private void ReportInvalidColumn(Identifier column, IEnumerable<string> candidates)
        {
            IReadOnlyList<string> suggestions = NameSuggester.Suggest(column.Value, candidates);
            _diagnostics.Add(new SqlDiagnostic(
                SqlDiagnosticKind.InvalidColumn,
                column.StartOffset,
                column.FragmentLength,
                AppendSuggestion($"Invalid column name '{column.Value}'.", suggestions),
                column.Value,
                suggestions));
        }

        private static string AppendSuggestion(string message, IReadOnlyList<string> suggestions) =>
            suggestions.Count == 0 ? message : $"{message} Did you mean '{suggestions[0]}'?";

        private static string DisplayName(SchemaObjectName name) => string.Join(".", name.Identifiers.Select(i => i.Value));

        private void AddSymbol(SqlSymbolKind kind, Identifier identifier, SchemaObject obj, SchemaColumn? column = null)
        {
            if (kind == SqlSymbolKind.Column && column == null)
            {
                return;
            }

            _symbols.Add(new SqlSymbol(kind, identifier.StartOffset, identifier.FragmentLength, obj, column));
        }

        // ---------------------------------------------------------------- helper types

        private sealed class Scope
        {
            private HashSet<string>? _selectAliases;

            public Scope(Scope? parent) => Parent = parent;

            public Scope? Parent { get; }

            public List<RowSource> Sources { get; } = new List<RowSource>();

            /// <summary>ORDER BY expressions that name exactly one output column of this query.</summary>
            public HashSet<TSqlFragment> OrderByOutputs { get; } = new HashSet<TSqlFragment>(ReferenceComparer.Instance);

            public void AddSelectAlias(string alias, StringComparer comparer) =>
                (_selectAliases ??= new HashSet<string>(comparer)).Add(alias);

            public bool HasSelectAlias(string name) => _selectAliases?.Contains(name) == true;
        }

        private sealed class RowSource
        {
            public RowSource(string? alias, string? name, SchemaObject? obj, HashSet<string>? columns, bool isPseudo = false)
            {
                Alias = alias;
                Name = name;
                Object = obj;
                Columns = columns;
                IsPseudo = isPseudo;
            }

            public static RowSource Unknown(string? alias) => new RowSource(alias, null, null, null);

            public string? Alias { get; }

            public string? Name { get; }

            public SchemaObject? Object { get; }

            /// <summary>Explicitly known column names (derived tables, CTEs, temp tables); null when unknown.</summary>
            public HashSet<string>? Columns { get; }

            /// <summary>Only reachable by qualified names, such as the <c>inserted</c>/<c>deleted</c> pseudo tables.</summary>
            public bool IsPseudo { get; }

            public string? ExposedName => Alias ?? Name;

            public IEnumerable<string> ColumnNames =>
                Object != null ? Object.Columns.Select(c => c.Name) : (IEnumerable<string>?)Columns ?? Array.Empty<string>();

            public RowSource WithAlias(string alias) => new RowSource(alias, Name, Object, Columns, IsPseudo);

            public RowSource QualifiedOnly() => new RowSource(Alias, Name, Object, Columns, isPseudo: true);

            public RowSource AsPseudo(string name) => new RowSource(name, null, Object, Columns, isPseudo: true);

            /// <summary>True/false when the answer is known, null when this source's columns are unknown.</summary>
            public bool? HasColumn(string column, StringComparer comparer)
            {
                if (Object != null)
                {
                    return Object.HasKnownColumns ? Object.FindColumn(column, comparer) != null : null;
                }

                return Columns?.Contains(column);
            }

            public bool MatchesQualifier(IReadOnlyList<string> qualifier, StringComparer comparer)
            {
                string last = qualifier[qualifier.Count - 1];
                if (Alias != null)
                {
                    // Once aliased, a table can only be referenced through its alias.
                    return qualifier.Count == 1 && comparer.Equals(Alias, last);
                }

                if (Name == null || !comparer.Equals(Name, last))
                {
                    return false;
                }

                return qualifier.Count == 1 || Object == null || comparer.Equals(Object.Schema, qualifier[qualifier.Count - 2]);
            }
        }

        /// <summary>Pre-pass collecting names declared anywhere in the script (created tables and table variables).</summary>
        private sealed class DeclarationCollector : TSqlFragmentVisitor
        {
            private readonly StringComparer _cmp;
            private readonly string _defaultSchema;
            private readonly Dictionary<string, HashSet<string>?> _createdTables;

            public DeclarationCollector(DatabaseSchema schema)
            {
                _cmp = schema.Comparer;
                _defaultSchema = schema.DefaultSchema;
                _createdTables = new Dictionary<string, HashSet<string>?>(_cmp);
                TableVariables = new Dictionary<string, HashSet<string>?>(_cmp);
            }

            /// <summary>Finds a temp or permanent table the script creates; null columns when they are not known.</summary>
            public bool TryGetCreatedTable(SchemaObjectName name, out HashSet<string>? columns) =>
                _createdTables.TryGetValue(Key(name), out columns);

            /// <summary>The schema and name. Temp tables ignore the schema, and <c>dbo</c> stands in for the default one, as in <see cref="DatabaseSchema.Find"/>.</summary>
            private string Key(SchemaObjectName name)
            {
                string table = name.BaseIdentifier.Value;
                string? schema = name.SchemaIdentifier?.Value;
                return table.StartsWith("#", StringComparison.Ordinal) || string.IsNullOrEmpty(schema) || _cmp.Equals(schema, "dbo") || _cmp.Equals(schema, _defaultSchema)
                    ? table
                    : schema + "." + table;
            }

            public Dictionary<string, HashSet<string>?> TableVariables { get; }

            public override void Visit(CreateTableStatement node) =>
                _createdTables[Key(node.SchemaObjectName)] = Columns(node.Definition);

            public override void Visit(AlterTableAddTableElementStatement node)
            {
                if (TryGetCreatedTable(node.SchemaObjectName, out HashSet<string>? columns))
                {
                    columns?.UnionWith(node.Definition.ColumnDefinitions.Select(c => c.ColumnIdentifier.Value));
                }
            }

            public override void Visit(DeclareTableVariableBody node) =>
                TableVariables[node.VariableName.Value] = Columns(node.Definition);

            public override void Visit(SelectStatement node)
            {
                // SELECT ... INTO t: columns depend on the query, treat as unknown.
                if (node.Into != null && !_createdTables.ContainsKey(Key(node.Into)))
                {
                    _createdTables[Key(node.Into)] = null;
                }
            }

            private HashSet<string>? Columns(TableDefinition? definition) =>
                definition == null ? null : new HashSet<string>(definition.ColumnDefinitions.Select(c => c.ColumnIdentifier.Value), _cmp);
        }

        private sealed class ReferenceComparer : IEqualityComparer<TSqlFragment>
        {
            public static readonly ReferenceComparer Instance = new ReferenceComparer();

            public bool Equals(TSqlFragment? x, TSqlFragment? y) => ReferenceEquals(x, y);

            public int GetHashCode(TSqlFragment obj) => RuntimeHelpers.GetHashCode(obj);
        }
    }
}
