# TCP SDK acceptance fixture

The program uses only `Sdk.Database`. It calls `server.Listen(endpoint)` for KeyValuePair,
Graph and Blob and `server.Listen(endpoint, tlsOptions)` for Documents. All four engines
use in-memory storage. The fixture runs unmanaged and leaves schema compilation to SampleHost.

Database.Testing starts the process and waits for `READY`. It checks the Documents server's
certificate, authenticates and requires Pong from every model. It sends `STOP` to request
shutdown. The build also checks that the compiler can see `Database.Tcp` and
`Connections.Security` while `Connections.Tcp` ships only at run time.

See [DESIGN.md](DESIGN.md) for ownership, readiness and build prerequisites.
