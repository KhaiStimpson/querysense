using System;
using System.Collections.Generic;
using System.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeRefactorings;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using SqlLense.Analyzers.CSharp;
using SqlLense.Sql;

namespace SqlLense.CodeFixes
{
    /// <summary>
    /// Light-bulb actions on a SQL string: format the SQL, join a concatenation into one raw or
    /// verbatim literal, and copy the SQL with typed <c>DECLARE</c>s for its parameters.
    /// </summary>
    [ExportCodeRefactoringProvider(LanguageNames.CSharp, Name = nameof(SqlStringRefactoringProvider)), Shared]
    public sealed class SqlStringRefactoringProvider : CodeRefactoringProvider
    {
        public const string FormatTitle = "Format SQL";
        public const string FormatRemovingCommentsTitle = "Format SQL (removes comments)";
        public const string ConvertToRawTitle = "Convert SQL to raw string literal";
        public const string ConvertToVerbatimTitle = "Convert SQL to verbatim string literal";
        public const string CopyTitle = "Copy SQL with parameters";

        public override async Task ComputeRefactoringsAsync(CodeRefactoringContext context)
        {
            Document document = context.Document;
            CancellationToken cancellationToken = context.CancellationToken;
            SyntaxNode? root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
            if (root == null)
            {
                return;
            }

            ExpressionSyntax? expression = SqlStringExtractor.FindRootAt(root, context.Span.Start);
            if (expression == null || !expression.Span.IntersectsWith(context.Span) && expression.Span.End != context.Span.Start)
            {
                return;
            }

            SemanticModel? semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
            SqlStringCandidate? candidate = SqlStringExtractor.TryExtractContaining(expression, semanticModel, SqlDetectionMode.Lenient, cancellationToken);
            if (candidate == null)
            {
                return;
            }

            SqlFormatOptions options = SqlFormatOptions.Current;
            List<StringPiece>? pieces = StringPieces.TryDecompose(expression, semanticModel, cancellationToken);
            if (pieces != null && CanRewrite(expression, pieces, semanticModel, cancellationToken))
            {
                SourceText text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
                CSharpParseOptions? parseOptions = expression.SyntaxTree.Options as CSharpParseOptions;
                bool rawSupported = StringLiteralWriter.SupportsRawStrings(parseOptions);
                bool builtUp = SqlStringExtractor.IsPartOfBuiltUpString(expression, semanticModel, cancellationToken);

                if (!builtUp)
                {
                    RegisterFormat(context, text, expression, pieces, rawSupported ? StringLiteralKind.Raw : StringLiteralKind.Verbatim, options);
                }

                if (rawSupported && !IsRaw(expression))
                {
                    RegisterRewrite(context, text, expression, pieces, StringLiteralKind.Raw, ConvertToRawTitle);
                }

                if (!IsVerbatim(expression))
                {
                    RegisterRewrite(context, text, expression, pieces, StringLiteralKind.Verbatim, ConvertToVerbatimTitle);
                }
            }

            if (SqlClipboard.IsAvailable)
            {
                context.RegisterRefactoring(new CopyAction(document, expression.SpanStart, options));
            }
        }

        private static void RegisterFormat(
            CodeRefactoringContext context, SourceText text, ExpressionSyntax expression, List<StringPiece> pieces, StringLiteralKind kind, SqlFormatOptions options)
        {
            string sql = StringPieces.ToSqlWithPlaceholders(pieces, out PlaceholderMap map);
            SqlFormatResult? formatted = SqlFormatter.Format(sql, options, "\n");
            List<StringPiece>? formattedPieces = formatted == null ? null : StringPieces.FromSqlWithPlaceholders(formatted.Text, pieces, map);
            if (formattedPieces == null)
            {
                return;
            }

            string? literal = Write(text, expression, formattedPieces, kind);
            if (literal == null || literal == expression.ToString())
            {
                return;
            }

            string title = formatted!.RemovedComments ? FormatRemovingCommentsTitle : FormatTitle;
            context.RegisterRefactoring(
                CodeAction.Create(title, _ => Task.FromResult(context.Document.WithText(text.Replace(expression.Span, literal))), "SqlLense.FormatSql"));
        }

        private static void RegisterRewrite(
            CodeRefactoringContext context, SourceText text, ExpressionSyntax expression, List<StringPiece> pieces, StringLiteralKind kind, string title)
        {
            string? literal = Write(text, expression, pieces, kind);
            if (literal == null)
            {
                return;
            }

            context.RegisterRefactoring(
                CodeAction.Create(title, _ => Task.FromResult(context.Document.WithText(text.Replace(expression.Span, literal))), kind == StringLiteralKind.Raw ? "SqlLense.ConvertToRaw" : "SqlLense.ConvertToVerbatim"));
        }

        private static string? Write(SourceText text, ExpressionSyntax expression, List<StringPiece> pieces, StringLiteralKind kind)
        {
            TextLine line = text.Lines.GetLineFromPosition(expression.SpanStart);
            string lineText = line.ToString();
            string indentation = lineText.Substring(0, lineText.Length - lineText.TrimStart().Length);
            string unit = indentation.IndexOf('\t') >= 0 ? "\t" : "    ";
            string newLine = NewLineOf(text);
            return StringLiteralWriter.Write(pieces, kind, indentation + unit, newLine);
        }

        /// <summary>The document's line break, from its first line that has one.</summary>
        private static string NewLineOf(SourceText text)
        {
            foreach (TextLine line in text.Lines)
            {
                if (line.EndIncludingLineBreak > line.End)
                {
                    return text.ToString(TextSpan.FromBounds(line.End, line.EndIncludingLineBreak));
                }
            }

            return Environment.NewLine;
        }

        /// <summary>
        /// Holes need an interpolated string. In a constant (a <c>const</c>, attribute argument or
        /// default value) that is only allowed when every hole is a constant string (C# 10).
        /// </summary>
        private static bool CanRewrite(ExpressionSyntax expression, List<StringPiece> pieces, SemanticModel? semanticModel, CancellationToken cancellationToken)
        {
            if (!StringPieces.HasHoles(pieces) || !IsConstantContext(expression))
            {
                return true;
            }

            if (semanticModel == null ||
                !(expression.SyntaxTree.Options is CSharpParseOptions options) || options.LanguageVersion < LanguageVersion.CSharp10)
            {
                return false;
            }

            return pieces.Where(p => p.IsHole).All(p =>
                p.Alignment == null && p.Format == null &&
                semanticModel.GetConstantValue(p.Expression!, cancellationToken) is { HasValue: true, Value: string });
        }

        private static bool IsConstantContext(ExpressionSyntax expression)
        {
            for (SyntaxNode? node = expression.Parent; node != null; node = node.Parent)
            {
                switch (node)
                {
                    case AttributeArgumentSyntax:
                    case ParameterSyntax:
                    case CaseSwitchLabelSyntax:
                    case ConstantPatternSyntax:
                        return true;
                    case FieldDeclarationSyntax field:
                        return field.Modifiers.Any(SyntaxKind.ConstKeyword);
                    case LocalDeclarationStatementSyntax local:
                        return local.Modifiers.Any(SyntaxKind.ConstKeyword);
                    case StatementSyntax:
                    case MemberDeclarationSyntax:
                        return false;
                }
            }

            return false;
        }

        private static bool IsRaw(ExpressionSyntax expression) => expression switch
        {
            LiteralExpressionSyntax literal => literal.Token.IsKind(SyntaxKind.MultiLineRawStringLiteralToken) || literal.Token.IsKind(SyntaxKind.SingleLineRawStringLiteralToken),
            InterpolatedStringExpressionSyntax interpolated => interpolated.StringStartToken.IsKind(SyntaxKind.InterpolatedMultiLineRawStringStartToken) ||
                                                               interpolated.StringStartToken.IsKind(SyntaxKind.InterpolatedSingleLineRawStringStartToken),
            _ => false,
        };

        private static bool IsVerbatim(ExpressionSyntax expression) => expression switch
        {
            LiteralExpressionSyntax literal => literal.Token.IsKind(SyntaxKind.StringLiteralToken) && literal.Token.Text.StartsWith("@", StringComparison.Ordinal),
            InterpolatedStringExpressionSyntax interpolated => interpolated.StringStartToken.IsKind(SyntaxKind.InterpolatedVerbatimStringStartToken),
            _ => false,
        };

        /// <summary>Copies the script on apply; it changes no document, so there is nothing to preview.</summary>
        private sealed class CopyAction : CodeAction
        {
            private readonly Document _document;
            private readonly int _position;
            private readonly SqlFormatOptions _options;

            public CopyAction(Document document, int position, SqlFormatOptions options)
            {
                _document = document;
                _position = position;
                _options = options;
            }

            public override string Title => CopyTitle;

            public override string EquivalenceKey => "SqlLense.CopySql";

            protected override Task<IEnumerable<CodeActionOperation>> ComputePreviewOperationsAsync(CancellationToken cancellationToken) =>
                Task.FromResult(Enumerable.Empty<CodeActionOperation>());

            protected override async Task<IEnumerable<CodeActionOperation>> ComputeOperationsAsync(CancellationToken cancellationToken)
            {
                SqlScript? script = await SqlScriptExporter.ExportAsync(_document, _position, _options, cancellationToken).ConfigureAwait(false);
                return script == null
                    ? Enumerable.Empty<CodeActionOperation>()
                    : new CodeActionOperation[] { new CopyOperation(script.Text) };
            }
        }

        internal sealed class CopyOperation : CodeActionOperation
        {
            public CopyOperation(string text) => Text = text;

            public string Text { get; }

            public override string Title => CopyTitle;

            public override void Apply(Workspace workspace, CancellationToken cancellationToken) => SqlClipboard.TrySetText(Text);
        }
    }
}
