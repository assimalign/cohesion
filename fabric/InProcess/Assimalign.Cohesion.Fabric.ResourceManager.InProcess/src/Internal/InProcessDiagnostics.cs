using System.Collections.Generic;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.ResourceManager.Provider;

namespace Assimalign.Cohesion.Fabric.ResourceManager.InProcess.Internal;

internal static class InProcessDiagnostics
{
    internal static ProviderResourceReconcileResult Failed(ResourceAddress address, string code, string message, string? path = null,
        List<ResourceDiagnostic>? diagnostics = null)
    {
        var error = new ResourceDiagnostic(ResourceDiagnosticSeverity.Error, code, message, path) { Resource = address.Resource };
        return new ProviderResourceReconcileResult
        {
            State = ProviderResourceReconcileState.Failed,
            Diagnostics = diagnostics is null ? [error] : [.. diagnostics, error],
        };
    }
}
