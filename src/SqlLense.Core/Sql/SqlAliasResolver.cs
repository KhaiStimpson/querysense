using System;
using System.Collections.Generic;
using System.Linq;

namespace SqlLense.Sql
{
    /// <summary>
    /// Finds aliases in a query and every place they are used, so each alias can be drawn in its own
    /// color. Valid SQL is resolved from the parse tree with proper scoping; while the user is typing
    /// (ScriptDom returns no tree for invalid SQL) a token scan keeps table aliases and CTEs colored.
    /// </summary>
    public static partial class SqlAliasResolver
    {
        private static readonly BoundedCache<string, Resolution> s_cache =
            new BoundedCache<string, Resolution>(2048, StringComparer.Ordinal);

        /// <summary>
        /// Alias spans sorted by start, without overlaps. Colors are numbered in order of declaration,
        /// counting only aliases that have at least one span selected by <paramref name="parts"/>.
        /// </summary>
        public static IReadOnlyList<SqlAliasSpan> Classify(string sql, SqlAliasParts parts)
        {
            if ((parts & (SqlAliasParts.Declarations | SqlAliasParts.References | SqlAliasParts.AliasedObjects)) == 0)
            {
                return Array.Empty<SqlAliasSpan>();
            }

            Resolution resolution = s_cache.GetOrAdd(sql, static text => Resolve(text));
            if (resolution.Spans.Count == 0)
            {
                return Array.Empty<SqlAliasSpan>();
            }

            List<RawSpan> included = new List<RawSpan>(resolution.Spans.Count);
            bool[] visible = new bool[resolution.Symbols.Count];
            foreach (RawSpan span in resolution.Spans)
            {
                if (IsIncluded(span, resolution.Symbols[span.Symbol].Kind, parts))
                {
                    included.Add(span);
                    visible[span.Symbol] = true;
                }
            }

            // Number the aliases that are still visible in declaration order.
            int[] colorOf = new int[resolution.Symbols.Count];
            int next = 0;
            foreach ((int Offset, int Id) symbol in resolution.Symbols.Select((s, i) => (s.Offset, Id: i)).OrderBy(s => s.Offset).ThenBy(s => s.Id))
            {
                colorOf[symbol.Id] = visible[symbol.Id] ? next++ : -1;
            }

            // Where spans coincide (a CTE referenced with an alias: the name is both a CTE reference and the
            // aliased object) the alias's own declaration or reference wins over the aliased-object tint.
            included.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : Priority(a.Role).CompareTo(Priority(b.Role)));
            List<SqlAliasSpan> result = new List<SqlAliasSpan>(included.Count);
            int end = -1;
            foreach (RawSpan span in included)
            {
                if (span.Start < end)
                {
                    continue;
                }

                Symbol symbol = resolution.Symbols[span.Symbol];
                result.Add(new SqlAliasSpan(span.Start, span.Length, colorOf[span.Symbol], symbol.Kind, span.Role));
                end = span.Start + span.Length;
            }

            return result;
        }

        private static bool IsIncluded(RawSpan span, SqlAliasKind kind, SqlAliasParts parts)
        {
            if (kind != SqlAliasKind.Table && (parts & SqlAliasParts.ColumnAndCteAliases) == 0)
            {
                return false;
            }

            SqlAliasParts role = span.Role switch
            {
                SqlAliasRole.Declaration => SqlAliasParts.Declarations,
                SqlAliasRole.Reference => SqlAliasParts.References,
                _ => SqlAliasParts.AliasedObjects,
            };
            return (parts & role) != 0;
        }

        private static int Priority(SqlAliasRole role) => role == SqlAliasRole.AliasedObject ? 1 : 0;

        internal static Resolution Resolve(string sql)
        {
            SqlParseResult parsed = SqlParser.Parse(sql);
            if (!parsed.HasErrors && parsed.Fragment != null)
            {
                TreeCollector collector = new TreeCollector();
                parsed.Fragment.Accept(collector);
                return collector.Result;
            }

            return TokenCollector.Collect(parsed.Tokens);
        }

        internal readonly struct Symbol
        {
            public Symbol(SqlAliasKind kind, int offset)
            {
                Kind = kind;
                Offset = offset;
            }

            public SqlAliasKind Kind { get; }

            /// <summary>Start of the first declaration; orders the colors.</summary>
            public int Offset { get; }
        }

        internal readonly struct RawSpan
        {
            public RawSpan(int start, int length, int symbol, SqlAliasRole role)
            {
                Start = start;
                Length = length;
                Symbol = symbol;
                Role = role;
            }

            public int Start { get; }

            public int Length { get; }

            public int Symbol { get; }

            public SqlAliasRole Role { get; }
        }

        internal sealed class Resolution
        {
            public List<Symbol> Symbols { get; } = new List<Symbol>();

            public List<RawSpan> Spans { get; } = new List<RawSpan>();

            public int Declare(SqlAliasKind kind, int start, int length)
            {
                Symbols.Add(new Symbol(kind, start));
                int id = Symbols.Count - 1;
                Add(start, length, id, SqlAliasRole.Declaration);
                return id;
            }

            public void Add(int start, int length, int symbol, SqlAliasRole role)
            {
                if (start >= 0 && length > 0)
                {
                    Spans.Add(new RawSpan(start, length, symbol, role));
                }
            }
        }
    }
}
