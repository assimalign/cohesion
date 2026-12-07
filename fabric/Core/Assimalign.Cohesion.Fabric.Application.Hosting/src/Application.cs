using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Hosting;

namespace Assimalign.Cohesion.Fabric.Application.Hosting;

public sealed class Application : Host<ApplicationContext>, IApplication
{
    internal Application(ApplicationContext context) : base(new Options())
    {
        Context = context;
    }

    public override ApplicationContext Context { get; }

    IApplicationContext IApplication.Context => Context;

    Task IApplication.StartAsync(CancellationToken cancellationToken)
        => ((IHost)this).StartAsync(cancellationToken);

    Task IApplication.StopAsync(CancellationToken cancellationToken)
        => ((IHost)this).StopAsync(cancellationToken);

    protected override Task OnStartingAsync(CancellationToken cancellationToken = default)
        => Context.Runner.RunAsync(Context.Model, cancellationToken);

    private sealed class Options : HostOptions<ApplicationContext>;
}
