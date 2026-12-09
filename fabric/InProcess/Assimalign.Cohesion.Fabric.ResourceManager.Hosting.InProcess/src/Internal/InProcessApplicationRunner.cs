using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Diagnostics;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.InProcess.Internal;

internal sealed class InProcessApplicationRunner : IApplicationRunner
{
    private readonly InProcessHost _host;
    private readonly ConvergingInProcessPlatform _platform;

    internal InProcessApplicationRunner(InProcessHost host, ConvergingInProcessPlatform platform)
    {
        _host = host;
        _platform = platform;
    }

    public async Task RunAsync(ResourceModel model, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        await _host.EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _host.Shutdown);
        var result = await _host.ResourceManager.DeployAsync(model, cancellation.Token).ConfigureAwait(false);

        Console.WriteLine(string.Format(CultureInfo.InvariantCulture, InProcessHostErrorMessages.Revision, result.Revision));
        foreach (var diagnostic in result.Diagnostics)
        {
            var output = diagnostic.Severity == ResourceDiagnosticSeverity.Error ? Console.Error : Console.Out;
            output.WriteLine(string.Format(CultureInfo.CurrentCulture, InProcessHostErrorMessages.Diagnostic,
                diagnostic.Severity, diagnostic.Resource, diagnostic.Path, diagnostic.Code, diagnostic.Message));
        }
        foreach (var (address, url) in _platform.GetUrls(model.Application))
        {
            Console.WriteLine($"{address} url {url}");
        }
        if (result.Diagnostics.Any(static diagnostic => diagnostic.Severity == ResourceDiagnosticSeverity.Error))
        {
            throw new InvalidOperationException(InProcessHostErrorMessages.DeploymentFailed);
        }
    }
}
