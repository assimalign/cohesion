using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Hosting;

namespace Assimalign.Cohesion.Fabric.Hosting;

internal sealed class Application : Host<ApplicationContext>, IApplication
{
    private readonly ApplicationManifest _manifest;

    internal Application(ApplicationContext context, ApplicationManifest manifest) : base(new Options())
    {
        Context = context;
        _manifest = manifest;
    }

    public override ApplicationContext Context { get; }

    IApplicationContext IApplication.Context => Context;

    Task IApplication.StartAsync(CancellationToken cancellationToken)
        => ((IHost)this).StartAsync(cancellationToken);

    Task IApplication.StopAsync(CancellationToken cancellationToken)
        => ((IHost)this).StopAsync(cancellationToken);

    protected override Task OnStartingAsync(CancellationToken cancellationToken = default)
        => Context.Runner.RunAsync(_manifest, cancellationToken);

    private sealed class Options : HostOptions<ApplicationContext>;
}
