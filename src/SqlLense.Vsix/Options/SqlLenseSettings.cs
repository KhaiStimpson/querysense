using System;
using System.Security.Cryptography;
using System.Text;
using Microsoft.VisualStudio.Settings;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Settings;
using SqlLense.Schema;
using SqlLense.Sql;

namespace SqlLense.Vsix.Options
{
    /// <summary>Connection settings for one solution.</summary>
    internal sealed class SolutionSettings
    {
        public string ConnectionString { get; set; } = string.Empty;

        /// <summary>Kept apart from the connection string so it can be masked in the UI.</summary>
        public string Password { get; set; } = string.Empty;

        /// <summary>Snapshot name; matches the <c>QuerySenseDatabase</c> MSBuild property (or the deprecated <c>SqlLenseDatabase</c>). "default" for single-database solutions.</summary>
        public string DatabaseProfile { get; set; } = SchemaLocator.DefaultDatabaseName;

        public bool RefreshOnSolutionOpen { get; set; }

        public bool IsConfigured => !string.IsNullOrWhiteSpace(ConnectionString);
    }

    /// <summary>Editor settings, shared by every solution.</summary>
    internal sealed class EditorSettings
    {
        public bool Highlighting { get; set; } = true;

        public bool QuickInfo { get; set; } = true;

        public bool AliasColoring { get; set; } = true;

        public bool AliasDeclarations { get; set; } = true;

        public bool AliasReferences { get; set; } = true;

        public bool AliasedTableNames { get; set; } = true;

        public bool ColumnAndCteAliases { get; set; } = true;

        /// <summary>The preset most recently written to Fonts and Colors.</summary>
        public SqlColorPreset LastAppliedPreset { get; set; } = SqlColorPreset.Custom;

        /// <summary>Layout for Format SQL and Copy SQL with Parameters.</summary>
        public SqlFormatOptions Format { get; set; } = new SqlFormatOptions();

        public SqlAliasParts AliasParts => !AliasColoring ? SqlAliasParts.None :
            (AliasDeclarations ? SqlAliasParts.Declarations : 0) |
            (AliasReferences ? SqlAliasParts.References : 0) |
            (AliasedTableNames ? SqlAliasParts.AliasedObjects : 0) |
            (ColumnAndCteAliases ? SqlAliasParts.ColumnAndCteAliases : 0);
    }

    /// <summary>
    /// Per-user settings in the Visual Studio settings store. Connection settings are keyed by solution
    /// folder (the same key the snapshot uses), and secrets are encrypted with DPAPI for the current
    /// Windows user. Nothing is written to the repository.
    /// </summary>
    internal static class SqlLenseSettings
    {
        // Internal store names from before the rename to QuerySense. Never shown to users; changing the
        // root or the entropy would lose every saved setting and connection.
        private const string Root = "SqlLense";
        private const string EditorCollection = Root + "\\Editor";
        private static readonly byte[] s_entropy = Encoding.UTF8.GetBytes("SqlLense.ConnectionSettings.v1");

        private static volatile EditorSettings s_editor = new EditorSettings();
        private static bool s_editorLoaded;

        /// <summary>Read by editor components on any thread; refreshed when the options page is saved.</summary>
        public static bool HighlightingEnabled => s_editor.Highlighting;

        public static bool QuickInfoEnabled => s_editor.QuickInfo;

        public static SqlAliasParts AliasParts => s_editor.AliasParts;

        public static SqlColorPreset LastAppliedPreset => s_editor.LastAppliedPreset;

        /// <summary>Raised on the UI thread when the editor settings were loaded or saved.</summary>
        public static event EventHandler? EditorSettingsChanged;

        /// <summary>Loads the settings if nothing has yet: the package only loads once a solution is open.</summary>
        public static void EnsureEditorSettingsLoaded()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!s_editorLoaded)
            {
                LoadEditorSettings();
            }
        }

        public static EditorSettings LoadEditorSettings()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            WritableSettingsStore store = GetStore();
            EditorSettings settings = new EditorSettings
            {
                Highlighting = store.GetBoolean(EditorCollection, "Highlighting", true),
                QuickInfo = store.GetBoolean(EditorCollection, "QuickInfo", true),
                AliasColoring = store.GetBoolean(EditorCollection, "AliasColoring", true),
                AliasDeclarations = store.GetBoolean(EditorCollection, "AliasDeclarations", true),
                AliasReferences = store.GetBoolean(EditorCollection, "AliasReferences", true),
                AliasedTableNames = store.GetBoolean(EditorCollection, "AliasedTableNames", true),
                ColumnAndCteAliases = store.GetBoolean(EditorCollection, "ColumnAndCteAliases", true),
                LastAppliedPreset = Enum.TryParse<SqlColorPreset>(store.GetString(EditorCollection, "LastAppliedPreset", string.Empty), out SqlColorPreset preset)
                    ? preset
                    : SqlColorPreset.Custom,
                Format = LoadFormatOptions(store),
            };
            SetCurrent(settings);
            return settings;
        }

        private static void SetCurrent(EditorSettings settings)
        {
            s_editor = settings;
            s_editorLoaded = true;
            SqlFormatOptions.Current = settings.Format;
            EditorSettingsChanged?.Invoke(null, EventArgs.Empty);
        }

        public static void SaveEditorSettings(EditorSettings settings)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            WritableSettingsStore store = GetStore();
            EnsureCollection(store, EditorCollection);
            store.SetBoolean(EditorCollection, "Highlighting", settings.Highlighting);
            store.SetBoolean(EditorCollection, "QuickInfo", settings.QuickInfo);
            store.SetBoolean(EditorCollection, "AliasColoring", settings.AliasColoring);
            store.SetBoolean(EditorCollection, "AliasDeclarations", settings.AliasDeclarations);
            store.SetBoolean(EditorCollection, "AliasReferences", settings.AliasReferences);
            store.SetBoolean(EditorCollection, "AliasedTableNames", settings.AliasedTableNames);
            store.SetBoolean(EditorCollection, "ColumnAndCteAliases", settings.ColumnAndCteAliases);
            store.SetString(EditorCollection, "LastAppliedPreset", settings.LastAppliedPreset.ToString());
            SaveFormatOptions(store, settings.Format);
            SetCurrent(settings);
        }

        private static SqlFormatOptions LoadFormatOptions(WritableSettingsStore store)
        {
            SqlFormatOptions defaults = new SqlFormatOptions();
            return new SqlFormatOptions
            {
                KeywordCase = Enum.TryParse<SqlKeywordCase>(store.GetString(EditorCollection, "Format.KeywordCase", string.Empty), out SqlKeywordCase keywordCase)
                    ? keywordCase
                    : defaults.KeywordCase,
                IndentSize = store.GetInt32(EditorCollection, "Format.IndentSize", defaults.IndentSize),
                LeadingCommas = store.GetBoolean(EditorCollection, "Format.LeadingCommas", defaults.LeadingCommas),
                IndentClauseBodies = store.GetBoolean(EditorCollection, "Format.IndentClauseBodies", defaults.IndentClauseBodies),
                AlignClauseBodies = store.GetBoolean(EditorCollection, "Format.AlignClauseBodies", defaults.AlignClauseBodies),
                ColumnsOnSeparateLines = store.GetBoolean(EditorCollection, "Format.ColumnsOnSeparateLines", defaults.ColumnsOnSeparateLines),
                ConditionsOnSeparateLines = store.GetBoolean(EditorCollection, "Format.ConditionsOnSeparateLines", defaults.ConditionsOnSeparateLines),
                NewLineBeforeJoin = store.GetBoolean(EditorCollection, "Format.NewLineBeforeJoin", defaults.NewLineBeforeJoin),
                NewLineBeforeOn = store.GetBoolean(EditorCollection, "Format.NewLineBeforeOn", defaults.NewLineBeforeOn),
            };
        }

        private static void SaveFormatOptions(WritableSettingsStore store, SqlFormatOptions format)
        {
            store.SetString(EditorCollection, "Format.KeywordCase", format.KeywordCase.ToString());
            store.SetInt32(EditorCollection, "Format.IndentSize", format.IndentSize);
            store.SetBoolean(EditorCollection, "Format.LeadingCommas", format.LeadingCommas);
            store.SetBoolean(EditorCollection, "Format.IndentClauseBodies", format.IndentClauseBodies);
            store.SetBoolean(EditorCollection, "Format.AlignClauseBodies", format.AlignClauseBodies);
            store.SetBoolean(EditorCollection, "Format.ColumnsOnSeparateLines", format.ColumnsOnSeparateLines);
            store.SetBoolean(EditorCollection, "Format.ConditionsOnSeparateLines", format.ConditionsOnSeparateLines);
            store.SetBoolean(EditorCollection, "Format.NewLineBeforeJoin", format.NewLineBeforeJoin);
            store.SetBoolean(EditorCollection, "Format.NewLineBeforeOn", format.NewLineBeforeOn);
        }

        /// <summary>Records a preset written to Fonts and Colors outside the options page.</summary>
        public static void SaveLastAppliedPreset(SqlColorPreset preset)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            WritableSettingsStore store = GetStore();
            EnsureCollection(store, EditorCollection);
            store.SetString(EditorCollection, "LastAppliedPreset", preset.ToString());
            EditorSettings settings = s_editor;
            s_editor = new EditorSettings
            {
                Highlighting = settings.Highlighting,
                QuickInfo = settings.QuickInfo,
                AliasColoring = settings.AliasColoring,
                AliasDeclarations = settings.AliasDeclarations,
                AliasReferences = settings.AliasReferences,
                AliasedTableNames = settings.AliasedTableNames,
                ColumnAndCteAliases = settings.ColumnAndCteAliases,
                LastAppliedPreset = preset,
                Format = settings.Format,
            };
        }

        /// <summary>
        /// Whether the one-time switch to the Sagaro (Gauge) default has run. Set even when it left the
        /// colors alone, so a user's own colors are never overwritten later.
        /// </summary>
        public static bool GaugeDefaultSeeded
        {
            get
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                return GetStore().GetBoolean(EditorCollection, "GaugeDefaultSeeded", false);
            }

            set
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                WritableSettingsStore store = GetStore();
                EnsureCollection(store, EditorCollection);
                store.SetBoolean(EditorCollection, "GaugeDefaultSeeded", value);
            }
        }

        /// <summary>Whether Gauge was last applied for a dark theme; null when that was never recorded.</summary>
        public static bool? GaugeAppliedDark
        {
            get
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                WritableSettingsStore store = GetStore();
                return store.CollectionExists(EditorCollection) && store.PropertyExists(EditorCollection, "GaugeAppliedDark")
                    ? store.GetBoolean(EditorCollection, "GaugeAppliedDark")
                    : null;
            }

            set
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                WritableSettingsStore store = GetStore();
                EnsureCollection(store, EditorCollection);
                store.SetBoolean(EditorCollection, "GaugeAppliedDark", value == true);
            }
        }

        public static SolutionSettings Load(string solutionDir)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            WritableSettingsStore store = GetStore();
            string collection = SolutionCollection(solutionDir);
            if (!store.CollectionExists(collection))
            {
                return new SolutionSettings();
            }

            return new SolutionSettings
            {
                ConnectionString = Unprotect(store.GetString(collection, "ConnectionString", string.Empty)),
                Password = Unprotect(store.GetString(collection, "Password", string.Empty)),
                DatabaseProfile = store.GetString(collection, "DatabaseProfile", SchemaLocator.DefaultDatabaseName),
                RefreshOnSolutionOpen = store.GetBoolean(collection, "RefreshOnSolutionOpen", false),
            };
        }

        public static void Save(string solutionDir, SolutionSettings settings)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            WritableSettingsStore store = GetStore();
            string collection = SolutionCollection(solutionDir);
            EnsureCollection(store, collection);
            store.SetString(collection, "SolutionDir", solutionDir);
            store.SetString(collection, "ConnectionString", Protect(settings.ConnectionString));
            store.SetString(collection, "Password", Protect(settings.Password));
            store.SetString(collection, "DatabaseProfile", SchemaLocator.NormalizeDatabaseName(settings.DatabaseProfile));
            store.SetBoolean(collection, "RefreshOnSolutionOpen", settings.RefreshOnSolutionOpen);
        }

        private static string SolutionCollection(string solutionDir) =>
            Root + "\\Solutions\\" + SchemaLocator.GetSolutionKey(solutionDir);

        private static WritableSettingsStore GetStore() =>
            new ShellSettingsManager(ServiceProvider.GlobalProvider).GetWritableSettingsStore(SettingsScope.UserSettings);

        private static void EnsureCollection(WritableSettingsStore store, string collection)
        {
            if (!store.CollectionExists(collection))
            {
                store.CreateCollection(collection);
            }
        }

        private static string Protect(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            byte[] bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(value), s_entropy, DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(bytes);
        }

        private static string Unprotect(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            try
            {
                byte[] bytes = ProtectedData.Unprotect(Convert.FromBase64String(value), s_entropy, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(bytes);
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
                // Written by another Windows user or corrupted: treat as not configured.
                return string.Empty;
            }
        }
    }
}
