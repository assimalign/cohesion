using System;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.ToolWindows;
using Microsoft.VisualStudio.Extensibility.UI;
using Microsoft.VisualStudio.RpcContracts.RemoteUI;

namespace Assimalign.Cohesion.VisualStudio.Internal;

[VisualStudioContribution]
internal sealed class CohesionWindow : ToolWindow
{
    private readonly ShellSession _session;

    public CohesionWindow(ShellSession session)
    {
        _session = session;
        Title = "Cohesion";
    }

    public override ToolWindowConfiguration ToolWindowConfiguration => new()
    {
        Placement = ToolWindowPlacement.DockedTo(new Guid("3ae79031-e1bc-11d0-8f78-00a0c9110057")),
        Toolbar = new ToolWindowToolbar(CohesionExtension.Toolbar)
    };

    public override Task<IRemoteUserControl> GetContentAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IRemoteUserControl>(new TreeControl(_session));

    public override Task OnShowAsync(CancellationToken cancellationToken = default)
        => _session.ConnectAsync(cancellationToken);
}

internal sealed class TreeControl : RemoteUserControl
{
    public TreeControl(ShellSession session)
        : base(session.Tree, session.Context)
    {
        ResourceDictionaries.AddEmbeddedResource(ModelAccent.Resources);
    }
}
