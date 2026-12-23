using SqlLense.Schema;
using Xunit;

namespace SqlLense.Core.Tests;

/// <summary>
/// Pins the snapshot file format and location as literals. Snapshots written by one version are read by
/// the others (VSIX, NuGet analyzer, CLI), so a change here orphans files already on users' machines.
/// </summary>
[Collection(nameof(EnvironmentVariables))]
public class SnapshotContractTests
{
    private const string Version1 = """
        {
          "version": 1,
          "database": "Shop",
          "server": "db01",
          "defaultSchema": "sales",
          "caseSensitive": true,
          "generatedUtc": "2026-01-02T03:04:05.0000000Z",
          "objects": [
            {"schema": "sales", "name": "Orders", "kind": "table", "columns": [
              ["Id", "int", false],
              ["Note", "nvarchar(50)", true]
            ]},
            {"schema": "sales", "name": "OpenOrders", "kind": "view"},
            {"schema": "sales", "name": "Ship", "kind": "procedure", "parameters": [
              ["@id", "int", false],
              ["@done", "bit", true]
            ]},
            {"schema": "sales", "name": "Vat", "kind": "scalarFunction"},
            {"schema": "sales", "name": "Lines", "kind": "tableFunction"},
            {"schema": "sales", "name": "Old", "kind": "synonym"}
          ]
        }

        """;

    [Fact]
    public void Version_1_text_is_read_and_written_unchanged()
    {
        string text = Version1.ReplaceLineEndings("\n");
        DatabaseSchema schema = SchemaSnapshotSerializer.Deserialize(text);

        Assert.Equal(("Shop", "db01", "sales", true), (schema.DatabaseName, schema.Server, schema.DefaultSchema, schema.CaseSensitive));
        Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), schema.GeneratedUtc);
        Assert.Equal(
            new[]
            {
                SchemaObjectKind.Table, SchemaObjectKind.View, SchemaObjectKind.Procedure,
                SchemaObjectKind.ScalarFunction, SchemaObjectKind.TableFunction, SchemaObjectKind.Synonym,
            },
            schema.Objects.Select(o => o.Kind));
        Assert.Equal(new[] { "Id int NOT NULL", "Note nvarchar(50) NULL" }, schema.Objects[0].Columns.Select(c => c.ToString()));
        Assert.Equal(new[] { ("@id", false), ("@done", true) }, schema.Objects[2].Parameters.Select(p => (p.Name, p.IsOutput)));
        Assert.Equal(text, SchemaSnapshotSerializer.Serialize(schema));
    }

    [Theory]
    [InlineData("""{"version": 2, "objects": []}""")]
    [InlineData("""{"objects": []}""")]
    [InlineData("[]")]
    public void Other_versions_are_rejected(string json) =>
        Assert.Throws<FormatException>(() => SchemaSnapshotSerializer.Deserialize(json));

    [Fact]
    public void Solution_key_is_the_folder_name_and_a_fixed_hash_of_its_path()
    {
        // The hash covers the full path, which gains a drive letter on Windows.
        (string folder, string key) = OperatingSystem.IsWindows()
            ? (@"C:\src\App\", "app-da1136c8546c00e1")
            : ("/src/App/", "app-36118851a1fd8860");
        Assert.Equal(key, SchemaLocator.GetSolutionKey(folder));
        Assert.EndsWith(Path.Combine(key, "default.json"), SchemaLocator.GetSnapshotPath(null, folder, null));
        Assert.EndsWith(Path.Combine(key, "Reporting.json"), SchemaLocator.GetSnapshotPath(null, folder, "Reporting"));
    }
}
