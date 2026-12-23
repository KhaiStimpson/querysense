using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using SqlLense.Sql;

namespace SqlLense.Analyzers.CSharp
{
    /// <summary>A C# string expression recognised as SQL.</summary>
    public sealed class SqlStringCandidate
    {
        internal SqlStringCandidate(ExpressionSyntax expression, string sql, SqlSourceMap map, TextSpan span)
        {
            Expression = expression;
            Sql = sql;
            Map = map;
            Span = map.Bounds.IsEmpty ? span : TextSpan.FromBounds(Math.Min(span.Start, map.Bounds.Start), Math.Max(span.End, map.Bounds.End));
        }

        /// <summary>
        /// The outermost expression: a literal, interpolated string, concatenation or format call. For a
        /// string built up over several statements, the first piece that starts like SQL.
        /// </summary>
        public ExpressionSyntax Expression { get; }

        public string Sql { get; }

        public SqlSourceMap Map { get; }

        /// <summary>
        /// Source covered by the SQL: <see cref="Expression"/>, every statement of a built-up string, and the
        /// initializers of inlined locals.
        /// </summary>
        public TextSpan Span { get; }
    }

    public enum SqlDetectionMode
    {
        /// <summary>Balanced heuristics; used for diagnostics.</summary>
        Diagnostics,

        /// <summary>Only a leading statement keyword is needed; used while the user is typing (completion, highlighting).</summary>
        Lenient,
    }

    /// <summary>
    /// Finds SQL in C# string expressions: regular, verbatim, raw and interpolated literals,
    /// <c>+</c> concatenations, <c>string.Format</c>/<c>Concat</c> and composite format strings, locals
    /// that hold a string, and strings built up over several statements with <c>+=</c> or a
    /// <c>StringBuilder</c>. Everything is syntactic except resolving constants, which uses the semantic
    /// model only when one is supplied.
    /// </summary>
    public static partial class SqlStringExtractor
    {
        /// <summary>
        /// True for the outermost node of a string expression: a literal or interpolated string that is
        /// not an operand of a concatenation, the top of a concatenation chain, or the first string
        /// argument of a <c>string.Format</c>/<c>string.Concat</c> call (which stands for the call).
        /// </summary>
        public static bool IsRootStringExpression(ExpressionSyntax node)
        {
            SyntaxNode? parent = SkipParenthesesUp(node).Parent;
            if (parent is BinaryExpressionSyntax binary && binary.IsKind(SyntaxKind.AddExpression))
            {
                return false;
            }

            bool isCandidate = node.Kind() switch
            {
                SyntaxKind.StringLiteralExpression => true,
                SyntaxKind.InterpolatedStringExpression => true,
                SyntaxKind.AddExpression => ContainsStringLeaf((BinaryExpressionSyntax)node),
                _ => false,
            };

            if (!isCandidate)
            {
                return false;
            }

            ExpressionSyntax outer = Outer(node);
            return outer == node || FirstRootCandidate(outer) == node;
        }

        /// <summary>Finds the root string expression containing <paramref name="position"/>, if any.</summary>
        public static ExpressionSyntax? FindRootAt(SyntaxNode root, int position)
        {
            SyntaxToken token = root.FindToken(position, findInsideTrivia: false);
            ExpressionSyntax? candidate = null;
            for (SyntaxNode? node = token.Parent; node != null; node = node.Parent)
            {
                if (node.IsKind(SyntaxKind.StringLiteralExpression) || node.IsKind(SyntaxKind.InterpolatedStringExpression))
                {
                    candidate = (ExpressionSyntax)node;
                }
                else if (candidate != null && !(node is ParenthesizedExpressionSyntax) &&
                         !(node is BinaryExpressionSyntax b && b.IsKind(SyntaxKind.AddExpression)))
                {
                    break;
                }
                else if (candidate != null && node is BinaryExpressionSyntax add && add.IsKind(SyntaxKind.AddExpression))
                {
                    candidate = add;
                }
                else if (candidate == null && (node is StatementSyntax || node is MemberDeclarationSyntax))
                {
                    return null;
                }
            }

            return candidate == null ? null : Outer(candidate);
        }

        /// <summary>
        /// True when <paramref name="expression"/> is one piece of a string built up over several
        /// statements (<c>sql += ...</c> or a <c>StringBuilder</c>), so its text is not the whole SQL.
        /// </summary>
        public static bool IsPartOfBuiltUpString(ExpressionSyntax expression, SemanticModel? semanticModel, CancellationToken cancellationToken)
        {
            ExpressionSyntax outer = Outer(expression);
            if (!SqlStringFlow.TryGetTarget(outer, out string? name, out StatementSyntax? statement, out bool isDefinition) ||
                (isDefinition && !SqlStringFlow.IsAppendedAfter(statement, name)))
            {
                return false;
            }

            SqlStringFlow.Chain? chain = SqlStringFlow.FindChain(outer, semanticModel, cancellationToken);
            return chain != null && chain.Fragments.Count > 1;
        }

        /// <summary>The expression whose value is the whole string <paramref name="expression"/> is part of.</summary>
        public static ExpressionSyntax OuterExpression(ExpressionSyntax expression) => Outer(expression);

        /// <summary>The method name a SQL string is passed to directly (<c>FromSqlRaw</c>, <c>Query</c>, ...), if any.</summary>
        public static InvocationExpressionSyntax? FindConsumingInvocation(ExpressionSyntax outer)
        {
            SyntaxNode node = SkipParenthesesUp(outer);
            return node.Parent is ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax invocation } } ? invocation : null;
        }

        /// <summary>
        /// Extracts the SQL of a root string expression. A piece of a string built up over several
        /// statements yields the whole statement, but only from its first piece that starts like SQL, so
        /// that each statement is reported once.
        /// </summary>
        public static SqlStringCandidate? TryExtract(
            ExpressionSyntax root,
            SemanticModel? semanticModel,
            SqlDetectionMode mode,
            CancellationToken cancellationToken) =>
            TryExtractCore(root, semanticModel, mode, containing: false, depth: 0, cancellationToken);

        /// <summary>
        /// Like <see cref="TryExtract"/>, but for any piece of a built-up string (for example the
        /// <c>" WHERE c."</c> being typed in <c>sql += " WHERE c."</c>) returns the whole statement.
        /// </summary>
        public static SqlStringCandidate? TryExtractContaining(
            ExpressionSyntax root,
            SemanticModel? semanticModel,
            SqlDetectionMode mode,
            CancellationToken cancellationToken) =>
            TryExtractCore(root, semanticModel, mode, containing: true, depth: 0, cancellationToken);

        private static SqlStringCandidate? TryExtractCore(
            ExpressionSyntax node,
            SemanticModel? semanticModel,
            SqlDetectionMode mode,
            bool containing,
            int depth,
            CancellationToken cancellationToken)
        {
            ExpressionSyntax outer = Outer(node);
            if (!SqlStringFlow.IsStringShaped(outer))
            {
                return null;
            }

            // Gate 1 (cheap): does the text start with a statement keyword? Pieces such as " WHERE ..."
            // stop here unless an editor feature asks for the statement they belong to.
            string? prefix = FirstText(outer, semanticModel, depth, cancellationToken);
            Directive? directives = null;
            bool passes = prefix != null && SqlHeuristics.StartsWithStatementKeyword(prefix);
            if (!passes)
            {
                directives = GetDirectives(node, outer);
                passes = (directives & Directive.LangSql) != 0;
            }
            if (!passes && !containing)
            {
                return null;
            }

            if (SqlStringFlow.TryGetTarget(outer, out string? name, out StatementSyntax? statement, out bool isDefinition) &&
                (!isDefinition || SqlStringFlow.IsAppendedAfter(statement, name)))
            {
                SqlStringFlow.Chain? chain = SqlStringFlow.FindChain(outer, semanticModel, cancellationToken);
                if (chain != null && chain.Fragments.Count > 1)
                {
                    SqlStringFlow.Fragment? owner = FindOwner(chain, semanticModel, depth, cancellationToken);
                    if (owner != null && (owner.Anchor == outer || containing))
                    {
                        SqlStringCandidate? candidate = TryExtractChain(chain, owner, semanticModel, mode, depth, cancellationToken, out bool unknownPrefix);
                        if (candidate != null || !unknownPrefix || owner.Anchor != outer)
                        {
                            return candidate;
                        }

                        // The pieces before this one make the start unknown (say, a parameter used as a
                        // prefix): fall back to this piece on its own.
                    }
                    else if (owner != null)
                    {
                        return null;
                    }
                }
            }

            return passes ? TryExtractExpression(outer, directives ?? GetDirectives(node, outer), semanticModel, mode, depth, cancellationToken) : null;
        }

        private static SqlStringCandidate? TryExtractExpression(
            ExpressionSyntax outer,
            Directive directives,
            SemanticModel? semanticModel,
            SqlDetectionMode mode,
            int depth,
            CancellationToken cancellationToken)
        {
            bool forced = (directives & Directive.LangSql) != 0;
            if ((directives & Directive.Ignore) != 0)
            {
                return null;
            }

            // Gate 2: build the text and apply the full heuristics.
            SqlTextBuilder builder = new SqlTextBuilder(semanticModel, depth, cancellationToken);
            builder.BeginFragment();
            builder.AddExpression(outer);
            if (!builder.TryBuild(out string? sql, out SqlSourceMap? map))
            {
                return null;
            }

            bool known = forced || mode == SqlDetectionMode.Lenient || IsSqlContext(outer);
            if (!SqlHeuristics.LooksLikeSql(sql, known) && !forced)
            {
                return null;
            }

            return new SqlStringCandidate(outer, sql, map, outer.Span);
        }

        private static SqlStringFlow.Fragment? FindOwner(SqlStringFlow.Chain chain, SemanticModel? semanticModel, int depth, CancellationToken cancellationToken)
        {
            foreach (SqlStringFlow.Fragment fragment in chain.Fragments)
            {
                if (fragment.Anchor == null || fragment.Kind == SqlStringFlow.FragmentKind.SelfAppend)
                {
                    continue;
                }

                string? text = FirstText(fragment.Anchor, semanticModel, depth, cancellationToken);
                if ((text != null && SqlHeuristics.StartsWithStatementKeyword(text)) || HasDirective(fragment.Anchor, fragment.Anchor, Directive.LangSql))
                {
                    return fragment;
                }
            }

            return null;
        }

        private static SqlStringCandidate? TryExtractChain(
            SqlStringFlow.Chain chain,
            SqlStringFlow.Fragment owner,
            SemanticModel? semanticModel,
            SqlDetectionMode mode,
            int depth,
            CancellationToken cancellationToken,
            out bool unknownPrefix)
        {
            unknownPrefix = false;
            bool forced = false;
            int start = int.MaxValue;
            int end = 0;
            SqlTextBuilder builder = new SqlTextBuilder(semanticModel, depth, cancellationToken);
            foreach (SqlStringFlow.Fragment fragment in chain.Fragments)
            {
                if (fragment.Anchor != null)
                {
                    Directive directives = GetDirectives(fragment.Anchor);
                    if ((directives & Directive.Ignore) != 0)
                    {
                        return null;
                    }

                    forced |= (directives & Directive.LangSql) != 0;
                }

                start = Math.Min(start, fragment.Span.Start);
                end = Math.Max(end, fragment.Span.End);
                builder.BeginFragment();
                switch (fragment.Kind)
                {
                    case SqlStringFlow.FragmentKind.Expression:
                        builder.AddExpression(fragment.Anchor!);
                        break;
                    case SqlStringFlow.FragmentKind.SelfAppend:
                        builder.AddExpression(fragment.Anchor!, skipFirstLeaf: true);
                        break;
                    case SqlStringFlow.FragmentKind.Format:
                        builder.AddFormatCall(fragment.Call!, fragment.FormatIndex, substituteArguments: true);
                        break;
                    case SqlStringFlow.FragmentKind.Text:
                        builder.AddText(fragment.Text!, fragment.Span);
                        break;
                    default:
                        builder.AddPlaceholder(fragment.Span);
                        break;
                }
            }

            if (!builder.TryBuild(out string? sql, out SqlSourceMap? map))
            {
                return null;
            }

            if (!SqlHeuristics.StartsWithStatementKeyword(sql) && !forced)
            {
                unknownPrefix = true;
                return null;
            }

            bool known = forced || mode == SqlDetectionMode.Lenient || IsSqlName(chain.Name) || IsSqlContext(owner.Anchor!);
            if (!SqlHeuristics.LooksLikeSql(sql, known) && !forced)
            {
                return null;
            }

            return new SqlStringCandidate(owner.Anchor!, sql, map, TextSpan.FromBounds(start, end));
        }

        /// <summary>
        /// True when <paramref name="expression"/> (the initializer of an inlined local) is reported as SQL
        /// on its own, so whoever inlines it should not report the same problems again.
        /// </summary>
        internal static bool IsAnalyzedOnItsOwn(ExpressionSyntax expression, SemanticModel? semanticModel, int depth, CancellationToken cancellationToken)
        {
            ExpressionSyntax root = FirstRootCandidate(expression);
            return IsRootStringExpression(root) &&
                TryExtractCore(root, semanticModel, SqlDetectionMode.Diagnostics, containing: false, depth, cancellationToken) != null;
        }

        // ------------------------------------------------------------------ shape

        /// <summary>
        /// Climbs from a string expression to the expression whose value is the whole string: through
        /// <c>+</c>, the format argument of <c>string.Format</c> and the arguments of <c>string.Concat</c>.
        /// </summary>
        internal static ExpressionSyntax Outer(ExpressionSyntax node)
        {
            ExpressionSyntax current = node;
            while (true)
            {
                SyntaxNode? parent = SkipParenthesesUp(current).Parent;
                if (parent is BinaryExpressionSyntax binary && binary.IsKind(SyntaxKind.AddExpression))
                {
                    current = binary;
                    continue;
                }

                if (parent is ArgumentSyntax { Parent: ArgumentListSyntax list } argument && list.Parent is InvocationExpressionSyntax invocation &&
                    (IsStringConcat(invocation) || (IsStringFormat(invocation, out int formatIndex) && list.Arguments.IndexOf(argument) == formatIndex)))
                {
                    current = invocation;
                    continue;
                }

                return current;
            }
        }

        /// <summary>The node that represents <paramref name="outer"/> among the analyzer's root nodes.</summary>
        private static ExpressionSyntax FirstRootCandidate(ExpressionSyntax outer)
        {
            outer = SkipParentheses(outer);
            if (outer is InvocationExpressionSyntax invocation)
            {
                if (IsStringFormat(invocation, out int formatIndex) && formatIndex < invocation.ArgumentList.Arguments.Count)
                {
                    return FirstRootCandidate(invocation.ArgumentList.Arguments[formatIndex].Expression);
                }

                if (IsStringConcat(invocation))
                {
                    foreach (ArgumentSyntax argument in invocation.ArgumentList.Arguments)
                    {
                        if (SqlStringFlow.IsStringShaped(argument.Expression))
                        {
                            return FirstRootCandidate(argument.Expression);
                        }
                    }
                }
            }

            return outer;
        }

        internal static void CollectLeaves(ExpressionSyntax node, List<ExpressionSyntax> leaves)
        {
            while (node is ParenthesizedExpressionSyntax parenthesized)
            {
                node = parenthesized.Expression;
            }

            if (node is BinaryExpressionSyntax binary && binary.IsKind(SyntaxKind.AddExpression))
            {
                CollectLeaves(binary.Left, leaves);
                CollectLeaves(binary.Right, leaves);
            }
            else
            {
                leaves.Add(node);
            }
        }

        internal static bool ContainsStringLeaf(BinaryExpressionSyntax node)
        {
            ExpressionSyntax current = node;
            while (true)
            {
                while (current is ParenthesizedExpressionSyntax p)
                {
                    current = p.Expression;
                }

                if (current is BinaryExpressionSyntax b && b.IsKind(SyntaxKind.AddExpression))
                {
                    if (IsStringLeaf(b.Right) || (b.Right is ParenthesizedExpressionSyntax or BinaryExpressionSyntax && ContainsStringLeafSlow(b.Right)))
                    {
                        return true;
                    }

                    current = b.Left;
                    continue;
                }

                return IsStringLeaf(current);
            }
        }

        private static bool ContainsStringLeafSlow(ExpressionSyntax node)
        {
            List<ExpressionSyntax> leaves = new List<ExpressionSyntax>();
            CollectLeaves(node, leaves);
            foreach (ExpressionSyntax leaf in leaves)
            {
                if (IsStringLeaf(leaf))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>A (non-UTF-8) string literal, interpolated string, or <c>string.Format</c>/<c>Concat</c> call.</summary>
        internal static bool IsStringLeaf(ExpressionSyntax node) =>
            (node.IsKind(SyntaxKind.StringLiteralExpression) && !IsUtf8(((LiteralExpressionSyntax)node).Token)) ||
            node.IsKind(SyntaxKind.InterpolatedStringExpression) ||
            (node is InvocationExpressionSyntax invocation && (IsStringFormat(invocation, out _) || IsStringConcat(invocation)));

        internal static bool IsUtf8(SyntaxToken token) =>
            token.IsKind(SyntaxKind.Utf8StringLiteralToken) ||
            token.IsKind(SyntaxKind.Utf8SingleLineRawStringLiteralToken) ||
            token.IsKind(SyntaxKind.Utf8MultiLineRawStringLiteralToken);

        /// <summary><c>string.Format(format, ...)</c> or <c>string.Format(provider, format, ...)</c>.</summary>
        internal static bool IsStringFormat(InvocationExpressionSyntax invocation, out int formatIndex)
        {
            formatIndex = 0;
            if (!(invocation.Expression is MemberAccessExpressionSyntax access) || access.Name.Identifier.ValueText != "Format" ||
                !IsStringType(access.Expression))
            {
                return false;
            }

            SeparatedSyntaxList<ArgumentSyntax> arguments = invocation.ArgumentList.Arguments;
            formatIndex = FormatIndex(arguments);
            return arguments.Count > 0;
        }

        /// <summary>Which argument is the format string: the second when an <c>IFormatProvider</c> comes first.</summary>
        internal static int FormatIndex(SeparatedSyntaxList<ArgumentSyntax> arguments) =>
            arguments.Count >= 2 && !SqlStringFlow.IsStringShaped(arguments[0].Expression) && SqlStringFlow.IsStringShaped(arguments[1].Expression) ? 1 : 0;

        internal static bool IsStringConcat(InvocationExpressionSyntax invocation) =>
            invocation.Expression is MemberAccessExpressionSyntax access && access.Name.Identifier.ValueText == "Concat" &&
            IsStringType(access.Expression) && invocation.ArgumentList.Arguments.Count > 0;

        internal static bool IsStringEmpty(MemberAccessExpressionSyntax member) =>
            member.Name.Identifier.ValueText == "Empty" && IsStringType(member.Expression);

        private static bool IsStringType(ExpressionSyntax expression) => expression switch
        {
            PredefinedTypeSyntax predefined => predefined.Keyword.IsKind(SyntaxKind.StringKeyword),
            IdentifierNameSyntax identifier => identifier.Identifier.ValueText == "String",
            MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText == "String" && member.Expression is IdentifierNameSyntax { Identifier.ValueText: "System" },
            _ => false,
        };

        /// <summary>
        /// Recognizes the format string argument of a call that treats <c>{0}</c> items specially:
        /// <c>string.Format</c> and <c>AppendFormat</c> (items are replaced by the argument text) or EF's
        /// <c>FromSqlRaw</c>/<c>ExecuteSqlRaw</c>/... (items become parameters).
        /// </summary>
        internal static bool TryGetFormatCall(ExpressionSyntax format, out InvocationExpressionSyntax invocation, out int formatIndex, out bool substituteArguments)
        {
            invocation = null!;
            formatIndex = 0;
            substituteArguments = false;
            if (!(SkipParenthesesUp(format).Parent is ArgumentSyntax { Parent: ArgumentListSyntax list } argument) ||
                !(list.Parent is InvocationExpressionSyntax call))
            {
                return false;
            }

            int index = list.Arguments.IndexOf(argument);
            string? name = MethodName(call.Expression);
            if (IsStringFormat(call, out int stringFormatIndex))
            {
                if (index != stringFormatIndex)
                {
                    return false;
                }

                substituteArguments = true;
            }
            else if (name == "AppendFormat")
            {
                if (index > 1 || (index == 1 && SqlStringFlow.IsStringShaped(list.Arguments[0].Expression)))
                {
                    return false;
                }

                substituteArguments = true;
            }
            else if (name == null || !s_formatParameterMethodNames.Contains(name) || index > 1)
            {
                return false;
            }

            invocation = call;
            formatIndex = index;
            return true;
        }

        // ------------------------------------------------------------------ gate

        /// <summary>The text at the start of the string, for the cheap keyword check; null when unknown.</summary>
        private static string? FirstText(ExpressionSyntax expression, SemanticModel? semanticModel, int depth, CancellationToken cancellationToken)
        {
            expression = SkipParentheses(expression);
            switch (expression)
            {
                case LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression):
                    return IsUtf8(literal.Token) ? null : literal.Token.ValueText;

                case InterpolatedStringExpressionSyntax interpolated:
                    return interpolated.Contents.Count > 0 && interpolated.Contents[0] is InterpolatedStringTextSyntax text
                        ? text.TextToken.ValueText
                        : null;

                case InvocationExpressionSyntax invocation when IsStringFormat(invocation, out int formatIndex):
                    return formatIndex < invocation.ArgumentList.Arguments.Count
                        ? FirstText(invocation.ArgumentList.Arguments[formatIndex].Expression, semanticModel, depth, cancellationToken)
                        : null;

                case InvocationExpressionSyntax invocation when IsStringConcat(invocation):
                    return FirstText(invocation.ArgumentList.Arguments[0].Expression, semanticModel, depth, cancellationToken);

                case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.AddExpression):
                    List<ExpressionSyntax> leaves = new List<ExpressionSyntax>(4);
                    CollectLeaves(binary, leaves);
                    if (IsStringLeaf(leaves[0]))
                    {
                        return FirstText(leaves[0], semanticModel, depth, cancellationToken);
                    }

                    // "BaseQuery + \" WHERE ...\"": only worth resolving when the rest looks like SQL clauses.
                    return leaves.Count >= 2 && OtherLeavesLookLikeSqlClauses(leaves)
                        ? OperandText(leaves[0], semanticModel, depth, cancellationToken)
                        : null;

                default:
                    return OperandText(expression, semanticModel, depth, cancellationToken);
            }
        }

        private static string? OperandText(ExpressionSyntax operand, SemanticModel? semanticModel, int depth, CancellationToken cancellationToken)
        {
            if (semanticModel != null)
            {
                Optional<object?> constant = semanticModel.GetConstantValue(operand, cancellationToken);
                if (constant.HasValue)
                {
                    return constant.Value as string;
                }
            }

            return operand is IdentifierNameSyntax identifier && depth < SqlTextBuilder.MaxInlineDepth &&
                   SqlStringFlow.TryFindInlinableLocal(identifier, out ExpressionSyntax? initializer)
                ? FirstText(initializer, semanticModel, depth + 1, cancellationToken)
                : null;
        }

        private static bool OtherLeavesLookLikeSqlClauses(List<ExpressionSyntax> leaves)
        {
            for (int i = 1; i < leaves.Count; i++)
            {
                if (leaves[i] is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.StringLiteralExpression))
                {
                    string text = literal.Token.ValueText;
                    if (ContainsWord(text, "WHERE") || ContainsWord(text, "FROM") || ContainsWord(text, "JOIN") ||
                        ContainsWord(text, "ORDER") || ContainsWord(text, "GROUP") || ContainsWord(text, "SET") ||
                        ContainsWord(text, "VALUES") || ContainsWord(text, "AND"))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool ContainsWord(string text, string word)
        {
            int index = 0;
            while ((index = text.IndexOf(word, index, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                bool before = index == 0 || !char.IsLetterOrDigit(text[index - 1]);
                int afterIndex = index + word.Length;
                bool after = afterIndex >= text.Length || !char.IsLetterOrDigit(text[afterIndex]);
                if (before && after)
                {
                    return true;
                }

                index = afterIndex;
            }

            return false;
        }

        internal static LiteralFlavor FlavorOf(SyntaxToken token)
        {
            switch (token.Kind())
            {
                case SyntaxKind.SingleLineRawStringLiteralToken:
                case SyntaxKind.MultiLineRawStringLiteralToken:
                case SyntaxKind.InterpolatedSingleLineRawStringStartToken:
                case SyntaxKind.InterpolatedMultiLineRawStringStartToken:
                    return LiteralFlavor.Raw;
                case SyntaxKind.InterpolatedVerbatimStringStartToken:
                    return LiteralFlavor.Verbatim;
                case SyntaxKind.StringLiteralToken:
                    return token.Text.StartsWith("@", StringComparison.Ordinal) ? LiteralFlavor.Verbatim : LiteralFlavor.Regular;
                default:
                    return LiteralFlavor.Regular;
            }
        }

        // ------------------------------------------------------------------ syntax helpers

        private static string? MethodName(ExpressionSyntax expression) => expression switch
        {
            MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
            MemberBindingExpressionSyntax binding => binding.Name.Identifier.ValueText,
            SimpleNameSyntax simple => simple.Identifier.ValueText,
            _ => null,
        };

        private static string? MemberName(ExpressionSyntax expression) => expression switch
        {
            MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
            SimpleNameSyntax simple => simple.Identifier.ValueText,
            _ => null,
        };

        internal static string TypeName(TypeSyntax type) => type switch
        {
            QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
            SimpleNameSyntax simple => simple.Identifier.ValueText,
            AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
            _ => string.Empty,
        };

        internal static ExpressionSyntax SkipParentheses(ExpressionSyntax node)
        {
            while (node is ParenthesizedExpressionSyntax parenthesized)
            {
                node = parenthesized.Expression;
            }

            return node;
        }

        internal static SyntaxNode SkipParenthesesUp(SyntaxNode node)
        {
            while (node.Parent is ParenthesizedExpressionSyntax parenthesized)
            {
                node = parenthesized;
            }

            return node;
        }
    }
}
