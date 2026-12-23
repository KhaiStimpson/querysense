using System;
using System.ComponentModel.Design;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text.Classification;
using SqlLense.Vsix.Commands;
using SqlLense.Vsix.Editor;
using SqlLense.Vsix.Options;
using SolutionEvents = Microsoft.VisualStudio.Shell.Events.SolutionEvents;
using Task = System.Threading.Tasks.Task;

namespace SqlLense.Vsix
{
    /// <summary>
    /// Hosts the options page and the schema commands. Editor features (highlighting, Quick Info) and
    /// Roslyn features (diagnostics, fixes, completion) are MEF/analyzer components and do not need the
    /// package to be loaded, so it loads in the background only once a solution is open.
    /// </summary>
    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    // Name (#110), description (#112) and icon (400) are in VSPackage.resx.
    [InstalledProductRegistration("#110", "#112", ProductInfo.Version, IconResourceID = 400)]
    [ProvideMenuResource("Menus.ctmenu", 1)]
    [ProvideOptionPage(typeof(SqlLenseOptionsPage), "QuerySense", "General", 0, 0, supportsAutomation: true)]
    [ProvideAutoLoad(VSConstants.UICONTEXT.SolutionExistsAndFullyLoaded_string, PackageAutoLoadFlags.BackgroundLoad)]
    [ProvideBindingPath]
    [Guid(PackageIds.PackageGuidString)]
    public sealed class SqlLensePackage : AsyncPackage
    {
        private SchemaRefreshService? _refresh;
        private GaugePresetThemeFollower? _themeFollower;

        protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
        {
            _refresh = new SchemaRefreshService(this);

            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            SqlLenseSettings.LoadEditorSettings();

            if (await GetServiceAsync(typeof(SComponentModel)) is IComponentModel componentModel)
            {
                _themeFollower = GaugePresetThemeFollower.Start(componentModel.GetService<IEditorFormatMapService>());
            }

            if (await GetServiceAsync(typeof(IMenuCommandService)) is OleMenuCommandService commands)
            {
                OleMenuCommand refresh = new OleMenuCommand(
                    (_, _) => JoinableTaskFactory.RunAsync(() => _refresh.RefreshAsync(interactive: true, DisposalToken)).FileAndForget("SqlLense/Refresh"),
                    new CommandID(PackageIds.CommandSet, PackageIds.RefreshSchemaCommandId));
                refresh.BeforeQueryStatus += (_, _) =>
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    refresh.Enabled = !_refresh.IsRunning && SolutionInfo.GetSolutionDirectory() != null;
                };
                commands.AddCommand(refresh);

                commands.AddCommand(new MenuCommand(
                    (_, _) => ShowOptionPage(typeof(SqlLenseOptionsPage)),
                    new CommandID(PackageIds.CommandSet, PackageIds.ConfigureCommandId)));

                CopySqlCommand.Register(this, commands);
            }

            SolutionEvents.OnAfterOpenSolution += (_, _) => RefreshIfConfiguredOnOpen();

            // The package loads after the solution has opened, so handle the current one too.
            RefreshIfConfiguredOnOpen();
        }

        private void RefreshIfConfiguredOnOpen()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string? solutionDir = SolutionInfo.GetSolutionDirectory();
            if (solutionDir == null || _refresh == null)
            {
                return;
            }

            SolutionSettings settings = SqlLenseSettings.Load(solutionDir);
            if (settings.IsConfigured && settings.RefreshOnSolutionOpen)
            {
                JoinableTaskFactory.RunAsync(() => _refresh.RefreshAsync(interactive: false, DisposalToken)).FileAndForget("SqlLense/AutoRefresh");
            }
        }
    }
}
