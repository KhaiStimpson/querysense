using SqlLense.Sql;
using Xunit;

namespace SqlLense.Core.Tests;

public class SqlFormatterTests
{
    private static readonly SqlFormatOptions Defaults = new();

    [Fact]
    public void Format_LaysOutClausesOnNewLines()
    {
        SqlFormatResult? result = SqlFormatter.Format("select c.Name, o.Total from Customers c join Orders o on o.CustomerId = c.Id where c.Id = @id and o.Total > 5", Defaults, "\n");

        Assert.NotNull(result);
        Assert.False(result!.RemovedComments);
        Assert.Equal(
            "SELECT c.Name,\n" +
            "       o.Total\n" +
            "FROM Customers AS c\n" +
            "     INNER JOIN Orders AS o ON o.CustomerId = c.Id\n" +
            "WHERE c.Id = @id\n" +
            "      AND o.Total > 5",
            result.Text);
    }

    [Fact]
    public void Format_ReturnsNullForInvalidSql() => Assert.Null(SqlFormatter.Format("SELECT * FROM", Defaults));

    [Fact]
    public void Format_KeepsComments()
    {
        SqlFormatResult? result = SqlFormatter.Format("-- customers\nSELECT Id, /* name */ Name FROM Customers", Defaults, "\n");

        Assert.NotNull(result);
        Assert.False(result!.RemovedComments);
        Assert.Contains("-- customers", result.Text);
        Assert.Contains("/* name */", result.Text);
    }

    [Fact]
    public void Format_UppercasesBuiltInFunctions() =>
        Assert.Contains("GETDATE()", SqlFormatter.Format("select getdate()", Defaults)!.Text);

    [Fact]
    public void Format_LeadingCommasAndIndentedBodies()
    {
        SqlFormatOptions options = new SqlFormatOptions { LeadingCommas = true, IndentClauseBodies = true };
        SqlFormatResult? result = SqlFormatter.Format("select Id, Name from Customers", options, "\n");

        Assert.Equal("SELECT\n    Id\n  , Name\nFROM\n    Customers", result!.Text);
    }

    [Fact]
    public void Format_KeepsSemicolonsOnlyWhenTheInputHasThem()
    {
        Assert.Equal("SELECT 1;\n\nSELECT 2;", SqlFormatter.Format("select 1; select 2", Defaults, "\n")!.Text);
        Assert.Equal("SELECT 1\n\nSELECT 2", SqlFormatter.Format("select 1 select 2", Defaults, "\n")!.Text);
    }

    [Fact]
    public void Format_HonoursKeywordCase()
    {
        SqlFormatResult? result = SqlFormatter.Format("SELECT Id FROM Customers", new SqlFormatOptions { KeywordCase = SqlKeywordCase.Lower }, "\n");

        Assert.StartsWith("select", result!.Text);
    }

    [Fact]
    public void Format_KeepsPlaceholdersAndStringLiterals()
    {
        string sql = "SELECT Id FROM Customers WHERE Name LIKE '%__querysense_p1%' AND Id = @__querysense_p0 AND [__querysense_p2] = 1";
        SqlFormatResult result = SqlFormatter.Format(sql, Defaults, "\n")!;

        Assert.Contains("'%__querysense_p1%'", result.Text);
        Assert.Contains("@__querysense_p0", result.Text);
        Assert.Contains("__querysense_p2", result.Text);
    }
}
