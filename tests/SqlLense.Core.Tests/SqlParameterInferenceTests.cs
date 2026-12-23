using SqlLense.Sql;
using Xunit;

namespace SqlLense.Core.Tests;

public class SqlParameterInferenceTests
{
    private static IReadOnlyList<SqlParameterUsage> Infer(string sql) => SqlParameterInference.Infer(sql, TestSchema.Shop);

    private static void AssertTypes(string sql, params (string Name, string? Type)[] expected)
    {
        (string Name, string? SqlType)[] actual = Infer(sql).Select(p => (p.Name, p.SqlType)).ToArray();
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Comparison_TakesTheColumnType() =>
        AssertTypes("SELECT * FROM Orders o JOIN Customers c ON c.Id = o.CustomerId WHERE o.CustomerId = @customerId AND @name = c.Name",
            ("@customerId", "int"), ("@name", "nvarchar(100)"));

    [Fact]
    public void InBetweenAndLike_TakeTheColumnType() =>
        AssertTypes("SELECT * FROM Orders WHERE Id IN (@a, @b) AND PlacedAt BETWEEN @from AND @to AND CustomerId = 1 " +
                    "AND Total > 0 AND EXISTS (SELECT 1 FROM Customers WHERE Name LIKE '%' + @search + '%')",
            ("@a", "int"), ("@b", "int"), ("@from", "datetime2"), ("@to", "datetime2"), ("@search", "nvarchar(100)"));

    [Fact]
    public void InsertAndUpdate_TakeTheTargetColumnType()
    {
        AssertTypes("INSERT INTO Customers (Name, Email) VALUES (@name, @email)", ("@name", "nvarchar(100)"), ("@email", "nvarchar(256)"));
        AssertTypes("UPDATE Orders SET Total = @total WHERE Id = @id", ("@total", "decimal(18,2)"), ("@id", "int"));
    }

    [Fact]
    public void ProcedureArguments_TakeTheParameterType()
    {
        SqlParameterUsage usage = Assert.Single(Infer("EXEC GetCustomer @id = @customer"));
        Assert.Equal("int", usage.SqlType);
        Assert.Equal("GetCustomer @id", usage.TypeSource);
    }

    [Fact]
    public void TopAndOffset_AreBigint() =>
        AssertTypes("SELECT TOP (@n) Id FROM Customers ORDER BY Id OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY",
            ("@n", "bigint"), ("@skip", "bigint"), ("@take", "bigint"));

    [Fact]
    public void DeclaredVariablesAndPlaceholders_AreLeftOut() =>
        AssertTypes("DECLARE @x int = 1; SELECT Id FROM Customers WHERE Id = @x OR Name = @__querysense_p0 OR Email = @email",
            ("@email", "nvarchar(256)"));

    [Fact]
    public void UnknownContext_HasNoType() =>
        AssertTypes("SELECT DATEADD(day, @days, GETDATE())", ("@days", null));

    [Fact]
    public void NamesAreCaseInsensitive_AndListedOnce() =>
        AssertTypes("SELECT Id FROM Customers WHERE Id = @Id OR Id = @id", ("@Id", "int"));

    [Fact]
    public void WithoutSchema_ListsNamesOnly() =>
        Assert.Equal(new[] { "@id" }, SqlParameterInference.Infer("SELECT 1 WHERE 1 = @id", null).Select(p => p.Name));
}
