# Fabric platform resources design

## Design intent

A model is written once and can be deployed to more than one platform. Most resources are portable: a Web
application or a volume means the same thing on every platform. Some are not, such as a resource only Kubernetes
understands. This project gives those a marker and gives a resource manager the one operation it needs: keep what my
platform can apply.

The diagram shows where selection sits in a deploy.

```mermaid
flowchart LR
    Model["Model from the AppHost"] --> Select["SelectPlatform with the platform's name"]
    Select --> Selected["Portable resources and this platform's resources"]
    Selected --> Order["Ordered, validated and applied by the resource manager"]
```

The AppHost sends the whole model. The resource manager's host selects with its platform's name, and only the selected
model is ordered, validated and applied.

## Decisions

**One model, selected by the receiver.** The AppHost does not filter its model for a target. A resource manager
serves exactly one platform, so it is the one place that knows which platform resources apply. The rejected
alternative was a model per platform built in the AppHost: it would have made the AppHost name its target at build
time and build the model again for each one.

**The marker is an interface on the resource.** `IPlatformResource.Platform` names the platform. A portable resource
does not implement it and is always kept. A field on every resource was rejected because the portable case, which is
the common one, would have carried a value that means nothing.

**Platform names compare without regard to case.** `PlatformName` is a generated value type with ordinal,
case-insensitive comparison, so `Kubernetes` and `kubernetes` select the same resources.

**Selection keeps declaration order and the definitions themselves.** `SelectPlatform` returns a new `ResourceModel`
that holds the selected `ResourceDefinition` objects unchanged. It does not rewrite prerequisites. A selected resource
that depends on a resource of another platform therefore keeps that prerequisite, and the resource manager refuses
the model when it orders it, naming both resources. A portable resource should not depend on a platform resource.

**The model document has no platform field.** The root project writes the document and may not reference this one,
so the envelope carries nothing about platforms. A platform resource type that is read back returns its platform
itself.

## Error model

`SelectPlatform` throws `ArgumentNullException` for a null model and `ArgumentException` when the requested platform
has no value, when a definition has no resource, when two definitions carry the same ID, or when a platform resource
names no platform. Messages come from `src/Properties/ErrorMessages.resx`.

## Placement

The project sits under `fabric/Core/` beside the root model (decided 2026-12-07). Platform packages themselves, with
their clients and drivers, live in the `cohesion-platforms` repository and reference this project and
`Assimalign.Cohesion.Fabric.ResourceManager`.

## Non-goals

- No platform. This project names platforms and marks resources; it implements none.
- No list of known platform names. A platform package chooses its own.
- No translation of a portable resource into a platform's objects. That is a provider's work.
