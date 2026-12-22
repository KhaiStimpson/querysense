using System;

namespace SqlLense.Sql
{
    public enum SqlAliasKind
    {
        /// <summary>A table, view, derived table or function alias: <c>FROM Customers c</c>.</summary>
        Table,

        /// <summary>A column alias: <c>SUM(Total) AS Revenue</c>, or a derived table / CTE column list.</summary>
        Column,

        /// <summary>A common table expression name: <c>WITH Recent AS (...)</c>.</summary>
        Cte,
    }

    public enum SqlAliasRole
    {
        /// <summary>Where the alias is introduced.</summary>
        Declaration,

        /// <summary>A use of the alias: <c>c.Name</c>, <c>ORDER BY Revenue</c>, <c>FROM Recent</c>.</summary>
        Reference,

        /// <summary>The table or view name an alias stands for: <c>Customers</c> in <c>FROM Customers c</c>.</summary>
        AliasedObject,
    }

    /// <summary>Which alias spans to color. Each flag is a user setting.</summary>
    [Flags]
    public enum SqlAliasParts
    {
        None = 0,
        Declarations = 1,
        References = 2,
        AliasedObjects = 4,
        ColumnAndCteAliases = 8,
        All = Declarations | References | AliasedObjects | ColumnAndCteAliases,
    }

    public readonly struct SqlAliasSpan
    {
        public SqlAliasSpan(int start, int length, int colorIndex, SqlAliasKind kind, SqlAliasRole role)
        {
            Start = start;
            Length = length;
            ColorIndex = colorIndex;
            Kind = kind;
            Role = role;
        }

        public int Start { get; }

        public int Length { get; }

        /// <summary>0 for the first alias in the query, 1 for the second... Every alias gets its own index.</summary>
        public int ColorIndex { get; }

        public SqlAliasKind Kind { get; }

        public SqlAliasRole Role { get; }

        public override string ToString() => $"{Kind}.{Role}#{ColorIndex}@{Start}+{Length}";
    }
}
