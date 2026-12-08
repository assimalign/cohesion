# Assimalign.Cohesion.Fabric.ResourceManager.Identity

Lets a resource manager operate identities, role definitions and role assignments, and answer access checks, through
one identity system. The project references `Assimalign.Cohesion.Fabric.Identity` and
`Assimalign.Cohesion.Fabric.ResourceManager`.

| Type | Role |
| --- | --- |
| `IdentityProvider` | The abstract class an identity system implements: one `ApplyAsync` per resource type, `RemoveAsync`, and the two `CheckAccessAsync` questions |
| `builder.AddIdentityProvider(provider)` | Adds a provider for each of the three identity categories, records the three resource types, and sets the provider as the resource manager's access provider |

The types are in the `Assimalign.Cohesion.Fabric.ResourceManager.Identity` namespace.

## Usage

An identity system derives from `IdentityProvider`:

```csharp
public sealed class DirectoryIdentityProvider : IdentityProvider
{
    public override ValueTask<ResourceReconcileResult> ApplyAsync(IdentityResource identity,
        ResourceOperationContext context, CancellationToken cancellationToken = default)
    {
        // Create or update the principal identity.Properties.IdentityId in the directory.
        return ValueTask.FromResult(new ResourceReconcileResult { State = ResourceReconcileState.Ready });
    }

    // ApplyAsync for a role definition and for a role assignment, RemoveAsync,
    // and the two CheckAccessAsync overloads follow the same pattern.
}
```

A resource manager adds it once:

```csharp
ResourceManagerBuilder builder = ResourceManagerBuilder.Create().UseTenant("contoso").AddPlatform(platform);
builder.AddIdentityProvider(new DirectoryIdentityProvider());

ResourceManagerHost manager = builder.Build();
```

`AddIdentityProvider` returns `IResourceManagerBuilder`, whose `Build()` returns an `IResourceManager`. Calling it as
a statement keeps the concrete builder, whose `Build()` returns the `ResourceManagerHost`.

From then on a deploy applies each identity, role and grant of a model through the provider, and every call made
through `manager.AsCaller(credential)` is checked by the provider's `CheckAccessAsync`.

A resource manager takes one access provider, so a second `AddIdentityProvider`, or one after `AddAccessProvider`,
throws `InvalidOperationException`.

The design is in [DESIGN.md](DESIGN.md).
