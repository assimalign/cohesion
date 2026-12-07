using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager;

namespace Assimalign.Cohesion.Fabric.Identity.ResourceManager.Tests.TestObjects;

internal sealed class RecordingIdentityProvider : IdentityProvider
{
    private static readonly ResourceReconcileResult _ready = new() { State = ResourceReconcileState.Ready };

    internal List<string> Calls { get; } = [];

    public override ValueTask<ResourceReconcileResult> ApplyAsync(IdentityResource identity, ResourceOperationContext context,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"identity {identity.Name}");
        return ValueTask.FromResult(_ready);
    }

    public override ValueTask<ResourceReconcileResult> ApplyAsync(IdentityRoleDefinitionResource role, ResourceOperationContext context,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"role {role.Name}");
        return ValueTask.FromResult(_ready);
    }

    public override ValueTask<ResourceReconcileResult> ApplyAsync(IdentityRoleAssignmentResource assignment, ResourceOperationContext context,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"assignment {assignment.Name}");
        return ValueTask.FromResult(_ready);
    }

    public override ValueTask<bool> RemoveAsync(ResourceOperationContext context, CancellationToken cancellationToken = default)
    {
        Calls.Add($"remove {context.Resource.Name}");
        return ValueTask.FromResult(true);
    }

    public override ValueTask<bool> CheckAccessAsync(string credential, string permission, ApplicationId application,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"check {credential} {permission} {application}");
        return ValueTask.FromResult(false);
    }

    public override ValueTask<bool> CheckAccessAsync(string credential, string permission, ResourceAddress resource,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"check {credential} {permission} {resource}");
        return ValueTask.FromResult(false);
    }
}
