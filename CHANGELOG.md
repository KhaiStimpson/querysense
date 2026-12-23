# Changelog

## 0.3.2 - 2026-12-24

### Fixed: SQL checks and completion

- No more false errors for: `ORDER BY` on a selected column that several joined tables have; tables the
  script creates (`CREATE TABLE`, `SELECT INTO`, `ALTER TABLE #t ADD`); `OUTPUT ... INTO` columns; the same
  CTE name in two statements; `inserted` and `deleted` in triggers; synonyms for procedures and table
  functions; `UPDATE T ... FROM T alias`; `ORDER BY` after `UNION` in an `INSERT`; XML `nodes()` calls; and
  subqueries whose select list has an interpolation hole.
- `x.*` reports an unknown alias `x`, and `ORDER BY` after `UNION` reports a column no `SELECT` has.
- Dapper's `WHERE Id IN @ids` is no longer a syntax error, and the rest of such a query is checked.
- A snapshot that is locked on the first read is read again, not ignored until it changes.
- Completion after `EXEC [dbo].` offers procedures, and completing inside `[brackets]` replaces the `]`.
- Alias coloring: `ORDER BY` inside `OVER (...)` is no longer colored as a select alias, and aliases named
  `target` or `source` are colored while the SQL is incomplete.

### Fixed: string conversion, fixes and Copy SQL

- Converting or formatting a string keeps its value when a hole has an escaped format (`{t:hh\\:mm}`), when
  the text has lines of only spaces, and when it uses `string.Concat(list)`. `string.Format` is not converted
  when its arguments are an array variable, or when it repeats an argument that is a call.
- Completion and *Change to* put names that need it in brackets: `[Order Details]`, `[Order]`.
- Text appended to an empty string (`var sql = ""; sql += ...`) is colored from its first word.
- Completion, Quick Info and Copy SQL read the deprecated `SqlLenseSchemaPath` and `SqlLenseDatabase` too.
- Copy SQL finds parameters in top-level programs, inherited properties and lists in `DynamicParameters`. It
  no longer takes a source column for the value, breaks on multi-line C#, rounds decimal constants, or
  declares types that SQL Server does not allow for variables.

### Fixed: Visual Studio and the CLI

- Colors you change under *Fonts and Colors* are kept when Visual Studio restarts. The Gauge preset is only
  applied again when the theme has switched between light and dark.
- SQL is colored in files that Visual Studio reopens with a solution, not only after the first edit.
- If Visual Studio cannot provide *Fonts and Colors*, the commands still load and the other options are saved.
- Editor settings apply to files that are already open, and to files opened without a solution.
- Opening another solution during a schema refresh no longer skips the new solution's refresh on open.
- `querysense` rejects unknown options, so a typo such as `--databse` no longer overwrites the default
  snapshot. `--solution` also takes the solution file, and `--help` works after a command.
- Refreshing the schema reads CLR aggregates, which were reported as unknown functions.

## 0.3.1 - 2026-12-16

- Sagaro QuerySense is now MIT licensed. `LICENSE` and `THIRD-PARTY-NOTICES.md` ship in the `.vsix`
  and both NuGet packages, and the packages declare `MIT` as their licence.

## 0.3.0 - 2026-12-16

### New: format, convert and copy SQL strings

- **Format SQL** (light bulb on any SQL string) lays out the SQL and rewrites the string as a raw
  `"""` literal on C# 11 and later, or as `@"..."` before that. Interpolation holes and concatenated
  values stay where they were, and comments are kept. Statements end with a semicolon only if the
  SQL already used them, so SQL that EF Core wraps as a subquery keeps working. A piece of a string
  built up with `+=` or a `StringBuilder` is not formatted.
- **Convert SQL to raw string literal** and **Convert SQL to verbatim string literal** join a `+`
  concatenation, `string.Concat` or `string.Format` into one literal. Values become `{holes}`
  (`string.Format` alignment and format are kept), and quotes and braces are escaped.
- **Copy SQL with parameters** (light bulb, or right-click > *QuerySense: Copy SQL with Parameters*)
  copies the formatted SQL with a typed `DECLARE` for each parameter, ready to run in a query window.
  The type comes from an explicit `SqlDbType`/`DbType`, then from the column or procedure parameter the
  value is compared with, assigned to or passed to, then from the C# type of the Dapper parameter
  object, `AddWithValue` value or interpolated value. Values that the C# code inserts into the SQL text
  become variables; table names and text inside quotes stay as `{expression}` with a TODO line.
- *Tools > Options > QuerySense > SQL formatting* sets keyword case, indent size, leading commas,
  clause layout, and line breaks for columns, conditions, JOIN and ON.

### Fixed

- `querysense refresh` crashed with "Globalization Invariant Mode is not supported" before
  connecting, because the CLI ran in invariant globalization mode, which Microsoft.Data.SqlClient
  does not support. It now runs with normal globalization.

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
