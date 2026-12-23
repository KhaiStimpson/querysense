using System;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace SqlLense.Analyzers.CSharp
{
    // Comments that turn SQL analysis on or off for a string.
    public static partial class SqlStringExtractor
    {
        [Flags]
        private enum Directive
        {
            None = 0,
            LangSql = 1,
            Ignore = 2,
        }

        /// <summary>
        /// Comments that turn SQL analysis off for a string. <c>querysense:ignore</c> is canonical (the quick fix
        /// inserts it); <c>sqllense:ignore</c> and <c>sqllense-ignore</c> are deprecated aliases that still work.
        /// </summary>
        public static readonly string[] IgnoreDirectives = { "querysense:ignore", "querysense-ignore", "sqllense:ignore", "sqllense-ignore" };

        /// <summary>True when the text contains any ignore directive, in any case.</summary>
        public static bool ContainsIgnoreDirective(string text)
        {
            foreach (string directive in IgnoreDirectives)
            {
                if (text.IndexOf(directive, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>True when a <c>querysense:ignore</c> comment applies to the expression.</summary>
        internal static bool IsIgnored(ExpressionSyntax expression) => (GetDirectives(expression) & Directive.Ignore) != 0;

        private static bool HasDirective(ExpressionSyntax node, ExpressionSyntax outer, Directive directive) =>
            (GetDirectives(node, outer) & directive) != 0;

        private static Directive GetDirectives(ExpressionSyntax node, ExpressionSyntax outer) =>
            node == outer ? GetDirectives(outer) : GetDirectives(outer) | GetDirectives(node);

        /// <summary>
        /// Looks for <c>/*lang=sql*/</c> or <c>// querysense:ignore</c> style comments immediately before the
        /// string, or on the line above the containing statement or member.
        /// </summary>
        private static Directive GetDirectives(ExpressionSyntax root)
        {
            SyntaxToken first = root.GetFirstToken();
            Directive found = Scan(first.LeadingTrivia);

            // Finding the previous token is a tree walk; only do it when a comment can be there.
            if (MayEndWithComment(first))
            {
                found |= Scan(first.GetPreviousToken().TrailingTrivia);
            }

            for (SyntaxNode? node = root.Parent; node != null; node = node.Parent)
            {
                if (node is StatementSyntax || node is MemberDeclarationSyntax)
                {
                    found |= Scan(node.GetFirstToken().LeadingTrivia);
                    break;
                }
            }

            return found;
        }

        /// <summary>
        /// The previous token's trailing trivia is the rest of its line. Checks that line (the current one,
        /// or the one above when <paramref name="token"/>'s trivia starts a line) for <c>//</c> or <c>*/</c>.
        /// </summary>
        private static bool MayEndWithComment(SyntaxToken token)
        {
            if (token.SyntaxTree == null || !token.SyntaxTree.TryGetText(out SourceText? text))
            {
                return true;
            }

            int i = Math.Min(token.FullSpan.Start, text.Length) - 1;
            if (i >= 0 && text[i] == '\n')
            {
                i--;
            }

            if (i >= 0 && text[i] == '\r')
            {
                i--;
            }

            for (; i > 0 && text[i] != '\n'; i--)
            {
                // The end of a /* */ comment, or a // comment.
                if (text[i] == '/' && (text[i - 1] == '*' || text[i - 1] == '/'))
                {
                    return true;
                }
            }

            return false;
        }

        private static Directive Scan(SyntaxTriviaList trivia)
        {
            Directive found = Directive.None;
            foreach (SyntaxTrivia t in trivia)
            {
                if (t.IsKind(SyntaxKind.SingleLineCommentTrivia) || t.IsKind(SyntaxKind.MultiLineCommentTrivia))
                {
                    found |= Matches(t);
                }
            }

            return found;
        }

        private static Directive Matches(SyntaxTrivia comment)
        {
            string text = comment.ToString();
            if (ContainsIgnoreDirective(text))
            {
                return Directive.Ignore;
            }

            return IsLangSqlComment(text) ? Directive.LangSql : Directive.None;
        }

        private static bool IsLangSqlComment(string comment)
        {
            StringBuilder compact = new StringBuilder(comment.Length);
            foreach (char c in comment)
            {
                if (!char.IsWhiteSpace(c))
                {
                    compact.Append(char.ToLowerInvariant(c));
                }
            }

            string text = compact.ToString();
            return text.Contains("lang=sql") || text.Contains("language=sql") || text.Contains("lang=tsql") || text.Contains("language=tsql");
        }
    }
}
