using System.Threading;
using System.Threading.Tasks;

using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Commands;

namespace Assimalign.Cohesion.VisualStudio.Internal;

[VisualStudioContribution]
internal sealed class ShowCohesionCommand : Command
{
    public override CommandConfiguration CommandConfiguration => new("%Cohesion.Open%")
    {
        Placements = [CommandPlacement.KnownPlacements.ViewOtherWindowsMenu],
        Icon = new(ImageMoniker.KnownValues.ToolWindow, IconSettings.IconAndText)
    };

    public override async Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken = default)
    {
        await Extensibility.Shell().ShowToolWindowAsync<CohesionWindow>(activate: true, cancellationToken);
    }
}
