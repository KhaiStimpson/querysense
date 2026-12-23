using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Xunit;

namespace SqlLense.Analyzers.Tests;

/// <summary>Pins, as literals, the names users write in .editorconfig, NoWarn and project files.</summary>
public class ContractTests
{
    [Fact]
    public void Diagnostic_ids_and_defaults()
    {
        (string Id, string Title)[] expected = new (string Id, string Title)[]
        {
            ("SQLL001", "SQL syntax error"),
            ("SQLL002", "Unknown SQL object"),
            ("SQLL003", "Unknown SQL column"),
            ("SQLL004", "Unknown SQL table alias"),
            ("SQLL005", "Ambiguous SQL column"),
            ("SQLL006", "Unknown stored procedure"),
            ("SQLL007", "Unknown stored procedure parameter"),
        };
        ImmutableArray<DiagnosticDescriptor> supported = new SqlLenseAnalyzer().SupportedDiagnostics;
        Assert.Equal(expected, supported.Select(d => (d.Id, d.Title.ToString(CultureInfo.InvariantCulture))).Order());
        Assert.All(supported, d => Assert.Equal(
            (DiagnosticSeverity.Error, true, "QuerySense", "https://github.com/KhaiStimpson/querysense#diagnostics"),
            (d.DefaultSeverity, d.IsEnabledByDefault, d.Category, d.HelpLinkUri)));
    }

    [Fact]
    public void MSBuild_properties_match_what_the_package_makes_visible()
    {
        string[] expected = new[]
        {
            "QuerySenseEnabled", "QuerySenseSchemaPath", "QuerySenseDatabase",
            "SqlLenseEnabled", "SqlLenseSchemaPath", "SqlLenseDatabase", "SolutionDir",
        };
        IEnumerable<string> visible = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Sagaro.QuerySense.props"))
            .Descendants("CompilerVisibleProperty").Select(e => e.Attribute("Include")!.Value);
        Assert.Equal(expected, visible);

        string[] read = new[]
        {
            SchemaResolver.EnabledProperty, SchemaResolver.SchemaPathProperty, SchemaResolver.DatabaseProperty,
            SchemaResolver.LegacyEnabledProperty, SchemaResolver.LegacySchemaPathProperty, SchemaResolver.LegacyDatabaseProperty,
            SchemaResolver.SolutionDirProperty,
        };
        Assert.Equal(expected.Select(p => "build_property." + p), read);
    }
}
