using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using SqlLense.Analyzers.CSharp;
using Xunit;
using static SqlLense.Analyzers.Tests.AnalyzerHarness;

namespace SqlLense.Analyzers.Tests;

/// <summary>
/// The rename from SqlLense to QuerySense keeps every identifier users depend on working: the old ignore
/// directives and MSBuild properties behave exactly like the new ones.
/// </summary>
public class RenameAliasTests
{
    private const string Prelude = "class C\n{\n";

    [Theory]
    [InlineData("// querysense:ignore")]
    [InlineData("// querysense-ignore")]
    [InlineData("// sqllense:ignore")] // deprecated
    [InlineData("// sqllense-ignore")] // deprecated
    [InlineData("/* QuerySense:Ignore */")]
    public async Task Every_ignore_directive_silences_the_string(string directive) =>
        await VerifyAsync(Prelude + directive + "\nstring s = \"SELECT * FORM Customers\";\n}\n");

    [Theory]
    [InlineData("querysense:ignore", true)]
    [InlineData("sqllense:ignore", true)]
    [InlineData("SQLLENSE-IGNORE", true)]
    [InlineData("lang=sql", false)]
    public void ContainsIgnoreDirective_accepts_new_and_old_spellings(string text, bool expected) =>
        Assert.Equal(expected, SqlStringExtractor.ContainsIgnoreDirective("/* " + text + " */"));

    [Theory]
    [InlineData(SchemaResolver.SchemaPathProperty)]
    [InlineData(SchemaResolver.LegacySchemaPathProperty)]
    public void SchemaPath_property_and_its_alias_select_the_snapshot(string property) =>
        Assert.Equal("/snapshots/shop.json", SchemaResolver.GetSnapshotPath(Options((property, "/snapshots/shop.json")), "/src/app/A.cs"));

    [Theory]
    [InlineData(SchemaResolver.DatabaseProperty)]
    [InlineData(SchemaResolver.LegacyDatabaseProperty)]
    public void Database_property_and_its_alias_select_the_snapshot_name(string property)
    {
        var path = SchemaResolver.GetSnapshotPath(Options((property, "Reporting"), (SchemaResolver.SolutionDirProperty, "/src/app")), null);
        Assert.EndsWith("Reporting.json", path);
    }

    [Theory]
    [InlineData(SchemaResolver.EnabledProperty)]
    [InlineData(SchemaResolver.LegacyEnabledProperty)]
    public void Enabled_property_and_its_alias_turn_analysis_off(string property)
    {
        Assert.False(SchemaResolver.IsEnabled(Options((property, "false"))));
        Assert.True(SchemaResolver.IsEnabled(Options((property, "true"))));
    }

    [Fact]
    public void New_properties_win_over_the_deprecated_ones()
    {
        var options = Options(
            (SchemaResolver.SchemaPathProperty, "/new.json"),
            (SchemaResolver.LegacySchemaPathProperty, "/old.json"),
            (SchemaResolver.EnabledProperty, "true"),
            (SchemaResolver.LegacyEnabledProperty, "false"));
        Assert.Equal("/new.json", SchemaResolver.GetSnapshotPath(options, null));
        Assert.True(SchemaResolver.IsEnabled(options));
    }

    [Fact]
    public void Analyzer_reads_the_schema_through_the_deprecated_property()
    {
        Assert.Equal("build_property.SqlLenseSchemaPath", SchemaResolver.LegacySchemaPathProperty);
        Assert.Equal("build_property.QuerySenseSchemaPath", SchemaResolver.SchemaPathProperty);
        Assert.Equal(SchemaPath, SchemaResolver.GetSnapshotPath(Options((SchemaResolver.LegacySchemaPathProperty, SchemaPath)), null));
    }

    [Fact]
    public void Diagnostics_use_the_QuerySense_category_and_help_link()
    {
        Assert.Equal("QuerySense", Descriptors.Category);
        Assert.All(Descriptors.All, d =>
        {
            Assert.Equal("QuerySense", d.Category);
            Assert.Equal("https://github.com/KhaiStimpson/querysense#diagnostics", d.HelpLinkUri);
        });
    }

    private static AnalyzerConfigOptions Options(params (string Key, string Value)[] values) =>
        new DictionaryOptions(values.ToDictionary(v => v.Key, v => v.Value));

    private sealed class DictionaryOptions : AnalyzerConfigOptions
    {
        private readonly Dictionary<string, string> _values;

        public DictionaryOptions(Dictionary<string, string> values) => _values = values;

        public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value) => _values.TryGetValue(key, out value);
    }
}
