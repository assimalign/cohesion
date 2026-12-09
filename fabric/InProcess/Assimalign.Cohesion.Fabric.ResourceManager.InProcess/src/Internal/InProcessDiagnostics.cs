using System.Collections.Generic;

using Assimalign.Cohesion.Fabric.Diagnostics;

namespace Assimalign.Cohesion.Fabric.ResourceManager.InProcess.Internal;

internal static class InProcessDiagnostics
{
    internal static ResourceReconcileResult Failed(ResourceAddress address, string code, string message, string? path = null,
        List<ResourceDiagnostic>? diagnostics = null)
    {
        var error = new ResourceDiagnostic(ResourceDiagnosticSeverity.Error, code, message, path) { Resource = address.Resource };
        return new ResourceReconcileResult
        {
            State = ResourceReconcileState.Failed,
            Diagnostics = diagnostics is null ? [error] : [.. diagnostics, error],
        };
    }
}
