# Changelog

## Unreleased

## 0.2.0 - 2026-12-11

### Renamed: SqlLense is now Sagaro QuerySense

- The extension is listed as **Sagaro QuerySense** by **Sagaro**. In Visual Studio it appears as
  **QuerySense**: *Tools > QuerySense: Refresh Database Schema*, *Tools > Options > QuerySense*, the
  *QuerySense* Output pane, and *QuerySense - SQL …* under Fonts and Colors.
- It's still the same extension (same identity), so it updates in place, and your settings, saved
  connections and Fonts and Colors customizations are kept.
- **Action needed for `.editorconfig` category rules.** The diagnostic category changed from `SqlLense`
  to `QuerySense`, and a category can't have an alias. Change
  `dotnet_analyzer_diagnostic.category-SqlLense.severity` to
  `dotnet_analyzer_diagnostic.category-QuerySense.severity`. Rules set per id (`SQLL001`–`SQLL007`) are
  unaffected.
- **Action needed: refresh the schema once.** Snapshots now live in
  `%LOCALAPPDATA%\Sagaro\QuerySense\schemas`. The old `%LOCALAPPDATA%\SqlLense` folder isn't read,
  moved or deleted, and you can delete it. Run *Refresh Database Schema* (or `querysense refresh`) once
  after upgrading. If you pin the folder with an environment variable or `QuerySenseSchemaPath`, nothing
  changes. Update the extension and the CLI together, or they won't share the default folder.
- New names, with the old ones still accepted as deprecated aliases:
  - ignore comment `querysense:ignore` (old: `sqllense:ignore`, `sqllense-ignore`); the quick fix now
    inserts `/* querysense:ignore */`;
  - environment variables `QUERYSENSE_SCHEMA_DIR` and `QUERYSENSE_CONNECTION` (old: `SQLLENSE_*`);
  - MSBuild properties `QuerySenseEnabled`, `QuerySenseSchemaPath` and `QuerySenseDatabase` (old:
    `SqlLense*`).
- NuGet packages are now `Sagaro.QuerySense` (was `SqlLense`) and `Sagaro.QuerySense.Cli` (was
  `SqlLense.Cli`), and the command is `querysense` (was `sqllense`). Existing references to the old
  packages keep working but get no updates.
- The SQL Server application name, shown to DBAs in `sys.dm_exec_sessions`, is now
  `Sagaro QuerySense`.
- The diagnostic help link points at `github.com/KhaiStimpson/querysense`.

### Colors

- **New default: Sagaro (Gauge).** SQL colors now come from the Gauge design kit's syntax colors, with
  separate light and dark values, and switch by themselves when you change between a light and a dark
  theme. If you never changed the SQL colors, you'll see the new colors after updating. To go back,
  apply **Mid-tone (previous default)** under *Tools > Options > QuerySense > General > Apply color
  preset*. If you applied a preset or edited a color yourself, nothing changes.
- **Every preset now meets WCAG AA contrast (4.5:1)** on the default Light, Blue and Dark editors. The
  old default (now *Mid-tone (previous default)*) gets a darker light variant, and the colors that fell
  short in *SSMS-like*, *DataGrip / JetBrains*, *Dracula* and *Solarized* are slightly darker or lighter,
  with the same hues. Presets write their colors once, so if you already use one of these, apply it
  again to get the adjusted colors.
- Under Windows high contrast, SQL and alias colors use the editor's high-contrast colors.

### Other

- Help > About shows the real version (it said 0.1.0) and the QuerySense icon, which also appears in
  Extensions > Manage Extensions and on the NuGet packages.
- While a schema refresh runs, the status bar shows "QuerySense: Reading the database schema…" only if it
  takes longer than 300 ms, and then for at least 400 ms, so quick refreshes don't flicker.
