# Assimalign.Cohesion.Fabric.ResourceManager.Client

Use `ResourceManagerClient` to deploy an application, list deployments, read a resource, change
its properties or invoke an action through the resource manager's HTTP endpoint.

```csharp
using var client = ResourceManagerClient.Create(endpoint, tenant, credential);
client.AddResourceConverters(new ResourceModelSerializerOptions().AddWebConverters());
var builder = ApplicationBuilder.Create(tenant, "storefront", client.AsRunner());
```

The AppHost runner prints the deployment revision and diagnostics. Register a resource type before
reading that category. List reads and deploys work without client-side type registrations. Use the
server's root HTTP address and pass its tenant separately. Keep the client alive while its runner is in use.

See [DESIGN.md](DESIGN.md) for result and error handling.
