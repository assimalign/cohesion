# Assimalign.Cohesion.Database.Client — Overview

SQL, Key-Value, Graph, Documents and Blob clients inherit connection management from
`Database.Client`. Choose a model client for its typed operations. Use the bases to manage
connections and handle failures across models.

## Scope

- `DatabaseClientOptions` supplies `Settings` and `ConnectionFactory`. Each model fixes its own
  message family. The application chooses an `IDuplexConnectionFactory` for its transport.
- `DatabaseConnectionSettings` accepts typed values or a connection string containing
  `Database`, `Principal`, `Password`, `Endpoint=host[:port]` and `MaxPoolSize`.
- `DatabaseClient.ConnectAsync` opens a new model connection over a pooled or newly authenticated
  session. Dispose the client to close its pool.
- `DatabaseConnection` admits one exchange at a time. `DisposeAsync` returns a healthy session
  to the pool. For SQL, Graph and Documents this includes rolling back unfinished work.
  `AbortAsync` discards the session. Both cancel and join an active exchange. Later calls
  await the same task. `IsOpen` becomes false, but `Database`, `Principal`, `ServerVersion`
  and `Capabilities` still report the handshake.
- `DatabaseClientException` covers all five model exceptions and connection text errors.
  Inspect `Code` for the protocol category and `Diagnostics` for structured errors. A failed
  dial reports `ConnectionFailure` and carries the transport error as its direct inner exception.

## Dependencies

`Database.Types` (`DatabaseType` identities and `Diagnostic`), `Database.Protocol`
(framing + shared messages and family binding), `Connections` (transport factories).
It does not reference the `Database` root: `DatabaseClientException` is its own
exception root.

## Usage

```csharp
using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Sql.Client;

await using var client = SqlClient.Create(new SqlClientOptions
{
    Settings = DatabaseConnectionSettings.Parse("Database=app;Principal=svc;Endpoint=db:5740"),
    ConnectionFactory = connectionFactory,
});

await using SqlConnection connection = await client.ConnectAsync();
SqlResultSet rows = await connection.QueryAsync("SELECT id, name FROM users");
```

A server that [accepts
passwords](../../Assimalign.Cohesion.Database.Security/docs/OVERVIEW.md#principals-of-a-database)
needs one in the settings: add `Password=...` to the connection string, or set
`DatabaseConnectionSettings.Password`. A client with a password refuses a server that does not ask
for it ([why](DESIGN.md#login-with-a-password)).

Read the Database wire address from configuration and keep it typed:

```csharp
Uri endpoint = new Uri(configuration["Database:Endpoint"]!);
DatabaseConnectionSettings settings = DatabaseConnectionSettings.For(
    endpoint,
    database: "app",
    principal: "orders-api");
```

`For(Uri)` requires a Cohesion endpoint URI—an absolute, host-bearing value with a valid port and
no user information, query, or fragment—and maps its `IdnHost` and `Port` directly to the socket
endpoint without formatting and reparsing a string.

See [DESIGN.md](DESIGN.md) for the pooling and settings decisions.

## Application exchanges

Implement `DatabaseProtocolExchange<long>.ExecuteCoreAsync` in an `AppExchange`. Pass the
same family instance to the exchange and the client. Derive `AppOptions` from
`DatabaseClientOptions` and `AppException` from `DatabaseClientException`, passing the four
exception arguments to its protected constructor. The connection can expose just one operation.

```csharp
sealed class AppConnection : DatabaseConnection
{
    public ValueTask<long> RunAsync(CancellationToken cancellationToken = default)
        => ExecuteAsync(new AppExchange(), cancellationToken);
}

sealed class AppClient : DatabaseClient
{
    private AppClient(AppOptions options) : base(options, AppProtocol.Family) { }
    public static AppClient Create(AppOptions options) => new AppClient(options);

    protected override DatabaseConnection CreateConnectionCore() => new AppConnection();

    protected override DatabaseClientException CreateExceptionCore(ProtocolErrorCode code,
        string message, IReadOnlyList<Diagnostic> diagnostics, Exception? innerException)
        => new AppException(code, message, diagnostics, innerException);

    public new async ValueTask<AppConnection> ConnectAsync(
        CancellationToken cancellationToken = default)
        => (AppConnection)await base.ConnectAsync(cancellationToken).ConfigureAwait(false);
}
```

Application code can then call `await using var connection = await client.ConnectAsync()`
and `long result = await connection.RunAsync()`.

For a byte stream, implement `DatabaseStreamingExchange` and use `ExecuteStreamingAsync` on
the derived connection. Dispose the stream and the connection separately.

## Dedicated test actors (#1285)

Deadline-dependent peers and busy test drivers use the linked Storage test helper's LongRunning
threads. Ordinary async driver continuations stay on their actor scheduler, without changing
SynchronizationContext. Existing deadlines of 25 seconds or more are hang guards. Runner settings
impose no parallel-thread cap. See the
[scheduling audit](../../Assimalign.Cohesion.Database.Storage/docs/TEST-HYGIENE-AUDIT.md) for every
original Task.Run site, the exact journal counters and the physical index-work guards.

Pool return discards sessions whose transaction status cannot be verified (#1540).

## Error and construction conventions (#1470)

Exception messages and format templates are generated from `src/Properties/ErrorMessages.resx`;
format arguments use the current culture. Cancellation and abort templates used during normal
cleanup are cached before reuse. Error identities remain separate from message text where a
structured diagnostic carrier exists. Standard .NET guards
retain their argument names and exception types.

## Debugger inspection

The client and connection bases supply debugger views inherited by the model types. Inspection
omits transport callbacks and live state that requires taking a lock. See the shared
[debugger convention](../../Assimalign.Cohesion.Database/docs/CONVENTIONS.md#debugger-inspection).

## Function exchange canary

The client-only NativeAOT sample exercises `KeyValueConnection.InvokeFunctionAsync` against an
in-memory protocol peer for an Int64 value, NULL, and binary data. It verifies parameterized CALL
text, typed component encoding, result headers and materialized values through the existing
Execute/result frames. The pre-trim reference-closure guard still excludes engine, parser,
storage and transaction assemblies; the canary gains no engine reference.

## Lease cancellation completion

Disposing or aborting an active rental joins its queued cancellation callbacks before exchange
cleanup disposes their source. Cancellation and cleanup claim ownership under the lease lock;
callbacks, source disposal and pool return run outside it. Callback failures still reach the
returning caller after the exchange and pool slot are released, while the exchange retains its
original result or cancellation exception. Repeated disposal joins the same return task.
See [DESIGN.md](DESIGN.md#lease-cancellation-completion).
