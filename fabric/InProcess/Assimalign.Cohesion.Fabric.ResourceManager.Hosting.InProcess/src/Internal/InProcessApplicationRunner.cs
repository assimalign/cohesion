using System;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.InProcess.Internal;

internal sealed class InProcessApplicationRunner : IApplicationRunner
{
    private readonly InProcessHost _host;
    private readonly UrlTrackingInProcessPlatform _platform;
    private readonly IApplicationRunner _runner;

    internal InProcessApplicationRunner(InProcessHost host, UrlTrackingInProcessPlatform platform)
    {
        _host = host;
        _platform = platform;
        _runner = host.ResourceManager.AsRunner();
    }

    public async Task RunAsync(ResourceModel model, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        await _host.EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _host.Shutdown);
        await _runner.RunAsync(model, cancellation.Token).ConfigureAwait(false);
        foreach (var (address, url) in _platform.GetUrls(model.Application))
        {
            Console.WriteLine($"{address} url {url}");
        }
    }
}
