using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using SqlLense.Schema;

namespace SqlLense.Analyzers
{
    /// <summary>
    /// Finds the schema snapshot for a project. MSBuild properties (surfaced by the NuGet package's
    /// props file) win; analyzers installed through the VSIX get no MSBuild properties (unless the project
    /// declares them as <c>CompilerVisibleProperty</c> itself) and fall back to locating the solution
    /// folder from the source file paths. Each <c>QuerySense*</c> property is read first, then its
    /// deprecated <c>SqlLense*</c> alias.
    /// </summary>
    public static class SchemaResolver
    {
        public const string EnabledProperty = "build_property.QuerySenseEnabled";
        public const string SchemaPathProperty = "build_property.QuerySenseSchemaPath";
        public const string DatabaseProperty = "build_property.QuerySenseDatabase";
        public const string LegacyEnabledProperty = "build_property.SqlLenseEnabled";
        public const string LegacySchemaPathProperty = "build_property.SqlLenseSchemaPath";
        public const string LegacyDatabaseProperty = "build_property.SqlLenseDatabase";
        public const string SolutionDirProperty = "build_property.SolutionDir";

        public static bool IsEnabled(AnalyzerConfigOptions globalOptions) =>
            !string.Equals(Get(globalOptions, EnabledProperty, LegacyEnabledProperty)?.Trim(), "false", System.StringComparison.OrdinalIgnoreCase);

        /// <summary>The snapshot file the project names, if any.</summary>
        public static string? GetExplicitPath(AnalyzerConfigOptions globalOptions) =>
            Get(globalOptions, SchemaPathProperty, LegacySchemaPathProperty);

        /// <summary>The database the project names, if any.</summary>
        public static string? GetDatabase(AnalyzerConfigOptions globalOptions) =>
            Get(globalOptions, DatabaseProperty, LegacyDatabaseProperty);

        public static string? GetSnapshotPath(AnalyzerConfigOptions globalOptions, string? anySourceFilePath)
        {
            string? explicitPath = GetExplicitPath(globalOptions);
            globalOptions.TryGetValue(SolutionDirProperty, out string? solutionDir);

            if (string.IsNullOrWhiteSpace(explicitPath) &&
                (string.IsNullOrWhiteSpace(solutionDir) || solutionDir!.Contains("*Undefined*")))
            {
                solutionDir = SchemaLocator.FindSolutionDirectory(anySourceFilePath);
            }

            return SchemaLocator.GetSnapshotPath(explicitPath, solutionDir, GetDatabase(globalOptions));
        }

        public static DatabaseSchema? GetSchema(AnalyzerConfigOptions globalOptions, Compilation compilation)
        {
            string? firstFile = null;
            foreach (SyntaxTree tree in compilation.SyntaxTrees)
            {
                if (!string.IsNullOrEmpty(tree.FilePath))
                {
                    firstFile = tree.FilePath;
                    break;
                }
            }

            return SchemaCache.TryGet(GetSnapshotPath(globalOptions, firstFile));
        }

        /// <summary>The property's value, or its deprecated alias's when the property is unset or empty.</summary>
        private static string? Get(AnalyzerConfigOptions globalOptions, string property, string legacyProperty) =>
            globalOptions.TryGetValue(property, out string? value) && !string.IsNullOrWhiteSpace(value)
                ? value
                : globalOptions.TryGetValue(legacyProperty, out string? legacy) ? legacy : null;
    }
}
