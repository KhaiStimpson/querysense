using System;
using System.ComponentModel.Design;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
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
            CopySqlCommand handler = new CopySqlCommand(package);
            OleMenuCommand command = new OleMenuCommand(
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
            IWpfTextView? view = GetActiveView();
            if (view == null)
            {
                return;
            }

            SnapshotPoint caret = view.Caret.Position.BufferPosition;
            Document? document = caret.Snapshot.GetOpenDocumentInCurrentContextWithChanges();
            if (document == null)
            {
                await _package.SetStatusAsync("QuerySense: this file is not part of a C# project.", _package.DisposalToken);
                return;
            }

            SqlScript? script = await SqlScriptExporter.ExportAsync(document, caret.Position, SqlFormatOptions.Current, _package.DisposalToken).ConfigureAwait(true);
            if (script == null)
            {
                await _package.SetStatusAsync("QuerySense: put the caret in a SQL string to copy it.", _package.DisposalToken);
                return;
            }

            if (!SqlClipboard.TrySetText(script.Text))
            {
                await _package.SetStatusAsync("QuerySense: the clipboard is in use by another program. Try again.", _package.DisposalToken);
                return;
            }

            string message = script.ParameterCount == 0
                ? "QuerySense: copied the SQL."
                : string.Format(CultureInfo.CurrentCulture, "QuerySense: copied the SQL with {0} parameter{1}", script.ParameterCount, script.ParameterCount == 1 ? string.Empty : "s") +
                  (script.UntypedCount == 0 ? "." : string.Format(CultureInfo.CurrentCulture, " ({0} with an unknown type, marked TODO).", script.UntypedCount));
            await _package.SetStatusAsync(message, _package.DisposalToken);
        }

        private IWpfTextView? GetActiveView()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!(Package.GetGlobalService(typeof(SVsTextManager)) is IVsTextManager textManager) ||
                textManager.GetActiveView(1, null, out IVsTextView? vsView) != 0 || vsView == null ||
                !(Package.GetGlobalService(typeof(SComponentModel)) is IComponentModel componentModel))
            {
                return null;
            }

            return componentModel.GetService<IVsEditorAdaptersFactoryService>().GetWpfTextView(vsView);
        }
    }
}
