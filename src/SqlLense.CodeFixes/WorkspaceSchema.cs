using System.IO;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using SqlLense.Analyzers;
using SqlLense.Schema;

namespace SqlLense.CodeFixes
{
    /// <summary>Resolves the schema snapshot for a workspace document (IDE features).</summary>
    public static class WorkspaceSchema
    {
        public static string? GetSnapshotPath(Document document)
        {
            AnalyzerConfigOptions globalOptions = document.Project.AnalyzerOptions.AnalyzerConfigOptionsProvider.GlobalOptions;

            // In the IDE the solution file is authoritative; fall back to walking up from the document.
            string? solutionPath = document.Project.Solution.FilePath;
            string? solutionDir = !string.IsNullOrEmpty(solutionPath)
                ? Path.GetDirectoryName(solutionPath)
                : SchemaLocator.FindSolutionDirectory(document.FilePath);

            return SchemaLocator.GetSnapshotPath(SchemaResolver.GetExplicitPath(globalOptions), solutionDir, SchemaResolver.GetDatabase(globalOptions));
        }

        public static DatabaseSchema? GetSchema(Document document) => SchemaCache.TryGet(GetSnapshotPath(document));
    }
}
