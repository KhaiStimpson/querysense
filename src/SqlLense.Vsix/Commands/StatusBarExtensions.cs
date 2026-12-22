using System.Threading;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Task = System.Threading.Tasks.Task;

namespace SqlLense.Vsix.Commands
{
    internal static class StatusBarExtensions
    {
        /// <summary>Shows <paramref name="text"/> in the Visual Studio status bar.</summary>
        public static async Task SetStatusAsync(this AsyncPackage package, string text, CancellationToken cancellationToken)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            if (await package.GetServiceAsync(typeof(SVsStatusbar)) is IVsStatusbar statusBar)
            {
                statusBar.SetText(text);
            }
        }
    }
}
