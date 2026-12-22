using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.Completion;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.Text;
using SqlLense.CodeFixes;
using Xunit;

namespace SqlLense.Analyzers.Tests;

public class IdeFeatureTests
{
    private static readonly MefHostServices s_host = MefHostServices.Create(
        MefHostServices.DefaultAssemblies
            .Add(typeof(Microsoft.CodeAnalysis.Completion.CompletionService).Assembly)
            .Add(System.Reflection.Assembly.Load("Microsoft.CodeAnalysis.CSharp.Features"))
            .Add(typeof(SqlCompletionProvider).Assembly)
            .Distinct());

    private static Document CreateDocument(string source, string schemaProperty = SchemaResolver.SchemaPathProperty)
    {
        var workspace = new AdhocWorkspace(s_host);
        var project = workspace.AddProject(ProjectInfo.Create(
                ProjectId.CreateNewId(), VersionStamp.Create(), "Test", "Test", LanguageNames.CSharp,
                filePath: "/test/Test.csproj",
                metadataReferences: AnalyzerHarness.References,
                parseOptions: new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(Microsoft.CodeAnalysis.CSharp.LanguageVersion.Latest)));
        project = project.AddAnalyzerConfigDocument(
            ".globalconfig",
            SourceText.From($"is_global = true\n{schemaProperty} = {AnalyzerHarness.SchemaPath}\n"),
            filePath: "/test/.globalconfig").Project;
        return project.AddDocument("Test.cs", SourceText.From(source), filePath: "/test/Test.cs");
    }

    [Theory]
    [InlineData(SchemaResolver.SchemaPathProperty)]
    [InlineData(SchemaResolver.LegacySchemaPathProperty)]
    public void Snapshot_IsFoundThroughThePropertyAndItsAlias(string property) =>
        Assert.Equal(AnalyzerHarness.SchemaPath, WorkspaceSchema.GetSnapshotPath(CreateDocument("class C { }", property)));

    private static async Task<string> ApplyFixAsync(string source, string title)
    {
        var diagnostics = await AnalyzerHarness.GetDiagnosticsAsync(source);
        return await ApplyFixAsync(source, Assert.Single(diagnostics), title);
    }

    private static async Task<string> ApplyFixAsync(string source, Diagnostic diagnostic, string title)
    {
        var document = CreateDocument(source);
        var actions = new List<CodeAction>();
        var context = new CodeFixContext(document, diagnostic, (a, _) => actions.Add(a), CancellationToken.None);
        await new SqlLenseCodeFixProvider().RegisterCodeFixesAsync(context);

        var action = actions.SingleOrDefault(a => a.Title == title);
        Assert.True(action != null, "Available fixes: " + string.Join(", ", actions.Select(a => a.Title)));
        var operation = (await action!.GetOperationsAsync(CancellationToken.None)).OfType<ApplyChangesOperation>().Single();
        var changed = operation.ChangedSolution.GetDocument(document.Id)!;
        return (await changed.GetTextAsync()).ToString();
    }

    [Fact]
    public async Task DidYouMean_ReplacesTableName() =>
        Assert.Equal(
            """class C { string s = "SELECT * FROM Customers WHERE Id = 1"; }""",
            await ApplyFixAsync("""class C { string s = "SELECT * FROM Custmers WHERE Id = 1"; }""", "Change to 'Customers'"));

    [Fact]
    public async Task DidYouMean_KeepsBrackets() =>
        Assert.Equal(
            """class C { string s = "SELECT [Name] FROM Customers"; }""",
            await ApplyFixAsync("""class C { string s = "SELECT [Nmae] FROM Customers"; }""", "Change to 'Name'"));

    [Theory]
    [InlineData("OrderDetail", "[Order Details]")]
    [InlineData("[OrderDetail]", "[Order Details]")]
    public async Task DidYouMean_BracketsNamesThatNeedIt(string written, string expected)
    {
        var source = "class C { string s = \"SELECT * FROM " + written + "\"; }";
        var start = source.IndexOf(written, StringComparison.Ordinal);
        var diagnostic = Diagnostic.Create(
            Descriptors.InvalidObject,
            Location.Create("/test/Test.cs", new TextSpan(start, written.Length), default),
            ImmutableDictionary<string, string?>.Empty.Add(Descriptors.SuggestionsProperty, "Order Details").Add(Descriptors.NameProperty, "OrderDetail"));
        Assert.Contains("FROM " + expected + "\"", await ApplyFixAsync(source, diagnostic, "Change to 'Order Details'"));
    }

    [Fact]
    public async Task DidYouMean_LeavesParameterNamesPlain() =>
        Assert.Contains("@id = 1", await ApplyFixAsync("""class C { string s = "EXEC GetCustomer @idd = 1"; }""", "Change to '@id'"));

    [Fact]
    public async Task DidYouMean_CanQualifyWithSchema() =>
        Assert.Equal(
            """class C { string s = "SELECT * FROM sales.Regions"; }""",
            await ApplyFixAsync("""class C { string s = "SELECT * FROM Regions"; }""", "Change to 'sales.Regions'"));

    [Fact]
    public async Task IgnoreFix_AddsComment() =>
        Assert.Equal(
            """class C { string s = /* querysense:ignore */ "SELECT * FORM Customers"; }""",
            await ApplyFixAsync("""class C { string s = "SELECT * FORM Customers"; }""", "Ignore SQL in this string"));

    private static async Task<ImmutableArray<CompletionItem>> CompleteAsync(string markup)
    {
        var position = markup.IndexOf('|', StringComparison.Ordinal);
        var source = markup.Remove(position, 1);
        var document = CreateDocument(source);
        var service = CompletionService.GetService(document)!;
        var completions = await service.GetCompletionsAsync(document, position);
        return completions.ItemsList.Where(i => i.Properties.ContainsKey("SqlLense.InsertText")).ToImmutableArray();
    }

    [Fact]
    public async Task Completion_OffersTablesAfterFrom()
    {
        var items = await CompleteAsync("""class C { string s = "SELECT * FROM Cu|"; }""");
        Assert.Contains(items, i => i.DisplayText == "Customers");
        Assert.DoesNotContain(items, i => i.DisplayText == "GetCustomer");
    }

    [Fact]
    public async Task Completion_OffersAliasColumns_InRawString()
    {
        var items = await CompleteAsync("class C { string s = \"\"\"\n    SELECT o.| FROM Orders o\n    \"\"\"; }");
        Assert.Contains(items, i => i.DisplayText == "Total");
    }

    [Fact]
    public async Task Completion_WorksInsideInterpolatedString()
    {
        var items = await CompleteAsync("""class C { string M(int id) => $"SELECT Na| FROM Customers WHERE Id = {id}"; }""");
        Assert.Contains(items, i => i.DisplayText == "Name");
    }

    [Fact]
    public async Task Completion_NothingOutsideSql()
    {
        Assert.Empty(await CompleteAsync("""class C { string s = "Hello wor|ld"; }"""));
        Assert.Empty(await CompleteAsync("""class C { void M() { var x = 1; x| } }"""));
    }

    [Fact]
    public async Task Completion_InLaterPieceOfBuiltUpString()
    {
        var items = await CompleteAsync("""
            class C
            {
                string M(bool b)
                {
                    var sql = "SELECT o.Id FROM Orders o";
                    if (b) sql += " WHERE o.|";
                    return sql;
                }
            }
            """);
        Assert.Contains(items, i => i.DisplayText == "Total");
    }

    [Fact]
    public async Task Completion_InFormatString()
    {
        var items = await CompleteAsync("""class C { string M(int id) => string.Format("SELECT * FROM Cu| WHERE Id = {0}", id); }""");
        Assert.Contains(items, i => i.DisplayText == "Customers");
    }

    [Fact]
    public async Task IgnoreFix_OnLaterPiece_SilencesTheStatement()
    {
        const string source = """
            class C
            {
                string M()
                {
                    var sql = "SELECT Id FROM Customers";
                    sql += " WHERE Nmae = 1";
                    return sql;
                }
            }
            """;
        var fixedSource = await ApplyFixAsync(source, "Ignore SQL in this string");
        Assert.Contains("sql += /* querysense:ignore */ \" WHERE", fixedSource);
        Assert.Empty(await AnalyzerHarness.GetDiagnosticsAsync(fixedSource));
    }
}
