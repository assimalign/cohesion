using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Client.Tests.TestObjects;

internal sealed class HttpTestAccessProvider : IResourceAccessProvider
{
    public ValueTask<bool> CheckAccessAsync(string credential, string permission, ApplicationId application,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(credential == "granted" &&
            (permission != "cohesion.fabric/application/read" || application.Name.Value != "private"));

    public ValueTask<bool> CheckAccessAsync(string credential, string permission, ResourceAddress resource,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(credential == "granted");
}
