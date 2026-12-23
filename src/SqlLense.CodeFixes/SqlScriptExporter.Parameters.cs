using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SqlLense.Analyzers.CSharp;

namespace SqlLense.CodeFixes
{
    // What the C# code says about each parameter: its type, its value and whether it is a list.
    public static partial class SqlScriptExporter
    {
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
            Dictionary<string, CSharpParameter> result = new Dictionary<string, CSharpParameter>(StringComparer.OrdinalIgnoreCase);
            if (semanticModel == null)
            {
                return result;
            }

            if (consumer != null && FindParamArgument(consumer) is { } param)
            {
                AddParameterObject(param, semanticModel, result, cancellationToken);
            }

            SyntaxNode body = Body(consumer ?? expression);
            foreach (InvocationExpressionSyntax invocation in Invocations(body))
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
            SeparatedSyntaxList<ArgumentSyntax> arguments = consumer.ArgumentList.Arguments;
            foreach (ArgumentSyntax argument in arguments)
            {
                if (argument.NameColon?.Name.Identifier.ValueText == "param")
                {
                    return argument.Expression;
                }
            }

            string name = MethodName(consumer);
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
                foreach (AnonymousObjectMemberDeclaratorSyntax member in anonymous.Initializers)
                {
                    string? name = member.NameEquals?.Name.Identifier.ValueText ?? LastName(member.Expression);
                    if (name == null)
                    {
                        continue;
                    }

                    CSharpParameter parameter = Get(result, name);
                    parameter.ClrType = SqlTypeMapper.FromClrType(semanticModel.GetTypeInfo(member.Expression, cancellationToken).Type, out bool isList);
                    parameter.ClrSource = parameter.ClrType == null ? null : "C# " + OneLine(member.Expression);
                    parameter.IsList = isList;
                    SetConstant(parameter, member.Expression, semanticModel, cancellationToken);
                }

                return;
            }

            ITypeSymbol? type = semanticModel.GetTypeInfo(param, cancellationToken).Type;
            if (type == null || type.SpecialType != SpecialType.None || type.Name == "DynamicParameters" || type.TypeKind == TypeKind.Error)
            {
                return;
            }

            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            IEnumerable<IPropertySymbol> properties = BaseTypes(type).SelectMany(t => t.GetMembers()).OfType<IPropertySymbol>();
            foreach (IPropertySymbol property in properties)
            {
                // A derived property hides the one it overrides or replaces.
                if (!seen.Add(property.Name) || property.IsStatic || property.IsIndexer || property.GetMethod == null || property.DeclaredAccessibility != Accessibility.Public)
                {
                    continue;
                }

                CSharpParameter parameter = Get(result, property.Name);
                parameter.ClrType = SqlTypeMapper.FromClrType(property.Type, out bool isList);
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

            ExpressionSyntax first = invocation.ArgumentList.Arguments[0].Expression;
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
            SeparatedSyntaxList<ArgumentSyntax> arguments = invocation.ArgumentList.Arguments;
            if (arguments[0].Expression is ObjectCreationExpressionSyntax creation)
            {
                if (creation.ArgumentList == null || creation.ArgumentList.Arguments.Count == 0)
                {
                    return;
                }

                ExpressionSyntax? value = creation.Initializer?.Expressions.OfType<AssignmentExpressionSyntax>()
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

            CSharpParameter parameter = Get(result, nameLiteral.Token.ValueText);
            bool typeIsSecond = false;
            int? size = null;
            ExpressionSyntax? value = initializerValue;
            for (int i = 1; i < arguments.Count; i++)
            {
                ArgumentSyntax argument = arguments[i];
                string? argumentName = argument.NameColon?.Name.Identifier.ValueText;
                ExpressionSyntax expression = argument.Expression;
                if (expression is MemberAccessExpressionSyntax { Expression: var enumType, Name: var enumMember } &&
                    (enumType.ToString().EndsWith("SqlDbType", StringComparison.Ordinal) || enumType.ToString().EndsWith("DbType", StringComparison.Ordinal)))
                {
                    typeIsSecond |= i == 1;
                    bool isSqlDbType = enumType.ToString().EndsWith("SqlDbType", StringComparison.Ordinal);
                    parameter.ExplicitSource = enumType + "." + enumMember;
                    parameter.ExplicitType = isSqlDbType ? enumMember.Identifier.ValueText : "db:" + enumMember.Identifier.ValueText;
                    continue;
                }

                if (argumentName == "size" || (argumentName == null && i == 2 && parameter.ExplicitType != null))
                {
                    Optional<object?> constant = semanticModel.GetConstantValue(expression, cancellationToken);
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
                string name = parameter.ExplicitType;
                parameter.ExplicitType = name.StartsWith("db:", StringComparison.Ordinal)
                    ? SqlTypeMapper.FromDbType(name.Substring(3), size)
                    : SqlTypeMapper.FromSqlDbType(name, size);
            }

            if (value != null)
            {
                if (parameter.ClrType == null)
                {
                    parameter.ClrType = SqlTypeMapper.FromClrType(semanticModel.GetTypeInfo(value, cancellationToken).Type, out bool isList);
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
            Optional<object?> constant = semanticModel.GetConstantValue(expression, cancellationToken);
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
            string key = Bare(name);
            if (!result.TryGetValue(key, out CSharpParameter? parameter))
            {
                parameter = new CSharpParameter();
                result.Add(key, parameter);
            }

            return parameter;
        }
    }
}
