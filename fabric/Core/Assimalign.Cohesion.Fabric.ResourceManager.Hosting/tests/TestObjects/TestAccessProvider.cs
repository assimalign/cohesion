using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;

internal sealed class TestAccessProvider : IResourceManagerAccessProvider
{
    private readonly bool _granted;

    internal TestAccessProvider(bool granted)
    {
        _granted = granted;
    }

    internal List<(string Credential, string Permission, object Scope)> Checks { get; } = [];

    public ValueTask<bool> CheckAccessAsync(string credential, string permission, ResourceScope scope, CancellationToken cancellationToken = default)
    {
        Checks.Add((credential, permission, scope.GetPath()));
        return ValueTask.FromResult(_granted || credential == "operator");
    }

    public ValueTask<bool> CheckAccessAsync(string credential, string permission, ResourceAddress resource, CancellationToken cancellationToken = default)
    {
        Checks.Add((credential, permission, resource));
        return ValueTask.FromResult(_granted || credential == "operator");
    }
}
