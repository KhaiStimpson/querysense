using System;
using System.Collections.Generic;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SqlLense.Analyzers.CSharp
{
    // Which C# APIs, names and types take SQL.
    public static partial class SqlStringExtractor
    {
        private static readonly HashSet<string> s_sqlMethodNames = new HashSet<string>(StringComparer.Ordinal)
        {
            // Dapper
            "Query", "QueryAsync", "QueryFirst", "QueryFirstAsync", "QueryFirstOrDefault", "QueryFirstOrDefaultAsync",
            "QuerySingle", "QuerySingleAsync", "QuerySingleOrDefault", "QuerySingleOrDefaultAsync", "QueryMultiple",
            "QueryMultipleAsync", "QueryUnbufferedAsync", "Execute", "ExecuteAsync", "ExecuteScalar", "ExecuteScalarAsync",
            "ExecuteReader", "ExecuteReaderAsync",

            // Entity Framework Core / EF6
            "FromSqlRaw", "FromSqlInterpolated", "FromSql", "ExecuteSqlRaw", "ExecuteSqlRawAsync", "ExecuteSqlInterpolated",
            "ExecuteSqlInterpolatedAsync", "ExecuteSql", "ExecuteSqlAsync", "SqlQuery", "SqlQueryRaw", "ExecuteSqlCommand",
            "ExecuteSqlCommandAsync",
        };

        /// <summary>APIs whose SQL string uses <c>{0}</c> items as parameters (never substituted as text).</summary>
        private static readonly HashSet<string> s_formatParameterMethodNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "FromSqlRaw", "ExecuteSqlRaw", "ExecuteSqlRawAsync", "SqlQueryRaw", "SqlQuery", "ExecuteSqlCommand", "ExecuteSqlCommandAsync",
        };

        private static readonly HashSet<string> s_sqlCommandTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "SqlCommand", "SqlDataAdapter", "OleDbCommand", "OdbcCommand", "DbCommand", "CommandDefinition",
        };

        private static readonly HashSet<string> s_sqlParameterNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "sql", "sqlText", "commandText", "cmdText", "query", "sqlQuery", "selectCommandText",
        };

        /// <summary>APIs whose <c>{0}</c> format items (or interpolation holes) are sent as SQL parameters.</summary>
        public static bool IsParameterizingMethod(string name) =>
            s_formatParameterMethodNames.Contains(name) || s_interpolatedParameterMethodNames.Contains(name);

        private static readonly HashSet<string> s_interpolatedParameterMethodNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "FromSqlInterpolated", "FromSql", "ExecuteSqlInterpolated", "ExecuteSqlInterpolatedAsync", "ExecuteSql", "ExecuteSqlAsync", "SqlQuery",
        };

        /// <summary>Syntactic check for "this string flows into a SQL API" (no semantic model needed).</summary>
        internal static bool IsSqlContext(ExpressionSyntax root)
        {
            SyntaxNode node = SkipParenthesesUp(root);
            switch (node.Parent)
            {
                case ArgumentSyntax argument:
                    if (argument.NameColon != null)
                    {
                        return s_sqlParameterNames.Contains(argument.NameColon.Name.Identifier.ValueText);
                    }

                    if (argument.Parent is not BaseArgumentListSyntax list)
                    {
                        return false;
                    }

                    int index = list.Arguments.IndexOf(argument);
                    switch (list.Parent)
                    {
                        case InvocationExpressionSyntax invocation:
                            string? name = MethodName(invocation.Expression);
                            return name != null && index <= 1 && s_sqlMethodNames.Contains(name);
                        case ObjectCreationExpressionSyntax creation:
                            return index == 0 && s_sqlCommandTypes.Contains(TypeName(creation.Type));
                        default:
                            return false;
                    }

                case AssignmentExpressionSyntax assignment when assignment.Right == node:
                    return MemberName(assignment.Left) is "CommandText" || IsSqlName(MemberName(assignment.Left));

                case EqualsValueClauseSyntax equals:
                    return equals.Parent switch
                    {
                        VariableDeclaratorSyntax declarator => IsSqlName(declarator.Identifier.ValueText),
                        PropertyDeclarationSyntax property => IsSqlName(property.Identifier.ValueText),
                        ParameterSyntax parameter => IsSqlName(parameter.Identifier.ValueText),
                        _ => false,
                    };

                case ArrowExpressionClauseSyntax arrow:
                    return arrow.Parent switch
                    {
                        PropertyDeclarationSyntax property => IsSqlName(property.Identifier.ValueText),
                        MethodDeclarationSyntax method => IsSqlName(method.Identifier.ValueText),
                        _ => false,
                    };

                default:
                    return false;
            }
        }

        /// <summary>Names such as <c>sql</c>, <c>GetUsersSql</c>, <c>selectQuery</c>.</summary>
        private static bool IsSqlName(string? name) =>
            name != null &&
            (name.EndsWith("sql", StringComparison.OrdinalIgnoreCase) || name.EndsWith("query", StringComparison.OrdinalIgnoreCase));
    }
}
