# Working on QuerySense

QuerySense finds T-SQL inside C# strings and checks it. Users see "Sagaro QuerySense" or "QuerySense".
Projects, namespaces and stored names keep the old code name, `SqlLense`.

## Where things live

| Path | What |
|---|---|
| `src/SqlLense.Core` | T-SQL parsing, checks, completion, formatting, colors, the schema snapshot. No Roslyn. |
| `src/SqlLense.Analyzers` | Finds SQL in C# and maps positions back to the source. Reports diagnostics. |
| `src/SqlLense.CodeFixes` | Light bulb actions, completion, Copy SQL, editor logic. |
| `src/SqlLense.Vsix` | Visual Studio only (net472): options, commands, highlighting. Has no unit tests. |
| `src/SqlLense.Cli`, `src/SqlLense.SchemaReader` | The `querysense` tool, and the catalog queries it shares with the VSIX. |
| `src/SqlLense.Package` | Packs the NuGet analyzer. |
| `tests` | Core tests also run the CLI. Analyzer tests also cover the code fixes. |

## Commands

```sh
dotnet test build/Tests.slnf -c Release                         # all tests
pwsh ./tools/gauge-check.ps1 -CoreTestsAlreadyPassed            # colors, old names, version
dotnet build benchmarks/SqlLense.Benchmarks -c Release          # CI compiles these too
```

The `.vsix` needs Windows and MSBuild from Visual Studio, as in `.github/workflows/ci.yml`:

```sh
dotnet restore src/SqlLense.Vsix -p:Configuration=Release
msbuild src/SqlLense.Vsix/SqlLense.Vsix.csproj -m -p:Configuration=Release -p:DeployExtension=false
```

## The SDK in CI

A newer SDK can add analyzer rules, and every warning is an error. So CI uses one SDK feature band and takes
only its patches. The band is set once, in `.github/actions/pin-sdk/action.yml`; every job that runs `dotnet`
or `msbuild` uses that action, and its log shows the version.

- **To raise it**, change the band there (`10.0.4xx`) in its own PR and fix the new findings in that PR. Do it when
  you want the new rules or language version, or before the band stops getting patches.
- **Don't commit a `global.json`.** A 10.0.4xx pin stops the extension building in Visual Studio 2022, and any pin
  stops people who have only the .NET 8 SDK.

## Code rules

`Sagaro.Rules` and its Essentials pack run in every build. A new finding is an error. Test folders are skipped.

| Rule | Don't | Instead |
|---|---|---|
| SR5000 | read the system clock | take the time as a parameter; most projects here have no `TimeProvider` |
| SR5010 | call `Thread.Sleep` | await `Task.Delay` |
| SR5011 | block on a task | await it |
| SR5020 | write `new HttpClient()` | pass one in |
| SR5030 | write to the console | on only in projects that load into an IDE, through their `.sagaro/rules/SR5030-on.yaml` |

- **To allow one line**, put `#pragma warning disable SR5010 // <the reason>` above the statement and restore it below.
- **There is no baseline of old violations.** Don't add one (`.sagaro/baseline/`); fix the finding, or allow the line as above.
- **Every warning fails the build**, in every project: the compiler, the .NET analyzers (`latest-recommended`) and NuGet,
  security advisories included. Fix it. If a rule doesn't fit, make it a `suggestion` in `.editorconfig` for the
  narrowest path, with the reason; don't use `NoWarn`.
- **`WarningsAsErrors` in `Directory.Build.props` makes these rules errors.** It wins over a severity of `none` in
  `.editorconfig`, so use the `#pragma`.
- **Code style is in `.editorconfig`.** Rules under "Enforced" fail the build; the rest are suggestions until the code meets them.

The CLI needs the .NET 10 runtime and restored projects. It reports these rules as warnings, so only the build
fails on them.

```sh
dotnet tool restore
dotnet sagaro-rules check SqlLense.sln                     # findings
dotnet sagaro-rules test build/Tests.slnf                  # rule files are valid; CI runs this
```

## Do not break

- **Names on users' machines.** Rule ids, MSBuild properties, the snapshot format and path, and CLI options
  and exit codes are pinned by `ContractTests`, `SnapshotContractTests` and `CliTests`. If one of those
  fails, the change breaks users.
- **Names no test pins.** The settings root and value names in `SqlLenseSettings`, its DPAPI entropy, the
  `SqlLense.*` classification names, and the GUIDs in `PackageIds` and the manifest. Changing one loses
  settings, saved connections or colors.
- **No false errors.** When a table's columns can't be known, the validator says nothing. A new check needs
  a case in `SqlEngineTests.ValidSql_ProducesNoDiagnostics` for the valid SQL closest to it.
- **Same string value.** Convert and Format rewrite the user's code. The new literal must have the old value.
- **Typing speed.** Most strings are rejected before any SQL parsing. Keep the semantic model out of that path.

## Releases

Every push to `main` runs `release.yml`. It publishes when `<Version>` in `Directory.Build.props` has no tag
yet, so only bump the version to release. The version is also in `source.extension.vsixmanifest` and
`ProductInfo.cs`; the Gauge check fails when they differ. Add user-visible changes to `CHANGELOG.md` under
"Unreleased".
