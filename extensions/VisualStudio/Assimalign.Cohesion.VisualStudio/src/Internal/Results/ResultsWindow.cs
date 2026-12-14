using System;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.ToolWindows;
using Microsoft.VisualStudio.Extensibility.UI;
using Microsoft.VisualStudio.RpcContracts.RemoteUI;

namespace Assimalign.Cohesion.VisualStudio.Internal;

[VisualStudioContribution]
internal sealed class ResultsWindow : ToolWindow
{
    private readonly ShellSession _session;

    public ResultsWindow(ShellSession session)
    {
        _session = session;
        Title = "Cohesion Results";
    }

    public override ToolWindowConfiguration ToolWindowConfiguration => new()
    {
        Placement = ToolWindowPlacement.DockedTo(new Guid("34e76e81-ee4a-11d0-ae2e-00a0c90fffc3"))
    };

    public override Task<IRemoteUserControl> GetContentAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IRemoteUserControl>(new ResultsControl(_session));
}

internal sealed class ResultsControl : RemoteUserControl
{
    public ResultsControl(ShellSession session)
        : base(session.Results, session.Context)
    {
        ResourceDictionaries.AddEmbeddedResource(ModelAccent.Resources);
    }
}
