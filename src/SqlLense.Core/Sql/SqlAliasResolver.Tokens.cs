using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlLense.Sql
{
    public static partial class SqlAliasResolver
    {
        /// <summary>
        /// Best-effort resolution for SQL that does not parse yet. Recognises table aliases, CTE names and
        /// select-list <c>AS</c> aliases; aliases with the same name share one color.
        /// </summary>
        private static class TokenCollector
        {
            private static readonly HashSet<string> s_tableContext = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "FROM", "JOIN", "UPDATE", "INTO", "USING", "APPLY", "DELETE",
            };

            private static readonly HashSet<string> s_clauseEnd = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "WHERE", "GROUP", "ORDER", "HAVING", "UNION", "EXCEPT", "INTERSECT", "SELECT", "SET", "VALUES",
                "OPTION", "FOR", "WINDOW", "OUTPUT", "WHEN",
            };

            public static Resolution Collect(IList<TSqlParserToken> tokens)
            {
                Resolution result = new Resolution();
                List<TSqlParserToken> t = tokens.Where(x => x.IsSignificant()).ToList();

                Dictionary<string, int> tables = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                Dictionary<string, int> ctes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                Dictionary<string, int> columns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                List<TSqlParserToken> bareNames = new List<TSqlParserToken>();
                HashSet<int> inSelectList = new HashSet<int>();
                int depth = 0;
                int fromDepth = -1;

                int Declare(Dictionary<string, int> names, SqlAliasKind kind, TSqlParserToken token)
                {
                    string name = Unquote(token.Text);
                    if (names.TryGetValue(name, out int symbol))
                    {
                        result.Add(token.Offset, token.Text.Length, symbol, SqlAliasRole.Declaration);
                    }
                    else
                    {
                        names[name] = symbol = result.Declare(kind, token.Offset, token.Text.Length);
                    }

                    return symbol;
                }

                for (int i = 0; i < t.Count; i++)
                {
                    TSqlParserToken token = t[i];
                    string text = token.Text ?? string.Empty;
                    switch (token.TokenType)
                    {
                        case TSqlTokenType.LeftParenthesis:
                            depth++;
                            continue;
                        case TSqlTokenType.RightParenthesis:
                            inSelectList.Remove(depth);
                            depth--;
                            if (fromDepth > depth)
                            {
                                fromDepth = -1;
                            }

                            continue;
                    }

                    if (text.Equals("SELECT", StringComparison.OrdinalIgnoreCase))
                    {
                        inSelectList.Add(depth);
                    }
                    else if (text.Equals("FROM", StringComparison.OrdinalIgnoreCase))
                    {
                        inSelectList.Remove(depth);
                        fromDepth = depth;
                    }
                    else if (fromDepth == depth && s_clauseEnd.Contains(text))
                    {
                        fromDepth = -1;
                    }

                    // WITH name [(columns)] AS ( ... ), name AS ( ... )
                    if (IsName(t, i) && i > 0 && (t[i - 1].TokenType == TSqlTokenType.With || (t[i - 1].TokenType == TSqlTokenType.Comma && fromDepth != depth)))
                    {
                        int j = i + 1;
                        int columnList = j < t.Count && t[j].TokenType == TSqlTokenType.LeftParenthesis ? j : -1;
                        if (columnList >= 0)
                        {
                            j = MatchingParenthesis(t, j) + 1;
                        }

                        if (j + 1 < t.Count && t[j].TokenType == TSqlTokenType.As && t[j + 1].TokenType == TSqlTokenType.LeftParenthesis)
                        {
                            Declare(ctes, SqlAliasKind.Cte, token);
                            for (int k = columnList + 1; columnList >= 0 && k < j - 1; k++)
                            {
                                if (IsName(t, k))
                                {
                                    Declare(columns, SqlAliasKind.Column, t[k]);
                                }
                            }

                            continue;
                        }
                    }

                    // expression AS alias, in a select list.
                    if (token.TokenType == TSqlTokenType.As && inSelectList.Contains(depth) && i + 1 < t.Count &&
                        (IsName(t, i + 1) || t[i + 1].TokenType is TSqlTokenType.AsciiStringLiteral or TSqlTokenType.UnicodeStringLiteral) &&
                        !(i + 2 < t.Count && t[i + 2].TokenType == TSqlTokenType.LeftParenthesis))
                    {
                        Declare(columns, SqlAliasKind.Column, t[i + 1]);
                        i++;
                        continue;
                    }

                    if (!(s_tableContext.Contains(text) || (token.TokenType == TSqlTokenType.Comma && fromDepth == depth)))
                    {
                        continue;
                    }

                    // FROM (subquery) alias: only the alias is read here; the subquery is scanned as usual.
                    int next = i + 1;
                    if (next < t.Count && t[next].TokenType == TSqlTokenType.LeftParenthesis)
                    {
                        int close = MatchingParenthesis(t, next);
                        if (AliasAt(t, close + 1) is int derivedAlias)
                        {
                            Declare(tables, SqlAliasKind.Table, t[derivedAlias]);
                        }

                        continue;
                    }

                    // [schema.]name [(arguments)] [AS] alias
                    int first = next;
                    int last = -1;
                    while (next < t.Count && (IsName(t, next) || t[next].TokenType == TSqlTokenType.Variable))
                    {
                        last = next;
                        if (next + 2 < t.Count && t[next + 1].TokenType == TSqlTokenType.Dot)
                        {
                            next += 2;
                            continue;
                        }

                        next++;
                        break;
                    }

                    if (last < 0)
                    {
                        continue;
                    }

                    bool isCall = next < t.Count && t[next].TokenType == TSqlTokenType.LeftParenthesis;
                    if (isCall)
                    {
                        next = MatchingParenthesis(t, next) + 1;
                    }

                    if (first == last && !isCall && ctes.TryGetValue(Unquote(t[first].Text), out int cte))
                    {
                        result.Add(t[first].Offset, t[first].Text.Length, cte, SqlAliasRole.Reference);
                    }

                    if (AliasAt(t, next) is int alias)
                    {
                        int symbol = Declare(tables, SqlAliasKind.Table, t[alias]);
                        int start = t[first].Offset;
                        if (!Enumerable.Range(first, last - first + 1).Any(k => SqlEngine.IsPlaceholder(t[k].Text)))
                        {
                            result.Add(start, t[last].Offset + t[last].Text.Length - start, symbol, SqlAliasRole.AliasedObject);
                        }

                        i = alias;
                    }
                    else if (first == last && !isCall)
                    {
                        bareNames.Add(t[first]);
                    }
                }

                // Qualifiers (c.Name) and alias targets (UPDATE c SET ... FROM Customers c).
                for (int i = 0; i < t.Count; i++)
                {
                    bool qualifier = IsName(t, i) && i + 1 < t.Count && t[i + 1].TokenType == TSqlTokenType.Dot &&
                        (i == 0 || t[i - 1].TokenType != TSqlTokenType.Dot);
                    if (qualifier && (tables.TryGetValue(Unquote(t[i].Text), out int symbol) || ctes.TryGetValue(Unquote(t[i].Text), out symbol)))
                    {
                        result.Add(t[i].Offset, t[i].Text.Length, symbol, SqlAliasRole.Reference);
                    }
                }

                foreach (TSqlParserToken name in bareNames)
                {
                    if (tables.TryGetValue(Unquote(name.Text), out int symbol))
                    {
                        result.Add(name.Offset, name.Text.Length, symbol, SqlAliasRole.Reference);
                    }
                }

                return result;
            }

            private static int? AliasAt(List<TSqlParserToken> t, int index)
            {
                bool afterAs = index < t.Count && t[index].TokenType == TSqlTokenType.As;
                if (afterAs)
                {
                    index++;
                }

                return IsName(t, index) && (afterAs || !SqlClassifier.IsSoftKeyword(t[index].Text)) &&
                    !(index + 1 < t.Count && t[index + 1].TokenType is TSqlTokenType.Dot or TSqlTokenType.LeftParenthesis)
                    ? index
                    : null;
            }

            private static bool IsName(List<TSqlParserToken> t, int index) =>
                index >= 0 && index < t.Count &&
                t[index].TokenType is TSqlTokenType.Identifier or TSqlTokenType.QuotedIdentifier &&
                !SqlEngine.IsPlaceholder(t[index].Text);

            private static int MatchingParenthesis(List<TSqlParserToken> t, int open)
            {
                int depth = 0;
                for (int i = open; i < t.Count; i++)
                {
                    if (t[i].TokenType == TSqlTokenType.LeftParenthesis)
                    {
                        depth++;
                    }
                    else if (t[i].TokenType == TSqlTokenType.RightParenthesis && --depth == 0)
                    {
                        return i;
                    }
                }

                return t.Count;
            }

            private static string Unquote(string text) =>
                text.Length >= 2 && (text[0] == '[' || text[0] == '"') ? text.Substring(1, text.Length - 2) : text;
        }
    }
}
