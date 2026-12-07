using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;

internal sealed class TestAccessProvider : IResourceAccessProvider
{
    private readonly bool _granted;

    internal TestAccessProvider(bool granted)
    {
        _granted = granted;
    }

    internal List<(string Credential, string Permission, object Scope)> Checks { get; } = [];

    public ValueTask<bool> CheckAccessAsync(string credential, string permission, ApplicationId application, CancellationToken cancellationToken = default)
    {
        Checks.Add((credential, permission, application));
        return ValueTask.FromResult(_granted);
    }

    public ValueTask<bool> CheckAccessAsync(string credential, string permission, ResourceAddress resource, CancellationToken cancellationToken = default)
    {
        Checks.Add((credential, permission, resource));
        return ValueTask.FromResult(_granted);
    }
}
