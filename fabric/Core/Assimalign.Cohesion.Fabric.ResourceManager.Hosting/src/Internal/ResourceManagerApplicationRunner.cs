using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Diagnostics;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

internal sealed class ResourceManagerApplicationRunner : IApplicationRunner
{
    private readonly ResourceManagerHost _host;

    internal ResourceManagerApplicationRunner(ResourceManagerHost host)
    {
        _host = host;
    }

    public async Task RunAsync(ResourceModel model, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        await _host.EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
        var result = await _host.DeployAsync(model, cancellationToken).ConfigureAwait(false);

        Console.WriteLine(string.Format(CultureInfo.InvariantCulture, Resources.Revision, result.Revision));
        var hasError = false;
        foreach (var diagnostic in result.Diagnostics)
        {
            var isError = diagnostic.Severity == ResourceDiagnosticSeverity.Error;
            hasError |= isError;
            var output = isError ? Console.Error : Console.Out;
            output.WriteLine(string.Format(CultureInfo.CurrentCulture, Resources.Diagnostic,
                diagnostic.Severity, diagnostic.Resource, diagnostic.Path, diagnostic.Code, diagnostic.Message));
        }
        if (hasError)
        {
            throw new InvalidOperationException(ResourceManagerErrorMessages.DeploymentFailed);
        }
    }
}
