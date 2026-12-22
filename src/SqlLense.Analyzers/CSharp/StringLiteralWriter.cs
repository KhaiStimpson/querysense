using System;
using System.Collections.Generic;
using System.Text;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SqlLense.Analyzers.CSharp
{
    public enum StringLiteralKind
    {
        /// <summary>A multi-line raw string literal (<c>"""</c>, C# 11).</summary>
        Raw,

        /// <summary>A verbatim string literal (<c>@"..."</c>).</summary>
        Verbatim,
    }

    /// <summary>Writes <see cref="StringPiece"/>s as one C# string literal, interpolated when there are holes.</summary>
    public static class StringLiteralWriter
    {
        /// <summary>
        /// Writes the literal. For <see cref="StringLiteralKind.Raw"/>, <paramref name="indentation"/> is
        /// the indentation of the content and the closing quotes. Line breaks in the text are written
        /// as <paramref name="newLine"/>. Returns null when the text holds control characters that
        /// should not be written literally.
        /// </summary>
        public static string? Write(IReadOnlyList<StringPiece> pieces, StringLiteralKind kind, string indentation, string newLine)
        {
            foreach (var piece in pieces)
            {
                if (HasControlCharacters((piece.IsHole ? piece.Format : piece.Text) ?? string.Empty))
                {
                    return null;
                }
            }

            return kind == StringLiteralKind.Raw
                ? WriteRaw(pieces, indentation, newLine)
                : WriteVerbatim(pieces, newLine);
        }

        private static string WriteVerbatim(IReadOnlyList<StringPiece> pieces, string newLine)
        {
            var interpolated = StringPieces.HasHoles(pieces);
            var sb = new StringBuilder(interpolated ? "$@\"" : "@\"");
            foreach (var piece in pieces)
            {
                if (piece.IsHole)
                {
                    AppendHole(sb, piece, 1, piece.Format?.Replace("\"", "\"\""));
                    continue;
                }

                foreach (var c in NormalizeNewLines(piece.Text!, newLine))
                {
                    switch (c)
                    {
                        case '"':
                            sb.Append("\"\"");
                            break;
                        case '{' when interpolated:
                            sb.Append("{{");
                            break;
                        case '}' when interpolated:
                            sb.Append("}}");
                            break;
                        default:
                            sb.Append(c);
                            break;
                    }
                }
            }

            return sb.Append('"').ToString();
        }

        private static string WriteRaw(IReadOnlyList<StringPiece> pieces, string indentation, string newLine)
        {
            var interpolated = StringPieces.HasHoles(pieces);
            var quotes = Math.Max(3, LongestRun(pieces, '"', '"') + 1);
            var dollars = interpolated ? LongestRun(pieces, '{', '}') + 1 : 0;

            var content = new StringBuilder();
            foreach (var piece in pieces)
            {
                if (piece.IsHole)
                {
                    AppendHole(content, piece, dollars, piece.Format);
                }
                else
                {
                    content.Append(NormalizeNewLines(piece.Text!, "\n"));
                }
            }

            var delimiter = new string('"', quotes);
            var sb = new StringBuilder();
            sb.Append('$', dollars).Append(delimiter).Append(newLine);
            foreach (var line in content.ToString().Split('\n'))
            {
                // Whitespace-only lines are written empty: the compiler reads them as empty anyway.
                if (line.Trim().Length > 0)
                {
                    sb.Append(indentation).Append(line);
                }

                sb.Append(newLine);
            }

            return sb.Append(indentation).Append(delimiter).ToString();
        }

        private static void AppendHole(StringBuilder sb, StringPiece piece, int braces, string? format)
        {
            var expression = piece.Expression!;
            var text = expression.ToString();
            var needsParentheses = expression is ConditionalExpressionSyntax || text.IndexOf(':') >= 0 ||
                                   (braces > 1 && (text.IndexOf('{') >= 0 || text.IndexOf('}') >= 0));

            sb.Append('{', braces);
            if (needsParentheses)
            {
                sb.Append('(').Append(text).Append(')');
            }
            else
            {
                sb.Append(text);
            }

            if (piece.Alignment != null)
            {
                sb.Append(',').Append(piece.Alignment);
            }

            if (format != null)
            {
                sb.Append(':').Append(format);
            }

            sb.Append('}', braces);
        }

        /// <summary>The longest run of <paramref name="a"/> or <paramref name="b"/> characters in the text.</summary>
        private static int LongestRun(IReadOnlyList<StringPiece> pieces, char a, char b)
        {
            var longest = 0;
            foreach (var piece in pieces)
            {
                if (piece.IsHole)
                {
                    continue;
                }

                var run = 0;
                var previous = '\0';
                foreach (var c in piece.Text!)
                {
                    run = c == a || c == b ? (c == previous ? run + 1 : 1) : 0;
                    previous = c;
                    longest = Math.Max(longest, run);
                }
            }

            return longest;
        }

        private static string NormalizeNewLines(string text, string newLine)
        {
            if (text.IndexOf('\r') < 0 && (newLine == "\n" || text.IndexOf('\n') < 0))
            {
                return text;
            }

            var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
            return newLine == "\n" ? normalized : normalized.Replace("\n", newLine);
        }

        private static bool HasControlCharacters(string text)
        {
            foreach (var c in text)
            {
                if ((c < ' ' && c != '\t' && c != '\r' && c != '\n') || c == '\u2028' || c == '\u2029' || c == '\u0085' || c == '\u007f')
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>True when the project can use raw string literals.</summary>
        public static bool SupportsRawStrings(CSharpParseOptions? options) =>
            options != null && options.LanguageVersion >= LanguageVersion.CSharp11;
    }
}
