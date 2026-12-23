using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using SqlLense.Analyzers.CSharp;
using SqlLense.Schema;
using SqlLense.Sql;

namespace SqlLense.CodeFixes
{
    /// <summary>A SQL string ready to paste into a query window.</summary>
    public sealed class SqlScript
    {
        internal SqlScript(string text, int parameterCount, int untypedCount)
        {
            Text = text;
            ParameterCount = parameterCount;
            UntypedCount = untypedCount;
        }

        public string Text { get; }

        /// <summary>How many <c>DECLARE</c>s the script starts with.</summary>
        public int ParameterCount { get; }

        /// <summary>How many of them have no known type.</summary>
        public int UntypedCount { get; }
    }

    /// <summary>
    /// Builds a runnable script from the SQL in a C# string: a typed <c>DECLARE</c> for every parameter,
    /// then the formatted SQL. Types come from an explicit <c>SqlDbType</c>/<c>DbType</c>, then from the
    /// schema (the column or procedure parameter the value meets), then from the C# value.
    /// </summary>
    public static partial class SqlScriptExporter
    {
        private static readonly Regex s_objectKeyword = new Regex(
            @"\b(FROM|JOIN|INTO|UPDATE|TABLE|EXEC|EXECUTE|APPLY|MERGE|USING)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.RightToLeft);

        private static readonly Regex s_placeholder = new Regex(@"@?" + SqlEngine.PlaceholderMarker + @"(\d+)", RegexOptions.CultureInvariant);

        /// <summary>The script for the SQL string at <paramref name="position"/>, or null when there is none.</summary>
        public static async Task<SqlScript?> ExportAsync(Document document, int position, SqlFormatOptions? options, CancellationToken cancellationToken)
        {
            SyntaxNode? root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
            SemanticModel? semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
            if (root == null)
            {
                return null;
            }

            ExpressionSyntax? expression = SqlStringExtractor.FindRootAt(root, position);
            if (expression == null)
            {
                return null;
            }

            SqlStringCandidate? candidate = SqlStringExtractor.TryExtractContaining(expression, semanticModel, SqlDetectionMode.Lenient, cancellationToken);
            return candidate == null
                ? null
                : Export(candidate, root, semanticModel, WorkspaceSchema.GetSchema(document), options ?? SqlFormatOptions.Current, cancellationToken);
        }

        internal static SqlScript Export(
            SqlStringCandidate candidate,
            SyntaxNode root,
            SemanticModel? semanticModel,
            DatabaseSchema? schema,
            SqlFormatOptions options,
            CancellationToken cancellationToken)
        {
            const string newLine = "\r\n";
            string sql = candidate.Sql;
            InvocationExpressionSyntax? consumer = FindConsumer(candidate.Expression, semanticModel, cancellationToken);
            bool parameterizing = consumer != null && SqlStringExtractor.IsParameterizingMethod(MethodName(consumer));
            Dictionary<string, CSharpParameter> fromCSharp = CollectCSharpParameters(candidate.Expression, consumer, semanticModel, cancellationToken);

            HashSet<string> usedNames = new HashSet<string>(SqlParameterInference.Infer(sql, null).Select(u => u.Name), StringComparer.OrdinalIgnoreCase);

            // Holes in the C# string: constants become their value, values become variables, the rest stays as {expression}.
            Dictionary<int, string> replacements = new Dictionary<int, string>();
            HashSet<int> variableHoles = new HashSet<int>();
            Dictionary<string, Declare> holeVariables = new Dictionary<string, Declare>(StringComparer.OrdinalIgnoreCase);
            List<string> todos = new List<string>();
            int efIndex = 0;
            foreach (Match match in s_placeholder.Matches(sql))
            {
                int number = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                if (replacements.ContainsKey(number))
                {
                    continue;
                }

                // After FROM/JOIN/INTO/... a "variable" stands for a table name inserted as text.
                bool isVariable = match.Value[0] == '@' && !s_objectKeyword.IsMatch(sql.Substring(0, match.Index));
                ExpressionSyntax? hole = FindHoleExpression(root, candidate.Map.MapSpan(match.Index, match.Length));
                if (hole == null)
                {
                    replacements[number] = "{?}";
                    todos.Add("-- TODO: fill in {?}, a value inserted by the C# code");
                    continue;
                }

                Optional<object?> constant = semanticModel?.GetConstantValue(hole, cancellationToken) ?? default;
                if (constant.HasValue && SqlTypeMapper.ToSqlLiteral(constant.Value) is { } literal)
                {
                    replacements[number] = isVariable || !(constant.Value is string) ? literal : (string)constant.Value!;
                    if (isVariable)
                    {
                        variableHoles.Add(number);
                    }

                    continue;
                }

                if (!isVariable)
                {
                    string holeText = "{" + OneLine(hole) + "}";
                    replacements[number] = holeText;
                    todos.Add("-- TODO: fill in " + holeText + ", which the C# code inserts into the SQL text");
                    continue;
                }

                string name = parameterizing ? "@p" + (efIndex++).ToString(CultureInfo.InvariantCulture) : UniqueName(NameFor(hole), usedNames);
                usedNames.Add(name);
                replacements[number] = name;
                variableHoles.Add(number);
                string? clrType = SqlTypeMapper.FromClrType(semanticModel?.GetTypeInfo(hole, cancellationToken).Type, out bool isList);
                holeVariables[name] = new Declare(name, clrType, "NULL", clrType == null ? null : "C# " + OneLine(hole), false, isList);
            }

            // Values in place, so the schema can type them too; text holes stay placeholders so the SQL still parses.
            string named = s_placeholder.Replace(sql, m =>
            {
                int number = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                return variableHoles.Contains(number) ? replacements[number] : m.Value;
            });

            List<Declare> declares = new List<Declare>();
            foreach (SqlParameterUsage usage in SqlParameterInference.Infer(named, schema))
            {
                if (holeVariables.TryGetValue(usage.Name, out Declare? holeVariable))
                {
                    holeVariables.Remove(usage.Name);
                    declares.Add(usage.SqlType == null
                        ? holeVariable
                        : new Declare(usage.Name, usage.SqlType, "NULL", usage.TypeSource, usage.IsOutput, holeVariable.IsList));
                    continue;
                }

                fromCSharp.TryGetValue(Bare(usage.Name), out CSharpParameter? info);
                string? type = info?.ExplicitType ?? usage.SqlType ?? info?.ClrType;
                string? source = info?.ExplicitType != null ? info.ExplicitSource : usage.SqlType != null ? usage.TypeSource : info?.ClrSource;
                declares.Add(new Declare(usage.Name, type, info?.Value ?? "NULL", source, usage.IsOutput, info?.IsList == true));
            }

            // Holes the SQL could not be parsed around keep their C# type.
            declares.AddRange(holeVariables.Values);

            string body = SqlFormatter.Format(named, options, newLine) is { RemovedComments: false } formatted ? formatted.Text : named.Trim();
            body = s_placeholder.Replace(body, m =>
                replacements.TryGetValue(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), out string? replacement) ? replacement : m.Value);

            StringBuilder text = new StringBuilder();
            WriteDeclares(text, declares, newLine);
            foreach (string todo in todos.Distinct())
            {
                text.Append(todo).Append(newLine);
            }

            if (text.Length > 0)
            {
                text.Append(newLine);
            }

            text.Append(body);
            return new SqlScript(text.ToString(), declares.Count, declares.Count(d => d.Type == null));
        }

        private static void WriteDeclares(StringBuilder text, List<Declare> declares, string newLine)
        {
            List<string> lines = declares.Select(d => "DECLARE " + d.Name + " " + (d.IsList ? "TABLE (Value " + (d.Type ?? "sql_variant") + ")" : (d.Type ?? "sql_variant")) +
                                             (d.IsList ? ";" : " = " + d.Value + ";")).ToList();
            int width = lines.Count == 0 ? 0 : lines.Max(l => l.Length);
            for (int i = 0; i < declares.Count; i++)
            {
                Declare d = declares[i];
                string? comment = d.Type == null ? "TODO: type unknown" : d.Source;
                if (d.IsOutput)
                {
                    comment = comment == null ? "OUTPUT" : comment + ", OUTPUT";
                }

                if (d.IsList)
                {
                    comment = (comment == null ? string.Empty : comment + ", ") + "a list: Dapper expands it into (@x1, @x2, ...)";
                }

                text.Append(lines[i]);
                if (comment != null)
                {
                    text.Append(' ', width - lines[i].Length + 1).Append("-- ").Append(comment);
                }

                text.Append(newLine);
            }
        }

        /// <summary>The C# expression behind a placeholder: an interpolation hole, an operand or a format item's argument.</summary>
        private static ExpressionSyntax? FindHoleExpression(SyntaxNode root, TextSpan span)
        {
            if (span.IsEmpty)
            {
                return null;
            }

            SyntaxNode node = root.FindNode(span, getInnermostNodeForTie: true);
            switch (node)
            {
                case InterpolationSyntax interpolation:
                    return interpolation.Expression;
                case ArgumentSyntax argument:
                    return argument.Expression;
                case ExpressionSyntax expression when !(expression is LiteralExpressionSyntax) && !(expression is InterpolatedStringExpressionSyntax):
                    return expression;
            }

            // A {0} format item inside a literal: the matching argument of the format call.
            LiteralExpressionSyntax? literal = node.FirstAncestorOrSelf<LiteralExpressionSyntax>();
            InvocationExpressionSyntax? invocation = literal?.FirstAncestorOrSelf<InvocationExpressionSyntax>();
            if (literal == null || invocation == null)
            {
                return null;
            }

            string itemText = root.SyntaxTree.GetText().ToString(span);
            string digits = new string(itemText.SkipWhile(c => c == '{').TakeWhile(char.IsDigit).ToArray());
            int formatIndex = invocation.ArgumentList.Arguments.IndexOf(a => a.Expression.Span.Contains(literal.Span));
            if (digits.Length == 0 || formatIndex < 0 || !int.TryParse(digits, out int item))
            {
                return null;
            }

            int argumentIndex = formatIndex + 1 + item;
            return argumentIndex < invocation.ArgumentList.Arguments.Count ? invocation.ArgumentList.Arguments[argumentIndex].Expression : null;
        }

        /// <summary>
        /// The call that runs the SQL: the invocation it is passed to, or for <c>var sql = ...</c> the
        /// first invocation in the same member that is passed <c>sql</c>.
        /// </summary>
        private static InvocationExpressionSyntax? FindConsumer(ExpressionSyntax expression, SemanticModel? semanticModel, CancellationToken cancellationToken)
        {
            ExpressionSyntax outer = SqlStringExtractor.OuterExpression(expression);
            InvocationExpressionSyntax? direct = SqlStringExtractor.FindConsumingInvocation(outer);
            if (direct != null)
            {
                return direct;
            }

            string? variable = null;
            SyntaxNode? node = outer.Parent;
            while (node is ParenthesizedExpressionSyntax)
            {
                node = node.Parent;
            }

            if (node is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax declarator })
            {
                variable = declarator.Identifier.ValueText;
            }
            else if (node is AssignmentExpressionSyntax { Left: IdentifierNameSyntax assigned })
            {
                variable = assigned.Identifier.ValueText;
            }

            SyntaxNode? body = Body(outer);
            if (body is FieldDeclarationSyntax || body is PropertyDeclarationSyntax)
            {
                // const string Sql = "..."; used by the methods of the same type.
                body = body.Parent;
            }

            if (variable == null || body == null)
            {
                return null;
            }

            foreach (InvocationExpressionSyntax invocation in Invocations(body))
            {
                if ((invocation.SpanStart > outer.SpanStart || !outer.Span.IntersectsWith(body.Span) || body is TypeDeclarationSyntax) &&
                    invocation.ArgumentList.Arguments.Any(a => a.Expression is IdentifierNameSyntax id && id.Identifier.ValueText == variable) &&
                    !IsParametersAdd(invocation))
                {
                    return invocation;
                }
            }

            return null;
        }

        /// <summary>The calls in a member. Top-level statements are one member: the file without its types.</summary>
        private static IEnumerable<InvocationExpressionSyntax> Invocations(SyntaxNode body) =>
            body.DescendantNodes(n => !(body is CompilationUnitSyntax && n is BaseTypeDeclarationSyntax)).OfType<InvocationExpressionSyntax>();

        private static SyntaxNode Body(SyntaxNode node) =>
            node.FirstAncestorOrSelf<SyntaxNode>(n => n is BaseMethodDeclarationSyntax || n is LocalFunctionStatementSyntax ||
                                                     n is AccessorDeclarationSyntax || n is AnonymousFunctionExpressionSyntax ||
                                                     n is PropertyDeclarationSyntax || n is FieldDeclarationSyntax)
            ?? node.SyntaxTree.GetRoot();

        private static string MethodName(InvocationExpressionSyntax invocation) => invocation.Expression switch
        {
            MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
            SimpleNameSyntax name => name.Identifier.ValueText,
            _ => string.Empty,
        };

        /// <summary>C# source for a <c>--</c> comment, which ends at the first line break.</summary>
        private static string OneLine(ExpressionSyntax expression) => Regex.Replace(expression.ToString(), @"\s+", " ");

        private static string Bare(string name) => name.TrimStart('@', ':', '?');

        private static string? LastName(ExpressionSyntax expression) => expression switch
        {
            IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
            MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
            _ => null,
        };

        /// <summary>A variable name for a value inserted into the SQL text: <c>customer.Id</c> becomes <c>@Id</c>.</summary>
        private static string NameFor(ExpressionSyntax expression)
        {
            string name = LastName(expression is InvocationExpressionSyntax call ? call.Expression : expression) ?? "value";
            StringBuilder sb = new StringBuilder("@");
            foreach (char c in name)
            {
                if (char.IsLetterOrDigit(c) || c == '_')
                {
                    sb.Append(c);
                }
            }

            return sb.Length > 1 ? sb.ToString() : "@value";
        }

        private static string UniqueName(string name, HashSet<string> used)
        {
            if (!used.Contains(name))
            {
                return name;
            }

            for (int i = 2; ; i++)
            {
                string candidate = name + i.ToString(CultureInfo.InvariantCulture);
                if (!used.Contains(candidate))
                {
                    return candidate;
                }
            }
        }

        private sealed class Declare
        {
            public Declare(string name, string? type, string value, string? source, bool isOutput, bool isList)
            {
                Name = name;
                Type = type;
                Value = value;
                Source = source;
                IsOutput = isOutput;
                IsList = isList;
            }

            public string Name { get; }

            public string? Type { get; }

            public string Value { get; }

            public string? Source { get; }

            public bool IsOutput { get; }

            public bool IsList { get; }
        }
    }
}
