using System;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Commands;

namespace Assimalign.Cohesion.VisualStudio.Internal;

[VisualStudioContribution]
internal sealed class RunQueryCommand : Command
{
    private readonly ShellSession _session;

    public RunQueryCommand(ShellSession session)
    {
        _session = session;
    }

    public override CommandConfiguration CommandConfiguration => new("%Cohesion.RunQuery%")
    {
        // guidSHLMainMenu / IDG_VS_CODEWIN_TEXTEDIT in vsshlids.h.
        Placements = [CommandPlacement.VsctParent(new Guid("d309f791-903f-11d0-9efc-00a0c911004f"), 0x01C0, 0x0600)],
        VisibleWhen = ActivationConstraint.ClientContext(ClientContextKey.Shell.ActiveEditorFileName, QueryDocumentTypes.FileNamePattern),
        EnabledWhen = ActivationConstraint.ClientContext(ClientContextKey.Shell.ActiveEditorFileName, QueryDocumentTypes.FileNamePattern),
        Shortcuts = [new(ModifierKey.Control, Key.K, ModifierKey.ControlLeftAlt, Key.Q)],
        Icon = new(ImageMoniker.KnownValues.Run, IconSettings.IconAndText)
    };

    public override async Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken = default)
    {
        using var view = await context.GetActiveTextViewAsync(cancellationToken);
        await _session.RunQueryAsync(view, cancellationToken);
    }
}
