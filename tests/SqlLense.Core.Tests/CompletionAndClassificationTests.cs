using SqlLense.Schema;
using SqlLense.Sql;
using Xunit;

namespace SqlLense.Core.Tests;

public class CompletionAndClassificationTests
{
    private static SqlCompletionResult Complete(string markup)
    {
        var offset = markup.IndexOf('|');
        var sql = markup.Remove(offset, 1);
        return SqlCompletionEngine.GetCompletions(sql, offset, TestSchema.Shop)!;
    }

    private static string[] Labels(SqlCompletionResult result) => result.Items.Select(i => i.DisplayText).ToArray();

    [Fact]
    public void AfterFrom_OffersTables()
    {
        var labels = Labels(Complete("SELECT * FROM Cu|"));
        Assert.Contains("Customers", labels);
        Assert.Contains("ActiveCustomers", labels);
        Assert.Contains("sales.Regions", labels);
        Assert.DoesNotContain("GetCustomer", labels);
    }

    [Fact]
    public void AfterJoin_OffersTables() =>
        Assert.Contains("Orders", Labels(Complete("SELECT * FROM Customers c JOIN |")));

    [Fact]
    public void AfterCommaInFromList_OffersTables() =>
        Assert.Contains("Orders", Labels(Complete("SELECT * FROM Customers c, |")));

    [Fact]
    public void AfterAliasDot_OffersThatTablesColumns()
    {
        var result = Complete("SELECT o.| FROM Customers c JOIN Orders o ON 1 = 1");
        var labels = Labels(result);
        Assert.Contains("Total", labels);
        Assert.DoesNotContain("Email", labels);
    }

    [Fact]
    public void AfterSchemaDot_OffersObjectsInSchema() =>
        Assert.Equal(new[] { "Regions" }, Labels(Complete("SELECT * FROM sales.|")));

    [Fact]
    public void InSelectList_OffersColumnsOfReferencedTables()
    {
        var result = Complete("SELECT Na| FROM Customers");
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
        var result = Complete(markup);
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
        var schema = new DatabaseSchema("Shop", new[] { new SchemaObject("dbo", name, SchemaObjectKind.Table) });
        var items = SqlCompletionEngine.GetCompletions("SELECT * FROM ", 14, schema)!.Items;
        Assert.Equal(inserted, items.Single(i => i.DisplayText == name).InsertText);
    }

    [Fact]
    public void InsideSqlStringLiteral_OffersNothing() =>
        Assert.Null(SqlCompletionEngine.GetCompletions("SELECT * FROM Customers WHERE Name = 'ab'", 40, TestSchema.Shop));

    [Fact]
    public void FindSymbol_FallsBackToTokensForInvalidSql()
    {
        const string sql = "SELECT c.Email FROM Customers c WHERE";
        var symbol = SqlCompletionEngine.FindSymbol(sql, sql.IndexOf("Email", StringComparison.Ordinal), TestSchema.Shop);
        Assert.Equal("Email", symbol!.Column!.Name);
    }

    [Fact]
    public async Task Snapshot_LockedOnFirstRead_IsRetried()
    {
        var path = Path.Combine(Path.GetTempPath(), "qs-locked-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            SchemaSnapshotSerializer.Save(TestSchema.Shop, path);
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.Null(SchemaCache.TryGet(path));
            }

            await Task.Delay(SchemaCache.RecheckInterval + TimeSpan.FromMilliseconds(100));
            Assert.NotNull(SchemaCache.TryGet(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Classifier_ClassifiesTokens()
    {
        const string sql = "SELECT COUNT(*), Name FROM Customers WHERE Id = @id AND Name = N'x' -- note";
        var spans = SqlClassifier.Classify(sql);
        string ClassOf(string text) => spans.Single(s => sql.Substring(s.Start, s.Length) == text).Class.ToString();

        Assert.Equal("Keyword", ClassOf("SELECT"));
        Assert.Equal("Function", ClassOf("COUNT"));
        Assert.Equal("Identifier", ClassOf("Customers"));
        Assert.Equal("Variable", ClassOf("@id"));
        Assert.Equal("String", ClassOf("N'x'"));
        Assert.Equal("Comment", ClassOf("-- note"));
    }

    [Fact]
    public void Snapshot_RoundTrips()
    {
        var json = SchemaSnapshotSerializer.Serialize(TestSchema.Shop);
        var copy = SchemaSnapshotSerializer.Deserialize(json);
        Assert.Equal(TestSchema.Shop.Objects.Count, copy.Objects.Count);
        var customers = copy.Find(null, "customers")!;
        Assert.Equal("nvarchar(100)", customers.FindColumn("NAME", copy.Comparer)!.DataType);
        Assert.Equal("@id", copy.Find("dbo", "GetCustomer")!.Parameters[0].Name);
        Assert.Equal(json, SchemaSnapshotSerializer.Serialize(copy));
    }

    [Fact]
    public void Locator_IsStablePerSolutionAndDatabase()
    {
        var a = SchemaLocator.GetSnapshotPath(null, "/src/app", null);
        var b = SchemaLocator.GetSnapshotPath(null, "/SRC/app/", "default");
        var c = SchemaLocator.GetSnapshotPath(null, "/src/app", "Reporting");
        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
        Assert.EndsWith("Reporting.json", c);
        Assert.Contains("app-", a);
        Assert.Null(SchemaLocator.GetSnapshotPath(null, null, null));
        Assert.Equal("/x.json", SchemaLocator.GetSnapshotPath("/x.json", "/src/app", null));
    }

    [Fact]
    public void Locator_FindsSolutionDirectoryFromSourceFile()
    {
        var root = Directory.CreateTempSubdirectory("sqllense");
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, "App.sln"), "");
            var src = Directory.CreateDirectory(Path.Combine(root.FullName, "src", "App"));
            var file = Path.Combine(src.FullName, "Repo.cs");
            File.WriteAllText(file, "");
            Assert.Equal(root.FullName, SchemaLocator.FindSolutionDirectory(file));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
