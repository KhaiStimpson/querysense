using System;
using System.Linq;
using System.Windows;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text.Classification;
using SqlLense.Sql;
using SqlLense.Vsix.Options;
using Task = System.Threading.Tasks.Task;

namespace SqlLense.Vsix.Editor
{
    /// <summary>
    /// Keeps the Sagaro (Gauge) preset in step with the VS theme. Presets write fixed colors into Fonts and
    /// Colors, so after a switch between a light and a dark theme this writes Gauge's other variant, but only
    /// while Gauge is the last applied preset. Other presets are left alone, and nothing is written under
    /// Windows high contrast.
    /// </summary>
    internal sealed class GaugePresetThemeFollower
    {
        private const string BackgroundItem = "TextView Background";

        private readonly IEditorFormatMap _editorFormatMap;
        private bool _dark;

        private GaugePresetThemeFollower(IEditorFormatMap editorFormatMap)
        {
            _editorFormatMap = editorFormatMap;
            _dark = SqlAliasClassifications.GetBackground(editorFormatMap).IsDark;
        }

        /// <summary>
        /// Runs the one-time switch to the Gauge default, re-applies Gauge if the theme changed while VS was
        /// closed, and starts following theme switches. Call once, on the UI thread, when the package loads.
        /// </summary>
        public static GaugePresetThemeFollower Start(IEditorFormatMapService editorFormatMaps)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var follower = new GaugePresetThemeFollower(editorFormatMaps.GetEditorFormatMap("text"));
            follower.SeedGaugeDefault();
            follower.ReapplyIfThemeChanged();
            follower._editorFormatMap.FormatMappingChanged += follower.OnFormatMappingChanged;
            return follower;
        }

        /// <summary>
        /// Moves users who never chose colors onto Gauge: the last preset is Custom (none) or the old
        /// default, and none of the six items holds a color other than the old default's. Runs once; a
        /// user's own colors are never overwritten.
        /// </summary>
        private void SeedGaugeDefault()
        {
            if (SqlLenseSettings.GaugeDefaultSeeded)
            {
                return;
            }

            try
            {
                var last = SqlLenseSettings.LastAppliedPreset;
                if ((last == SqlColorPreset.Custom || last == SqlColorPreset.SqlLense) &&
                    !SystemParameters.HighContrast &&
                    SqlColorPresetApplier.HasOnlyOriginalDefaults())
                {
                    SqlColorPresetApplier.Apply(SqlColorPreset.Gauge, _dark);
                    SqlLenseSettings.SaveLastAppliedPreset(SqlColorPreset.Gauge);
                }
            }
            finally
            {
                SqlLenseSettings.GaugeDefaultSeeded = true;
            }
        }

        /// <summary>
        /// Applying Gauge again would undo colors the user changed since, so it only happens when the last
        /// time was for the other theme.
        /// </summary>
        private void ReapplyIfThemeChanged()
        {
            if (SqlLenseSettings.GaugeAppliedDark is not { } appliedDark)
            {
                // Applied by a version that did not record the theme.
                SqlLenseSettings.GaugeAppliedDark = _dark;
            }
            else if (appliedDark != _dark)
            {
                ReapplyIfGauge();
            }
        }

        private void ReapplyIfGauge()
        {
            if (SqlLenseSettings.LastAppliedPreset == SqlColorPreset.Gauge && !SystemParameters.HighContrast)
            {
                SqlColorPresetApplier.Apply(SqlColorPreset.Gauge, _dark);
            }
        }

        private void OnFormatMappingChanged(object sender, FormatItemsEventArgs e)
        {
            if (!e.ChangedItems.Contains(BackgroundItem))
            {
                return;
            }

            var dark = SqlAliasClassifications.GetBackground(_editorFormatMap).IsDark;
            if (dark == _dark)
            {
                return;
            }

            _dark = dark;

            // Write outside the format map's change notification: Apply itself changes the format map.
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await Task.Yield();
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                ReapplyIfGauge();
            }).FileAndForget("SqlLense/GaugeThemeFollower");
        }
    }
}
