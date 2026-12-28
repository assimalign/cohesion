# Assimalign.Cohesion.Database.Testing

Integration testing for Cohesion database programs. The package's
`DatabaseApplicationTestFactory.FromProgram<TProgram>()` entry point runs the program's real
`Program.Main` on a background thread inside its own Core `AppEnvironmentScope`, and `StopAsync`
requests shutdown through that scope and waits for `Main` to return; a non-zero exit code throws.
The retired resource integration (an isolated `ResourceContext`, and readiness and stop through
the generated admin plane) was removed on 2026-10-31 with the application-model restart
(assimalign/cohesion#1759). `StartAsync` returns once the entry point is running, without waiting
for readiness.

The program stays an ordinary top-level `Program.cs`:

```csharp
DatabaseApplicationBuilder builder = DatabaseApplication.CreateBuilder(args);
builder.AddSqlEngine("app-sql", sql =>
{
    sql.Options.RootPath = builder.Configuration["App:DataPath"] ?? "data";
    sql.AddDatabase("app", database => database.Schema(schema =>
        schema.Table("Account", table =>
        {
            table.Column("Id").IntType().NotNull();
            table.Constraint("PK_Account").PrimaryKey("Id");
        }))));
    sql.AddServer(server => server.Listen(new Uri("cohesion-db://127.0.0.1:5740")));
});

await using DatabaseApplication application = builder.Build();
await application.RunAsync();

public partial class Program { }
```

The test references that executable and drives the same entry point used out of process:

```csharp
await using DatabaseApplicationTestFactory factory = DatabaseApplicationTestFactory.FromProgram<global::Program>(
    new DatabaseApplicationTestFactoryOptions { Arguments = ["--App:DataPath=" + dataPath] });

await factory.StartAsync();

// Exercise the program through Database.Client, then stop it gracefully.
await factory.StopAsync();
```

- The package has no assertion helpers and no test-framework dependency.
- Factories stop the program through its scope's shutdown, the way a signal stops it out of
  process; they add no test-only bootstrap path.
- The compiler-rooted entry point plus the generic preservation annotation make the
  sanctioned `Assembly.EntryPoint` invocation trim/NativeAOT safe.
- No assembly scanning, dynamic loading, or runtime code generation is used.

## Running this project's tests

**This suite does not run correctly with the commands that work everywhere else in the area.**
Two things differ, and both have cost real debugging time:

**1. Pass the csproj, not the directory.** `tests/` holds two projects — `.Tests.csproj` and the
`.TestHost.csproj` fixture — so `dotnet test <dir>` fails with `MSB1050: Specify which project or
solution file to use`. In a scripted loop that filters output, that error is indistinguishable
from a project that simply has no tests, so the suite silently does not run:

```bash
dotnet test resources/Database/Assimalign.Cohesion.Database.Testing/tests/Assimalign.Cohesion.Database.Testing.Tests.csproj
```

**2. Pack the local feed first.** The acceptance tests build
`fixtures/Assimalign.Cohesion.Database.SampleHost` and the TCP composition consumer
`fixtures/Assimalign.Cohesion.Database.TcpSdkHost` through the real `Sdk.Database`, which resolves
its SDK and framework packages from `_out/packages`. Without them the fixture cannot build and the
tests fail on missing generated output rather than on anything they are actually asserting:

```bash
pwsh scripts/Install-Local.ps1 -Configuration Release -SkipLibraries
```

This is the same command the `database-testing-pack` job runs in
[`.github/workflows/resource-database.yml`](../../../.github/workflows/resource-database.yml)
before the `Database.Testing E2E` matrix. Run it once; it is reused across runs until the packed
versions change.

**Do not write a new bootstrap script for this.** `Install-Local.ps1` already packs the SDK and
framework closure into `_out/packages` and is the documented dev loop in the repo's `CLAUDE.md`.

See [`docs/OVERVIEW.md`](docs/OVERVIEW.md) and [`docs/DESIGN.md`](docs/DESIGN.md).

## Shared TCP SDK acceptance

The [TCP SDK fixture](fixtures/Assimalign.Cohesion.Database.TcpSdkHost/README.md) uses only
SDK framework references. It checks compiler visibility of `Database.Tcp` and
`Connections.Security` and runtime-only delivery of `Connections.Tcp`. The parent checks
authentication and Ping over plain TCP for KeyValuePair, Graph and Blob and over TLS
for Documents. It verifies the server certificate against the SHA-256 hash in `READY`.
