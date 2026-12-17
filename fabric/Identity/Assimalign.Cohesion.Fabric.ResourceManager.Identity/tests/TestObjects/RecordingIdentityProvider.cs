using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager.Provider;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Identity.Tests.TestObjects;

internal sealed class RecordingIdentityProvider : IdentityProvider
{
    private static readonly ProviderResourceReconcileResult _ready = new() { State = ProviderResourceReconcileState.Ready };

    internal List<string> Calls { get; } = [];

    public override ValueTask<ProviderResourceReconcileResult> ApplyAsync(IdentityResource identity, ProviderResourceOperationContext context,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"identity {identity.Name}");
        return ValueTask.FromResult(_ready);
    }

    public override ValueTask<ProviderResourceReconcileResult> ApplyAsync(IdentityRoleDefinitionResource role, ProviderResourceOperationContext context,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"role {role.Name}");
        return ValueTask.FromResult(_ready);
    }

    public override ValueTask<ProviderResourceReconcileResult> ApplyAsync(IdentityRoleAssignmentResource assignment, ProviderResourceOperationContext context,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"assignment {assignment.Name}");
        return ValueTask.FromResult(_ready);
    }

    public override ValueTask<bool> RemoveAsync(ProviderResourceOperationContext context, CancellationToken cancellationToken = default)
    {
        Calls.Add($"remove {context.Resource.Name}");
        return ValueTask.FromResult(true);
    }

    public override ValueTask<bool> CheckAccessAsync(string credential, string permission, ResourceScope scope,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"check {credential} {permission} {scope.GetPath()}");
        return ValueTask.FromResult(false);
    }

    public override ValueTask<bool> CheckAccessAsync(string credential, string permission, ResourceAddress resource,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"check {credential} {permission} {resource}");
        return ValueTask.FromResult(false);
    }
}
