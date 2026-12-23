using System;
using System.Collections.Generic;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text.Classification;
using Microsoft.VisualStudio.TextManager.Interop;
using SqlLense.Sql;
using SqlLense.Vsix.Editor;

namespace SqlLense.Vsix.Options;

/// <summary>
/// Writes a preset into the "QuerySense - SQL ..." items under Tools &gt; Options &gt; Environment &gt;
/// Fonts and Colors, so users can still adjust single colors afterwards. The light or dark variant is
/// chosen from the current editor background.
/// </summary>
internal static class SqlColorPresetApplier
{
    // Fonts and Colors category "Text Editor".
    private static readonly Guid TextEditorCategory = new("A27B4E24-A735-4D1D-B8E7-9716E1E3D8E0");

    /// <summary>The first default's colors (keyword ... comment), before any preset was adjusted.</summary>
    private static readonly string[] OriginalDefaults = { "3E8EDE", "1FA09A", "B06AC8", "C77C1E", "3A9A5C", "6A8F5A" };

    /// <summary>
    /// False when Fonts and Colors cannot be read or written, for example while Visual Studio shuts down.
    /// Colors are optional, so callers carry on without them.
    /// </summary>
    public static bool IsAvailable
    {
        get
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return GetStorage() != null;
        }
    }

    /// <returns>False when Visual Studio could not provide Fonts and Colors, so nothing was written.</returns>
    public static bool Apply(SqlColorPreset preset)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (ServiceProvider.GlobalProvider.GetService(typeof(SComponentModel)) is not IComponentModel componentModel)
        {
            return false;
        }

        IEditorFormatMap editorFormatMap = componentModel.GetService<IEditorFormatMapService>().GetEditorFormatMap("text");
        return Apply(preset, SqlAliasClassifications.GetBackground(editorFormatMap).IsDark);
    }

    /// <returns>False when Visual Studio could not provide Fonts and Colors, so nothing was written.</returns>
    public static bool Apply(SqlColorPreset preset, bool darkBackground)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        IReadOnlyDictionary<SqlTokenClass, SqlTokenStyle>? scheme = SqlColorPresets.GetScheme(preset, darkBackground);
        if (scheme == null)
        {
            return true;
        }

        IVsFontAndColorStorage? storage = GetStorage();
        if (storage == null)
        {
            return false;
        }

        Guid category = TextEditorCategory;
        ErrorHandler.ThrowOnFailure(storage.OpenCategory(
            ref category,
            (uint)(__FCSTORAGEFLAGS.FCSF_LOADDEFAULTS | __FCSTORAGEFLAGS.FCSF_PROPAGATECHANGES)));
        try
        {
            foreach (KeyValuePair<SqlTokenClass, SqlTokenStyle> entry in scheme)
            {
                string? name = SqlClassificationDefinitions.NameOf(entry.Key);
                if (name == null)
                {
                    continue;
                }

                // Start from the stored item so its background and other flags are kept.
                ColorableItemInfo[] item = new ColorableItemInfo[1];
                if (storage.GetItem(name, item) != VSConstants.S_OK)
                {
                    item[0] = new ColorableItemInfo();
                }

                SqlRgb color = entry.Value.Foreground;
                item[0].bForegroundValid = 1;
                item[0].crForeground = ToColorRef(color);
                item[0].bFontFlagsValid = 1;
                item[0].dwFontFlags = entry.Value.Bold
                    ? item[0].dwFontFlags | (uint)FONTFLAGS.FF_BOLD
                    : item[0].dwFontFlags & ~(uint)FONTFLAGS.FF_BOLD;
                ErrorHandler.ThrowOnFailure(storage.SetItem(name, item));
            }
        }
        finally
        {
            storage.CloseCategory();
        }

        if (preset == SqlColorPreset.Gauge)
        {
            SqlLenseSettings.GaugeAppliedDark = darkBackground;
        }

        return true;
    }

    /// <summary>
    /// True when none of the six token items holds a color the user chose: each one is either not
    /// stored at all or still the first default's color. False when that cannot be read.
    /// </summary>
    public static bool HasOnlyOriginalDefaults()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        IVsFontAndColorStorage? storage = GetStorage();
        if (storage == null)
        {
            return false;
        }

        Guid category = TextEditorCategory;

        // Without FCSF_LOADDEFAULTS only what the user (or a preset) stored is returned.
        ErrorHandler.ThrowOnFailure(storage.OpenCategory(ref category, (uint)__FCSTORAGEFLAGS.FCSF_READONLY));
        try
        {
            for (int i = 0; i < SqlColorPresets.StyledClasses.Count; i++)
            {
                string? name = SqlClassificationDefinitions.NameOf(SqlColorPresets.StyledClasses[i]);
                ColorableItemInfo[] item = new ColorableItemInfo[1];
                if (name == null || storage.GetItem(name, item) != VSConstants.S_OK || item[0].bForegroundValid == 0)
                {
                    continue;
                }

                SqlRgb original = SqlRgb.FromHex(OriginalDefaults[i]);
                uint stored = item[0].crForeground;
                if ((stored & 0xFF000000) != 0 ||
                    (stored & 0x00FFFFFF) != ToColorRef(original))
                {
                    return false;
                }
            }

            return true;
        }
        finally
        {
            storage.CloseCategory();
        }
    }

    private static IVsFontAndColorStorage? GetStorage()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return ServiceProvider.GlobalProvider.GetService(typeof(SVsFontAndColorStorage)) as IVsFontAndColorStorage;
    }

    /// <summary>The Win32 COLORREF (0x00BBGGRR) that Fonts and Colors stores.</summary>
    private static uint ToColorRef(SqlRgb color) => (uint)(color.R | (color.G << 8) | (color.B << 16));
}
