using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlLense.Schema;

namespace SqlLense.Sql
{
    public enum SqlCompletionKind
    {
        Table,
        View,
        Column,
        Procedure,
        Function,
        Schema,
        Alias,
    }

    public sealed class SqlCompletionItem
    {
        public SqlCompletionItem(string displayText, string insertText, SqlCompletionKind kind, string? detail, string sortPrefix)
        {
            DisplayText = displayText;
            InsertText = insertText;
            Kind = kind;
            Detail = detail;
            SortText = sortPrefix + displayText;
        }

        public string DisplayText { get; }

        public string InsertText { get; }

        public SqlCompletionKind Kind { get; }

        public string? Detail { get; }

        public string SortText { get; }

        public override string ToString() => $"{Kind}:{DisplayText}";
    }

    public sealed class SqlCompletionResult
    {
        public SqlCompletionResult(int replaceStart, int replaceLength, IReadOnlyList<SqlCompletionItem> items)
        {
            ReplaceStart = replaceStart;
            ReplaceLength = replaceLength;
            Items = items;
        }

        /// <summary>Start of the partially typed word, as an offset into the SQL text.</summary>
        public int ReplaceStart { get; }

        public int ReplaceLength { get; }

        public IReadOnlyList<SqlCompletionItem> Items { get; }
    }

    /// <summary>
    /// Schema-aware completion for SQL being typed. It is token based rather than AST based because
    /// SQL under the caret is almost never syntactically complete.
    /// </summary>
    public static class SqlCompletionEngine
    {
        private static readonly Regex s_regularIdentifier = new Regex(@"^[A-Za-z_][A-Za-z0-9_@$#]*$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly HashSet<string> s_tableContextKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FROM", "JOIN", "INTO", "UPDATE", "TABLE", "MERGE", "USING", "APPLY",
        };

        private static readonly HashSet<string> s_clauseEndKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "WHERE", "GROUP", "ORDER", "HAVING", "UNION", "EXCEPT", "INTERSECT", "SELECT", "SET", "ON",
            "OPTION", "FOR", "WINDOW", "VALUES", "OUTPUT", "WHEN",
        };

        public static SqlCompletionResult? GetCompletions(string sql, int offset, DatabaseSchema schema)
        {
            if (offset < 0 || offset > sql.Length)
            {
                return null;
            }

            IList<TSqlParserToken> tokens = SqlParser.Tokenize(sql);
            if (IsInsideStringOrComment(tokens, offset))
            {
                return null;
            }

            int wordStart = offset;
            while (wordStart > 0 && IsWordChar(sql[wordStart - 1]))
            {
                wordStart--;
            }

            if (wordStart < sql.Length && sql[wordStart] == '@')
            {
                return null; // variables and parameters
            }

            int replaceStart = wordStart;
            int replaceEnd = offset;
            while (replaceEnd < sql.Length && IsWordChar(sql[replaceEnd]))
            {
                replaceEnd++;
            }

            if (wordStart < replaceEnd && sql[wordStart] == '[' && replaceEnd < sql.Length && sql[replaceEnd] == ']')
            {
                replaceEnd++;
            }

            References references = CollectReferences(tokens, schema);
            List<SqlCompletionItem> items = new List<SqlCompletionItem>();
            string? qualifier = ReadQualifier(sql, wordStart, out int qualifierStart);

            if (qualifier != null)
            {
                AddQualifiedItems(items, qualifier, references, schema, PreviousKeyword(tokens, qualifierStart));
            }
            else
            {
                string? previous = PreviousKeyword(tokens, wordStart);
                if (previous == "EXEC" || previous == "EXECUTE")
                {
                    AddObjects(items, schema, o => o.Kind == SchemaObjectKind.Procedure);
                    AddSchemas(items, schema);
                }
                else if (previous != null && s_tableContextKeywords.Contains(previous))
                {
                    AddObjects(items, schema, o => o.IsRowSource);
                    AddSchemas(items, schema);
                }
                else
                {
                    AddColumns(items, references, schema);
                }
            }

            return new SqlCompletionResult(replaceStart, replaceEnd - replaceStart, items);
        }

        /// <summary>
        /// Finds the schema element under <paramref name="offset"/>. Uses the full semantic analysis when
        /// the SQL parses, and falls back to token-level alias resolution when it does not.
        /// </summary>
        public static SqlSymbol? FindSymbol(string sql, int offset, DatabaseSchema schema)
        {
            SqlSymbol? analyzed = SqlEngine.Analyze(sql, schema).FindSymbolAt(offset);
            if (analyzed != null)
            {
                return analyzed;
            }

            IList<TSqlParserToken> tokens = SqlParser.Parse(sql).Tokens;
            int index = SqlEngine.FindTokenIndex(tokens, offset);
            if (index < 0 || index >= tokens.Count)
            {
                return null;
            }

            TSqlParserToken token = tokens[index];
            if (token.TokenType is not (TSqlTokenType.Identifier or TSqlTokenType.QuotedIdentifier) ||
                offset < token.Offset || offset > token.Offset + token.Text.Length)
            {
                return null;
            }

            string name = Unquote(token.Text);
            References references = CollectReferences(tokens, schema);
            if (index >= 2 && tokens[index - 1].TokenType == TSqlTokenType.Dot)
            {
                string qualifier = Unquote(tokens[index - 2].Text);
                if (references.Aliases.TryGetValue(qualifier, out SchemaObject? aliased) &&
                    aliased.FindColumn(name, schema.Comparer) is { } qualifiedColumn)
                {
                    return new SqlSymbol(SqlSymbolKind.Column, token.Offset, token.Text.Length, aliased, qualifiedColumn);
                }

                if (schema.Find(qualifier, name) is { } qualifiedObject)
                {
                    return new SqlSymbol(KindOf(qualifiedObject), token.Offset, token.Text.Length, qualifiedObject);
                }

                return null;
            }

            if (schema.Find(null, name) is { } obj)
            {
                return new SqlSymbol(KindOf(obj), token.Offset, token.Text.Length, obj);
            }

            foreach (SchemaObject referenced in references.Objects)
            {
                if (referenced.FindColumn(name, schema.Comparer) is { } column)
                {
                    return new SqlSymbol(SqlSymbolKind.Column, token.Offset, token.Text.Length, referenced, column);
                }
            }

            return null;
        }

        private static SqlSymbolKind KindOf(SchemaObject obj) => obj.Kind switch
        {
            SchemaObjectKind.Procedure => SqlSymbolKind.Procedure,
            SchemaObjectKind.ScalarFunction or SchemaObjectKind.TableFunction => SqlSymbolKind.Function,
            _ => SqlSymbolKind.Table,
        };

        private static void AddQualifiedItems(List<SqlCompletionItem> items, string qualifier, References references, DatabaseSchema schema, string? previousKeyword)
        {
            if (references.Aliases.TryGetValue(qualifier, out SchemaObject? aliased))
            {
                AddColumnsOf(items, aliased, includeTable: false);
                return;
            }

            if (schema.HasSchema(qualifier))
            {
                Func<SchemaObject, bool> filter = previousKeyword is "EXEC" or "EXECUTE"
                    ? o => o.Kind == SchemaObjectKind.Procedure
                    : previousKeyword != null && s_tableContextKeywords.Contains(previousKeyword)
                        ? o => o.IsRowSource
                        : o => o.Kind != SchemaObjectKind.Procedure;
                foreach (SchemaObject obj in schema.Objects)
                {
                    if (schema.Comparer.Equals(obj.Schema, qualifier) && filter(obj))
                    {
                        items.Add(ObjectItem(obj, qualify: false));
                    }
                }

                return;
            }

            if (schema.Find(null, qualifier) is { } table)
            {
                AddColumnsOf(items, table, includeTable: false);
            }
        }

        private static void AddColumns(List<SqlCompletionItem> items, References references, DatabaseSchema schema)
        {
            foreach (KeyValuePair<string, SchemaObject> alias in references.Aliases)
            {
                if (!schema.Comparer.Equals(alias.Key, alias.Value.Name))
                {
                    items.Add(new SqlCompletionItem(alias.Key, Quote(alias.Key), SqlCompletionKind.Alias, "alias for " + alias.Value.QualifiedName, "1"));
                }
            }

            bool includeTable = references.Objects.Count > 1;
            foreach (SchemaObject obj in references.Objects)
            {
                AddColumnsOf(items, obj, includeTable);
            }
        }

        private static void AddColumnsOf(List<SqlCompletionItem> items, SchemaObject obj, bool includeTable)
        {
            foreach (SchemaColumn column in obj.Columns)
            {
                string detail = (includeTable ? obj.Name + "." : string.Empty) + column;
                items.Add(new SqlCompletionItem(column.Name, Quote(column.Name), SqlCompletionKind.Column, detail, "0"));
            }
        }

        private static void AddObjects(List<SqlCompletionItem> items, DatabaseSchema schema, Func<SchemaObject, bool> filter)
        {
            foreach (SchemaObject obj in schema.Objects)
            {
                if (filter(obj))
                {
                    bool inDefault = schema.Comparer.Equals(obj.Schema, schema.DefaultSchema) || schema.Comparer.Equals(obj.Schema, "dbo");
                    items.Add(ObjectItem(obj, qualify: !inDefault));
                }
            }
        }

        private static void AddSchemas(List<SqlCompletionItem> items, DatabaseSchema schema)
        {
            foreach (string name in schema.SchemaNames)
            {
                items.Add(new SqlCompletionItem(name, Quote(name), SqlCompletionKind.Schema, "schema", "2"));
            }
        }

        private static SqlCompletionItem ObjectItem(SchemaObject obj, bool qualify)
        {
            SqlCompletionKind kind = obj.Kind switch
            {
                SchemaObjectKind.View => SqlCompletionKind.View,
                SchemaObjectKind.Procedure => SqlCompletionKind.Procedure,
                SchemaObjectKind.ScalarFunction or SchemaObjectKind.TableFunction => SqlCompletionKind.Function,
                _ => SqlCompletionKind.Table,
            };

            string display = qualify ? obj.Schema + "." + obj.Name : obj.Name;
            string insert = qualify ? Quote(obj.Schema) + "." + Quote(obj.Name) : Quote(obj.Name);
            string detail = obj.Kind.ToString().ToLowerInvariant() + " " + obj.QualifiedName +
                (obj.Columns.Count > 0 ? $" ({obj.Columns.Count} columns)" : string.Empty);
            return new SqlCompletionItem(display, insert, kind, detail, qualify ? "1" : "0");
        }

        /// <summary>The name as it must be written in SQL: in brackets when it is a keyword or not a regular identifier.</summary>
        public static string Quote(string name) => s_regularIdentifier.IsMatch(name) && !SqlParser.IsReservedWord(name) ? name : "[" + name.Replace("]", "]]") + "]";

        private static string Unquote(string text)
        {
            if (text.Length >= 2 && ((text[0] == '[' && text[text.Length - 1] == ']') || (text[0] == '"' && text[text.Length - 1] == '"')))
            {
                return text.Substring(1, text.Length - 2).Replace("]]", "]");
            }

            return text;
        }

        private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '#' || c == '@' || c == '$' || c == '[';

        /// <summary>Reads the identifier before a '.' that immediately precedes <paramref name="wordStart"/>.</summary>
        private static string? ReadQualifier(string sql, int wordStart, out int start)
        {
            start = wordStart;
            if (wordStart == 0 || sql[wordStart - 1] != '.')
            {
                return null;
            }

            int end = wordStart - 1;
            start = end;
            if (start > 0 && sql[start - 1] == ']')
            {
                int open = sql.LastIndexOf('[', start - 1);
                if (open < 0)
                {
                    return null;
                }

                start = open;
                return sql.Substring(open + 1, end - 2 - open);
            }

            while (start > 0 && (char.IsLetterOrDigit(sql[start - 1]) || sql[start - 1] == '_' || sql[start - 1] == '#'))
            {
                start--;
            }

            return start == end ? null : sql.Substring(start, end - start);
        }

        private static string? PreviousKeyword(IList<TSqlParserToken> tokens, int qualifierStart)
        {
            for (int i = tokens.Count - 1; i >= 0; i--)
            {
                TSqlParserToken token = tokens[i];
                if (token.Offset >= qualifierStart || !token.IsSignificant())
                {
                    continue;
                }

                if (token.TokenType == TSqlTokenType.Comma)
                {
                    // "FROM a, |" still completes tables.
                    return InFromList(tokens, i) ? "FROM" : ",";
                }

                return token.Text?.ToUpperInvariant();
            }

            return null;
        }

        private static bool InFromList(IList<TSqlParserToken> tokens, int commaIndex)
        {
            for (int i = commaIndex - 1; i >= 0; i--)
            {
                string text = tokens[i].Text;
                if (tokens[i].TokenType is TSqlTokenType.WhiteSpace || text == null)
                {
                    continue;
                }

                if (text.Equals("FROM", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (s_clauseEndKeywords.Contains(text) || text.Equals("JOIN", StringComparison.OrdinalIgnoreCase) || tokens[i].TokenType == TSqlTokenType.LeftParenthesis)
                {
                    return false;
                }
            }

            return false;
        }

        private static bool IsInsideStringOrComment(IList<TSqlParserToken> tokens, int offset)
        {
            foreach (TSqlParserToken token in tokens)
            {
                if (token.TokenType is TSqlTokenType.AsciiStringLiteral or TSqlTokenType.UnicodeStringLiteral
                    or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment)
                {
                    int end = token.Offset + (token.Text?.Length ?? 0);
                    if (offset > token.Offset && offset < end)
                    {
                        return true;
                    }

                    if (token.TokenType == TSqlTokenType.SingleLineComment && offset == end && !token.Text!.EndsWith("\n", StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private sealed class References
        {
            public References(StringComparer comparer) => Aliases = new Dictionary<string, SchemaObject>(comparer);

            public Dictionary<string, SchemaObject> Aliases { get; }

            public List<SchemaObject> Objects { get; } = new List<SchemaObject>();
        }

        /// <summary>Finds "&lt;keyword&gt; [schema.]name [AS] alias" table references in a token stream.</summary>
        private static References CollectReferences(IList<TSqlParserToken> tokens, DatabaseSchema schema)
        {
            References result = new References(schema.Comparer);
            List<TSqlParserToken> significant = tokens.Where(t => t.IsSignificant()).ToList();
            bool inFrom = false;

            for (int i = 0; i < significant.Count; i++)
            {
                string text = significant[i].Text ?? string.Empty;
                bool isComma = significant[i].TokenType == TSqlTokenType.Comma;
                if (text.Equals("FROM", StringComparison.OrdinalIgnoreCase))
                {
                    inFrom = true;
                }
                else if (s_clauseEndKeywords.Contains(text))
                {
                    inFrom = false;
                }

                if (!(s_tableContextKeywords.Contains(text) || (isComma && inFrom)))
                {
                    continue;
                }

                // Read a dotted name.
                int j = i + 1;
                List<string> parts = new List<string>();
                while (j < significant.Count && significant[j].TokenType is TSqlTokenType.Identifier or TSqlTokenType.QuotedIdentifier)
                {
                    parts.Add(Unquote(significant[j].Text));
                    if (j + 1 < significant.Count && significant[j + 1].TokenType == TSqlTokenType.Dot)
                    {
                        j += 2;
                        continue;
                    }

                    j++;
                    break;
                }

                if (parts.Count == 0)
                {
                    continue;
                }

                SchemaObject? obj = schema.Find(parts.Count >= 2 ? parts[parts.Count - 2] : null, parts[parts.Count - 1]);
                if (obj == null)
                {
                    continue;
                }

                if (!result.Objects.Contains(obj))
                {
                    result.Objects.Add(obj);
                }

                result.Aliases[obj.Name] = obj;
                if (j < significant.Count && significant[j].TokenType == TSqlTokenType.As)
                {
                    j++;
                }

                if (j < significant.Count && significant[j].TokenType is TSqlTokenType.Identifier or TSqlTokenType.QuotedIdentifier &&
                    !significant[j].IsKeyword())
                {
                    result.Aliases[Unquote(significant[j].Text)] = obj;
                }
            }

            return result;
        }
    }
}
