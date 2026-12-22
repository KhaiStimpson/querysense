using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeRefactorings;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.Text;
using SqlLense.CodeFixes;
using SqlLense.Sql;
using Xunit;

namespace SqlLense.Analyzers.Tests;

public class SqlStringActionTests
{
    private const string Db = """

        static class Db
        {
            public static int Query(this object connection, string sql, object param = null) => 0;
            public static int FromSqlInterpolated(this object set, System.FormattableString sql) => 0;
            public static int FromSqlRaw(this object set, string sql, params object[] parameters) => 0;
        }
        """;

    private static Document CreateDocument(string source, LanguageVersion version = LanguageVersion.Latest)
    {
        var workspace = new AdhocWorkspace(MefHostServices.DefaultHost);
        var project = workspace.AddProject(ProjectInfo.Create(
                ProjectId.CreateNewId(), VersionStamp.Create(), "Test", "Test", LanguageNames.CSharp,
                filePath: "/test/Test.csproj",
                metadataReferences: AnalyzerHarness.References,
                compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
                parseOptions: new CSharpParseOptions(version)));
        project = project.AddAnalyzerConfigDocument(
            ".globalconfig",
            SourceText.From($"is_global = true\n{SchemaResolver.SchemaPathProperty} = {AnalyzerHarness.SchemaPath}\n"),
            filePath: "/test/.globalconfig").Project;
        return project.AddDocument("Test.cs", SourceText.From(source.Replace("\r\n", "\n")), filePath: "/test/Test.cs");
    }

    private static async Task<List<CodeAction>> GetActionsAsync(Document document, string source, string at)
    {
        var position = source.Replace("\r\n", "\n").IndexOf(at, StringComparison.Ordinal);
        Assert.True(position >= 0, "Marker not found: " + at);
        var actions = new List<CodeAction>();
        var context = new CodeRefactoringContext(document, new TextSpan(position, 0), actions.Add, CancellationToken.None);
        await new SqlStringRefactoringProvider().ComputeRefactoringsAsync(context);
        return actions;
    }

    private static async Task<string> ApplyAsync(string source, string at, string title, LanguageVersion version = LanguageVersion.Latest)
    {
        var document = CreateDocument(source, version);
        var actions = await GetActionsAsync(document, source, at);
        var action = actions.SingleOrDefault(a => a.Title == title);
        Assert.True(action != null, "Available actions: " + string.Join(", ", actions.Select(a => a.Title)));
        var operation = (await action!.GetOperationsAsync(CancellationToken.None)).OfType<ApplyChangesOperation>().Single();
        var changed = operation.ChangedSolution.GetDocument(document.Id)!;
        var text = (await changed.GetTextAsync()).ToString();

        var errors = (await changed.GetSemanticModelAsync())!.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.True(errors.Count == 0, "The rewritten code does not compile:\n" + string.Join("\n", errors) + "\n" + text);
        return text;
    }

    private static async Task<string[]> TitlesAsync(string source, string at, LanguageVersion version = LanguageVersion.Latest)
    {
        var document = CreateDocument(source, version);
        return (await GetActionsAsync(document, source, at)).Select(a => a.Title).ToArray();
    }

    private static async Task<string> CopyAsync(string source, string at)
    {
        var document = CreateDocument(source);
        var script = await SqlScriptExporter.ExportAsync(document, source.Replace("\r\n", "\n").IndexOf(at, StringComparison.Ordinal), new SqlFormatOptions(), CancellationToken.None);
        Assert.NotNull(script);
        Assert.DoesNotContain(SqlEngine.PlaceholderMarker, script!.Text);
        return script.Text.Replace("\r\n", "\n");
    }

    // ------------------------------------------------------------------ convert

    [Fact]
    public async Task Concatenation_BecomesRawInterpolatedString() =>
        Assert.Equal(
            """
            class C
            {
                string M(int id) => "SELECT Id " + "FROM Customers WHERE Id = " + id;
            }
            """.Replace("\r\n", "\n").Replace("\"SELECT Id \" + \"FROM Customers WHERE Id = \" + id", "$\"\"\"\n        SELECT Id FROM Customers WHERE Id = {id}\n        \"\"\""),
            await ApplyAsync(
                """
                class C
                {
                    string M(int id) => "SELECT Id " + "FROM Customers WHERE Id = " + id;
                }
                """, "SELECT", SqlStringRefactoringProvider.ConvertToRawTitle));

    [Fact]
    public async Task Verbatim_EscapesQuotesAndBraces() =>
        Assert.Equal(
            "class C { string M(int id) => $@\"SELECT '{{x}}' AS [\"\"q\"\"] FROM Customers WHERE Id = {id}\"; }",
            await ApplyAsync(
                "class C { string M(int id) => \"SELECT '{x}' AS [\\\"q\\\"] FROM Customers WHERE Id = \" + id; }",
                "SELECT", SqlStringRefactoringProvider.ConvertToVerbatimTitle));

    [Fact]
    public async Task Raw_UsesMoreQuotesAndDollarsWhenNeeded()
    {
        var result = await ApplyAsync(
            "class C { string M(int id) => \"SELECT '\\\"\\\"\\\"' AS [{x}] FROM Customers WHERE Id = \" + id; }",
            "SELECT", SqlStringRefactoringProvider.ConvertToRawTitle);

        Assert.Contains("$$\"\"\"\"", result);
        Assert.Contains("WHERE Id = {{id}}", result);
    }

    [Fact]
    public async Task NumericAddition_StaysOneHole()
    {
        var result = await ApplyAsync(
            "class C { string M(int a, int b) => \"SELECT * FROM Orders WHERE Id = \" + (a + b) + \" OR Id = \" + a + b; }",
            "SELECT", SqlStringRefactoringProvider.ConvertToVerbatimTitle);

        Assert.Contains("$@\"SELECT * FROM Orders WHERE Id = {a + b} OR Id = {a}{b}\"", result);
    }

    [Fact]
    public async Task StringFormat_KeepsAlignmentAndFormat()
    {
        var result = await ApplyAsync(
            "class C { string M(decimal t, bool f) => string.Format(\"SELECT * FROM Orders WHERE Total > {0:F2} AND {1}\", t, f ? 1 : 0); }",
            "SELECT", SqlStringRefactoringProvider.ConvertToVerbatimTitle);

        Assert.Contains("$@\"SELECT * FROM Orders WHERE Total > {t:F2} AND {(f ? 1 : 0)}\"", result);
    }

    [Fact]
    public async Task ConstantContext_NeedsConstantStringHoles()
    {
        const string withConstant = "class C { const string Cols = \"Id\"; const string Sql = \"SELECT \" + Cols + \" FROM Customers\"; }";
        Assert.Contains("const string Sql = $@\"SELECT {Cols} FROM Customers\"", await ApplyAsync(withConstant, "SELECT", SqlStringRefactoringProvider.ConvertToVerbatimTitle));

        const string withInt = "class C { const int N = 5; const string Sql = \"SELECT TOP \" + N + \" Id FROM Customers\"; }";
        Assert.DoesNotContain(await TitlesAsync(withInt, "SELECT"), t => t.StartsWith("Convert", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RawIsOfferedFromCSharp11() =>
        Assert.DoesNotContain(SqlStringRefactoringProvider.ConvertToRawTitle, await TitlesAsync("class C { string s = \"SELECT Id FROM Customers\"; }", "SELECT", LanguageVersion.CSharp10));

    [Fact]
    public async Task NotOfferedOutsideSql() =>
        Assert.Empty(await TitlesAsync("class C { string s = \"Hello \" + 1; }", "Hello"));

    // ------------------------------------------------------------------ format

    [Fact]
    public async Task Conversion_KeepsTheMeaningOfAnEscapedHoleFormat()
    {
        const string source = "class C { string M(System.TimeSpan t) => $\"SELECT Id FROM Customers WHERE Name = '{t:hh\\\\:mm}'\"; }";
        Assert.Contains(@"{t:hh\:mm}", await ApplyAsync(source, "SELECT", SqlStringRefactoringProvider.ConvertToVerbatimTitle));
        Assert.Contains(@"{t:hh\:mm}", await ApplyAsync(source, "SELECT", SqlStringRefactoringProvider.ConvertToRawTitle));
    }

    [Theory]
    [InlineData("string[]")]
    [InlineData("System.Collections.Generic.List<string>")]
    public async Task Conversion_KeepsConcatOfACollection(string type) =>
        Assert.Contains(
            "IN ({string.Concat(parts)})",
            await ApplyAsync("class C { string M(" + type + " parts) => \"SELECT Id FROM Customers WHERE Id IN (\" + string.Concat(parts) + \")\"; }", "SELECT", SqlStringRefactoringProvider.ConvertToVerbatimTitle));

    [Theory]
    [InlineData("object[] args", "\"SELECT Id FROM Customers WHERE Id = {0}\", args")]
    [InlineData("string[] args", "\"SELECT Id FROM Customers WHERE Id = {0}\", args")]
    [InlineData("int a", "\"SELECT Id FROM Customers WHERE Name = '{0}' OR Email = '{0}'\", System.Guid.NewGuid()")]
    public async Task Conversion_NotOfferedWhenFormatArgumentsCannotBeInlined(string parameters, string arguments)
    {
        var titles = await TitlesAsync("class C { string M(" + parameters + ") => string.Format(" + arguments + "); }", "SELECT");
        Assert.DoesNotContain(SqlStringRefactoringProvider.ConvertToVerbatimTitle, titles);
        Assert.DoesNotContain(SqlStringRefactoringProvider.ConvertToRawTitle, titles);
    }

    [Fact]
    public async Task Conversion_RepeatsAPlainFormatArgument() =>
        Assert.Contains(
            "Id = {c.Length} OR Id = {c.Length}",
            await ApplyAsync("class C { string M(string c) => string.Format(\"SELECT Id FROM Customers WHERE Id = {0} OR Id = {0}\", c.Length); }", "SELECT", SqlStringRefactoringProvider.ConvertToVerbatimTitle));

    [Fact]
    public async Task Raw_KeepsWhitespaceOnlyLines()
    {
        var result = await ApplyAsync("class C { string s = \"SELECT 'a\\n   \\nb' FROM Customers\"; }", "SELECT", SqlStringRefactoringProvider.ConvertToRawTitle);
        var literal = CSharpSyntaxTree.ParseText(result).GetRoot().DescendantTokens().Single(t => t.IsKind(SyntaxKind.MultiLineRawStringLiteralToken));
        Assert.Equal("SELECT 'a\n   \nb' FROM Customers", literal.ValueText.ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task Format_KeepsHolesAndWritesRaw()
    {
        var result = await ApplyAsync(
            """
            class C
            {
                string M(int id, string name) =>
                    "select c.Name, o.Total from Customers c join Orders o on o.CustomerId = c.Id where c.Id = " + id + " and c.Name like '%" + name + "%'";
            }
            """, "select", SqlStringRefactoringProvider.FormatTitle);

        Assert.Equal(
            """"
            class C
            {
                string M(int id, string name) =>
                    $"""
                        SELECT c.Name,
                               o.Total
                        FROM Customers AS c
                             INNER JOIN Orders AS o ON o.CustomerId = c.Id
                        WHERE c.Id = {id}
                              AND c.Name LIKE '%{name}%'
                        """;
            }
            """".Replace("\r\n", "\n"),
            result);
    }

    [Fact]
    public async Task Format_UsesVerbatimBeforeCSharp11()
    {
        var result = await ApplyAsync("class C\n{ string s = \"select Id from Customers\"; }", "select", SqlStringRefactoringProvider.FormatTitle, LanguageVersion.CSharp10);

        Assert.Equal("class C\n{ string s = @\"SELECT Id\nFROM Customers\"; }", result);
    }

    [Fact]
    public async Task Format_NotOfferedForPieceOfBuiltUpString()
    {
        const string source = """
            class C
            {
                string M(bool f)
                {
                    var sql = "select Id from Customers";
                    if (f) sql += " where Id = 1";
                    return sql;
                }
            }
            """;

        var titles = await TitlesAsync(source, "select");
        Assert.DoesNotContain(SqlStringRefactoringProvider.FormatTitle, titles);
        Assert.Contains(SqlStringRefactoringProvider.ConvertToVerbatimTitle, titles);
    }

    [Fact]
    public async Task Format_NotOfferedWhenAlreadyFormatted() =>
        Assert.DoesNotContain(
            SqlStringRefactoringProvider.FormatTitle,
            await TitlesAsync("class C { string s = \"\"\"\n    SELECT Id\n    FROM Customers\n    \"\"\"; }", "SELECT"));

    // ------------------------------------------------------------------ copy

    [Fact]
    public async Task Copy_TypesDapperParametersFromTheSchema()
    {
        var text = await CopyAsync(
            """
            class C
            {
                void M(object conn, int id, string search)
                {
                    conn.Query("select o.Id from Orders o join Customers c on c.Id = o.CustomerId where o.CustomerId = @CustomerId and c.Name like @search and o.Total > @min",
                        new { CustomerId = id, search, min = 10 });
                }
            }
            """ + Db, "select");

        Assert.Equal(
            """
            DECLARE @CustomerId int = NULL;       -- Orders.CustomerId
            DECLARE @search nvarchar(100) = NULL; -- Customers.Name
            DECLARE @min decimal(18,2) = 10;      -- Orders.Total

            SELECT o.Id
            FROM Orders AS o
                 INNER JOIN Customers AS c ON c.Id = o.CustomerId
            WHERE o.CustomerId = @CustomerId
                  AND c.Name LIKE @search
                  AND o.Total > @min
            """.Replace("\r\n", "\n"),
            text);
    }

    [Fact]
    public async Task Copy_UsesExplicitSqlDbTypeThenCSharpType()
    {
        var text = await CopyAsync(
            """
            class C
            {
                void M(System.Data.Common.DbCommand cmd, System.Guid token, System.DateTime since)
                {
                    cmd.CommandText = "SELECT Id FROM Customers WHERE Email = @email AND CreatedAt > @since AND @token IS NOT NULL";
                    cmd.Parameters.Add("@email", SqlDbType.VarChar, 320);
                    cmd.Parameters.AddWithValue("@token", token);
                    cmd.Parameters.AddWithValue("@since", since);
                }
            }
            enum SqlDbType { VarChar }
            static class Ext
            {
                public static void Add(this System.Data.Common.DbParameterCollection p, string name, SqlDbType type, int size) { }
                public static void AddWithValue(this System.Data.Common.DbParameterCollection p, string name, object value) { }
            }
            """, "SELECT");

        Assert.Contains("DECLARE @email varchar(320) = NULL;", text);
        Assert.Contains("-- SqlDbType.VarChar", text);
        Assert.Contains("DECLARE @since datetime2 = NULL;", text);
        Assert.Contains("-- Customers.CreatedAt", text);
        Assert.Contains("DECLARE @token uniqueidentifier = NULL;", text);
        Assert.Contains("-- C# token", text);
    }

    [Fact]
    public async Task Copy_EfInterpolationHolesBecomeParameters()
    {
        var text = await CopyAsync(
            """
            class C
            {
                void M(object set, int id, string name)
                {
                    set.FromSqlInterpolated($"SELECT * FROM Customers WHERE Id = {id} AND Name = {name}");
                }
            }
            """ + Db, "SELECT");

        Assert.StartsWith("DECLARE @p0 int = NULL;", text);
        Assert.Contains("DECLARE @p1 nvarchar(100) = NULL;", text);
        Assert.Contains("WHERE Id = @p0", text);
        Assert.Contains("AND Name = @p1", text);
    }

    [Fact]
    public async Task Copy_ConcatenatedValuesBecomeVariablesAndTextHolesTodos()
    {
        var text = await CopyAsync(
            """
            class C
            {
                const int Limit = 5;
                string M(Customer customer, string table) =>
                    "SELECT TOP " + Limit + " Id FROM " + table + " t WHERE t.Id = " + customer.Id + " AND EXISTS (SELECT 1 FROM Customers c WHERE c.Id = " + customer.Id + ")";
            }
            class Customer { public long Id { get; set; } }
            """, "SELECT");

        Assert.Contains("DECLARE @Id bigint = NULL; -- C# customer.Id", text);
        Assert.Contains("DECLARE @Id2 int = NULL;   -- Customers.Id", text);
        Assert.Contains("-- TODO: fill in {table}", text);
        Assert.Contains("TOP (5) Id", text);
        Assert.Contains("FROM {table}", text);
        Assert.Contains("WHERE t.Id = @Id", text);
        Assert.Contains("c.Id = @Id2", text);
    }

    private const string AdoNet = """

        enum SqlDbType { NVarChar, VarChar, Char, Text, NText, Image, VarBinary }
        enum Direction { Input }
        static class Ext
        {
            public static void Add(this System.Data.Common.DbParameterCollection p, string name, SqlDbType type, int size = 0, string sourceColumn = null) { }
            public static void Add(this System.Data.Common.DbParameterCollection p, SqlParameter parameter) { }
        }
        class SqlParameter
        {
            public SqlParameter(string name, SqlDbType type, int size, Direction direction, bool isNullable, byte precision, byte scale, string sourceColumn, int version, object value) { }
        }
        """;

    private static Task<string> CopyWithParameterAsync(string add) =>
        CopyAsync(
            "class C { void M(System.Data.Common.DbCommand cmd) { cmd.CommandText = \"SELECT Id FROM Customers WHERE @p IS NULL\"; cmd.Parameters.Add(" + add + "); } }" + AdoNet,
            "SELECT");

    [Theory]
    [InlineData("\"@p\", SqlDbType.NVarChar, 50, \"Name\"", "DECLARE @p nvarchar(50) = NULL;")]
    [InlineData("new SqlParameter(\"@p\", SqlDbType.NVarChar, 50, Direction.Input, false, 0, 0, \"Name\", 0, \"x\")", "DECLARE @p nvarchar(50) = N'x';")]
    public async Task Copy_ReadsTheValueNotTheSourceColumn(string add, string declare) =>
        Assert.StartsWith(declare, await CopyWithParameterAsync(add));

    [Theory]
    [InlineData("SqlDbType.Text", "varchar(max)")]
    [InlineData("SqlDbType.NText", "nvarchar(max)")]
    [InlineData("SqlDbType.Image", "varbinary(max)")]
    [InlineData("SqlDbType.NVarChar, 4000", "nvarchar(4000)")]
    [InlineData("SqlDbType.NVarChar, 5000", "nvarchar(max)")]
    [InlineData("SqlDbType.VarChar, 8000", "varchar(8000)")]
    [InlineData("SqlDbType.VarBinary, 8001", "varbinary(max)")]
    [InlineData("SqlDbType.NVarChar, -1", "nvarchar(max)")]
    [InlineData("SqlDbType.Char, 9000", "varchar(max)")]
    public async Task Copy_DeclaresTypesAllowedForVariables(string type, string declared) =>
        Assert.StartsWith("DECLARE @p " + declared + " = NULL;", await CopyWithParameterAsync("\"@p\", " + type));

    [Fact]
    public async Task Copy_FindsParametersInTopLevelStatements()
    {
        var text = await CopyAsync(
            """
            object conn = null;
            var sql = "SELECT Id FROM Customers WHERE @x IS NULL";
            conn.Query(sql, new { x = 1 });
            """ + Db, "SELECT");
        Assert.StartsWith("DECLARE @x int = 1;", text);
    }

    [Fact]
    public async Task Copy_WritesMultiLineCSharpOnOneCommentLine()
    {
        var text = await CopyAsync(
            """
            class C
            {
                void M(object conn, string name, string table) =>
                    conn.Query("SELECT Id FROM " + table
                        .Trim() + " WHERE @n IS NULL", new { n = name
                        .Trim() });
            }
            """ + Db, "SELECT");
        Assert.Contains("-- C# name .Trim()\n", text);
        Assert.Contains("-- TODO: fill in {table .Trim()}, which", text);
    }

    [Fact]
    public async Task Copy_ReadsInheritedProperties()
    {
        var text = await CopyAsync(
            """
            class C { void M(object conn, Filter filter) => conn.Query("SELECT Id FROM Customers WHERE @Page IS NULL AND @Tag IS NULL", filter); }
            class Paged { public int Page { get; set; } public object Tag { get; set; } }
            class Filter : Paged { public new System.Guid Tag { get; set; } }
            """ + Db, "SELECT");
        Assert.Contains("DECLARE @Page int = NULL;", text);
        Assert.Contains("DECLARE @Tag uniqueidentifier = NULL;", text);
    }

    [Fact]
    public async Task Copy_DeclaresAListAddedToDynamicParameters()
    {
        var text = await CopyAsync(
            """
            class C { void M(object conn, DynamicParameters parameters, int[] ids) { parameters.Add("ids", ids); conn.Query("SELECT 1 WHERE 1 IN @ids", parameters); } }
            class DynamicParameters { public void Add(string name, object value) { } }
            """ + Db, "SELECT");
        Assert.StartsWith("DECLARE @ids TABLE (Value int);", text);
    }

    [Theory]
    [InlineData("0.12345m", "decimal(38,5) = 0.12345;")]
    [InlineData("123456789012345678m", "decimal(38,0) = 123456789012345678;")]
    [InlineData("1.5m", "decimal(18,4) = 1.5;")]
    public async Task Copy_DeclaresADecimalThatHoldsTheConstant(string value, string declared) =>
        Assert.StartsWith(
            "DECLARE @x " + declared,
            await CopyAsync("class C { void M(object conn) => conn.Query(\"SELECT 1 WHERE @x IS NULL\", new { x = " + value + " }); }" + Db, "SELECT"));

    [Fact]
    public async Task Copy_ActionPutsTheScriptOnTheClipboard()
    {
        const string source = "class C { string s = \"SELECT Id FROM Customers WHERE Id = @id\"; }";
        var document = CreateDocument(source);
        string? copied = null;
        SqlClipboard.Override = t => copied = t;
        try
        {
            var action = (await GetActionsAsync(document, source, "SELECT")).Single(a => a.Title == SqlStringRefactoringProvider.CopyTitle);
            var operation = Assert.Single(await action.GetOperationsAsync(CancellationToken.None));
            operation.Apply(document.Project.Solution.Workspace, CancellationToken.None);
        }
        finally
        {
            SqlClipboard.Override = null;
        }

        Assert.Equal("DECLARE @id int = NULL; -- Customers.Id\r\n\r\nSELECT Id\r\nFROM Customers\r\nWHERE Id = @id", copied);
    }
}
