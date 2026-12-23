using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.Shell;
using SqlLense.Schema;
using SqlLense.Sql;

namespace SqlLense.Vsix.Options
{
    /// <summary>
    /// Tools &gt; Options &gt; QuerySense &gt; General. Connection settings apply to the solution that is
    /// currently open and are stored per user (never in the repository).
    /// </summary>
    [ComVisible(true)]
    [Guid("5f0b8d3e-6c2a-4c1f-9a51-2c6f7c3e9b10")]
    public sealed class SqlLenseOptionsPage : DialogPage
    {
        private const string ConnectionCategory = "Connection (current solution)";
        private const string EditorCategory = "Editor";
        private const string AliasCategory = "Editor: alias colors";
        private const string ThemeCategory = "Editor: color theme";
        private const string FormatCategory = "SQL formatting";

        [Category(ConnectionCategory)]
        [DisplayName("Solution folder")]
        [Description("Connection settings below apply to this solution only.")]
        [ReadOnly(true)]
        public string SolutionFolder { get; private set; } = "(no solution open)";

        [Category(ConnectionCategory)]
        [DisplayName("Connection string")]
        [Description("SQL Server connection string used by 'Refresh Database Schema', e.g. " +
                     "Server=localhost;Database=Shop;Integrated Security=true;TrustServerCertificate=true. " +
                     "Stored encrypted for your Windows account.")]
        public string ConnectionString { get; set; } = string.Empty;

        [Category(ConnectionCategory)]
        [DisplayName("Password")]
        [Description("Optional SQL authentication password, applied on top of the connection string. Stored encrypted.")]
        [PasswordPropertyText(true)]
        public string Password { get; set; } = string.Empty;

        [Category(ConnectionCategory)]
        [DisplayName("Database profile")]
        [Description("Snapshot name. Leave as 'default' unless projects select a database with the QuerySenseDatabase MSBuild property.")]
        public string DatabaseProfile { get; set; } = SchemaLocator.DefaultDatabaseName;

        [Category(ConnectionCategory)]
        [DisplayName("Refresh schema when the solution opens")]
        [Description("Re-read the database schema in the background every time this solution is opened.")]
        public bool RefreshOnSolutionOpen { get; set; }

        [Category(ConnectionCategory)]
        [DisplayName("Snapshot file")]
        [Description("Where the cached schema for this solution is stored.")]
        [ReadOnly(true)]
        public string SnapshotPath { get; private set; } = string.Empty;

        [Category(EditorCategory)]
        [DisplayName("SQL syntax highlighting")]
        [Description("Color SQL keywords, identifiers, variables and comments inside C# strings.")]
        public bool EnableHighlighting { get; set; } = true;

        [Category(EditorCategory)]
        [DisplayName("SQL Quick Info")]
        [Description("Show table, column and procedure details when hovering SQL inside C# strings.")]
        public bool EnableQuickInfo { get; set; } = true;

        [Category(AliasCategory)]
        [DisplayName("Color aliases")]
        [Description("Give every alias in a query its own color. Colors are generated automatically, never repeat " +
                     "within a query, and adapt to light and dark themes. Requires SQL syntax highlighting.")]
        public bool AliasColoring { get; set; } = true;

        [Category(AliasCategory)]
        [DisplayName("Alias declarations")]
        [Description("Color the alias where it is introduced: 'c' in FROM Customers c.")]
        public bool AliasDeclarations { get; set; } = true;

        [Category(AliasCategory)]
        [DisplayName("Alias references")]
        [Description("Color uses of an alias: 'c' in c.Name, ORDER BY Total, FROM RecentOrders.")]
        public bool AliasReferences { get; set; } = true;

        [Category(AliasCategory)]
        [DisplayName("Aliased table names")]
        [Description("Color the table, view or function an alias stands for in its alias's color: 'Customers' in FROM Customers c.")]
        public bool AliasedTableNames { get; set; } = true;

        [Category(AliasCategory)]
        [DisplayName("Column aliases and CTE names")]
        [Description("Also color column aliases (SUM(x) AS Total) and common table expression names (WITH Recent AS ...). " +
                     "When off, only table aliases are colored.")]
        public bool ColumnAndCteAliases { get; set; } = true;

        [Category(ThemeCategory)]
        [DisplayName("Apply color preset")]
        [Description("Pick a preset and press OK to write its colors into the 'QuerySense - SQL \u2026' entries under " +
                     "Environment > Fonts and Colors, where you can still change single colors. Sagaro (Gauge) switches " +
                     "between its light and dark colors when you change theme; other presets use the variant for the " +
                     "current theme, so apply them again after switching.")]
        [TypeConverter(typeof(EnumDescriptionConverter<SqlColorPreset>))]
        public SqlColorPreset ColorPreset { get; set; } = SqlColorPreset.Custom;

        [Category(ThemeCategory)]
        [DisplayName("Last applied preset")]
        [Description("The preset most recently written to Fonts and Colors.")]
        [ReadOnly(true)]
        public string LastAppliedPreset { get; private set; } = string.Empty;

        [Category(FormatCategory)]
        [DisplayName("Keyword case")]
        [Description("Case of keywords and built-in functions (SELECT, GETDATE) in Format SQL and Copy SQL with Parameters.")]
        public SqlKeywordCase KeywordCase { get; set; } = SqlKeywordCase.Upper;

        [Category(FormatCategory)]
        [DisplayName("Indent size")]
        [Description("Spaces per indentation level, from 1 to 16.")]
        public int IndentSize { get; set; } = 4;

        [Category(FormatCategory)]
        [DisplayName("Leading commas")]
        [Description("Start each line of a multi-line list with its comma (, Name) instead of ending the line with it.")]
        public bool LeadingCommas { get; set; }

        [Category(FormatCategory)]
        [DisplayName("Clause bodies on their own line")]
        [Description("Put what follows SELECT, FROM, WHERE, ... on the next line, indented one level. When off, it stays on the keyword's line.")]
        public bool IndentClauseBodies { get; set; }

        [Category(FormatCategory)]
        [DisplayName("Align clause bodies")]
        [Description("Line up the bodies of SELECT, FROM, WHERE, ... in one column. Ignored when clause bodies are on their own line.")]
        public bool AlignClauseBodies { get; set; }

        [Category(FormatCategory)]
        [DisplayName("One column per line")]
        [Description("Put each column of a SELECT list on its own line.")]
        public bool ColumnsOnSeparateLines { get; set; } = true;

        [Category(FormatCategory)]
        [DisplayName("One condition per line")]
        [Description("Put each AND/OR condition of a WHERE clause on its own line.")]
        public bool ConditionsOnSeparateLines { get; set; } = true;

        [Category(FormatCategory)]
        [DisplayName("JOIN on a new line")]
        [Description("Start each JOIN on its own line.")]
        public bool NewLineBeforeJoin { get; set; } = true;

        [Category(FormatCategory)]
        [DisplayName("ON on a new line")]
        [Description("Put the ON condition of a JOIN on its own line.")]
        public bool NewLineBeforeOn { get; set; }

        public override void LoadSettingsFromStorage()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            EditorSettings editor = SqlLenseSettings.LoadEditorSettings();
            EnableHighlighting = editor.Highlighting;
            EnableQuickInfo = editor.QuickInfo;
            AliasColoring = editor.AliasColoring;
            AliasDeclarations = editor.AliasDeclarations;
            AliasReferences = editor.AliasReferences;
            AliasedTableNames = editor.AliasedTableNames;
            ColumnAndCteAliases = editor.ColumnAndCteAliases;
            KeywordCase = editor.Format.KeywordCase;
            IndentSize = editor.Format.IndentSize;
            LeadingCommas = editor.Format.LeadingCommas;
            IndentClauseBodies = editor.Format.IndentClauseBodies;
            AlignClauseBodies = editor.Format.AlignClauseBodies;
            ColumnsOnSeparateLines = editor.Format.ColumnsOnSeparateLines;
            ConditionsOnSeparateLines = editor.Format.ConditionsOnSeparateLines;
            NewLineBeforeJoin = editor.Format.NewLineBeforeJoin;
            NewLineBeforeOn = editor.Format.NewLineBeforeOn;

            // The picker always opens on "Custom" so choosing any preset, even the last one, applies it.
            ColorPreset = SqlColorPreset.Custom;
            LastAppliedPreset = editor.LastAppliedPreset == SqlColorPreset.Custom
                ? "(none)"
                : EnumDescriptionConverter<SqlColorPreset>.Describe(editor.LastAppliedPreset);

            string? solutionDir = SolutionInfo.GetSolutionDirectory();
            if (solutionDir == null)
            {
                SolutionFolder = "(no solution open)";
                SnapshotPath = string.Empty;
                ConnectionString = Password = string.Empty;
                DatabaseProfile = SchemaLocator.DefaultDatabaseName;
                RefreshOnSolutionOpen = false;
                return;
            }

            SolutionSettings settings = SqlLenseSettings.Load(solutionDir);
            SolutionFolder = solutionDir;
            ConnectionString = settings.ConnectionString;
            Password = settings.Password;
            DatabaseProfile = settings.DatabaseProfile;
            RefreshOnSolutionOpen = settings.RefreshOnSolutionOpen;
            SnapshotPath = SchemaLocator.GetSnapshotPath(null, solutionDir, settings.DatabaseProfile) ?? string.Empty;
        }

        public override void SaveSettingsToStorage()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            SqlColorPreset lastApplied = SqlLenseSettings.LastAppliedPreset;
            if (ColorPreset != SqlColorPreset.Custom)
            {
                SqlColorPresetApplier.Apply(ColorPreset);
                lastApplied = ColorPreset;
                LastAppliedPreset = EnumDescriptionConverter<SqlColorPreset>.Describe(ColorPreset);
                ColorPreset = SqlColorPreset.Custom;
            }

            SqlLenseSettings.SaveEditorSettings(new EditorSettings
            {
                Highlighting = EnableHighlighting,
                QuickInfo = EnableQuickInfo,
                AliasColoring = AliasColoring,
                AliasDeclarations = AliasDeclarations,
                AliasReferences = AliasReferences,
                AliasedTableNames = AliasedTableNames,
                ColumnAndCteAliases = ColumnAndCteAliases,
                LastAppliedPreset = lastApplied,
                Format = new SqlFormatOptions
                {
                    KeywordCase = KeywordCase,
                    IndentSize = Math.Max(1, Math.Min(16, IndentSize)),
                    LeadingCommas = LeadingCommas,
                    IndentClauseBodies = IndentClauseBodies,
                    AlignClauseBodies = AlignClauseBodies,
                    ColumnsOnSeparateLines = ColumnsOnSeparateLines,
                    ConditionsOnSeparateLines = ConditionsOnSeparateLines,
                    NewLineBeforeJoin = NewLineBeforeJoin,
                    NewLineBeforeOn = NewLineBeforeOn,
                },
            });

            string? solutionDir = SolutionInfo.GetSolutionDirectory();
            if (solutionDir == null)
            {
                return;
            }

            SqlLenseSettings.Save(solutionDir, new SolutionSettings
            {
                ConnectionString = ConnectionString?.Trim() ?? string.Empty,
                Password = Password ?? string.Empty,
                DatabaseProfile = DatabaseProfile,
                RefreshOnSolutionOpen = RefreshOnSolutionOpen,
            });
            SnapshotPath = SchemaLocator.GetSnapshotPath(null, solutionDir, DatabaseProfile) ?? string.Empty;
        }
    }
}
