using System;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Shell;
using Microsoft.VisualStudio.Extensibility.UI;
using Microsoft.VisualStudio.RpcContracts.Notifications;

using Assimalign.Cohesion.Ide;

namespace Assimalign.Cohesion.VisualStudio.Internal;

internal sealed class FormControl : RemoteUserControl
{
    private FormControl(ResultForm model, ShellSession session)
        : base(model, session.Context) { }

    internal static async Task<(ToolCommand Command, ToolCommandResult Result)?> ShowAsync(
        ShellSession session, VisualStudioExtensibility vs, FormView form, string panelId, string toolId,
        ToolNodeId? node, Func<ToolCommand, CancellationToken, Task<ToolCommandResult>> invoke,
        Func<CancellationToken, Task<string?>> pickFile, CancellationToken cancellationToken = default)
    {
        using var dialog = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var model = new ResultForm(form, panelId, toolId, node, invoke, pickFile, dialog);
        try
        {
            // VS owns the control. The built-in OK button would close it before validation.
            await vs.Shell().ShowDialogAsync(new FormControl(model, session), form.Title,
                new DialogOption(DialogButton.None, DialogResult.None), dialog.Token);
        }
        catch (OperationCanceledException) when (dialog.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // Both custom buttons dismiss this dialog by cancelling its lifetime.
        }
        finally
        {
            // Closing the title bar also cancels pending field and submission callbacks.
            await dialog.CancelAsync();
        }

        cancellationToken.ThrowIfCancellationRequested();
        return model.Submission;
    }
}
