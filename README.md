# Sagaro QuerySense

[![Proudly Vibe Coded - Neon Flame](https://vibecoded.fyi/badges/terminal/main/proudly-vibe-coded-neon-flame.svg)](https://vibecoded.fyi/)

**Catch a misspelled column before the query runs.** QuerySense checks T-SQL inside C# strings as you type in Visual Studio. Syntax checks work immediately. A schema snapshot adds table and column checks, completion and quick fixes.

[QuerySense on Sagaro](https://sagaro.stimpson.dev/querysense/) · [Download the VSIX](https://github.com/KhaiStimpson/querysense/releases/latest) · [Builds and CI](#command-line-builds-and-ci) · [Diagnostics](#diagnostics)

![Visual Studio offering to change Custmers to Customers in a C# string](docs/screenshots/sagaro-ui/after-light-bulb-fix.png)

## Choose an installation

Download the file you need from the [latest release](https://github.com/KhaiStimpson/querysense/releases/latest).

| Goal | File | Next step |
| --- | --- | --- |
| Check SQL while editing C# | `Sagaro.QuerySense.<version>.vsix` | [Install in Visual Studio](#getting-started-visual-studio) |
| Report diagnostics during builds | `Sagaro.QuerySense.<version>.nupkg` | [Reference the analyzer package](#command-line-builds-and-ci) |
| Refresh a schema outside Visual Studio | `Sagaro.QuerySense.Cli.<version>.nupkg` | [Install the CLI](#command-line-querysense-tool) |

Choose either the VSIX or the analyzer package for a project. Installing both reports each diagnostic twice. The CLI can supply snapshots for either.

## Getting started (Visual Studio)

1. Close Visual Studio 2022 (17.8 or later), run the downloaded `.vsix` and reopen your C# solution.
2. Try `const string Sql = "SELECT * FROM";` in a method. The incomplete statement should produce **SQLL001** even without a connection.
3. To check object names, open **Tools > QuerySense: Configure Connection…** and enter a SQL Server connection string for your database.
4. Choose **Tools > QuerySense: Refresh Database Schema**. Repeat after schema changes or enable *Refresh schema when the solution opens*.

## What the editor checks

With a snapshot containing `Customers` and `Orders`, QuerySense can flag both a misspelled column and a misspelled table.

```csharp
const string Sql = """
    SELECT c.Name, o.Totl
    FROM Customers c
    JOIN Orders o ON o.CustomerId = c.Id
    """;
// SQLL003 on "Totl": Invalid column name 'Totl'. Did you mean 'Total'?

var n = conn.ExecuteScalar<int>($"SELECT COUNT(*) FROM Custmers WHERE Region = {region}");
// SQLL002 on "Custmers": Invalid object name 'Custmers'. Did you mean 'Customers'?
```

- **Syntax errors** get red squiggles on the exact offending token, including inside verbatim, raw
  (`"""`), interpolated, concatenated and `string.Format` strings, and SQL built up with `+=` or a
  `StringBuilder`.
- **Schema errors** cover unknown tables, views, columns, aliases, stored procedures and procedure
  parameters, checked against a cached snapshot of your database.
- **Quick fixes** offer *Change to 'Customers'* (keeping `[bracket]` quoting and schema-qualifying
  names when needed) and *Ignore SQL in this string*. The error itself ends with *Did you mean 'Customers'?*
- **Format SQL, convert and copy** are in the light bulb on any SQL string. *Format SQL* lays out the
  query and keeps interpolation holes and comments. *Convert SQL to raw string literal* (C# 11) and *to
  verbatim string literal* join a concatenation or `string.Format` into one literal. *Copy SQL with
  parameters*, also on the right-click menu, copies the query with a typed `DECLARE` for each parameter.
  Set the layout under **Tools > Options > QuerySense > General**, *SQL formatting*.
- **Completion** suggests tables after `FROM`/`JOIN`, alias-aware columns after `c.`, schema members,
  and procedures after `EXEC`.
- **Syntax highlighting** colors SQL keywords, identifiers, functions, variables, numbers and comments
  inside C# strings, with built-in color presets.
- **Alias colors** give every alias in a query its own color, both where it is declared and everywhere
  it is used, so `c.Name` and `FROM Customers c` match at a glance.
- **Quick Info** shows a table's columns, a column's type and nullability, and a procedure's parameters
  on hover.

## How SQL is detected

No markers are needed. A string is treated as SQL when:

1. it starts with a statement keyword (`SELECT`, `INSERT`, `UPDATE`, `DELETE`, `MERGE`, `WITH`,
   `EXEC`, `CREATE`/`ALTER`/`DROP`, `TRUNCATE`, `DECLARE`, `SET`, `IF`, `BEGIN`), after skipping whitespace,
   comments, `(` and `;`;
2. that keyword is written **ALL UPPER** or **all lower** case. Sentence case such as `"Select an item"`
   reads as UI text;
3. the statement has the shape its keyword requires, for example `SELECT … FROM`, `UPDATE … SET`,
   `INSERT INTO`, `DELETE FROM`, `EXEC name`, or `WITH x AS (`.

Rules 2 and 3 are skipped when the string clearly goes to SQL:

- it is an argument to Dapper (`Query*`, `Execute*`), EF Core (`FromSqlRaw`, `ExecuteSqlRaw`,
  `SqlQuery`, …) or `new SqlCommand(...)`;
- it is assigned to `CommandText`;
- it initializes a variable, field or property whose name ends in `Sql` or `Query`.

Comments control detection explicitly:

```csharp
var q = /*lang=sql*/ "Select * From Users";   // force: analyze this string as SQL
var s = /* querysense:ignore */ "SELECT whatever, not valid on purpose";   // opt out (a quick fix inserts this)
```

`// querysense:ignore` on the line above works too.

**Interpolation holes and non-constant concatenation operands** become placeholders. A hole in a value
position becomes a parameter, and one in a name position (`FROM {table}`) is never validated. Syntax
errors next to a placeholder are suppressed. Constant operands (`const string Columns = "Id, Name";`)
are resolved and validated, and so are locals that are assigned a string once and never changed:

```csharp
var where = "WHERE Region = @region";
var sql = $"SELECT Id FROM Customers {where}";   // validated as one statement
```

**Format strings** work the same way. In `string.Format`, `AppendFormat` and EF Core's `FromSqlRaw`,
`ExecuteSqlRaw` and `SqlQueryRaw`, `{0}`-style items become placeholders (`{{`/`}}` are unescaped), and
`string.Format` arguments that are constants are substituted. Any other literal containing `{0}` items is
read as a format string too, so `const string Sql = "... WHERE Id = {0}";` is not a syntax error.

**SQL built up over several statements** is validated as one statement when it is assembled in a local
`string` or `StringBuilder`:

```csharp
var sql = "SELECT Id, Name FROM Customers WHERE 1 = 1";
if (region != null)
    sql += " AND Region = @region";                     // optional clauses are included
sql += string.Format(" ORDER BY {0}", sortColumn);

var sb = new StringBuilder("SELECT o.Id FROM Orders o");
sb.AppendLine(" WHERE o.Total > @min")
  .AppendFormat(" AND o.CustomerId = {0}", id);
```

`+=`, `x = x + ...`, `Append`, `AppendLine` and `AppendFormat` are followed through the rest of the block.
The body of an `if` is included; for `if`/`else` and `switch` only the first branch is followed, and a
loop that appends becomes a single placeholder. A call that consumes the variable ends the statement,
and an unknown change (say, `sql = sql.Replace(...)`) ends it with a placeholder. Errors land on the piece
that contains them, and `// querysense:ignore` on any piece silences the whole statement.

## Colors and themes

Each SQL token class is listed under **Tools > Options > Environment > Fonts and Colors** as
*QuerySense - SQL Keyword*, *Identifier* and so on.

**Alias colors** are on by default. Every table alias, column alias and CTE name in a query gets its
own color, numbered in the order the aliases are declared. Colors are generated automatically and never
repeat within a query, and they adapt to the editor background so they stay readable in light, dark and
blue themes. **Tools > Options > QuerySense > General** has a switch for each part:

| Setting | Colors |
|---|---|
| Color aliases | Turns alias coloring on or off. Needs *SQL syntax highlighting*. |
| Alias declarations | `c` in `FROM Customers c` |
| Alias references | `c` in `c.Name`, `Total` in `ORDER BY Total`, `Recent` in `FROM Recent` |
| Aliased table names | `Customers` in `FROM Customers c`, shown in `c`'s color |
| Column aliases and CTE names | `SUM(x) AS Total` and `WITH Recent AS (...)`. When off, only table aliases are colored. |

Aliases are resolved with T-SQL scoping, so an alias redeclared in a subquery gets a new color, and a
correlated subquery's `c.Id` matches the outer `c`. While a query is still being typed and does not parse
yet, a token scan keeps table aliases, CTE names and `AS` column aliases colored.

**Color presets** (*Apply color preset* on the same page) write a whole scheme into the Fonts and Colors
entries above: *Sagaro (Gauge)*, *Mid-tone (previous default)*, *SSMS-like*, *Azure Data Studio-like*,
*DataGrip / JetBrains*, *Dracula* and *Solarized*. Each preset has a light and a dark variant, and the one
matching the current theme is used. Every color in every preset meets WCAG AA contrast (4.5:1) on the
default Visual Studio Light, Blue and Dark editors. Presets set foreground colors and bold only; the
editor background is not changed. You can still adjust single colors in Fonts and Colors afterwards.

*Sagaro (Gauge)* is the default. It uses the Gauge design kit's syntax colors and switches between its
light and dark colors by itself when you change theme. Other presets use the variant for the theme that
is active when you apply them, so apply them again after switching between a light and a dark theme.
Under Windows high contrast, SQL and aliases take the editor's own high-contrast colors.

## Where settings and schemas live

Nothing is written to your repository.

| What | Where |
|---|---|
| Connection settings | VS per-user settings store, keyed by solution folder. The connection string and password are encrypted with DPAPI for your Windows account. |
| Editor and color settings | VS per-user settings store. Preset colors live in Fonts and Colors. |
| Schema snapshot | `%LOCALAPPDATA%\Sagaro\QuerySense\schemas\<solution-folder>-<hash>\<database>.json` |
| Snapshot root override | environment variable `QUERYSENSE_SCHEMA_DIR` |

The analyzer finds the snapshot from the solution folder, the nearest folder above the source files
that contains a `.sln`/`.slnx`. Visual Studio's refresh and completion use the folder of the solution you
opened. These are the same folder unless your sources sit outside the solution's folder, or a nested folder
has its own solution file. In that case names are completed but not checked: install the NuGet package
instead of the VSIX and set `QuerySenseSchemaPath` to the snapshot.

## Command line (`querysense` tool)

The CLI uses `Microsoft.Data.SqlClient`, so every authentication mode works, including Entra ID
(`Authentication=Active Directory Default`). The VSIX deliberately uses the SQL client built into
.NET Framework, so it never loads extra SQL client binaries into `devenv.exe`.

With the .NET 8 SDK and the CLI package in a local folder named `packages`, install the tool and run it from your solution folder.

```sh
dotnet tool install --global Sagaro.QuerySense.Cli --add-source ./packages
querysense refresh --connection "Server=...;Database=Shop;Authentication=Active Directory Default"
querysense where                     # or: --solution <folder or .sln>; prints the snapshot path for the current solution
```

To build the CLI package yourself, run `dotnet pack src/SqlLense.Cli -o packages` from this repository.

## Diagnostics

| Id | Meaning |
|---|---|
| SQLL001 | SQL syntax error |
| SQLL002 | Unknown table, view or function |
| SQLL003 | Unknown column |
| SQLL004 | Qualifier (alias/table) that is not in scope, e.g. `x.Id` |
| SQLL005 | Ambiguous column |
| SQLL006 | Unknown stored procedure (system `sp_`/`xp_` procedures are ignored) |
| SQLL007 | Unknown stored procedure parameter |

All diagnostics default to *error*. Change severity per rule in `.editorconfig`, for example
`dotnet_diagnostic.SQLL005.severity = warning`. All rules are in the `QuerySense` category, so
`dotnet_analyzer_diagnostic.category-QuerySense.severity = warning` changes them all. (The category
changed with the rename; see [Renamed](#renamed).)

Validation is conservative. It stays silent when columns cannot be known, for example with temp tables
created elsewhere, table-valued functions without metadata, `OPENJSON`, `PIVOT`, cross-database or linked
server names, `sys.*` and `INFORMATION_SCHEMA.*`. CTEs, derived tables, table variables, tables created in
the same string, `inserted`/`deleted`, `UPDATE alias … FROM`, `MERGE` and `ORDER BY` select aliases are all
understood. Dapper's `WHERE Id IN @ids` is accepted everywhere, so it is not flagged in plain ADO.NET code,
where SQL Server rejects it.

## Command-line builds and CI

Put the analyzer `.nupkg` in a NuGet source your build can reach. In the project directory, use the version from the filename and the path to that source. For example, with the 0.3.2 package in `./packages`, run the following commands.

```sh
dotnet add package Sagaro.QuerySense --version 0.3.2 --source ./packages
dotnet build
```

For a local build of the package, run `dotnet pack src/SqlLense.Package -o packages` in this repository. For schema diagnostics in CI, supply a snapshot via `QuerySenseSchemaPath`.

MSBuild properties (surfaced to the analyzer by the package):

| Property | Effect |
|---|---|
| `QuerySenseEnabled` | `false` disables analysis for the project |
| `QuerySenseSchemaPath` | explicit snapshot file, e.g. one produced in CI by `querysense refresh --out` |
| `QuerySenseDatabase` | snapshot name for projects that use a different database (default `default`) |

## Performance

The design goal is that you never feel it while typing.

- **Cheap rejection:** almost every string is dismissed after an allocation-free check of its leading
  keyword (~50 ns), before any SQL work is done.
- **Parse cache:** parsing is memoized per SQL text, and validation per SQL text and snapshot. Editing
  one method never re-parses the SQL in another.
- **Schema cache:** the snapshot is loaded once, indexed with hash lookups, and only re-read when the
  file's timestamp changes (checked at most every 2 seconds). No network access happens during analysis.
- **Mostly syntactic:** the semantic model is only touched to resolve `const` operands of concatenations
  that already look like SQL. Following a built-up string is a syntactic walk of one block, and only
  happens for a string that starts with a keyword and whose variable a quick text scan shows is
  appended to later. Source maps from SQL offsets back to C# positions are built lazily, only
  when a diagnostic is actually reported.
- **Highlighting off the UI thread:** highlighting and Quick Info run on a debounced background thread
  using Roslyn's incrementally parsed syntax tree. Tags are translated forward to newer snapshots, so
  typing never waits on analysis.

`benchmarks/SqlLense.Benchmarks` (BenchmarkDotNet, `--job short`, Linux container):

| Scenario | Result |
|---|---|
| Analyze one CTE/JOIN statement, uncached (parse + validate) | ~0.43 ms |
| Same statement, cached | ~125 ns, 88 B |
| Reject a prose string (`"Select an item from the list"`) | ~52 ns, 0 B |
| Full analyzer pass, 20k-line file with 2,000 SQL strings | ~360 ms, vs ~350 ms for a no-op analyzer on the same file (the Roslyn baseline) |
| Recompute highlighting regions for that file | ~22 ms (background, debounced) |
| Full analyzer pass, 40k-line file with 4,000 SQL statements built with `+=`, `StringBuilder` and `string.Format` | ~2.4 s, vs ~2.3 s for the no-op analyzer |
| Recompute highlighting regions for that file | ~220 ms |

In the IDE, analyzers run per changed document, so ordinary files cost a small fraction of this.

## Repository layout

| Project | Target | Purpose |
|---|---|---|
| `src/SqlLense.Core` | netstandard2.0 | T-SQL parsing (Microsoft ScriptDom), schema model and snapshot format, validation, detection heuristics, classification, completion engine |
| `src/SqlLense.Analyzers` | netstandard2.0 | Roslyn analyzer: SQL extraction from C# expressions, source mapping, diagnostics |
| `src/SqlLense.CodeFixes` | netstandard2.0 | Code fixes, format/convert/copy actions, completion provider, editor services (highlighting and Quick Info logic) |
| `src/SqlLense.SchemaReader` | netstandard2.0 | Reads a SQL Server catalog over any `DbConnection` |
| `src/SqlLense.Vsix` | net472 | Visual Studio package: options, commands, classifier, Quick Info |
| `src/SqlLense.Cli` | net8.0 | `querysense` dotnet tool (package `Sagaro.QuerySense.Cli`) |
| `src/SqlLense.Package` | — | Packs the `Sagaro.QuerySense` NuGet analyzer package |

## Building

Project, assembly and namespace names keep the original code name; only what users see was renamed.

```sh
git clone https://github.com/KhaiStimpson/querysense
cd querysense
dotnet test build/Tests.slnf
```

Building the `.vsix` needs Windows with Visual Studio 2022 or later and the *Visual Studio extension
development* workload. From the repo root in Developer PowerShell for Visual Studio:

```sh
dotnet restore src/SqlLense.Vsix -p:Configuration=Release
msbuild src/SqlLense.Vsix/SqlLense.Vsix.csproj -m -p:Configuration=Release -p:DeployExtension=false
```

The file is written to `src/SqlLense.Vsix/bin/Release/net472`. On Windows, `dotnet build` can't build this
project or `SqlLense.sln`; use `msbuild`. On Linux, `dotnet build src/SqlLense.Vsix` only checks that the C# compiles.

To debug, open `SqlLense.sln`, set `SqlLense.Vsix` as the startup project and press F5 to launch the
experimental instance (`/rootSuffix Exp`).

### Development: the Gauge check

`tools/gauge-check.ps1` runs in CI after the tests and fails the build when any check
fails. It needs PowerShell 7, Python 3 and the .NET 8 SDK. Run it locally from the repo root:

```sh
pwsh ./tools/gauge-check.ps1
```

| Check | Fails when |
|---|---|
| Drift | `tools/gauge/tokens.json` or `check-contrast.py` differ from `tools/gauge/SHA256SUMS`. With `GAUGE_KIT` set to a `gauge-design-kit` checkout, also when they differ from the kit commit in `tools/gauge/GAUGE_COMMIT` |
| Contrast | The kit's `check-contrast.py` fails on the vendored tokens, or `PresetContrastTests` fails: any preset color under 4.5:1 on `#FFFFFF` (light) or `#1E1E1E` (dark), or the *Sagaro (Gauge)* preset no longer equal to the `syn-*` tokens; or `GaugeMotionParityTests` fails: `GaugeMotion` (the status-bar loading delay and minimum) no longer equal to `motion.loading-delay` and `motion.loading-min` |
| Old names | The old product name appears where users see it: menu text, the manifest, C# string literals in `src`, the CLI usage text, package metadata or this README (outside the *Renamed* section). Internal ids and deprecated aliases are listed, with reasons, in `tools/gauge/old-names-allow.txt`. The old repository name fails anywhere in `src` or this README |
| Version | `Directory.Build.props` `<Version>`, the manifest's `Identity/@Version` and `ProductInfo.Version` (Help > About) differ |

## Limitations and roadmap

- T-SQL (SQL Server) only. The dialect-specific code is isolated in `SqlLense.Core`.
- One database per solution in the UI. The snapshot format, locator and `QuerySenseDatabase` property
  already support several; the options page will grow a per-project mapping.
- SQL built across statements is followed within one block only: not through fields, helper methods,
  `string.Join`, or every branch of an `if`/`else` (only the first branch is checked).
- Razor (`.cshtml`/`.razor`) buffers are not highlighted.
- Highlighting colors come from presets; only *Sagaro (Gauge)* follows theme switches by itself.
  Customize single colors under *Fonts and Colors > "QuerySense - SQL …"*.

<!-- old-names:allow-start (this section names the old identifiers on purpose) -->
## Renamed

QuerySense was called SqlLense. The extension keeps your settings, saved connections and Fonts and
Colors customizations. These old names still work but are deprecated; switch to the new ones:

| Old name (deprecated) | New name |
|---|---|
| `// sqllense:ignore`, `sqllense-ignore` | `// querysense:ignore`, `querysense-ignore` |
| `SQLLENSE_SCHEMA_DIR` | `QUERYSENSE_SCHEMA_DIR` |
| `SQLLENSE_CONNECTION` | `QUERYSENSE_CONNECTION` |
| `SqlLenseEnabled`, `SqlLenseSchemaPath`, `SqlLenseDatabase` (MSBuild) | `QuerySenseEnabled`, `QuerySenseSchemaPath`, `QuerySenseDatabase` |
| NuGet packages `SqlLense`, `SqlLense.Cli` | `Sagaro.QuerySense`, `Sagaro.QuerySense.Cli` |
| `sqllense` command | `querysense` command |

Two changes need action:

- **Diagnostic category.** The category is now `QuerySense`, and a category can't have an alias. Change
  `.editorconfig` lines like `dotnet_analyzer_diagnostic.category-SqlLense.severity` to
  `category-QuerySense`. Rules set per id (`SQLL001`–`SQLL007`) are unaffected.
- **Schema snapshots** now live in `%LOCALAPPDATA%\Sagaro\QuerySense\schemas`. The old
  `%LOCALAPPDATA%\SqlLense` folder isn't read, moved or deleted; you can delete it. Run
  **Refresh Database Schema** (or `querysense refresh`) once after upgrading. If you pin the folder with
  `QUERYSENSE_SCHEMA_DIR`, `SQLLENSE_SCHEMA_DIR` or `QuerySenseSchemaPath`, nothing changes.
<!-- old-names:allow-end -->

## Licence

Sagaro QuerySense is released under the [MIT License](LICENSE), Copyright (c) Khai Stimpson.
The extension and packages bundle third-party components, mostly Microsoft libraries under MIT;
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) lists them and ships inside the `.vsix` and both NuGet
packages.
