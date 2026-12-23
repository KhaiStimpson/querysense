using SqlLense.Schema;
using SqlLense.Sql;
using Xunit;

namespace SqlLense.Core.Tests;

public class CompletionAndClassificationTests
{
    private static SqlCompletionResult Complete(string markup)
    {
        int offset = markup.IndexOf('|');
        string sql = markup.Remove(offset, 1);
        return SqlCompletionEngine.GetCompletions(sql, offset, TestSchema.Shop)!;
    }

    private static string[] Labels(SqlCompletionResult result) => result.Items.Select(i => i.DisplayText).ToArray();

    [Fact]
    public void AfterFrom_OffersTables()
    {
        string[] labels = Labels(Complete("SELECT * FROM Cu|"));
        Assert.Contains("Customers", labels);
        Assert.Contains("ActiveCustomers", labels);
        Assert.Contains("sales.Regions", labels);
        Assert.DoesNotContain("GetCustomer", labels);
    }

    [Theory]
    [InlineData("SELECT * FROM Customers c JOIN |")]
    [InlineData("SELECT * FROM Customers c, |")]
    public void AfterJoinOrComma_OffersTables(string markup) =>
        Assert.Contains("Orders", Labels(Complete(markup)));

    [Fact]
    public void AfterAliasDot_OffersThatTablesColumns()
    {
        SqlCompletionResult result = Complete("SELECT o.| FROM Customers c JOIN Orders o ON 1 = 1");
        string[] labels = Labels(result);
        Assert.Contains("Total", labels);
        Assert.DoesNotContain("Email", labels);
    }

    [Fact]
    public void AfterSchemaDot_OffersObjectsInSchema() =>
        Assert.Equal(new[] { "Regions" }, Labels(Complete("SELECT * FROM sales.|")));

    [Fact]
    public void InSelectList_OffersColumnsOfReferencedTables()
    {
        SqlCompletionResult result = Complete("SELECT Na| FROM Customers");
        Assert.Contains("Name", Labels(result));
        Assert.Equal("SELECT ".Length, result.ReplaceStart);
        Assert.Equal(2, result.ReplaceLength);
    }

    [Fact]
    public void AfterExec_OffersProcedures() =>
        Assert.Contains("GetCustomer", Labels(Complete("EXEC |")));

    [Theory]
    [InlineData("EXEC dbo.|")]
    [InlineData("EXEC [dbo].|")]
    public void AfterExecSchemaDot_OffersOnlyProcedures(string markup) =>
        Assert.Equal(new[] { "GetCustomer" }, Labels(Complete(markup)));

    [Theory]
    [InlineData("SELECT * FROM [Cu|]", "[Cu]")]
    [InlineData("SELECT * FROM [Cu|", "[Cu")]
    [InlineData("SELECT * FROM Cu|]", "Cu")]
    public void BracketedName_IsReplacedWhole(string markup, string replaced)
    {
        SqlCompletionResult result = Complete(markup);
        Assert.Equal(replaced, markup.Replace("|", "").Substring(result.ReplaceStart, result.ReplaceLength));
    }

    [Theory]
    [InlineData("Order Details", "[Order Details]")]
    [InlineData("Order", "[Order]")]
    [InlineData("user", "[user]")]
    [InlineData("Orders", "Orders")]
    [InlineData("Status", "Status")]
    public void InsertedName_IsBracketedWhenItMustBe(string name, string inserted)
    {
        DatabaseSchema schema = new DatabaseSchema("Shop", new[] { new SchemaObject("dbo", name, SchemaObjectKind.Table) });
        IReadOnlyList<SqlCompletionItem> items = SqlCompletionEngine.GetCompletions("SELECT * FROM ", 14, schema)!.Items;
        Assert.Equal(inserted, items.Single(i => i.DisplayText == name).InsertText);
    }

    [Fact]
    public void InsideSqlStringLiteral_OffersNothing() =>
        Assert.Null(SqlCompletionEngine.GetCompletions("SELECT * FROM Customers WHERE Name = 'ab'", 40, TestSchema.Shop));

    [Fact]
    public void FindSymbol_FallsBackToTokensForInvalidSql()
    {
        const string sql = "SELECT c.Email FROM Customers c WHERE";
        SqlSymbol? symbol = SqlCompletionEngine.FindSymbol(sql, sql.IndexOf("Email", StringComparison.Ordinal), TestSchema.Shop);
        Assert.Equal("Email", symbol!.Column!.Name);
    }

    [Fact]
    public void Classifier_ClassifiesTokens()
    {
        const string sql = "SELECT COUNT(*), Name FROM Customers WHERE Id = @id AND Name = N'x' -- note";
        IReadOnlyList<SqlClassifiedSpan> spans = SqlClassifier.Classify(sql);
        string ClassOf(string text) => spans.Single(s => sql.Substring(s.Start, s.Length) == text).Class.ToString();

        Assert.Equal("Keyword", ClassOf("SELECT"));
        Assert.Equal("Function", ClassOf("COUNT"));
        Assert.Equal("Identifier", ClassOf("Customers"));
        Assert.Equal("Variable", ClassOf("@id"));
        Assert.Equal("String", ClassOf("N'x'"));
        Assert.Equal("Comment", ClassOf("-- note"));
    }
}
