# Assimalign.Cohesion.Fabric.ResourceManager.Identity design

## Design intent

An identity system does two jobs for a resource manager: it holds the identities, roles and grants an application
declares, and it answers whether a caller may do something. This project puts both jobs behind one class,
`IdentityProvider`, so that an identity system is written once and added with one call (decided 2026-12-07). The
system that stores a grant is then the same system that answers the access check the grant affects.

## Family map

The diagram shows the project's references. An arrow means "references".

```mermaid
flowchart LR
    RmIdentity["Fabric.ResourceManager.Identity"] --> Identity["Fabric.Identity"]
    RmIdentity --> Rm["Fabric.ResourceManager"]
    Identity --> Fabric["Fabric"]
    Rm --> Fabric
    Rm --> Platforms["Fabric.Platforms"]
```

No fabric project references this one. A platform package, or the program that composes a resource manager,
references it to supply or add an identity provider.

## One class, three categories

The resource manager contracts give a provider exactly one category. Identity has three:
`cohesion.identity/identity`, `cohesion.identity/roleDefinition` and `cohesion.identity/roleAssignment`.
`AddIdentityProvider` therefore adds three internal adapters, one per category, that all forward to the one
`IdentityProvider`:

| Resource manager call | Adapter does |
| --- | --- |
| `PlanAsync(resource)` | Returns an empty plan: an identity resource has no children |
| `ReconcileAsync(context)` | Casts `context.Resource` to the category's type and calls the matching `ApplyAsync` overload |
| `ReleaseAsync(context)` | Calls `RemoveAsync(context)`; `context.Resource` says which kind is removed |

**Why an abstract class and not three interfaces.** An identity system that implemented only some of the three
would leave a model that the resource manager cannot apply. One class with three abstract `ApplyAsync` overloads
makes the compiler require all of them.

**Why one `RemoveAsync`.** A release needs the resource's address and its recorded outputs, which the context
carries, and nothing typed. An implementation that needs the kind reads `context.Resource.Category`.

**Why the same object is the access provider.** `AddIdentityProvider` ends with `AddAccessProvider(provider)`.
A resource manager takes one access provider, so the call throws `InvalidOperationException` when one is already
set. A resource manager that wants a different access check must not use `AddIdentityProvider`; it adds its own
providers for the three categories instead.

`AddIdentityProvider` also calls `AddResourceType` for the three resource types. That records them with the
resource manager's host, which reads no model document yet, so today the call reserves the three categories.

## Apply order

The provider does not order anything. The model already says that an identity is applied before the resource that
runs as it, and that an assignment follows its identity and its role (`Fabric.Identity`'s design). The resource
manager's host reconciles in that order and releases in reverse, so `ApplyAsync` for an assignment can rely on its
identity and role having been applied in the same deploy.

## Error model

| Condition | Result |
| --- | --- |
| `provider` or the builder is `null` | `ArgumentNullException` |
| The builder already has an access provider | `InvalidOperationException` from the builder |
| A category already has a provider | `InvalidOperationException` when the resource manager is built |
| An adapter is handed a resource that is not its category's type | `ArgumentException` (`ResourceTypeMismatch`) naming the resource and the expected type |
| The identity system cannot apply a resource | The implementation returns `ResourceReconcileState.Failed` with diagnostics; it does not throw for an expected failure |

An adapter adds no diagnostics of its own. What `ApplyAsync` returns is what the deploy reports.

## AOT posture

No reflection and no serializer. The adapters are closed generic classes over the three resource types.

## Extending

A new identity resource type needs four changes together: the resource in `Fabric.Identity`, an abstract
`ApplyAsync` overload on `IdentityProvider`, an adapter, and its registration in `AddIdentityProvider`. The new
abstract member breaks every existing identity provider, which is intended: an implementation must add the
overload before it takes the new version.

## Non-goals

- No identity system. Nothing here creates a principal or stores a grant; an implementation does.
- No token validation. `CheckAccessAsync` receives the credential as the caller presented it, and the
  implementation decides what it means.
- No caching of access answers. Each call through `AsCaller` asks again.
