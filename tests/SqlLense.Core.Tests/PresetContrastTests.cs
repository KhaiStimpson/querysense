using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using SqlLense.Sql;
using Xunit;

namespace SqlLense.Core.Tests;

/// <summary>
/// Every color preset meets WCAG 2.2 AA (4.5:1) on the Visual Studio editor backgrounds, and the
/// "Sagaro (Gauge)" preset is exactly the vendored Gauge syntax tokens. There is no known-failures list.
/// </summary>
public class PresetContrastTests
{
    private const double Aa = 4.5;

    /// <summary>VS Light and Blue editors.</summary>
    private static readonly SqlRgb LightEditor = SqlRgb.FromHex("FFFFFF");

    /// <summary>VS Dark editor.</summary>
    private static readonly SqlRgb DarkEditor = SqlRgb.FromHex("1E1E1E");

    /// <summary>Gauge dark is also held to older and other dark editors, and Gauge's own bg-0.</summary>
    private static readonly string[] GaugeDarkBackgrounds = { "1E1E1E", "1F1F1F", "252526", "181818" };

    /// <summary>Which Gauge role each token class uses.</summary>
    private static readonly Dictionary<SqlTokenClass, string> GaugeRoles = new()
    {
        [SqlTokenClass.Keyword] = "syn-keyword",
        [SqlTokenClass.Identifier] = "syn-text",
        [SqlTokenClass.Function] = "syn-method",
        [SqlTokenClass.Variable] = "syn-variable",
        [SqlTokenClass.Number] = "syn-number",
        [SqlTokenClass.Comment] = "syn-comment",
    };

    public static TheoryData<SqlColorPreset> Presets()
    {
        var data = new TheoryData<SqlColorPreset>();
        foreach (var preset in Enum.GetValues<SqlColorPreset>().Where(p => p != SqlColorPreset.Custom))
        {
            data.Add(preset);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Presets))]
    public void Light_variant_meets_AA_on_the_VS_light_editor(SqlColorPreset preset)
    {
        AssertContrast(preset, dark: false, LightEditor);
    }

    [Theory]
    [MemberData(nameof(Presets))]
    public void Dark_variant_meets_AA_on_the_VS_dark_editor(SqlColorPreset preset)
    {
        AssertContrast(preset, dark: true, DarkEditor);
    }

    [Theory]
    [InlineData("1F1F1F")]
    [InlineData("252526")]
    [InlineData("181818")]
    public void Gauge_dark_meets_AA_on_other_dark_editors(string background)
    {
        Assert.Contains(background, GaugeDarkBackgrounds);
        AssertContrast(SqlColorPreset.Gauge, dark: true, SqlRgb.FromHex(background));
    }

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public void Gauge_preset_equals_the_vendored_syn_tokens(string theme)
    {
        var scheme = SqlColorPresets.GetScheme(SqlColorPreset.Gauge, darkBackground: theme == "dark")!;
        foreach (var (tokenClass, role) in GaugeRoles)
        {
            var expected = SqlRgb.FromHex(GaugeTokens.Resolve(theme, role));
            Assert.True(
                expected.Equals(scheme[tokenClass].Foreground),
                $"Gauge {theme} {tokenClass}: preset has {scheme[tokenClass].Foreground}, tokens.json {role} is {expected}.");
        }

        Assert.Equal(SqlColorPresets.StyledClasses.OrderBy(c => c), GaugeRoles.Keys.OrderBy(c => c));
    }

    [Fact]
    public void Gauge_is_the_first_real_preset_and_named_for_Sagaro()
    {
        var order = Enum.GetValues<SqlColorPreset>();
        Assert.Equal(SqlColorPreset.Custom, order[0]);
        Assert.Equal(SqlColorPreset.Gauge, order[1]);
        Assert.Equal("Sagaro (Gauge)", Describe(SqlColorPreset.Gauge));
    }

    [Fact]
    public void Old_default_keeps_its_stored_name_under_a_new_label()
    {
        // LastAppliedPreset is stored as the member name and read back with Enum.TryParse.
        Assert.True(Enum.TryParse<SqlColorPreset>("SqlLense", out var preset));
        Assert.Equal(SqlColorPreset.SqlLense, preset);
        Assert.Equal("Mid-tone (previous default)", Describe(preset));
    }

    private static void AssertContrast(SqlColorPreset preset, bool dark, SqlRgb background)
    {
        var scheme = SqlColorPresets.GetScheme(preset, dark)!;
        var failures = scheme
            .Select(e => (Class: e.Key, Color: e.Value.Foreground, Ratio: SqlRgb.Contrast(e.Value.Foreground, background)))
            .Where(x => x.Ratio < Aa)
            .Select(x => $"{x.Class} {x.Color} is {x.Ratio:0.00}:1")
            .ToList();
        Assert.True(
            failures.Count == 0,
            $"{preset} ({(dark ? "dark" : "light")}) on {background} needs {Aa}:1: {string.Join("; ", failures)}");
    }

    private static string Describe(SqlColorPreset preset) =>
        typeof(SqlColorPreset).GetField(preset.ToString())!.GetCustomAttribute<DescriptionAttribute>()!.Description;
}

/// <summary>Reads the vendored tools/gauge/tokens.json, resolving "{role}" references as the kit does.</summary>
internal static class GaugeTokens
{
    private static readonly Lazy<JsonDocument> s_tokens = new(() =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "gauge", "tokens.json"))));

    public static JsonElement Root => s_tokens.Value.RootElement;

    public static string Resolve(string theme, string role)
    {
        var themeTokens = Root.GetProperty("themes").GetProperty(theme);
        var value = themeTokens.GetProperty(role).GetString()!;
        for (var depth = 0; value.StartsWith('{'); depth++)
        {
            Assert.True(depth < 10, $"Circular reference at {role}");
            value = themeTokens.GetProperty(value.Trim('{', '}')).GetString()!;
        }

        return value;
    }
}

/// <summary>QuerySense's copies of Gauge motion tokens equal the vendored tokens.json.</summary>
public class GaugeMotionParityTests
{
    [Theory]
    [InlineData("loading-delay", SqlLense.Ui.GaugeMotion.LoadingDelay)]
    [InlineData("loading-min", SqlLense.Ui.GaugeMotion.LoadingMin)]
    public void Motion_constants_equal_the_vendored_tokens(string token, int milliseconds)
    {
        var value = GaugeTokens.Root.GetProperty("motion").GetProperty(token).GetString()!;
        Assert.Equal(milliseconds + "ms", value);
    }
}
