using SqlLense.Schema;
using Xunit;

namespace SqlLense.Core.Tests;

public class SchemaSnapshotTests
{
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
