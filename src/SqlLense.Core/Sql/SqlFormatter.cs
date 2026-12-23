using System;
using System.Linq;
using System.Text;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlLense.Sql
{
    /// <summary>Keyword casing for <see cref="SqlFormatter"/>.</summary>
    public enum SqlKeywordCase
    {
        Upper,
        Lower,
        Pascal,
    }

    /// <summary>
    /// Layout settings for <see cref="SqlFormatter"/>. Immutable; the Visual Studio options page
    /// replaces <see cref="Current"/> when it is saved.
    /// </summary>
    public sealed class SqlFormatOptions
    {
        private static volatile SqlFormatOptions s_current = new SqlFormatOptions();

        /// <summary>The settings IDE features use. Defaults until the options page loads.</summary>
        public static SqlFormatOptions Current
        {
            get => s_current;
            set => s_current = value ?? throw new ArgumentNullException(nameof(value));
        }

        public SqlKeywordCase KeywordCase { get; set; } = SqlKeywordCase.Upper;

        /// <summary>Spaces per indentation level.</summary>
        public int IndentSize { get; set; } = 4;

        /// <summary>Starts multi-line lists with the comma (<c>, Name</c>) instead of ending lines with it.</summary>
        public bool LeadingCommas { get; set; }

        /// <summary>Puts clause bodies on their own indented line instead of after the keyword.</summary>
        public bool IndentClauseBodies { get; set; }

        /// <summary>Lines up the bodies of FROM, WHERE, ... in one column after the widest keyword.</summary>
        public bool AlignClauseBodies { get; set; }

        /// <summary>Puts every select-list column on its own line.</summary>
        public bool ColumnsOnSeparateLines { get; set; } = true;

        /// <summary>Puts each <c>AND</c>/<c>OR</c> condition of a WHERE clause on its own line.</summary>
        public bool ConditionsOnSeparateLines { get; set; } = true;

        /// <summary>Starts each JOIN on a new line.</summary>
        public bool NewLineBeforeJoin { get; set; } = true;

        /// <summary>Puts the ON condition of a JOIN on its own line.</summary>
        public bool NewLineBeforeOn { get; set; }

        internal SqlScriptGeneratorOptions ToGeneratorOptions() => new SqlScriptGeneratorOptions
        {
            SqlVersion = SqlVersion.Sql170,
            KeywordCasing = KeywordCase switch
            {
                SqlKeywordCase.Lower => KeywordCasing.Lowercase,
                SqlKeywordCase.Pascal => KeywordCasing.PascalCase,
                _ => KeywordCasing.Uppercase,
            },
            BuiltInFunctionCasing = KeywordCase switch
            {
                SqlKeywordCase.Lower => BuiltInFunctionCasing.Lowercase,
                SqlKeywordCase.Pascal => BuiltInFunctionCasing.PascalCase,
                _ => BuiltInFunctionCasing.Uppercase,
            },
            IndentationSize = Math.Max(1, Math.Min(16, IndentSize)),
            CommaPlacement = LeadingCommas ? CommaPlacement.Leading : CommaPlacement.Trailing,
            ClauseBodyAlignment = IndentClauseBodies ? ClauseBodyAlignment.Indented : ClauseBodyAlignment.Aligned,
            AlignClauseBodies = AlignClauseBodies,
            MultilineSelectElementsList = ColumnsOnSeparateLines,
            MultilineWherePredicatesList = ConditionsOnSeparateLines,
            NewLineBeforeJoinClause = NewLineBeforeJoin,
            NewLineAfterJoinKeyword = false,
            NewLineBeforeOnClause = NewLineBeforeOn,
            PreserveComments = true,
            NewLineBeforeFromClause = true,
            NewLineBeforeWhereClause = true,
            NewLineBeforeGroupByClause = true,
            NewLineBeforeHavingClause = true,
            NewLineBeforeOrderByClause = true,
            NewLineBeforeOffsetClause = true,
            NewLineBeforeOutputClause = true,
            MultilineSetClauseItems = true,
            MultilineInsertTargetsList = false,
            MultilineInsertSourcesList = false,
            MultilineInValuesList = false,
        };
    }

    /// <summary>The outcome of <see cref="SqlFormatter.Format"/>.</summary>
    public sealed class SqlFormatResult
    {
        internal SqlFormatResult(string text, bool removedComments)
        {
            Text = text;
            RemovedComments = removedComments;
        }

        public string Text { get; }

        /// <summary>Some comments of the input are missing from <see cref="Text"/>.</summary>
        public bool RemovedComments { get; }
    }

    /// <summary>
    /// Lays out T-SQL with ScriptDom's script generator. The SQL is rebuilt from its syntax tree; the
    /// generator carries comments over, and <see cref="SqlFormatResult.RemovedComments"/> reports any
    /// it could not place. Statements end with a semicolon only when the input used them.
    /// </summary>
    public static class SqlFormatter
    {
        /// <summary>Formats <paramref name="sql"/>, or returns null when it does not parse or uses Dapper lists (<c>IN @ids</c>).</summary>
        public static SqlFormatResult? Format(string sql, SqlFormatOptions? options = null, string newLine = "\r\n")
        {
            SqlParseResult parse = SqlParser.Parse(sql);
            if (parse.HasErrors || parse.HasListParameters || parse.Fragment == null)
            {
                return null;
            }

            Sql170ScriptGenerator generator = new Sql170ScriptGenerator((options ?? SqlFormatOptions.Current).ToGeneratorOptions());
            generator.GenerateScript(parse.Fragment, out string? script);
            if (string.IsNullOrWhiteSpace(script))
            {
                return null;
            }

            if (SqlParser.Tokenize(sql).All(t => t.TokenType != TSqlTokenType.Semicolon))
            {
                // The generator ends every statement with one; SQL that EF Core composes as a subquery breaks on it.
                script = RemoveSemicolons(script);
            }

            string text = NormalizeNewLines(script.Trim(), newLine);
            return new SqlFormatResult(text, CountComments(text) < CountComments(sql));
        }

        private static string RemoveSemicolons(string script)
        {
            StringBuilder sb = new System.Text.StringBuilder(script.Length);
            foreach (TSqlParserToken token in SqlParser.Tokenize(script))
            {
                if (token.TokenType != TSqlTokenType.Semicolon && token.TokenType != TSqlTokenType.EndOfFile)
                {
                    sb.Append(token.Text);
                }
            }

            return sb.ToString();
        }

        private static int CountComments(string sql) =>
            SqlParser.Tokenize(sql).Count(t => t.TokenType is TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment);

        /// <summary>The text with every line break written as <paramref name="newLine"/>.</summary>
        public static string NormalizeNewLines(string text, string newLine)
        {
            // Not trimming line ends: a line can end inside a multi-line SQL string literal.
            string normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
            return newLine == "\n" ? normalized : normalized.Replace("\n", newLine);
        }
    }
}
