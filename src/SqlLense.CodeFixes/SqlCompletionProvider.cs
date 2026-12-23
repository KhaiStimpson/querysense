using System.Collections.Immutable;
using System.Composition;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Completion;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Options;
using Microsoft.CodeAnalysis.Tags;
using Microsoft.CodeAnalysis.Text;
using SqlLense.Analyzers.CSharp;
using SqlLense.Schema;
using SqlLense.Sql;

namespace SqlLense.CodeFixes
{
    /// <summary>
    /// Table, column, schema and procedure completion inside SQL strings. Returns immediately (without
    /// touching the semantic model) whenever the caret is not inside a string that starts like SQL.
    /// </summary>
    [ExportCompletionProvider(nameof(SqlCompletionProvider), LanguageNames.CSharp), Shared]
    public sealed class SqlCompletionProvider : CompletionProvider
    {
        private const string InsertTextProperty = "SqlLense.InsertText";
        private const string DetailProperty = "SqlLense.Detail";

        public override bool ShouldTriggerCompletion(SourceText text, int caretPosition, CompletionTrigger trigger, OptionSet options)
        {
            if (trigger.Kind == CompletionTriggerKind.Invoke || trigger.Kind == CompletionTriggerKind.InvokeAndCommitIfUnique)
            {
                return true;
            }

            return trigger.Kind == CompletionTriggerKind.Insertion &&
                (char.IsLetter(trigger.Character) || trigger.Character == '.' || trigger.Character == '[' || trigger.Character == '_');
        }

        public override async Task ProvideCompletionsAsync(CompletionContext context)
        {
            Document document = context.Document;
            int position = context.Position;
            CancellationToken cancellationToken = context.CancellationToken;

            SyntaxNode? root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
            if (root == null)
            {
                return;
            }

            // Cheap syntactic gate: the character before the caret must be string content.
            if (position == 0 || !IsStringContentToken(root.FindToken(position - 1)))
            {
                return;
            }

            ExpressionSyntax? expression = SqlStringExtractor.FindRootAt(root, position);
            if (expression == null)
            {
                return;
            }

            SqlStringCandidate? candidate = SqlStringExtractor.TryExtractContaining(expression, semanticModel: null, SqlDetectionMode.Lenient, cancellationToken);
            if (candidate == null)
            {
                return;
            }

            int sqlOffset = candidate.Map.MapToSql(position);
            DatabaseSchema? schema = sqlOffset < 0 ? null : WorkspaceSchema.GetSchema(document);
            if (schema == null)
            {
                return;
            }

            SqlCompletionResult? result = SqlCompletionEngine.GetCompletions(candidate.Sql, sqlOffset, schema);
            if (result == null || result.Items.Count == 0)
            {
                return;
            }

            TextSpan span = candidate.Map.MapSpan(result.ReplaceStart, result.ReplaceLength);
            context.CompletionListSpan = span.Length == 0 ? new TextSpan(position, 0) : span;
            context.IsExclusive = true;

            foreach (SqlCompletionItem item in result.Items)
            {
                ImmutableDictionary<string, string> properties = ImmutableDictionary<string, string>.Empty
                    .Add(InsertTextProperty, item.InsertText)
                    .Add(DetailProperty, item.Detail ?? string.Empty);
                context.AddItem(CompletionItem.Create(
                    item.DisplayText,
                    filterText: item.DisplayText,
                    sortText: item.SortText,
                    properties: properties,
                    tags: ImmutableArray.Create(TagFor(item.Kind)),
                    inlineDescription: item.Detail));
            }
        }

        public override Task<CompletionDescription?> GetDescriptionAsync(Document document, CompletionItem item, CancellationToken cancellationToken) =>
            Task.FromResult<CompletionDescription?>(
                item.Properties.TryGetValue(DetailProperty, out string? detail) && !string.IsNullOrEmpty(detail)
                    ? CompletionDescription.FromText(detail)
                    : CompletionDescription.Empty);

        public override Task<CompletionChange> GetChangeAsync(Document document, CompletionItem item, char? commitKey, CancellationToken cancellationToken)
        {
            string insert = item.Properties.TryGetValue(InsertTextProperty, out string? text) ? text : item.DisplayText;
            return Task.FromResult(CompletionChange.Create(new TextChange(item.Span, insert)));
        }

        private static bool IsStringContentToken(SyntaxToken token) =>
            token.IsKind(SyntaxKind.StringLiteralToken) ||
            token.IsKind(SyntaxKind.SingleLineRawStringLiteralToken) ||
            token.IsKind(SyntaxKind.MultiLineRawStringLiteralToken) ||
            token.IsKind(SyntaxKind.InterpolatedStringTextToken);

        private static string TagFor(SqlCompletionKind kind) => kind switch
        {
            SqlCompletionKind.Table => WellKnownTags.Class,
            SqlCompletionKind.View => WellKnownTags.Structure,
            SqlCompletionKind.Column => WellKnownTags.Field,
            SqlCompletionKind.Procedure => WellKnownTags.Method,
            SqlCompletionKind.Function => WellKnownTags.Method,
            SqlCompletionKind.Schema => WellKnownTags.Namespace,
            _ => WellKnownTags.Local,
        };
    }
}
