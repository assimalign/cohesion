# Database sample host fixture

This non-packable acceptance fixture composes the SQL engine, its server and its one database in
its ordinary `Program.cs`, through the three composition levels of the engine extensibility design
(B1, owner decisions 49 to 59 of 2026-10-09): the application builder registers the engine
`sample-sql` with `AddSqlEngine`, the engine builder sets its options, adds its TCP server with
`AddServer(server => server.Listen(...))` and declares the database `sample`, and the database
builder declares its schema inline with `database.Schema(...)`.

That inline declaration is the one schema source. At build time the `Sdk.Database` compiler reads
it as an anchor and writes `obj/<configuration>/<framework>/cohesion/database/sample.schema.json`
and `sample.schema.sha256`. During application `Build()` the SQL engine opens or creates `sample`.
The `Database.Sql.Schema.Migrations` supplier compiles that declaration and reads
the last recorded revision. The engine runs the transition one statement at a time
before the host accepts connections. A retry resumes after the committed prefix.

The fixture is owned by `Database.Testing`. The retired resource integration was removed on
2026-10-31 with the application-model restart (assimalign/cohesion#1759), and its successor,
`Assimalign.Cohesion.Database.Hosting.ApplicationModel`, was removed with the old application
model in #1869 on 2026-11-18.

The opt-in Sample:TestHandshake=true mode reserves a loopback port in 20000-31999 through Build,
retrying occupied/reserved candidates below the platform ephemeral ranges. It releases the port
immediately before StartAsync, writes READY with its port and waits for STOP on stdin.
Database.Testing verifies a successful connection and a refused destructive transition
when an older executable opens a newer schema. Test mode reports CS03105 and exits
with a failure status. Ordinary mode retains RunAsync. AppendRuntimeIdentifierToOutputPath=false puts the
self-contained apphost in bin/<configuration>/net11.0 so the acceptance copy places it directly
in SampleHost/, matching the executable path the test launches. Clean output is required when
verifying the copy, so an older flat apphost cannot mask a RID-directory regression.

The sequence below shows the ordinary build and run of the fixture.

```mermaid
sequenceDiagram
    participant Program
    participant Builder as DatabaseApplicationBuilder
    participant Sql as SqlDatabaseEngineBuilder
    participant Application as DatabaseApplication
    Program->>Builder: AddSqlEngine("sample-sql", configure)
    Program->>Builder: Build
    Builder->>Sql: configure: Options, AddServer, AddDatabase("sample")
    Builder->>Sql: Build
    Sql-->>Builder: engine with "sample" provisioned, server stopped
    Builder-->>Program: application owning engine and server
    Program->>Application: RunAsync, then the server accepts
    Program->>Application: DisposeAsync
```
