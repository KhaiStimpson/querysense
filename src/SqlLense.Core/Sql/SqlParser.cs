using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlLense.Sql
{
    public sealed class SqlParseResult
    {
        private IList<TSqlParserToken>? _tokens;

        internal SqlParseResult(string text, TSqlFragment? fragment, IList<ParseError> errors, bool hasListParameters = false)
        {
            HasListParameters = hasListParameters;
            Text = text;
            Fragment = fragment;
            Errors = errors;
            _tokens = hasListParameters ? null : fragment?.ScriptTokenStream;
        }

        public string Text { get; }

        public TSqlFragment? Fragment { get; }

        public IList<ParseError> Errors { get; }

        public bool HasErrors => Errors.Count > 0;

        /// <summary>
        /// Uses Dapper's <c>IN @ids</c>. The tree reads it as <c>IN (@ids)</c>, so SQL must not be generated from it.
        /// </summary>
        public bool HasListParameters { get; }

        /// <summary>The lexical tokens. Available even when parsing failed.</summary>
        public IList<TSqlParserToken> Tokens
        {
            get
            {
                IList<TSqlParserToken>? tokens = _tokens;
                if (tokens == null)
                {
                    tokens = SqlParser.Tokenize(Text);
                    Interlocked.CompareExchange(ref _tokens, tokens, null);
                    tokens = _tokens!;
                }

                return tokens;
            }
        }
    }

    /// <summary>
    /// Thread-safe front end over ScriptDom with a bounded, process-wide parse cache keyed by SQL text.
    /// Re-analysing an unchanged string (the common case when the user edits elsewhere) costs a single
    /// dictionary lookup.
    /// </summary>
    public static class SqlParser
    {
        [ThreadStatic]
        private static TSqlParser? t_parser;

        private static readonly BoundedCache<string, SqlParseResult> s_cache =
            new BoundedCache<string, SqlParseResult>(4096, StringComparer.Ordinal);

        private static TSqlParser Parser => t_parser ??= new TSql170Parser(initialQuotedIdentifiers: true);

        public static SqlParseResult Parse(string sql) => s_cache.GetOrAdd(sql, static text => ParseUncached(text));

        public static SqlParseResult ParseUncached(string sql)
        {
            using StringReader reader = new StringReader(sql);
            TSqlFragment fragment = Parser.Parse(reader, out IList<ParseError>? errors);
            if (errors is { Count: > 0 } && WithParenthesizedLists(sql) is { } tokens)
            {
                fragment = Parser.Parse(tokens, out errors);
                return new SqlParseResult(sql, fragment, errors ?? Array.Empty<ParseError>(), hasListParameters: true);
            }

            return new SqlParseResult(sql, fragment, errors ?? Array.Empty<ParseError>());
        }

        /// <summary>
        /// The tokens with parentheses around each <c>IN @list</c>, or null when there is none. Dapper expands
        /// the list before SQL Server sees it. The added tokens are empty, so all offsets stay those of the text.
        /// </summary>
        private static IList<TSqlParserToken>? WithParenthesizedLists(string sql)
        {
            using StringReader reader = new StringReader(sql);
            IList<TSqlParserToken> tokens = Parser.GetTokenStream(reader, out IList<ParseError>? errors);
            if (tokens == null || errors is { Count: > 0 })
            {
                return null;
            }

            List<TSqlParserToken> result = new List<TSqlParserToken>(tokens.Count + 2);
            bool afterIn = false;
            bool found = false;
            foreach (TSqlParserToken token in tokens)
            {
                if (token.TokenType is TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment)
                {
                    result.Add(token);
                    continue;
                }

                if (afterIn && token.TokenType == TSqlTokenType.Variable)
                {
                    found = true;
                    result.Add(new TSqlParserToken(TSqlTokenType.LeftParenthesis, token.Offset, string.Empty, token.Line, token.Column));
                    result.Add(token);
                    result.Add(new TSqlParserToken(TSqlTokenType.RightParenthesis, token.Offset + token.Text.Length, string.Empty, token.Line, token.Column + token.Text.Length));
                }
                else
                {
                    result.Add(token);
                }

                afterIn = token.TokenType == TSqlTokenType.In;
            }

            return found ? result : null;
        }

        public static IList<TSqlParserToken> Tokenize(string sql)
        {
            using StringReader reader = new StringReader(sql);
            return Parser.GetTokenStream(reader, out _) ?? Array.Empty<TSqlParserToken>();
        }

        /// <summary>False for whitespace, comments and the end of the file.</summary>
        internal static bool IsSignificant(this TSqlParserToken token) =>
            token.TokenType is not (TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment
                or TSqlTokenType.MultilineComment or TSqlTokenType.EndOfFile);

        /// <summary>True for T-SQL reserved words, which are only valid as names in brackets.</summary>
        public static bool IsReservedWord(string name) => s_reservedWords.Value.Contains(name);

        // ScriptDom has no list of its keywords, but each has a token type: Order, CurrentDate (CURRENT_DATE), ...
        private static readonly Lazy<HashSet<string>> s_reservedWords = new Lazy<HashSet<string>>(() => new HashSet<string>(
            Enum.GetNames(typeof(TSqlTokenType))
                .SelectMany(name => new[] { name, Regex.Replace(name, "(?<=[a-z])(?=[A-Z])", "_") })
                .Where(word => Tokenize(word) is { Count: > 0 } tokens && tokens[0].Text == word && tokens[0].IsKeyword()),
            StringComparer.OrdinalIgnoreCase));
    }
}
