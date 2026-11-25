# Assimalign.Cohesion.Fabric.Hosting

Builds and runs an AppHost. `FabricApplication.CreateBuilder` takes the application name and
target platforms. Its builder declares resources, configures services, and builds a
`FabricApplication`. The application runs one command and returns its exit code.

```csharp
var builder = FabricApplication.CreateBuilder("orders", Platforms.InProcess);
await using IFabricApplication app = builder.Build();
return await app.RunAsync(args);
```

The builder also carries `Configuration` (appsettings files and `COHESION_CONFIG__` variables)
and `Logging`, as the area hosting modules do.

References Fabric.Authoring, DependencyInjection, Hosting, Configuration and Logging.

See [DESIGN.md](DESIGN.md).
