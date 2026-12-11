using SqlLense.Schema;
using Xunit;

namespace SqlLense.Core.Tests;

/// <summary>Tests here change process environment variables, so they never run beside other tests.</summary>
[CollectionDefinition(nameof(EnvironmentVariables), DisableParallelization = true)]
public class EnvironmentVariables
{
}

/// <summary>
/// The snapshot root and the CLI connection string read the new QUERYSENSE_* variables first and the
/// deprecated SQLLENSE_* ones second; the default root moved to %LOCALAPPDATA%\Sagaro\QuerySense\schemas.
/// </summary>
[Collection(nameof(EnvironmentVariables))]
public sealed class RenameAliasTests : IDisposable
{
    private static readonly string[] Variables =
    {
        SchemaLocator.RootOverrideEnvironmentVariable, SchemaLocator.LegacyRootOverrideEnvironmentVariable,
        ConnectionEnvironment.Variable, ConnectionEnvironment.LegacyVariable,
    };

    private readonly Dictionary<string, string?> _saved = Variables.ToDictionary(v => v, Environment.GetEnvironmentVariable);

    public RenameAliasTests()
    {
        foreach (var variable in Variables)
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    public void Dispose()
    {
        foreach (var (variable, value) in _saved)
        {
            Environment.SetEnvironmentVariable(variable, value);
        }
    }

    [Theory]
    [InlineData("QUERYSENSE_SCHEMA_DIR")]
    [InlineData("SQLLENSE_SCHEMA_DIR")] // deprecated
    public void Schema_dir_variable_and_its_alias_set_the_root(string variable)
    {
        var root = Path.Combine(Path.GetTempPath(), "qs-root");
        Environment.SetEnvironmentVariable(variable, root);
        Assert.Equal(root, SchemaLocator.GetRootDirectory());
        Assert.StartsWith(root, SchemaLocator.GetSnapshotPath(null, "/src/app", null));
    }

    [Fact]
    public void New_schema_dir_variable_wins_over_the_deprecated_one()
    {
        Environment.SetEnvironmentVariable("QUERYSENSE_SCHEMA_DIR", "/new");
        Environment.SetEnvironmentVariable("SQLLENSE_SCHEMA_DIR", "/old");
        Assert.Equal("/new", SchemaLocator.GetRootDirectory());
    }

    [Fact]
    public void Default_root_is_under_Sagaro_QuerySense_and_never_the_old_folder()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(localAppData))
        {
            localAppData = Path.GetTempPath();
        }

        var expected = Path.Combine(localAppData, "Sagaro", "QuerySense", "schemas");
        Assert.Equal(expected, SchemaLocator.GetRootDirectory());

        // Snapshots are only ever read from the path the locator returns, so one left under the old
        // %LOCALAPPDATA%\SqlLense\schemas root is not read.
        var path = SchemaLocator.GetSnapshotPath(null, "/src/app", null)!;
        Assert.StartsWith(expected, path);
        Assert.DoesNotContain(Path.Combine(localAppData, "SqlLense"), path, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_snapshot_only_under_the_old_root_is_not_read()
    {
        var temp = Path.Combine(Path.GetTempPath(), "qs-alias-" + Guid.NewGuid().ToString("N"));
        try
        {
            var oldRoot = Path.Combine(temp, "SqlLense", "schemas");
            var newRoot = Path.Combine(temp, "Sagaro", "QuerySense", "schemas");

            Environment.SetEnvironmentVariable("QUERYSENSE_SCHEMA_DIR", oldRoot);
            var oldPath = SchemaLocator.GetSnapshotPath(null, "/src/app", null)!;
            Directory.CreateDirectory(Path.GetDirectoryName(oldPath)!);
            SchemaSnapshotSerializer.Save(TestSchema.Shop, oldPath);

            Environment.SetEnvironmentVariable("QUERYSENSE_SCHEMA_DIR", newRoot);
            var newPath = SchemaLocator.GetSnapshotPath(null, "/src/app", null)!;
            Assert.NotEqual(oldPath, newPath);
            Assert.Null(SchemaCache.TryGet(newPath));
        }
        finally
        {
            if (Directory.Exists(temp))
            {
                Directory.Delete(temp, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("QUERYSENSE_CONNECTION")]
    [InlineData("SQLLENSE_CONNECTION")] // deprecated
    public void Connection_variable_and_its_alias_give_the_CLI_connection(string variable)
    {
        Environment.SetEnvironmentVariable(variable, "Server=x");
        Assert.Equal("Server=x", ConnectionEnvironment.GetConnectionString());
    }

    [Fact]
    public void New_connection_variable_wins_over_the_deprecated_one()
    {
        Environment.SetEnvironmentVariable("QUERYSENSE_CONNECTION", "Server=new");
        Environment.SetEnvironmentVariable("SQLLENSE_CONNECTION", "Server=old");
        Assert.Equal("Server=new", ConnectionEnvironment.GetConnectionString());
        Environment.SetEnvironmentVariable("QUERYSENSE_CONNECTION", null);
        Environment.SetEnvironmentVariable("SQLLENSE_CONNECTION", null);
        Assert.Null(ConnectionEnvironment.GetConnectionString());
    }
}
