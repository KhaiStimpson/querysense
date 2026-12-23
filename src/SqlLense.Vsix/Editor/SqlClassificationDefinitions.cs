using System;
using System.ComponentModel.Composition;
using System.Windows;
using System.Windows.Media;
using Microsoft.VisualStudio.Language.StandardClassification;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text.Classification;
using Microsoft.VisualStudio.Utilities;
using SqlLense.Sql;

namespace SqlLense.Vsix.Editor
{
    /// <summary>
    /// Classification types for SQL tokens inside C# strings. They are listed under
    /// Tools &gt; Options &gt; Environment &gt; Fonts and Colors as "QuerySense - SQL ...". Defaults are the
    /// Sagaro (Gauge) preset for the theme VS starts in; <see cref="GaugePresetThemeFollower"/> keeps
    /// them in step when the theme changes. SQL string literals and operators are left unclassified so
    /// they keep the C# string color. The classification names stay "SqlLense.*": VS stores user colors
    /// under them.
    /// </summary>
    internal static class SqlClassificationDefinitions
    {
        public const string Keyword = "SqlLense.Keyword";
        public const string Identifier = "SqlLense.Identifier";
        public const string Function = "SqlLense.Function";
        public const string Variable = "SqlLense.Variable";
        public const string Number = "SqlLense.Number";
        public const string Comment = "SqlLense.Comment";

        /// <summary>The Fonts and Colors item for a token class, or null for classes QuerySense leaves uncolored.</summary>
        public static string? NameOf(SqlTokenClass tokenClass) => tokenClass switch
        {
            SqlTokenClass.Keyword => Keyword,
            SqlTokenClass.Identifier => Identifier,
            SqlTokenClass.Function => Function,
            SqlTokenClass.Variable => Variable,
            SqlTokenClass.Number => Number,
            SqlTokenClass.Comment => Comment,
            _ => null,
        };

#pragma warning disable CS0649 // Assigned by MEF.
        [Export, Name(Keyword), BaseDefinition(PredefinedClassificationTypeNames.FormalLanguage)]
        internal static ClassificationTypeDefinition? KeywordType;

        [Export, Name(Identifier), BaseDefinition(PredefinedClassificationTypeNames.FormalLanguage)]
        internal static ClassificationTypeDefinition? IdentifierType;

        [Export, Name(Function), BaseDefinition(PredefinedClassificationTypeNames.FormalLanguage)]
        internal static ClassificationTypeDefinition? FunctionType;

        [Export, Name(Variable), BaseDefinition(PredefinedClassificationTypeNames.FormalLanguage)]
        internal static ClassificationTypeDefinition? VariableType;

        [Export, Name(Number), BaseDefinition(PredefinedClassificationTypeNames.FormalLanguage)]
        internal static ClassificationTypeDefinition? NumberType;

        [Export, Name(Comment), BaseDefinition(PredefinedClassificationTypeNames.FormalLanguage)]
        internal static ClassificationTypeDefinition? CommentType;
#pragma warning restore CS0649
    }

    internal abstract class SqlFormatDefinition : ClassificationFormatDefinition
    {
        /// <summary>
        /// Defaults come from the Sagaro (Gauge) preset, light or dark for the current VS theme. Under
        /// Windows high contrast no color is set, so SQL takes the editor's own high-contrast text color.
        /// </summary>
        protected SqlFormatDefinition(string displayName, SqlTokenClass tokenClass, bool italic = false)
        {
            SqlTokenStyle style = SqlColorPresets.GetScheme(SqlColorPreset.Gauge, darkBackground: IsDarkTheme())![tokenClass];
            DisplayName = "QuerySense - SQL " + displayName;
            if (!SystemParameters.HighContrast)
            {
                ForegroundColor = Color.FromRgb(style.Foreground.R, style.Foreground.G, style.Foreground.B);
            }

            IsBold = style.Bold ? true : null;
            IsItalic = italic ? true : null;
        }

        /// <summary>
        /// Whether VS is in a dark theme, by the same rule as <see cref="SqlRgb.IsDark"/>. The tool window
        /// background follows the editor (white in Light and Blue, dark in Dark); the "text" format map is
        /// not reachable while MEF is still building format definitions.
        /// </summary>
        internal static bool IsDarkTheme()
        {
            try
            {
                if (!ThreadHelper.CheckAccess())
                {
                    return false;
                }

                System.Drawing.Color color = VSColorTheme.GetThemedColor(EnvironmentColors.ToolWindowBackgroundColorKey);
                return new SqlRgb(color.R, color.G, color.B).IsDark;
            }
            catch (Exception)
            {
                // No theme service (tests, or very early in startup): use the light variant.
                return false;
            }
        }
    }

    [Export(typeof(EditorFormatDefinition))]
    [ClassificationType(ClassificationTypeNames = SqlClassificationDefinitions.Keyword)]
    [Name(SqlClassificationDefinitions.Keyword)]
    [UserVisible(true)]
    [Order(After = Priority.High)]
    internal sealed class SqlKeywordFormat : SqlFormatDefinition
    {
        public SqlKeywordFormat() : base("Keyword", SqlTokenClass.Keyword) { }
    }

    [Export(typeof(EditorFormatDefinition))]
    [ClassificationType(ClassificationTypeNames = SqlClassificationDefinitions.Identifier)]
    [Name(SqlClassificationDefinitions.Identifier)]
    [UserVisible(true)]
    [Order(After = Priority.High)]
    internal sealed class SqlIdentifierFormat : SqlFormatDefinition
    {
        public SqlIdentifierFormat() : base("Identifier", SqlTokenClass.Identifier) { }
    }

    [Export(typeof(EditorFormatDefinition))]
    [ClassificationType(ClassificationTypeNames = SqlClassificationDefinitions.Function)]
    [Name(SqlClassificationDefinitions.Function)]
    [UserVisible(true)]
    [Order(After = Priority.High)]
    internal sealed class SqlFunctionFormat : SqlFormatDefinition
    {
        public SqlFunctionFormat() : base("Function", SqlTokenClass.Function) { }
    }

    [Export(typeof(EditorFormatDefinition))]
    [ClassificationType(ClassificationTypeNames = SqlClassificationDefinitions.Variable)]
    [Name(SqlClassificationDefinitions.Variable)]
    [UserVisible(true)]
    [Order(After = Priority.High)]
    internal sealed class SqlVariableFormat : SqlFormatDefinition
    {
        public SqlVariableFormat() : base("Variable", SqlTokenClass.Variable, italic: true) { }
    }

    [Export(typeof(EditorFormatDefinition))]
    [ClassificationType(ClassificationTypeNames = SqlClassificationDefinitions.Number)]
    [Name(SqlClassificationDefinitions.Number)]
    [UserVisible(true)]
    [Order(After = Priority.High)]
    internal sealed class SqlNumberFormat : SqlFormatDefinition
    {
        public SqlNumberFormat() : base("Number", SqlTokenClass.Number) { }
    }

    [Export(typeof(EditorFormatDefinition))]
    [ClassificationType(ClassificationTypeNames = SqlClassificationDefinitions.Comment)]
    [Name(SqlClassificationDefinitions.Comment)]
    [UserVisible(true)]
    [Order(After = Priority.High)]
    internal sealed class SqlCommentFormat : SqlFormatDefinition
    {
        public SqlCommentFormat() : base("Comment", SqlTokenClass.Comment, italic: true) { }
    }
}
