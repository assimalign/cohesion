# TCP SDK acceptance fixture design

Each engine declares `app`. KeyValuePair, Graph and Blob call
`AddServer(server => server.Listen(endpoint))`. Documents supplies `TlsServerOptions` to
the second overload. The program imports `Assimalign.Cohesion.Database` for the extensions
and `Assimalign.Cohesion.Connections.Security` for the options. Only the SDK supplies
assembly references. The fixture links the sample's certificate helper as source.

The test builds and runs a separate SDK consumer.

```mermaid
flowchart LR
    Tests["Database.Testing.Tests"] -->|"build only"| Fixture["TcpSdkHost"]
    Fixture --> SDK["Sdk.Database"]
    SDK --> App["App / App.Database packs"]
```

The parent builds the fixture with `ReferenceOutputAssembly=false` and copies its
self-contained output. The fixture records the compiler's `ReferencePath` identities after
`ResolveAssemblyReferences`. The parent requires `Database.Tcp` and `Connections.Security`
from the `App.Database` reference pack. It checks that `Connections.Tcp` appears beside the
executable and is absent from the compiler inputs.

The application owns four in-memory engines and their servers. It tries up to five groups
of four consecutive loopback ports if the OS refuses a bind. Only a successful
`StartAsync` produces `READY`. The parent reads the four ports and the SHA-256 hash of
the self-signed certificate from that line. It accepts only that certificate for
`localhost` on the Documents connection. The private key stays in the child process.

Each external DatabaseClient binds one of the exported model protocol-family singletons. Renting
a connection completes Startup, authentication and Ready. A private test-only
DatabaseProtocolExchange sends Ping and requires Pong without adding any public API. No typed
model connection exposes a Ping method, so the existing generic exchange seam owns that check.
The test then sends STOP and requires STOPPED and exit code zero. Application stop precedes
engine disposal, and every server/listener is released by its existing owner.

The process lifetime and parent operation budgets are 90-second hang guards. Cleanup gets an
independent 30-second hang guard, so cancellation does not skip graceful stop. On failure, the
parent closes stdin first and kills only the process it started if that process refuses to exit.
A separate 30-second hang guard then confirms the killed process has exited. The parent never
scans or kills other dotnet processes. No allocation, timing ratio or duration maximum
is an acceptance assertion.

Run `pwsh scripts/Install-Local.ps1 -Configuration Release -SkipLibraries` before the parent suite.
The fixture runs unmanaged and leaves schema tooling off. SampleHost covers SQL schema
compilation and durable restart.
