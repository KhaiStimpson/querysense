using System;
using System.Data.SqlClient;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Threading;
using SqlLense.Schema;
using SqlLense.SchemaReader;
using SqlLense.Ui;
using SqlLense.Vsix.Options;
using Task = System.Threading.Tasks.Task;

namespace SqlLense.Vsix.Commands
{
    /// <summary>
    /// Reads the database schema and writes the per-user snapshot. Uses the in-box
    /// System.Data.SqlClient so no SQL client binaries are loaded into devenv.exe; for Entra ID
    /// authentication use the <c>querysense</c> CLI instead.
    /// </summary>
    internal sealed class SchemaRefreshService
    {
        /// <summary>Shown in the status bar while the schema is read, if that takes longer than Gauge's loading-delay.</summary>
        internal const string LoadingLabel = "QuerySense: Reading the database schema\u2026";

        private static readonly Guid s_outputPaneGuid = new Guid("0d4e3b3a-1f7e-4d55-9a0c-5a1b1c2d9e77");

        private readonly AsyncPackage _package;
        private readonly object _gate = new object();
        private bool _running;
        private bool _requestedAgain;

        public SchemaRefreshService(AsyncPackage package) => _package = package;

        public bool IsRunning
        {
            get
            {
                lock (_gate)
                {
                    return _running;
                }
            }
        }

        /// <summary>
        /// Refreshes the snapshot for the open solution. Safe to call from any thread. When another solution
        /// is opened during a refresh, that one is refreshed next.
        /// </summary>
        public async Task RefreshAsync(bool interactive, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                if (_running)
                {
                    _requestedAgain = true;
                    return;
                }

                _running = true;
            }

            string? refreshed = null;
            var again = true;
            try
            {
                while (again)
                {
                    refreshed = await RefreshOpenSolutionAsync(interactive, refreshed, cancellationToken).ConfigureAwait(false);
                    interactive = false;
                    lock (_gate)
                    {
                        again = _running = _requestedAgain;
                        _requestedAgain = false;
                    }
                }
            }
            catch
            {
                lock (_gate)
                {
                    _running = _requestedAgain = false;
                }

                throw;
            }
        }

        /// <summary>Returns the solution folder, which is skipped when it is <paramref name="alreadyRefreshed"/>.</summary>
        private async Task<string?> RefreshOpenSolutionAsync(bool interactive, string? alreadyRefreshed, CancellationToken cancellationToken)
        {
            DelayedIndicator? loading = null;
            string? solutionDir = null;
            try
            {
                await _package.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                solutionDir = SolutionInfo.GetSolutionDirectory();
                if (alreadyRefreshed != null && (solutionDir == null || solutionDir == alreadyRefreshed))
                {
                    return solutionDir;
                }

                if (solutionDir == null)
                {
                    await ReportAsync("Open a solution before refreshing the database schema.", error: true, interactive, cancellationToken);
                    return null;
                }

                var settings = SqlLenseSettings.Load(solutionDir);
                if (!settings.IsConfigured)
                {
                    await ReportAsync("No connection string is configured for this solution. Use Tools > QuerySense: Configure Connection…", error: true, interactive, cancellationToken);
                    if (interactive)
                    {
                        _package.ShowOptionPage(typeof(SqlLenseOptionsPage));
                    }

                    return solutionDir;
                }

                var path = SchemaLocator.GetSnapshotPath(null, solutionDir, settings.DatabaseProfile)!;

                // Gauge loading: the label appears only after GaugeMotion.LoadingDelay (300 ms) and, once
                // shown, stays for at least GaugeMotion.LoadingMin (400 ms) before the result replaces it.
                // No status bar animation: Gauge has no spinners.
                loading = DelayedIndicator.Start(() => SetStatusAsync(LoadingLabel, cancellationToken));

                // Leave the UI thread for all I/O.
                await TaskScheduler.Default;
                var stopwatch = Stopwatch.StartNew();
                DatabaseSchema schema;
                using (var connection = new SqlConnection(BuildConnectionString(settings)))
                {
                    schema = await SqlServerSchemaReader.ReadAsync(connection, cancellationToken).ConfigureAwait(false);
                }

                SchemaSnapshotSerializer.Save(schema, path);
                SchemaCache.Invalidate(path);

                await loading.CompleteAsync().ConfigureAwait(false);
                await ReportAsync(
                    $"Schema for '{schema.DatabaseName}' refreshed: {schema.Objects.Count} objects in {stopwatch.ElapsedMilliseconds} ms. Snapshot: {path}",
                    error: false,
                    interactive: false,
                    cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex) when (ex is SqlException or InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                if (loading != null)
                {
                    await loading.CompleteAsync().ConfigureAwait(false);
                }

                await ReportAsync("Schema refresh failed: " + ex.Message, error: true, interactive, CancellationToken.None);
            }

            return solutionDir;
        }

        internal static string BuildConnectionString(SolutionSettings settings)
        {
            var builder = new SqlConnectionStringBuilder(settings.ConnectionString);
            if (!string.IsNullOrEmpty(settings.Password))
            {
                builder.Password = settings.Password;
            }

            if (string.IsNullOrEmpty(builder.ApplicationName) || builder.ApplicationName == ".Net SqlClient Data Provider")
            {
                builder.ApplicationName = "Sagaro QuerySense";
            }

            return builder.ConnectionString;
        }

        private async Task ReportAsync(string message, bool error, bool interactive, CancellationToken cancellationToken)
        {
            await _package.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            await SetStatusAsync("QuerySense: " + message, cancellationToken);

            if (await _package.GetServiceAsync(typeof(SVsOutputWindow)) is IVsOutputWindow output)
            {
                var guid = s_outputPaneGuid;
                if (output.GetPane(ref guid, out var pane) != VSConstants.S_OK || pane == null)
                {
                    output.CreatePane(ref guid, "QuerySense", 1, 0);
                    output.GetPane(ref guid, out pane);
                }

                pane?.OutputStringThreadSafe($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
                if (error)
                {
                    pane?.Activate();
                }
            }

            if (error && interactive)
            {
                VsShellUtilities.ShowMessageBox(_package, message, "QuerySense", OLEMSGICON.OLEMSGICON_WARNING,
                    OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
            }
        }

        private async Task SetStatusAsync(string text, CancellationToken cancellationToken)
        {
            await _package.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            if (await _package.GetServiceAsync(typeof(SVsStatusbar)) is IVsStatusbar statusBar)
            {
                statusBar.SetText(text);
            }
        }
    }
}
