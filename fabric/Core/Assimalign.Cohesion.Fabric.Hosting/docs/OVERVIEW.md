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
References Fabric, Configuration and its EnvironmentVariables and Json sources,
DependencyInjection, FileSystem.Physical, Hosting, and Logging. AppHosts reference
[InProcess and the area providers](../../../README.md) to make their targets and declaration
verbs available.

See [DESIGN.md](DESIGN.md).
