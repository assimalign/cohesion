using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.DependencyInjection;

namespace Assimalign.Cohesion.Fabric.Hosting.Tests.TestObjects;

internal sealed class DeclaredApplication : IFabricApplicationRunner
{
    private FabricApplicationDefinition _definition = null!;

    internal static DeclaredApplication Capture(FabricApplicationBuilder builder)
    {
        var capture = new DeclaredApplication();
        builder.Services.AddSingleton<IFabricApplicationRunner>(capture);
        using var app = builder.Build();
        app.RunAsync([]).GetAwaiter().GetResult();
        return capture;
    }

    internal int Count => _definition.Resources.Count;

    internal string Describe(string name)
        => _definition.Resources.Zip(_definition.DescribeResources())
            .Single(resource => resource.First.Name.Value == name).Second;

    Task<int> IFabricApplicationRunner.RunAsync(FabricApplicationDefinition application, CancellationToken cancellationToken)
    {
        _definition = application;
        return Task.FromResult(0);
    }
}
