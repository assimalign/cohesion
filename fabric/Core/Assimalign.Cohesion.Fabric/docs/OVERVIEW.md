# Assimalign.Cohesion.Fabric

Each resource model declares the typed resources owned by one tenant or application. This
project holds the types every other fabric project builds on: the resource and its properties, its definition,
bindings, the model and its builder, the identifiers, and the serializer for the model document. It references
`Assimalign.Cohesion.Core` and no other fabric project.

## What is in it

| Piece | Types | Role |
| --- | --- | --- |
| Identifiers | `TenantId`, `ApplicationId`, `ResourceScope`, `ResourceCategory`, `ResourceId`, `ResourceAddress` and the three name types | Identify a model's owner and the resources within that scope |
| Resource | `IResource`, `Resource`, `Resource<TProperties>`, `ResourceProperties` | A resource's desired state and metadata |
| Definition | `ResourceDefinition`, `ResourceDefinition<TResource>`, `ResourceWritableProperty`, `ResourcePropertyChange` | A resource with its prerequisites, its rules and the properties a change may replace |
| Binding | `ResourceBinding`, `ResourceBinding<TReference>`, `ResourceBindingOrder` | A resource that travels with another and is applied before or after it |
| Model | `ResourceModelBuilder`, `ResourceModelContext`, `ResourceModel` | Collects declarations and builds the model of one tenant or application |
| Values | `ResourceValue<T>`, `ResourceOutputReference`, `ResourceReference<TResource>` | A literal or another resource's output, and a reference to a declared resource |
| Diagnostics | `ResourceDiagnostic`, `ResourceDiagnosticSeverity`, `ResourceValidationContext` | What validation reports |
| Serialization | `ResourceModelSerializer`, `ResourceModelSerializerContext`, `ResourceModelReader`, `ResourceModelWriter`, `IResourceReadable<TSelf>` | Writes and reads model and resource documents |

Diagnostics are in the `Assimalign.Cohesion.Fabric.Diagnostics` namespace and serialization in
`Assimalign.Cohesion.Fabric.Serialization`. Everything else is in `Assimalign.Cohesion.Fabric`.

## Usage

The project has no resource type of its own; an area package supplies them. With the Web area's `WebResource`:

```csharp
var application = new ApplicationId(new TenantId("contoso"), "storefront");

ResourceModel model = new ResourceModelBuilder(application)
    .AddResource(context => new WebResource("api"))
    .Build();

foreach (var definition in model.Definitions)
{
    var validation = new ResourceValidationContext();
    await definition.Resource.ValidateAsync(validation);
}

await ResourceModelSerializer.Default.SerializeResourceModelAsync(stream, model);
```

An AppHost does not use `ResourceModelBuilder` directly. `ApplicationBuilder` in
`Assimalign.Cohesion.Fabric.Application.Hosting` is a model builder, and each area adds its own section to it
(`builder.Web`, `builder.Storage`, `builder.Identity`).

Set metadata in a resource's declaration callback with `resource.Metadata["owner"] = "payments"`.
The document carries those entries on the resource, alongside its desired properties.
Derived resources can use `Detach()` to prepare a resource and its properties for a desired-state transformation.

The design is in [DESIGN.md](DESIGN.md). The design of the whole application model is in
[`docs/programs/APPLICATION_MODEL_RESOURCE_PROVIDERS.md`](../../../../docs/programs/APPLICATION_MODEL_RESOURCE_PROVIDERS.md).
