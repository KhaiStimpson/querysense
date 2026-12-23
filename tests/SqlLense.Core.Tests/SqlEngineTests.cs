using SqlLense.Schema;
using SqlLense.Sql;
using Xunit;

namespace SqlLense.Core.Tests;

public class SqlEngineTests
{
    private static IReadOnlyList<SqlDiagnostic> Analyze(string sql) => SqlEngine.Analyze(sql, TestSchema.Shop).Diagnostics;

    private static void AssertClean(string sql)
    {
        IReadOnlyList<SqlDiagnostic> diagnostics = Analyze(sql);
        Assert.True(diagnostics.Count == 0, string.Join("\n", diagnostics));
    }

    private static SqlDiagnostic AssertSingle(string sql, SqlDiagnosticKind kind, string markedText)
    {
        IReadOnlyList<SqlDiagnostic> diagnostics = Analyze(sql);
        SqlDiagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal(kind, diagnostic.Kind);
        Assert.Equal(markedText, sql.Substring(diagnostic.Start, diagnostic.Length));
        return diagnostic;
    }

    [Theory]
    [InlineData("SELECT Id, Name FROM Customers WHERE Id = @id")]
    [InlineData("SELECT c.Id, o.Total FROM dbo.Customers c JOIN Orders AS o ON o.CustomerId = c.Id")]
    [InlineData("SELECT * FROM Customers")]
    [InlineData("SELECT c.* FROM Customers c")]
    [InlineData("SELECT Name AS DisplayName FROM Customers ORDER BY DisplayName")]
    [InlineData("SELECT COUNT(*) FROM Orders GROUP BY CustomerId HAVING SUM(Total) > 10")]
    [InlineData("SELECT DATEADD(day, 1, PlacedAt) FROM Orders")]
    [InlineData("SELECT Id FROM Customers c WHERE EXISTS (SELECT 1 FROM Orders o WHERE o.CustomerId = c.Id AND Total > 5)")]
    [InlineData("SELECT x.Id FROM (SELECT Id, Name FROM Customers) x")]
    [InlineData("WITH recent AS (SELECT CustomerId, Total FROM Orders) SELECT CustomerId FROM recent")]
    [InlineData("WITH t (A, B) AS (SELECT 1, 2) SELECT A, B FROM t")]
    [InlineData("INSERT INTO Customers (Name, Email) VALUES (@name, @email)")]
    [InlineData("INSERT INTO Customers (Name) OUTPUT inserted.Id VALUES (@name)")]
    [InlineData("UPDATE Customers SET Name = @name WHERE Id = @id")]
    [InlineData("UPDATE c SET c.Name = o.Total FROM Customers c JOIN Orders o ON o.CustomerId = c.Id")]
    [InlineData("DELETE FROM Orders WHERE PlacedAt < @cutoff")]
    [InlineData("DELETE o FROM Orders o JOIN Customers c ON c.Id = o.CustomerId WHERE c.Name = 'x'")]
    [InlineData("SELECT RegionName FROM sales.Regions")]
    [InlineData("SELECT Id FROM ActiveCustomers")]
    [InlineData("SELECT * FROM OtherDb.dbo.Whatever")]
    [InlineData("SELECT Foo FROM #temp")]
    [InlineData("DECLARE @t TABLE (A int); SELECT A FROM @t")]
    [InlineData("CREATE TABLE #x (A int); SELECT A FROM #x")]
    [InlineData("SELECT value FROM STRING_SPLIT(@list, ',')")]
    [InlineData("SELECT o.OrderId FROM dbo.fnOrdersFor(@id) o")]
    [InlineData("SELECT dbo.fnTax(Total) FROM Orders")]
    [InlineData("EXEC GetCustomer @id = 5")]
    [InlineData("EXEC sp_executesql @sql")]
    [InlineData("MERGE INTO Customers AS t USING (SELECT @id AS Id, @name AS Name) AS s ON t.Id = s.Id WHEN MATCHED THEN UPDATE SET Name = s.Name WHEN NOT MATCHED THEN INSERT (Name) VALUES (s.Name);")]
    [InlineData("SELECT Id FROM Customers WHERE Name = @__querysense_p0")]
    [InlineData("SELECT * FROM @__querysense_p0")]
    [InlineData("SELECT __querysense_p0 FROM Customers")]
    [InlineData("SELECT Id FROM Customers UNION SELECT Id FROM Orders ORDER BY Id")]
    [InlineData("SELECT Id FROM CUSTOMERS WHERE name = 'a'")]
    [InlineData("SELECT c.Id FROM Customers c JOIN Orders o ON o.CustomerId = c.Id ORDER BY Id")]
    [InlineData("SELECT c.Id AS Id FROM Customers c JOIN Orders o ON o.CustomerId = c.Id ORDER BY Id DESC")]
    [InlineData("SELECT c.* FROM Customers c JOIN Orders o ON o.CustomerId = c.Id ORDER BY Id")]
    [InlineData("SELECT x.Name FROM (SELECT @__querysense_p0 FROM Customers) x")]
    [InlineData("SELECT x.Name FROM (SELECT Id, __querysense_p0 FROM Customers) x")]
    [InlineData("WITH t AS (SELECT __querysense_p0 FROM Customers) SELECT Name FROM t")]
    [InlineData("DECLARE @ids TABLE (CustomerId int); INSERT INTO Customers (Name) OUTPUT inserted.Id INTO @ids (CustomerId) VALUES (@n)")]
    [InlineData("DECLARE @ids TABLE (OldId int); DELETE FROM Customers OUTPUT deleted.Id INTO @ids (OldId) WHERE Id = 1")]
    [InlineData("WITH t AS (SELECT Id FROM Customers) SELECT Id FROM t; WITH t AS (SELECT Total FROM Orders) SELECT Total FROM t")]
    [InlineData("CREATE TABLE Foo (A int); SELECT A FROM Foo")]
    [InlineData("SELECT * INTO Foo FROM Customers; SELECT Id FROM Foo")]
    [InlineData("CREATE TABLE #t (A int); ALTER TABLE #t ADD B int; SELECT A, B FROM #t")]
    [InlineData("CREATE TRIGGER trg ON Customers AFTER INSERT AS SELECT Id FROM inserted")]
    [InlineData("ALTER TRIGGER trg ON Customers AFTER UPDATE AS UPDATE c SET Name = d.Name FROM Customers c JOIN deleted d ON d.Id = c.Id")]
    [InlineData("UPDATE Customers SET Name = 'x' FROM Customers c WHERE Id = 1")]
    [InlineData("DELETE FROM Customers FROM Customers c WHERE Id = 1")]
    [InlineData("INSERT INTO OrderLines (OrderId) SELECT Id FROM Customers UNION SELECT Id FROM Orders ORDER BY Id")]
    [InlineData("INSERT INTO Orders (Total) SELECT Id AS N FROM Customers UNION SELECT Id FROM Orders ORDER BY N")]
    [InlineData("SELECT n.x.value('.', 'int') FROM Customers CROSS APPLY Data.nodes('/a') n(x)")]
    [InlineData("INSERT INTO Customers (Name) OUTPUT inserted.* VALUES (@n)")]
    [InlineData("SELECT dbo.Customers.* FROM dbo.Customers")]
    [InlineData("SELECT __querysense_p0.* FROM Customers c")]
    [InlineData("SELECT Id FROM Customers WHERE Id IN @ids")]
    [InlineData("SELECT Id FROM Customers WHERE Id NOT IN /* all */ @ids AND Name = 'x'")]
    [InlineData("CREATE TABLE sales.Staging (X int); CREATE TABLE dbo.Staging (Y int); SELECT X FROM sales.Staging")]
    [InlineData("CREATE TABLE sales.Staging (X int); CREATE TABLE dbo.Staging (Y int); SELECT Y FROM Staging")]
    [InlineData("CREATE TABLE Staging (X int); SELECT X FROM dbo.Staging")]
    [InlineData("CREATE TABLE dbo.Staging (X int); ALTER TABLE Staging ADD Y int; SELECT Y FROM Staging")]
    [InlineData("SELECT Id INTO sales.Copy FROM Customers; SELECT Id FROM sales.Copy")]
    [InlineData("SELECT Id AS K FROM Customers UNION SELECT Id FROM Orders ORDER BY Id")]
    [InlineData("SELECT Id AS K FROM Customers UNION SELECT Id FROM Orders UNION SELECT OrderId FROM OrderLines ORDER BY K")]
    [InlineData("SELECT * FROM Customers UNION SELECT * FROM Customers ORDER BY Name")]
    [InlineData("SELECT Id FROM Customers UNION SELECT Id FROM Orders ORDER BY __querysense_p0")]
    public void ValidSql_ProducesNoDiagnostics(string sql) => AssertClean(sql);

    [Fact]
    public void Table_created_in_another_schema_is_not_found() =>
        AssertSingle("CREATE TABLE sales.Staging (X int); SELECT X FROM dbo.Staging", SqlDiagnosticKind.InvalidObject, "Staging");

    [Fact]
    public void Column_of_a_same_named_table_in_another_schema_is_unknown() =>
        AssertSingle("CREATE TABLE sales.Staging (X int); CREATE TABLE dbo.Staging (Y int); SELECT Y FROM sales.Staging", SqlDiagnosticKind.InvalidColumn, "Y");

    [Theory]
    [InlineData("SELECT Id FROM Customers UNION SELECT Id FROM Orders ORDER BY Missing")]
    [InlineData("INSERT INTO Customers (Id) SELECT Id FROM Orders UNION SELECT Id FROM Orders ORDER BY Missing")]
    public void Order_by_after_union_must_name_a_selected_column(string sql) => AssertSingle(sql, SqlDiagnosticKind.InvalidColumn, "Missing");

    [Fact]
    public void UnknownTable_IsReportedOnName_WithSuggestion()
    {
        SqlDiagnostic d = AssertSingle("SELECT * FROM Custmers", SqlDiagnosticKind.InvalidObject, "Custmers");
        Assert.Equal("Customers", d.Suggestions[0]);
        Assert.Contains("Did you mean 'Customers'?", d.Message);
    }

    [Fact]
    public void TableInOtherSchema_SuggestsQualifiedName()
    {
        SqlDiagnostic d = AssertSingle("SELECT * FROM Regions", SqlDiagnosticKind.InvalidObject, "Regions");
        Assert.Equal("sales.Regions", d.Suggestions[0]);
    }

    [Fact]
    public void UnknownColumn_Unqualified()
    {
        SqlDiagnostic d = AssertSingle("SELECT Nmae FROM Customers", SqlDiagnosticKind.InvalidColumn, "Nmae");
        Assert.Equal("Name", d.Suggestions[0]);
    }

    [Fact]
    public void UnknownColumn_Qualified() =>
        AssertSingle("SELECT c.Total FROM Customers c", SqlDiagnosticKind.InvalidColumn, "Total");

    [Fact]
    public void UnknownAlias() =>
        AssertSingle("SELECT x.Id FROM Customers c", SqlDiagnosticKind.UnboundIdentifier, "x");

    [Fact]
    public void TableNameCannotBeUsedOnceAliased() =>
        AssertSingle("SELECT Customers.Id FROM Customers c", SqlDiagnosticKind.UnboundIdentifier, "Customers");

    [Fact]
    public void AmbiguousColumn() =>
        AssertSingle("SELECT Id FROM Customers c JOIN Orders o ON o.CustomerId = c.Id", SqlDiagnosticKind.AmbiguousColumn, "Id");

    [Fact]
    public void UnknownColumn_InWhereOfCorrelatedSubquery() =>
        AssertSingle("SELECT Id FROM Customers c WHERE EXISTS (SELECT 1 FROM Orders o WHERE o.Bogus = c.Id)", SqlDiagnosticKind.InvalidColumn, "Bogus");

    [Fact]
    public void UnknownColumn_InDerivedTable() =>
        AssertSingle("SELECT x.Email FROM (SELECT Id, Name FROM Customers) x", SqlDiagnosticKind.InvalidColumn, "Email");

    [Fact]
    public void UnknownColumn_InInsertList() =>
        AssertSingle("INSERT INTO Customers (Name, Phone) VALUES (@a, @b)", SqlDiagnosticKind.InvalidColumn, "Phone");

    [Fact]
    public void UnknownColumn_InUpdateSet() =>
        AssertSingle("UPDATE Customers SET Nam = @n WHERE Id = 1", SqlDiagnosticKind.InvalidColumn, "Nam");

    [Fact]
    public void UnknownProcedure() =>
        AssertSingle("EXEC GetCustomr @id = 1", SqlDiagnosticKind.UnknownProcedure, "GetCustomr");

    [Fact]
    public void UnknownProcedureParameter() =>
        AssertSingle("EXEC GetCustomer @customerId = 1", SqlDiagnosticKind.UnknownParameter, "@customerId");

    [Fact]
    public void UnknownScalarFunction() =>
        AssertSingle("SELECT dbo.fnTaks(Total) FROM Orders", SqlDiagnosticKind.InvalidObject, "fnTaks");

    [Fact]
    public void SyntaxError_PointsAtOffendingToken()
    {
        SqlDiagnostic d = AssertSingle("SELECT * FORM Customers", SqlDiagnosticKind.SyntaxError, "FORM");
        Assert.Equal("Incorrect syntax near 'FORM'.", d.Message);
    }

    [Fact]
    public void SyntaxError_AtEndOfInput_PointsAtLastToken() =>
        AssertSingle("SELECT * FROM Customers WHERE", SqlDiagnosticKind.SyntaxError, "WHERE");

    [Fact]
    public void SyntaxError_NextToPlaceholder_IsSuppressed() =>
        Assert.Empty(Analyze("SELECT * FROM Customers ORDER BY @__querysense_p0 @__querysense_p1"));

    [Theory]
    [InlineData("SELECT c.Id, o.Id FROM Customers c JOIN Orders o ON o.CustomerId = c.Id ORDER BY Id")]
    [InlineData("SELECT c.Name FROM Customers c JOIN Orders o ON o.CustomerId = c.Id ORDER BY Id")]
    public void AmbiguousColumn_InOrderBy(string sql) => AssertSingle(sql, SqlDiagnosticKind.AmbiguousColumn, "Id");

    [Fact]
    public void UnknownColumn_InOutputInto() =>
        AssertSingle("DECLARE @t TABLE (A int); DELETE FROM Customers OUTPUT deleted.Id INTO @t (B)", SqlDiagnosticKind.InvalidColumn, "B");

    [Fact]
    public void Cte_IsNotVisibleToTheNextStatement() =>
        AssertSingle("WITH t AS (SELECT Id FROM Customers) SELECT Id FROM t; SELECT Id FROM t", SqlDiagnosticKind.InvalidObject, "t");

    [Fact]
    public void UnknownColumn_OfATableTheScriptCreates() =>
        AssertSingle("CREATE TABLE Foo (A int); SELECT B FROM Foo", SqlDiagnosticKind.InvalidColumn, "B");

    [Fact]
    public void UnknownColumn_InTriggerTable() =>
        AssertSingle("CREATE TRIGGER trg ON Customers AFTER INSERT AS SELECT Total FROM inserted", SqlDiagnosticKind.InvalidColumn, "Total");

    [Fact]
    public void InsertedTable_OutsideATrigger() =>
        AssertSingle("SELECT Id FROM inserted", SqlDiagnosticKind.InvalidObject, "inserted");

    [Theory]
    [InlineData("EXEC Syn @anything = 1")]
    [InlineData("SELECT Anything FROM Syn(1)")]
    [InlineData("SELECT Anything FROM Syn")]
    [InlineData("SELECT dbo.Syn(1)")]
    public void Synonym_CanStandForAnyObject(string sql)
    {
        DatabaseSchema schema = new DatabaseSchema("Shop", new[] { new SchemaObject("dbo", "Syn", SchemaObjectKind.Synonym) });
        Assert.Empty(SqlEngine.Analyze(sql, schema).Diagnostics);
    }

    [Fact]
    public void UnknownAlias_WithStar()
    {
        SqlDiagnostic d = AssertSingle("SELECT x.* FROM Customers c", SqlDiagnosticKind.UnboundIdentifier, "x");
        Assert.Equal("The multi-part identifier 'x.*' could not be bound.", d.Message);
    }

    [Theory]
    [InlineData("SELECT Id FROM Customers WHERE Id IN @ids AND Bogus = 1", SqlDiagnosticKind.InvalidColumn, "Bogus")]
    [InlineData("SELECT Id FROM Customers WHERE Id IN @ids AND AND 1 = 1", SqlDiagnosticKind.SyntaxError, "AND")]
    [InlineData("SELECT Id FROM Customers WHERE Id = IN @ids", SqlDiagnosticKind.SyntaxError, "IN")]
    public void DapperList_DoesNotHideOtherErrors(string sql, SqlDiagnosticKind kind, string marked) => AssertSingle(sql, kind, marked);

    [Fact]
    public void DapperList_IsTypedButNotFormatted()
    {
        const string sql = "SELECT Id FROM Customers WHERE Id IN @ids";
        SqlParameterUsage usage = Assert.Single(SqlParameterInference.Infer(sql, TestSchema.Shop));
        Assert.Equal(("@ids", "int"), (usage.Name, usage.SqlType));

        // The generator would write IN (@ids), which Dapper turns into IN ((@ids1, @ids2)).
        Assert.Null(SqlFormatter.Format(sql));
        Assert.Equal(sql, string.Concat(SqlParser.Parse(sql).Tokens.Select(t => t.Text)));
    }

    [Fact]
    public void WithoutSchema_OnlySyntaxIsChecked()
    {
        Assert.Empty(SqlEngine.Analyze("SELECT Bogus FROM Nowhere", null).Diagnostics);
        Assert.Single(SqlEngine.Analyze("SELECT FROM", null).Diagnostics);
    }

    [Fact]
    public void Results_AreCached()
    {
        SqlAnalysisResult first = SqlEngine.Analyze("SELECT Id FROM Customers WHERE Id = 42", TestSchema.Shop);
        SqlAnalysisResult second = SqlEngine.Analyze("SELECT Id FROM Customers WHERE Id = 42", TestSchema.Shop);
        Assert.Same(first, second);
    }

    [Fact]
    public void Symbols_AreRecordedForQuickInfo()
    {
        const string sql = "SELECT c.Email FROM Customers c";
        SqlAnalysisResult result = SqlEngine.Analyze(sql, TestSchema.Shop);
        SqlSymbol? column = result.FindSymbolAt(sql.IndexOf("Email", StringComparison.Ordinal) + 1);
        Assert.NotNull(column);
        Assert.Equal(SqlSymbolKind.Column, column!.Kind);
        Assert.Equal("Email", column.Column!.Name);

        SqlSymbol? table = result.FindSymbolAt(sql.IndexOf("Customers", StringComparison.Ordinal));
        Assert.Equal(SqlSymbolKind.Table, table!.Kind);
        Assert.Equal("dbo.Customers", table.Object.QualifiedName);
    }
}
