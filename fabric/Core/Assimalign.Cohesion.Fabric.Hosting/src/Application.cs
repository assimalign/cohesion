using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Hosting;

namespace Assimalign.Cohesion.Fabric.Hosting;

internal sealed class Application : Host<ApplicationContext>, IApplication
{
    private readonly ResourceModel _model;

    internal Application(ApplicationContext context, ResourceModel model) : base(new Options())
    {
        Context = context;
        _model = model;
    }

    public override ApplicationContext Context { get; }

    IApplicationContext IApplication.Context => Context;

    Task IApplication.StartAsync(CancellationToken cancellationToken)
        => ((IHost)this).StartAsync(cancellationToken);

    Task IApplication.StopAsync(CancellationToken cancellationToken)
        => ((IHost)this).StopAsync(cancellationToken);

    protected override Task OnStartingAsync(CancellationToken cancellationToken = default)
        => Context.Runner.RunAsync(_model, cancellationToken);

    private sealed class Options : HostOptions<ApplicationContext>;
}
