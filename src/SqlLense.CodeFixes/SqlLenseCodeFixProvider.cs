using System;
using System.Collections.Immutable;
using System.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using SqlLense.Analyzers;
using SqlLense.Analyzers.CSharp;
using SqlLense.Sql;

namespace SqlLense.CodeFixes
{
    /// <summary>
    /// "Did you mean ...?" replacements for unknown names, and "Ignore SQL in this string" for any
    /// SqlLense diagnostic.
    /// </summary>
    [ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(SqlLenseCodeFixProvider)), Shared]
    public sealed class SqlLenseCodeFixProvider : CodeFixProvider
    {
        public const string IgnoreEquivalenceKey = "SqlLense.Ignore";
        public const string IgnoreComment = "/* querysense:ignore */";

        public override ImmutableArray<string> FixableDiagnosticIds => Descriptors.All.Select(d => d.Id).ToImmutableArray();

        public override FixAllProvider GetFixAllProvider() => WellKnownFixAllProviders.BatchFixer;

        public override async Task RegisterCodeFixesAsync(CodeFixContext context)
        {
            SyntaxNode? root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
            SourceText text = await context.Document.GetTextAsync(context.CancellationToken).ConfigureAwait(false);
            if (root == null)
            {
                return;
            }

            foreach (Diagnostic diagnostic in context.Diagnostics)
            {
                RegisterRenames(context, diagnostic, text);

                ExpressionSyntax? expression = SqlStringExtractor.FindRootAt(root, diagnostic.Location.SourceSpan.Start);
                if (expression != null)
                {
                    context.RegisterCodeFix(
                        CodeAction.Create(
                            "Ignore SQL in this string",
                            ct => AddIgnoreCommentAsync(context.Document, expression.SpanStart, ct),
                            IgnoreEquivalenceKey),
                        diagnostic);
                }
            }
        }

        private static void RegisterRenames(CodeFixContext context, Diagnostic diagnostic, SourceText text)
        {
            if (!diagnostic.Properties.TryGetValue(Descriptors.SuggestionsProperty, out string? joined) || string.IsNullOrEmpty(joined) ||
                !diagnostic.Properties.TryGetValue(Descriptors.NameProperty, out string? name) || name == null)
            {
                return;
            }

            TextSpan span = diagnostic.Location.SourceSpan;
            string written = text.ToString(span);
            bool bracketed = written.Length >= 2 && written[0] == '[' && written[written.Length - 1] == ']';
            string unquoted = bracketed ? written.Substring(1, written.Length - 2) : written;

            // Only offer the rename when the name is written plainly in the literal (no escapes, not a
            // constant defined elsewhere), so replacing the span is guaranteed to be correct.
            if (!string.Equals(unquoted, name, StringComparison.Ordinal))
            {
                return;
            }

            foreach (string suggestion in joined!.Split('|'))
            {
                string replacement = bracketed
                    ? string.Join(".", suggestion.Split('.').Select(part => "[" + part + "]"))
                    : suggestion.StartsWith("@", StringComparison.Ordinal)
                        ? suggestion
                        : string.Join(".", suggestion.Split('.').Select(SqlCompletionEngine.Quote));
                context.RegisterCodeFix(
                    CodeAction.Create(
                        $"Change to '{suggestion}'",
                        ct => Task.FromResult(context.Document.WithText(text.WithChanges(new TextChange(span, replacement)))),
                        "SqlLense.Rename." + suggestion),
                    diagnostic);
            }
        }

        private static async Task<Document> AddIgnoreCommentAsync(Document document, int position, CancellationToken cancellationToken)
        {
            SyntaxNode? root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
            if (root == null)
            {
                return document;
            }

            // Re-resolve by position so batch fix-all works on the updated tree.
            ExpressionSyntax? expression = SqlStringExtractor.FindRootAt(root, position);
            if (expression == null)
            {
                return document;
            }

            SyntaxToken first = expression.GetFirstToken();
            if (SqlStringExtractor.ContainsIgnoreDirective(first.LeadingTrivia.ToString()))
            {
                return document;
            }

            SyntaxToken updated = first.WithLeadingTrivia(first.LeadingTrivia
                .Add(SyntaxFactory.Comment(IgnoreComment))
                .Add(SyntaxFactory.Space));
            return document.WithSyntaxRoot(root.ReplaceToken(first, updated));
        }
    }
}
