using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using SqlLense.Schema;
using SqlLense.SchemaReader;
using SqlLense.Sql;
using Xunit;

namespace SqlLense.Core.Tests;

public class SchemaReaderTests
{
    public static IEnumerable<object[]> CatalogQueries() => new[]
    {
        new object[] { SqlServerSchemaReader.DatabaseInfoQuery },
        new object[] { SqlServerSchemaReader.ObjectsQuery },
        new object[] { SqlServerSchemaReader.ParametersQuery },
    };

    [Theory]
    [MemberData(nameof(CatalogQueries))]
    public void CatalogQueries_AreValidSql_AndSystemViewsAreNotFlagged(string sql) =>
        Assert.Empty(SqlEngine.Analyze(sql, TestSchema.Shop).Diagnostics);

    [Theory]
    [InlineData("nvarchar", 200, 0, 0, "nvarchar(100)")]
    [InlineData("nvarchar", -1, 0, 0, "nvarchar(max)")]
    [InlineData("varchar", 50, 0, 0, "varchar(50)")]
    [InlineData("decimal", 9, 18, 2, "decimal(18,2)")]
    [InlineData("datetime2", 8, 27, 7, "datetime2")]
    [InlineData("datetime2", 6, 23, 3, "datetime2(3)")]
    [InlineData("int", 4, 10, 0, "int")]
    public void FormatType(string type, int maxLength, int precision, int scale, string expected) =>
        Assert.Equal(expected, SqlServerSchemaReader.FormatType(type, maxLength, precision, scale));

    [Theory]
    [InlineData("U", SchemaObjectKind.Table)]
    [InlineData("V", SchemaObjectKind.View)]
    [InlineData("PC", SchemaObjectKind.Procedure)]
    [InlineData("IF", SchemaObjectKind.TableFunction)]
    [InlineData("FN", SchemaObjectKind.ScalarFunction)]
    [InlineData("AF", SchemaObjectKind.ScalarFunction)]
    [InlineData("SN", SchemaObjectKind.Synonym)]
    public void MapKind(string code, SchemaObjectKind expected)
    {
        Assert.Equal(expected, SqlServerSchemaReader.MapKind(code));
        Assert.Contains($"'{code}'", SqlServerSchemaReader.ObjectsQuery);
    }

    [Fact]
    public async Task ReadAsync_DatesTheSnapshot_AfterTheLastQuery()
    {
        using FakeConnection connection = new();
        DateTime now = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        List<int> queriesRunAtClockRead = new();

        DatabaseSchema schema = await SqlServerSchemaReader.ReadAsync(
            connection,
            () =>
            {
                queriesRunAtClockRead.Add(connection.QueriesRun);
                return now;
            },
            CancellationToken.None);

        Assert.Equal(new[] { 3 }, queriesRunAtClockRead);
        Assert.Contains("\"generatedUtc\": \"2026-01-02T03:04:05.0000000Z\"", SchemaSnapshotSerializer.Serialize(schema));
    }

    [Fact]
    public async Task ReadAsync_UsesTheSystemClock_InUtc()
    {
        using FakeConnection connection = new();
        DateTime before = DateTime.UtcNow;

        DatabaseSchema schema = await SqlServerSchemaReader.ReadAsync(connection);

        DateTime generated = Assert.NotNull(schema.GeneratedUtc);
        Assert.Equal(DateTimeKind.Utc, generated.Kind);
        Assert.InRange(generated, before, DateTime.UtcNow);
    }

    /// <summary>An open connection to an empty database: every query returns no rows.</summary>
    private sealed class FakeConnection : DbConnection
    {
        public int QueriesRun { get; set; }

        [AllowNull]
        public override string ConnectionString { get; set; } = "";
        public override string Database => "Shop";
        public override string DataSource => "";
        public override string ServerVersion => "";
        public override ConnectionState State => ConnectionState.Open;

        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
        public override void Close() { }
        public override void Open() => throw new NotSupportedException();
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => new FakeCommand(this);
    }

    private sealed class FakeCommand(FakeConnection connection) : DbCommand
    {
        [AllowNull]
        public override string CommandText { get; set; } = "";
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; } = connection;
        protected override DbParameterCollection DbParameterCollection => throw new NotSupportedException();
        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel() { }
        public override int ExecuteNonQuery() => throw new NotSupportedException();
        public override object? ExecuteScalar() => throw new NotSupportedException();
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => throw new NotSupportedException();

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        {
            connection.QueriesRun++;
            return new DataTable().CreateDataReader();
        }
    }
}
