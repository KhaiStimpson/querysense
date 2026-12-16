using System;
using System.ComponentModel.Design;
using System.Globalization;
using Microsoft.CodeAnalysis.Text;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.TextManager.Interop;
using SqlLense.CodeFixes;
using SqlLense.Sql;
using Task = System.Threading.Tasks.Task;

namespace SqlLense.Vsix.Commands
{
    /// <summary>
    /// Editor context menu: QuerySense: Copy SQL with Parameters. Copies the SQL string at the caret
    /// with a typed DECLARE for each parameter, ready to run in a query window.
    /// </summary>
    internal sealed class CopySqlCommand
    {
        private readonly AsyncPackage _package;

        private CopySqlCommand(AsyncPackage package) => _package = package;

        public static void Register(AsyncPackage package, OleMenuCommandService commands)
        {
            var handler = new CopySqlCommand(package);
            var command = new OleMenuCommand(
                (_, _) => package.JoinableTaskFactory.RunAsync(handler.ExecuteAsync).FileAndForget("SqlLense/CopySql"),
                new CommandID(PackageIds.CommandSet, PackageIds.CopySqlCommandId));
            command.BeforeQueryStatus += (_, _) =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                command.Visible = command.Enabled = handler.GetActiveView()?.TextBuffer.ContentType.IsOfType("CSharp") == true;
            };
            commands.AddCommand(command);
        }

        private async Task ExecuteAsync()
        {
            await _package.JoinableTaskFactory.SwitchToMainThreadAsync(_package.DisposalToken);
            var view = GetActiveView();
            if (view == null)
            {
                return;
            }

            var caret = view.Caret.Position.BufferPosition;
            var document = caret.Snapshot.GetOpenDocumentInCurrentContextWithChanges();
            if (document == null)
            {
                await SetStatusAsync("QuerySense: this file is not part of a C# project.");
                return;
            }

            var script = await SqlScriptExporter.ExportAsync(document, caret.Position, SqlFormatOptions.Current, _package.DisposalToken).ConfigureAwait(true);
            if (script == null)
            {
                await SetStatusAsync("QuerySense: put the caret in a SQL string to copy it.");
                return;
            }

            if (!SqlClipboard.TrySetText(script.Text))
            {
                await SetStatusAsync("QuerySense: the clipboard is in use by another program. Try again.");
                return;
            }

            var message = script.ParameterCount == 0
                ? "QuerySense: copied the SQL."
                : string.Format(CultureInfo.CurrentCulture, "QuerySense: copied the SQL with {0} parameter{1}", script.ParameterCount, script.ParameterCount == 1 ? string.Empty : "s") +
                  (script.UntypedCount == 0 ? "." : string.Format(CultureInfo.CurrentCulture, " ({0} with an unknown type, marked TODO).", script.UntypedCount));
            await SetStatusAsync(message);
        }

        private IWpfTextView? GetActiveView()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!(Package.GetGlobalService(typeof(SVsTextManager)) is IVsTextManager textManager) ||
                textManager.GetActiveView(1, null, out var vsView) != 0 || vsView == null ||
                !(Package.GetGlobalService(typeof(SComponentModel)) is IComponentModel componentModel))
            {
                return null;
            }

            return componentModel.GetService<IVsEditorAdaptersFactoryService>().GetWpfTextView(vsView);
        }

        private async Task SetStatusAsync(string text)
        {
            await _package.JoinableTaskFactory.SwitchToMainThreadAsync(_package.DisposalToken);
            if (await _package.GetServiceAsync(typeof(SVsStatusbar)) is IVsStatusbar statusBar)
            {
                statusBar.SetText(text);
            }
        }
    }
}
