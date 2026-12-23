using System.Collections.Generic;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SqlLense.Sql;

namespace SqlLense.Analyzers.CSharp
{
    /// <summary>One piece of a string expression: literal text, or a hole holding a C# expression.</summary>
    public sealed class StringPiece
    {
        private StringPiece(string? text, ExpressionSyntax? expression, string? alignment, string? format)
        {
            Text = text;
            Expression = expression;
            Alignment = alignment;
            Format = format;
        }

        /// <summary>The text (unescaped), or null for a hole.</summary>
        public string? Text { get; }

        /// <summary>The expression of a hole.</summary>
        public ExpressionSyntax? Expression { get; }

        /// <summary>The <c>,alignment</c> of a hole, without the comma.</summary>
        public string? Alignment { get; }

        /// <summary>The <c>:format</c> of a hole, without the colon.</summary>
        public string? Format { get; }

        public bool IsHole => Text == null;

        public static StringPiece Literal(string text) => new StringPiece(text, null, null, null);

        public static StringPiece Hole(ExpressionSyntax expression, string? alignment = null, string? format = null) =>
            new StringPiece(null, expression, alignment, format);

        public override string ToString() => IsHole ? "{" + Expression + "}" : Text!;
    }

    /// <summary>Which piece each SQL placeholder stands for (see <see cref="StringPieces.ToSqlWithPlaceholders"/>).</summary>
    public sealed class PlaceholderMap
    {
        internal List<int> PieceIndexes { get; } = new List<int>();

        /// <summary>For each placeholder: written as a <c>@variable</c> (the <c>@</c> is not part of the C# text).</summary>
        internal List<bool> IsVariable { get; } = new List<bool>();

        public int Count => PieceIndexes.Count;

        /// <summary>The placeholder number of a variable name such as <c>@__querysense_p0</c>, or -1.</summary>
        public static int ParseNumber(string? name)
        {
            if (name == null)
            {
                return -1;
            }

            int index = name.IndexOf(SqlEngine.PlaceholderMarker, System.StringComparison.Ordinal);
            if (index < 0)
            {
                return -1;
            }

            string digits = name.Substring(index + SqlEngine.PlaceholderMarker.Length);
            return int.TryParse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int number) ? number : -1;
        }
    }

    /// <summary>
    /// Splits one string expression (a literal, interpolated string, <c>+</c> concatenation,
    /// <c>string.Concat</c> or <c>string.Format</c> with a literal format) into text and holes, so it
    /// can be written back as a single literal with the same value.
    /// </summary>
    public static class StringPieces
    {
        /// <summary>
        /// Decomposes <paramref name="expression"/>, merging neighbouring text. Returns null when it
        /// cannot be written as one interpolated string with the same value (a UTF-8 literal, a
        /// <c>string.Format</c> with a culture or a non-literal format).
        /// </summary>
        public static List<StringPiece>? TryDecompose(ExpressionSyntax expression, SemanticModel? semanticModel, CancellationToken cancellationToken)
        {
            List<StringPiece> pieces = new List<StringPiece>();
            if (!Add(expression, semanticModel, pieces, cancellationToken))
            {
                return null;
            }

            return Merge(pieces);
        }

        /// <summary>True when the pieces need an interpolated string.</summary>
        public static bool HasHoles(IReadOnlyList<StringPiece> pieces)
        {
            foreach (StringPiece piece in pieces)
            {
                if (piece.IsHole)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// The SQL the pieces stand for, with each hole replaced by a placeholder that keeps the SQL
        /// parseable (see <see cref="SqlTextBuilder"/>): a <c>@variable</c> in value positions, a bare
        /// name next to dots, brackets and quotes, and a parenthesized variable after TOP.
        /// </summary>
        public static string ToSqlWithPlaceholders(IReadOnlyList<StringPiece> pieces, out PlaceholderMap map)
        {
            map = new PlaceholderMap();
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < pieces.Count; i++)
            {
                StringPiece piece = pieces[i];
                if (!piece.IsHole)
                {
                    sb.Append(piece.Text);
                    continue;
                }

                string? next = i + 1 < pieces.Count && !pieces[i + 1].IsHole ? pieces[i + 1].Text : null;
                string placeholder = SqlTextBuilder.Placeholder(sb, next, map.Count);

                map.PieceIndexes.Add(i);
                map.IsVariable.Add(placeholder.IndexOf('@') >= 0);
                sb.Append(placeholder);
            }

            return sb.ToString();
        }

        /// <summary>
        /// Turns SQL made by <see cref="ToSqlWithPlaceholders"/> (for example after formatting) back into
        /// pieces. Returns null unless every placeholder appears exactly once.
        /// </summary>
        public static List<StringPiece>? FromSqlWithPlaceholders(string sql, IReadOnlyList<StringPiece> original, PlaceholderMap map)
        {
            List<StringPiece> pieces = new List<StringPiece>();
            bool[] seen = new bool[map.Count];
            string marker = SqlEngine.PlaceholderMarker;
            int textStart = 0;
            int index = sql.IndexOf(marker, System.StringComparison.Ordinal);
            while (index >= 0)
            {
                int digitsStart = index + marker.Length;
                int digitsEnd = digitsStart;
                while (digitsEnd < sql.Length && sql[digitsEnd] >= '0' && sql[digitsEnd] <= '9')
                {
                    digitsEnd++;
                }

                int number = PlaceholderMap.ParseNumber(sql.Substring(index, digitsEnd - index));
                if (number < 0 || number >= map.Count || seen[number])
                {
                    return null;
                }

                seen[number] = true;
                int start = map.IsVariable[number] && index > 0 && sql[index - 1] == '@' ? index - 1 : index;
                pieces.Add(StringPiece.Literal(sql.Substring(textStart, start - textStart)));
                pieces.Add(original[map.PieceIndexes[number]]);
                textStart = digitsEnd;
                index = sql.IndexOf(marker, digitsEnd, System.StringComparison.Ordinal);
            }

            foreach (bool found in seen)
            {
                if (!found)
                {
                    return null;
                }
            }

            pieces.Add(StringPiece.Literal(sql.Substring(textStart)));
            return Merge(pieces);
        }

        private static bool Add(ExpressionSyntax expression, SemanticModel? semanticModel, List<StringPiece> pieces, CancellationToken cancellationToken)
        {
            ExpressionSyntax node = SqlStringExtractor.SkipParentheses(expression);
            switch (node)
            {
                case LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression):
                    if (SqlStringExtractor.IsUtf8(literal.Token))
                    {
                        return false;
                    }

                    pieces.Add(StringPiece.Literal(literal.Token.ValueText));
                    return true;

                case LiteralExpressionSyntax character when character.IsKind(SyntaxKind.CharacterLiteralExpression):
                    pieces.Add(StringPiece.Literal(character.Token.ValueText));
                    return true;

                case MemberAccessExpressionSyntax member when SqlStringExtractor.IsStringEmpty(member):
                    return true;

                case InterpolatedStringExpressionSyntax interpolated:
                    foreach (InterpolatedStringContentSyntax content in interpolated.Contents)
                    {
                        if (content is InterpolatedStringTextSyntax text)
                        {
                            pieces.Add(StringPiece.Literal(text.TextToken.ValueText));
                        }
                        else if (content is InterpolationSyntax hole)
                        {
                            pieces.Add(StringPiece.Hole(
                                hole.Expression,
                                hole.AlignmentClause?.Value.ToString(),
                                hole.FormatClause?.FormatStringToken.ValueText));
                        }
                    }

                    return true;

                case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.AddExpression) && IsStringConcatenation(binary, semanticModel, cancellationToken):
                    return AddOperand(binary.Left, semanticModel, pieces, cancellationToken) &&
                           AddOperand(binary.Right, semanticModel, pieces, cancellationToken);

                case InvocationExpressionSyntax invocation when SqlStringExtractor.IsStringConcat(invocation) &&
                    (invocation.ArgumentList.Arguments.Count > 1 || SqlStringFlow.IsStringShaped(invocation.ArgumentList.Arguments[0].Expression)):
                    // One argument that is not text may be a collection, which only Concat joins; it stays one hole.
                    foreach (ArgumentSyntax argument in invocation.ArgumentList.Arguments)
                    {
                        if (!AddOperand(argument.Expression, semanticModel, pieces, cancellationToken))
                        {
                            return false;
                        }
                    }

                    return true;

                case InvocationExpressionSyntax invocation when SqlStringExtractor.IsStringFormat(invocation, out int formatIndex):
                    return formatIndex == 0 && AddFormat(invocation, semanticModel, pieces, cancellationToken);

                default:
                    pieces.Add(StringPiece.Hole(node));
                    return true;
            }
        }

        /// <summary>An operand of a concatenation: string-shaped operands are split further, others become holes.</summary>
        private static bool AddOperand(ExpressionSyntax operand, SemanticModel? semanticModel, List<StringPiece> pieces, CancellationToken cancellationToken)
        {
            ExpressionSyntax node = SqlStringExtractor.SkipParentheses(operand);
            if (node is BinaryExpressionSyntax binary && binary.IsKind(SyntaxKind.AddExpression) && !IsStringConcatenation(binary, semanticModel, cancellationToken))
            {
                // 1 + 2 + "a" is "3a": the numeric addition stays one hole.
                pieces.Add(StringPiece.Hole(node));
                return true;
            }

            return Add(node, semanticModel, pieces, cancellationToken);
        }

        private static bool IsStringConcatenation(BinaryExpressionSyntax binary, SemanticModel? semanticModel, CancellationToken cancellationToken)
        {
            if (semanticModel != null)
            {
                ITypeSymbol? type = semanticModel.GetTypeInfo(binary, cancellationToken).Type;
                if (type != null && type.TypeKind != TypeKind.Error)
                {
                    return type.SpecialType == SpecialType.System_String;
                }
            }

            return SqlStringExtractor.ContainsStringLeaf(binary);
        }

        private static bool AddFormat(InvocationExpressionSyntax invocation, SemanticModel? semanticModel, List<StringPiece> pieces, CancellationToken cancellationToken)
        {
            SeparatedSyntaxList<ArgumentSyntax> arguments = invocation.ArgumentList.Arguments;
            if (!(SqlStringExtractor.SkipParentheses(arguments[0].Expression) is LiteralExpressionSyntax format) ||
                !format.IsKind(SyntaxKind.StringLiteralExpression) || SqlStringExtractor.IsUtf8(format.Token))
            {
                return false;
            }

            // string.Format(string, object[]) with an array argument cannot be expanded item by item.
            if (arguments.Count == 2 &&
                (arguments[1].Expression is ArrayCreationExpressionSyntax or ImplicitArrayCreationExpressionSyntax ||
                 semanticModel?.GetTypeInfo(arguments[1].Expression, cancellationToken).Type is IArrayTypeSymbol))
            {
                return false;
            }

            string value = format.Token.ValueText;
            List<CompositeFormat.Item> items = new List<CompositeFormat.Item>();
            if (!CompositeFormat.TryParse(value, items))
            {
                return false;
            }

            HashSet<int> used = new HashSet<int>();
            foreach (CompositeFormat.Item item in items)
            {
                if (!item.IsHole)
                {
                    pieces.Add(StringPiece.Literal(item.Text!));
                    continue;
                }

                int argumentIndex = 1 + item.ArgumentIndex;
                if (argumentIndex >= arguments.Count)
                {
                    return false;
                }

                // {0} twice evaluates its argument once; two holes would evaluate it twice.
                if (!used.Add(argumentIndex) && !IsRepeatable(arguments[argumentIndex].Expression))
                {
                    return false;
                }

                SplitHoleSpec(value.Substring(item.Start, item.End - item.Start), out string? alignment, out string? holeFormat);
                pieces.Add(StringPiece.Hole(SqlStringExtractor.SkipParentheses(arguments[argumentIndex].Expression), alignment, holeFormat));
            }

            return true;
        }

        /// <summary>True for names, member access and constants: evaluating them twice gives the same value.</summary>
        private static bool IsRepeatable(ExpressionSyntax expression) => SqlStringExtractor.SkipParentheses(expression) switch
        {
            IdentifierNameSyntax or LiteralExpressionSyntax or ThisExpressionSyntax or PredefinedTypeSyntax => true,
            MemberAccessExpressionSyntax member => IsRepeatable(member.Expression),
            _ => false,
        };

        /// <summary>Splits <c>{0,5:N2}</c> into its alignment (<c>5</c>) and format (<c>N2</c>).</summary>
        private static void SplitHoleSpec(string hole, out string? alignment, out string? format)
        {
            alignment = null;
            format = null;
            string inner = hole.Substring(1, hole.Length - 2);
            int colon = inner.IndexOf(':');
            if (colon >= 0)
            {
                format = inner.Substring(colon + 1).Replace("{{", "{").Replace("}}", "}");
                inner = inner.Substring(0, colon);
            }

            int comma = inner.IndexOf(',');
            if (comma >= 0)
            {
                alignment = inner.Substring(comma + 1).Trim();
            }
        }

        private static List<StringPiece> Merge(List<StringPiece> pieces)
        {
            List<StringPiece> merged = new List<StringPiece>(pieces.Count);
            StringBuilder? text = null;
            foreach (StringPiece piece in pieces)
            {
                if (!piece.IsHole)
                {
                    (text ??= new StringBuilder()).Append(piece.Text);
                    continue;
                }

                if (text != null && text.Length > 0)
                {
                    merged.Add(StringPiece.Literal(text.ToString()));
                }

                text?.Clear();
                merged.Add(piece);
            }

            if (text != null && text.Length > 0)
            {
                merged.Add(StringPiece.Literal(text.ToString()));
            }

            return merged;
        }
    }
}
