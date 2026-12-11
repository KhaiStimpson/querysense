# Sagaro UI consistency: proof screenshots

Taken on 2026-12-11 in a Visual Studio 2022 17.14 experimental instance (`devenv /rootsuffix Exp`, reset
first), with the VSIX built from `origin/main` (`before-*`) and from the `sagaro-ui-consistency` branch
(`after-*`). The demo solution is a small C# project with SQL in strings; the schema comes from a LocalDB
database refreshed with *Tools > QuerySense: Refresh Database Schema*. Captured by script (DTE plus UI
Automation), not edited.

| File | Shows |
|---|---|
| `before-vs-light-highlighted-sql.png`, `-crop.png` | `origin/main`, VS Light: the old mid-tone defaults (keyword `#3E8EDE`, 3.43:1 on white) |
| `after-vs-light-highlighted-sql.png` | Sagaro (Gauge) on VS Light: keyword `#0000FF` (`syn-keyword`), comment `#4D4D4D` (`syn-comment`) |
| `after-vs-dark-highlighted-sql.png` | The same file after switching to VS Dark, with no settings touched: keyword `#86B6E2`, comment `#B4B4B4`; alias colors regenerated for the dark editor |
| `after-options-page.png`, `after-options-preset-list.png` | Tools > Options > QuerySense > General, with "Sagaro (Gauge)" second in the preset list and "Mid-tone (previous default)"; last applied preset is Sagaro (Gauge) after the one-time migration |
| `after-fonts-and-colors.png` | Fonts and Colors: the six "QuerySense - SQL …" items, Keyword at its Gauge default (blue, bold) |
| `after-quick-info.png` | Quick Info on `Customers`: table, columns, types and nullability |
| `after-light-bulb-fix.png` | The light bulb on `Custmers`: "Change to 'Customers'" with its preview, and "Ignore SQL in this string" |
| `after-error-list.png` | Error List with SQLL003 and SQLL002 |
| `after-output-pane.png`, `-crop.png` | The QuerySense Output pane after a schema refresh |
| `after-status-bar-fast-refresh.png` | A 123 ms refresh: the loading label never appears (Gauge loading-delay), only the result |
| `after-help-about.png` | Help > About: "Sagaro QuerySense – 0.2.0" and its description (VS 2022 draws no product icons in this list) |
| `after-extensions-manager.png` | Extensions > Manage Extensions: "Sagaro QuerySense" by Sagaro, with the QuerySense icon |
