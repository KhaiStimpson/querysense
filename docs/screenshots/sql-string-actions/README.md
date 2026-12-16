# SQL string actions: proof screenshots

Taken on 2026-12-16 in a Visual Studio 2022 experimental instance (`devenv /rootsuffix Exp`) with the VSIX
built from the `feature/sql-string-actions` branch. The demo solution is a small C# project with SQL in
strings, and the schema snapshot comes from a LocalDB database (written with `querysense refresh`).
Captured by script (DTE plus UI Automation), not edited.

| File | Shows |
|---|---|
| `bulb-convert.png` | The light bulb on a SQL string: Format SQL, Convert SQL to raw/verbatim string literal, Copy SQL with parameters |
| `preview-raw.png`, `after-raw.png` | A `+` concatenation turned into one `$"""` raw string, with `{customerId}` and `{region}` holes |
| `preview-verbatim.png` | The same concatenation as a `$@"..."` verbatim string |
| `preview-format.png`, `after-format.png` | Format SQL on a one-line Dapper query; the Error List stays clean |
| `pasted-copy.png` | Copy SQL with parameters, pasted: `@CustomerId int` (Orders.CustomerId) and `@Region nvarchar(50)` (Customers.Region) from the schema |
| `context-menu.png`, `pasted-context.png` | Right-click > QuerySense: Copy SQL with Parameters on a concatenated string: the value becomes `@customerId int` (Customers.Id); `{region}` inside quotes stays as text with a TODO |
| `options-changed.png`, `after-format-options.png` | Tools > Options > QuerySense > SQL formatting with leading commas and indented clause bodies turned on, and Format SQL following them |
