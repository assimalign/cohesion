using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.Application.Hosting.Tests.TestObjects;

/// <summary>
/// A runner that counts how often an application handed it a model.
/// </summary>
internal sealed class CountingRunner : IApplicationRunner
{
    internal int Runs { get; private set; }

    internal ResourceModel? Model { get; private set; }

    public Task RunAsync(ResourceModel model, CancellationToken cancellationToken = default)
    {
        Runs++;
        Model = model;
        return Task.CompletedTask;
    }
}
