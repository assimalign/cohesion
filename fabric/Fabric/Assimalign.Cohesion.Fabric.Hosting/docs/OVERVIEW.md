# Assimalign.Cohesion.Fabric.Hosting

Builds and runs an AppHost. `FabricApplication.CreateBuilder` takes the application name and
target platforms. Its builder declares resources, configures services, and builds a
`FabricApplication`. The application runs one command and returns its exit code.

```csharp
using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Fabric.Hosting;
using Assimalign.Cohesion.Fabric.Providers;

var builder = FabricApplication.CreateBuilder("orders", Platforms.InProcess);
await using IFabricApplication app = builder.Build();
return await app.RunAsync(args);
```

The builder also carries `Configuration` (appsettings files and `COHESION_CONFIG__` variables)
and `Logging`, as the area hosting modules do.

The concrete builder, application, and context use `Assimalign.Cohesion.Fabric.Hosting`.
References Fabric, DependencyInjection, Hosting, Configuration and Logging.

See [DESIGN.md](DESIGN.md).
