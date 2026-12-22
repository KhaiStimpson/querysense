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
    public static class SqlScriptExporter
    {
        private static readonly Regex s_objectKeyword = new Regex(
            @"\b(FROM|JOIN|INTO|UPDATE|TABLE|EXEC|EXECUTE|APPLY|MERGE|USING)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.RightToLeft);

        private static readonly Regex s_placeholder = new Regex(@"@?" + SqlEngine.PlaceholderMarker + @"(\d+)", RegexOptions.CultureInvariant);

        /// <summary>The script for the SQL string at <paramref name="position"/>, or null when there is none.</summary>
        public static async Task<SqlScript?> ExportAsync(Document document, int position, SqlFormatOptions? options, CancellationToken cancellationToken)
        {
            var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
            var semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
            if (root == null)
            {
                return null;
            }

            var expression = SqlStringExtractor.FindRootAt(root, position);
            if (expression == null)
            {
                return null;
            }

            var candidate = SqlStringExtractor.TryExtractContaining(expression, semanticModel, SqlDetectionMode.Lenient, cancellationToken);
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
            var sql = candidate.Sql;
            var consumer = FindConsumer(candidate.Expression, semanticModel, cancellationToken);
            var parameterizing = consumer != null && SqlStringExtractor.IsParameterizingMethod(MethodName(consumer));
            var fromCSharp = CollectCSharpParameters(candidate.Expression, consumer, semanticModel, cancellationToken);

            var usedNames = new HashSet<string>(SqlParameterInference.Infer(sql, null).Select(u => u.Name), StringComparer.OrdinalIgnoreCase);

            // Holes in the C# string: constants become their value, values become variables, the rest stays as {expression}.
            var replacements = new Dictionary<int, string>();
            var variableHoles = new HashSet<int>();
            var holeVariables = new Dictionary<string, Declare>(StringComparer.OrdinalIgnoreCase);
            var todos = new List<string>();
            var efIndex = 0;
            foreach (Match match in s_placeholder.Matches(sql))
            {
                var number = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                if (replacements.ContainsKey(number))
                {
                    continue;
                }

                // After FROM/JOIN/INTO/... a "variable" stands for a table name inserted as text.
                var isVariable = match.Value[0] == '@' && !s_objectKeyword.IsMatch(sql.Substring(0, match.Index));
                var hole = FindHoleExpression(root, candidate.Map.MapSpan(match.Index, match.Length));
                if (hole == null)
                {
                    replacements[number] = "{?}";
                    todos.Add("-- TODO: fill in {?}, a value inserted by the C# code");
                    continue;
                }

                var constant = semanticModel?.GetConstantValue(hole, cancellationToken) ?? default;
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
                    var holeText = "{" + OneLine(hole) + "}";
                    replacements[number] = holeText;
                    todos.Add("-- TODO: fill in " + holeText + ", which the C# code inserts into the SQL text");
                    continue;
                }

                var name = parameterizing ? "@p" + (efIndex++).ToString(CultureInfo.InvariantCulture) : UniqueName(NameFor(hole), usedNames);
                usedNames.Add(name);
                replacements[number] = name;
                variableHoles.Add(number);
                var clrType = SqlTypeMapper.FromClrType(semanticModel?.GetTypeInfo(hole, cancellationToken).Type, out var isList);
                holeVariables[name] = new Declare(name, clrType, "NULL", clrType == null ? null : "C# " + OneLine(hole), false, isList);
            }

            // Values in place, so the schema can type them too; text holes stay placeholders so the SQL still parses.
            var named = s_placeholder.Replace(sql, m =>
            {
                var number = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                return variableHoles.Contains(number) ? replacements[number] : m.Value;
            });

            var declares = new List<Declare>();
            foreach (var usage in SqlParameterInference.Infer(named, schema))
            {
                if (holeVariables.TryGetValue(usage.Name, out var holeVariable))
                {
                    holeVariables.Remove(usage.Name);
                    declares.Add(usage.SqlType == null
                        ? holeVariable
                        : new Declare(usage.Name, usage.SqlType, "NULL", usage.TypeSource, usage.IsOutput, holeVariable.IsList));
                    continue;
                }

                fromCSharp.TryGetValue(Bare(usage.Name), out var info);
                var type = info?.ExplicitType ?? usage.SqlType ?? info?.ClrType;
                var source = info?.ExplicitType != null ? info.ExplicitSource : usage.SqlType != null ? usage.TypeSource : info?.ClrSource;
                declares.Add(new Declare(usage.Name, type, info?.Value ?? "NULL", source, usage.IsOutput, info?.IsList == true));
            }

            // Holes the SQL could not be parsed around keep their C# type.
            declares.AddRange(holeVariables.Values);

            var body = SqlFormatter.Format(named, options, newLine) is { RemovedComments: false } formatted ? formatted.Text : named.Trim();
            body = s_placeholder.Replace(body, m =>
                replacements.TryGetValue(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), out var replacement) ? replacement : m.Value);

            var text = new StringBuilder();
            WriteDeclares(text, declares, newLine);
            foreach (var todo in todos.Distinct())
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
            var lines = declares.Select(d => "DECLARE " + d.Name + " " + (d.IsList ? "TABLE (Value " + (d.Type ?? "sql_variant") + ")" : (d.Type ?? "sql_variant")) +
                                             (d.IsList ? ";" : " = " + d.Value + ";")).ToList();
            var width = lines.Count == 0 ? 0 : lines.Max(l => l.Length);
            for (var i = 0; i < declares.Count; i++)
            {
                var d = declares[i];
                var comment = d.Type == null ? "TODO: type unknown" : d.Source;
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

            var node = root.FindNode(span, getInnermostNodeForTie: true);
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
            var literal = node.FirstAncestorOrSelf<LiteralExpressionSyntax>();
            var invocation = literal?.FirstAncestorOrSelf<InvocationExpressionSyntax>();
            if (literal == null || invocation == null)
            {
                return null;
            }

            var itemText = root.SyntaxTree.GetText().ToString(span);
            var digits = new string(itemText.SkipWhile(c => c == '{').TakeWhile(char.IsDigit).ToArray());
            var formatIndex = invocation.ArgumentList.Arguments.IndexOf(a => a.Expression.Span.Contains(literal.Span));
            if (digits.Length == 0 || formatIndex < 0 || !int.TryParse(digits, out var item))
            {
                return null;
            }

            var argumentIndex = formatIndex + 1 + item;
            return argumentIndex < invocation.ArgumentList.Arguments.Count ? invocation.ArgumentList.Arguments[argumentIndex].Expression : null;
        }

        /// <summary>
        /// The call that runs the SQL: the invocation it is passed to, or for <c>var sql = ...</c> the
        /// first invocation in the same member that is passed <c>sql</c>.
        /// </summary>
        private static InvocationExpressionSyntax? FindConsumer(ExpressionSyntax expression, SemanticModel? semanticModel, CancellationToken cancellationToken)
        {
            var outer = SqlStringExtractor.OuterExpression(expression);
            var direct = SqlStringExtractor.FindConsumingInvocation(outer);
            if (direct != null)
            {
                return direct;
            }

            string? variable = null;
            var node = outer.Parent;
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

            var body = Body(outer);
            if (body is FieldDeclarationSyntax || body is PropertyDeclarationSyntax)
            {
                // const string Sql = "..."; used by the methods of the same type.
                body = body.Parent;
            }

            if (variable == null || body == null)
            {
                return null;
            }

            foreach (var invocation in Invocations(body))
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

        // ------------------------------------------------------------------ C# parameters

        private sealed class CSharpParameter
        {
            public string? ExplicitType { get; set; }

            public string? ExplicitSource { get; set; }

            public string? ClrType { get; set; }

            public string? ClrSource { get; set; }

            public string? Value { get; set; }

            public bool IsList { get; set; }
        }

        /// <summary>
        /// Parameter names and types from the C# code: the Dapper parameter object passed with the SQL,
        /// and every <c>Parameters.Add</c>/<c>AddWithValue</c>/<c>DynamicParameters.Add</c> in the same member.
        /// </summary>
        private static Dictionary<string, CSharpParameter> CollectCSharpParameters(
            ExpressionSyntax expression, InvocationExpressionSyntax? consumer, SemanticModel? semanticModel, CancellationToken cancellationToken)
        {
            var result = new Dictionary<string, CSharpParameter>(StringComparer.OrdinalIgnoreCase);
            if (semanticModel == null)
            {
                return result;
            }

            if (consumer != null && FindParamArgument(consumer) is { } param)
            {
                AddParameterObject(param, semanticModel, result, cancellationToken);
            }

            var body = Body(consumer ?? expression);
            foreach (var invocation in Invocations(body))
            {
                if (IsParametersAdd(invocation))
                {
                    AddParametersCall(invocation, semanticModel, result, cancellationToken);
                }
            }

            return result;
        }

        /// <summary>Dapper's <c>param</c>: named, or the argument after the SQL.</summary>
        private static ExpressionSyntax? FindParamArgument(InvocationExpressionSyntax consumer)
        {
            var arguments = consumer.ArgumentList.Arguments;
            foreach (var argument in arguments)
            {
                if (argument.NameColon?.Name.Identifier.ValueText == "param")
                {
                    return argument.Expression;
                }
            }

            var name = MethodName(consumer);
            if (SqlStringExtractor.IsParameterizingMethod(name))
            {
                return null;
            }

            return arguments.Count >= 2 && arguments[1].NameColon == null ? arguments[1].Expression : null;
        }

        private static void AddParameterObject(ExpressionSyntax param, SemanticModel semanticModel, Dictionary<string, CSharpParameter> result, CancellationToken cancellationToken)
        {
            if (param is AnonymousObjectCreationExpressionSyntax anonymous)
            {
                foreach (var member in anonymous.Initializers)
                {
                    var name = member.NameEquals?.Name.Identifier.ValueText ?? LastName(member.Expression);
                    if (name == null)
                    {
                        continue;
                    }

                    var parameter = Get(result, name);
                    parameter.ClrType = SqlTypeMapper.FromClrType(semanticModel.GetTypeInfo(member.Expression, cancellationToken).Type, out var isList);
                    parameter.ClrSource = parameter.ClrType == null ? null : "C# " + OneLine(member.Expression);
                    parameter.IsList = isList;
                    SetConstant(parameter, member.Expression, semanticModel, cancellationToken);
                }

                return;
            }

            var type = semanticModel.GetTypeInfo(param, cancellationToken).Type;
            if (type == null || type.SpecialType != SpecialType.None || type.Name == "DynamicParameters" || type.TypeKind == TypeKind.Error)
            {
                return;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var properties = BaseTypes(type).SelectMany(t => t.GetMembers()).OfType<IPropertySymbol>();
            foreach (var property in properties)
            {
                // A derived property hides the one it overrides or replaces.
                if (!seen.Add(property.Name) || property.IsStatic || property.IsIndexer || property.GetMethod == null || property.DeclaredAccessibility != Accessibility.Public)
                {
                    continue;
                }

                var parameter = Get(result, property.Name);
                parameter.ClrType = SqlTypeMapper.FromClrType(property.Type, out var isList);
                parameter.ClrSource = parameter.ClrType == null ? null : "C# " + type.Name + "." + property.Name;
                parameter.IsList = isList;
            }
        }

        /// <summary>The type and its base types, most derived first.</summary>
        private static IEnumerable<ITypeSymbol> BaseTypes(ITypeSymbol type)
        {
            for (ITypeSymbol? current = type; current != null; current = current.BaseType)
            {
                yield return current;
            }
        }

        private static bool IsParametersAdd(InvocationExpressionSyntax invocation)
        {
            if (!(invocation.Expression is MemberAccessExpressionSyntax member) ||
                (member.Name.Identifier.ValueText != "Add" && member.Name.Identifier.ValueText != "AddWithValue") ||
                invocation.ArgumentList.Arguments.Count == 0)
            {
                return false;
            }

            var first = invocation.ArgumentList.Arguments[0].Expression;
            return first is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.StringLiteralExpression)
                ? member.Expression.ToString().EndsWith("Parameters", StringComparison.Ordinal) || LooksLikeDynamicParameters(member.Expression)
                : first is ObjectCreationExpressionSyntax creation && creation.Type.ToString().EndsWith("Parameter", StringComparison.Ordinal);
        }

        private static bool LooksLikeDynamicParameters(ExpressionSyntax receiver) =>
            receiver.ToString().IndexOf("param", StringComparison.OrdinalIgnoreCase) >= 0 ||
            receiver.ToString().IndexOf("args", StringComparison.OrdinalIgnoreCase) >= 0 ||
            receiver is IdentifierNameSyntax { Identifier.ValueText: "p" or "dp" };

        /// <summary>
        /// <c>Parameters.Add("@id", SqlDbType.Int)</c>, <c>Parameters.AddWithValue("@id", id)</c>,
        /// <c>Parameters.Add(new SqlParameter("@id", ...))</c> and <c>parameters.Add("id", id, DbType.Int32, size: 50)</c>.
        /// </summary>
        private static void AddParametersCall(InvocationExpressionSyntax invocation, SemanticModel semanticModel, Dictionary<string, CSharpParameter> result, CancellationToken cancellationToken)
        {
            var arguments = invocation.ArgumentList.Arguments;
            if (arguments[0].Expression is ObjectCreationExpressionSyntax creation)
            {
                if (creation.ArgumentList == null || creation.ArgumentList.Arguments.Count == 0)
                {
                    return;
                }

                var value = creation.Initializer?.Expressions.OfType<AssignmentExpressionSyntax>()
                    .FirstOrDefault(a => a.Left is IdentifierNameSyntax { Identifier.ValueText: "Value" })?.Right;
                AddFromArguments(creation.ArgumentList.Arguments, value, semanticModel, result, cancellationToken);
                return;
            }

            AddFromArguments(arguments, null, semanticModel, result, cancellationToken);
        }

        private static void AddFromArguments(
            SeparatedSyntaxList<ArgumentSyntax> arguments, ExpressionSyntax? initializerValue, SemanticModel semanticModel,
            Dictionary<string, CSharpParameter> result, CancellationToken cancellationToken)
        {
            if (!(arguments[0].Expression is LiteralExpressionSyntax nameLiteral) || !nameLiteral.IsKind(SyntaxKind.StringLiteralExpression))
            {
                return;
            }

            var parameter = Get(result, nameLiteral.Token.ValueText);
            var typeIsSecond = false;
            int? size = null;
            ExpressionSyntax? value = initializerValue;
            for (var i = 1; i < arguments.Count; i++)
            {
                var argument = arguments[i];
                var argumentName = argument.NameColon?.Name.Identifier.ValueText;
                var expression = argument.Expression;
                if (expression is MemberAccessExpressionSyntax { Expression: var enumType, Name: var enumMember } &&
                    (enumType.ToString().EndsWith("SqlDbType", StringComparison.Ordinal) || enumType.ToString().EndsWith("DbType", StringComparison.Ordinal)))
                {
                    typeIsSecond |= i == 1;
                    var isSqlDbType = enumType.ToString().EndsWith("SqlDbType", StringComparison.Ordinal);
                    parameter.ExplicitSource = enumType + "." + enumMember;
                    parameter.ExplicitType = isSqlDbType ? enumMember.Identifier.ValueText : "db:" + enumMember.Identifier.ValueText;
                    continue;
                }

                if (argumentName == "size" || (argumentName == null && i == 2 && parameter.ExplicitType != null))
                {
                    var constant = semanticModel.GetConstantValue(expression, cancellationToken);
                    if (constant.HasValue && constant.Value is int n)
                    {
                        size = n;
                    }

                    continue;
                }

                // Add(name, SqlDbType, size, sourceColumn) has no value; the longest SqlParameter constructor has it last.
                if (argumentName == "value" || (argumentName == null && (!typeIsSecond || i == 9)))
                {
                    value ??= expression;
                }
            }

            if (parameter.ExplicitType != null)
            {
                var name = parameter.ExplicitType;
                parameter.ExplicitType = name.StartsWith("db:", StringComparison.Ordinal)
                    ? SqlTypeMapper.FromDbType(name.Substring(3), size)
                    : SqlTypeMapper.FromSqlDbType(name, size);
            }

            if (value != null)
            {
                if (parameter.ClrType == null)
                {
                    parameter.ClrType = SqlTypeMapper.FromClrType(semanticModel.GetTypeInfo(value, cancellationToken).Type, out var isList);
                    parameter.IsList = isList;
                }

                parameter.ClrSource ??= parameter.ClrType == null ? null : "C# " + OneLine(value);
                if (parameter.Value == null)
                {
                    SetConstant(parameter, value, semanticModel, cancellationToken);
                }
            }
        }

        private static void SetConstant(CSharpParameter parameter, ExpressionSyntax expression, SemanticModel semanticModel, CancellationToken cancellationToken)
        {
            var constant = semanticModel.GetConstantValue(expression, cancellationToken);
            if (!constant.HasValue)
            {
                return;
            }

            parameter.Value = SqlTypeMapper.ToSqlLiteral(constant.Value);
            if (constant.Value is decimal number)
            {
                parameter.ClrType = SqlTypeMapper.FromDecimal(number);
            }
        }

        private static CSharpParameter Get(Dictionary<string, CSharpParameter> result, string name)
        {
            var key = Bare(name);
            if (!result.TryGetValue(key, out var parameter))
            {
                parameter = new CSharpParameter();
                result.Add(key, parameter);
            }

            return parameter;
        }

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
            var name = LastName(expression is InvocationExpressionSyntax call ? call.Expression : expression) ?? "value";
            var sb = new StringBuilder("@");
            foreach (var c in name)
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

            for (var i = 2; ; i++)
            {
                var candidate = name + i.ToString(CultureInfo.InvariantCulture);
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
