# Assimalign.Cohesion.Database.Testing — Design

## Design intent

A database resource's schema and runtime composition live in its ordinary `Program.cs`.
Integration tests must not reproduce that composition in a callback or a second bootstrap:
doing so can pass while the deployable executable is broken.
`DatabaseApplicationTestFactory.FromProgram<TProgram>()` therefore drives
the executable entry point itself under a test-scoped carrier.

This is the Database equivalent of an application factory, but its boundary differs from
the socketless Web factory. Database wire clients already abstract their transports, while
a Database program also has before-accept provisioning and a long-running host. The factory
preserves those layers.

## Invocation model

The retired resource integration was removed on 2026-10-31 with the application-model restart
(assimalign/cohesion#1759), and its successor, `Assimalign.Cohesion.Database.Hosting.ApplicationModel`,
was removed with the old application model in #1869 on 2026-11-18.

`TProgram` is an assembly and entry-point marker, not a composition interface. Requiring an
`IDatabaseApplicationProgram` implementation or a factory delegate would add a test-only API
to every resource and create a second path around top-level statements.

The marker must be the actual declaring type of `Assembly.EntryPoint`. For C# top-level
statements, consumers make the compiler-created type nameable with an empty
`public partial class Program { }` declaration. The entry point may accept no arguments or
one `string[]`, and may return `void`, `int`, `Task`, or `Task<int>`.

## AOT and trimming posture

Top-level C# entry points have compiler-synthesized method names, so reflection-free method
naming is not available. The signed runtime design permits exactly one lookup:
`Assembly.EntryPoint`, on a method the compiler already roots. `FromProgram<TProgram>()` applies the matching
`DynamicallyAccessedMembers` annotation to its statically referenced marker. The small
invocation method carries an explicit trimming suppression documenting why this one lookup
and invoke are safe.

There is no assembly scan, `Assembly.Load*`, string-to-type activation, expression
compilation, reflection-based serialization, or runtime code generation. The testing
package is therefore trim/NativeAOT safe within the deliberately documented entry-point
exception.

## Hosting-isolation exception

Resource-area libraries normally cannot reference their concrete `*.Hosting` module
(`COHRES001`). The area's testing package is the single standing exception because its sole
purpose is to drive that concrete runtime. Its project declares exactly:

```xml
<CohesionHostingIsolationExemptions>Assimalign.Cohesion.Database.Hosting</CohesionHostingIsolationExemptions>
```

The exception does not flow to production libraries. `Database.Testing` is framework-neutral
test infrastructure and the nonpackable SDK sample is consumer evidence; neither moves
or duplicates runtime implementation.

## Non-goals

- Assertions, fixture base classes, and test-framework adapters.
- A second builder/composition callback or resource-specific bootstrap interface.
- Schema compilation or migration policy; the resource's normal builder owns declarations
  and provisioning, and their dedicated work items own compilation.

The fixture imports `Database.Sql.Schema.Migrations` for the `Schema` extension.
The SDK analyzes that declaration and writes `cohesion/database/sample.schema.json`
with its hash. At startup the add-on compares the compiled document with the last
revision and supplies a script for a change. The SQL engine runs the script before
any server accepts. A restart resumes at the committed prefix.

## Phase 29 Database composition migration

Database programs now capture `AddSqlEngine(name, sql => ...)` intent (B1 replaced the
phase-29 `AddSqlEngine((context, engine) => ...)` shape), register the server through that engine
builder's deferred `AddServer`, and declare the databases the engine provisions on the same
builder. One application Build
constructs and owns the engine and nested server, with every declared database
provisioned; the program disposes the application. The standalone template still
uses its ordinary local data path.
The Phase 29 migration changed composition only. Template acceptance explicitly builds all
five emitted Database programs; the Templates workflow runs when Database.Hosting,
Database.Sql, Database.Sql.Schema, Database.Client, Database.Sql.Client or
libraries/Connections change (`tooling-templates.yml`), so an API change those
programs compose reaches template CI.

## SDK startup acceptance

The SampleHost supports an opt-in READY/STOP handshake on a reserved loopback port.
The process test runs the packaged SDK executable and exercises the database over TCP.
It then deploys an additive declaration with the schema add-on. Restarting the older
executable would drop a column without opting in. Build fails with CS03105. Reopening
the newer declaration in Verify mode confirms that the newer data survived.
The main integration gate runs this suite after SDK packing.
The fixture disables the RID output suffix so the tests' recursive copy
puts its apphost directly under SampleHost/, as the executable test requires.

## Diagnostics

This test harness owns no EventSource. Database.Hosting reports application transitions and
cleanup failures; the root and model sources report the engine work the harness drives.

## Error and construction conventions (#1470)

Exception messages and format templates are generated from `src/Properties/ErrorMessages.resx`;
format arguments use the current culture. Cancellation and abort templates used during normal
cleanup are cached before reuse. Error identities remain separate from message text where a
structured diagnostic carrier exists. Standard .NET guards retain their argument names and exception types.


## Shared TCP binding in the SDK fixture (found during #1470)

The real SampleHost imports `Assimalign.Cohesion.Database` for the generic `Listen(Uri)`
extension supplied by Database.Tcp. Its SQL namespace import supplies model APIs; it does not
bring the shared server-options extension into scope. This fixture is compiled against the
installed SDK/framework packs after Install-Local, so it verifies the same exported binding an
application consumes. Retained outputs compiled against the former Sql.Tcp namespace must not
be used as evidence that a fresh compile succeeds. No fixture-specific listener or alternate
bootstrap replaces the resource's ordinary Program entry point.


## Workflow hang guards (#1470)

The Database workflow keeps a 60-minute build-job timeout and an explicit 45-minute E2E-job
timeout. The three latest successful consolidated main runs (39656175267, 39625288435 and
39285511469) measured at most 24m 1s for a build leg and 3m 15s for an E2E leg. Twice each
maximum rounded up to 15 minutes gives 60 and 15 minutes respectively; the issue's 45-minute
E2E minimum governs the latter. These job timeouts and the fixture's existing two-minute test
budget are hang guards. The shared build action retains blame-hang diagnostics and mini-dumps.


## Debugger inspection (#1470)

Eligible concrete source types use private nested debugger views of reviewed public/protected
state; existing inherited display/proxy pairs are reused. See the shared
[debugger convention](../../Assimalign.Cohesion.Database/docs/CONVENTIONS.md#debugger-inspection).
Runtime APIs, methods, allocation budgets, persistent formats and wire behavior are unchanged.

## Packaged TCP composition acceptance (#1391)

The [TCP SDK fixture](../fixtures/Assimalign.Cohesion.Database.TcpSdkHost/README.md) uses only
SDK framework references. It checks compiler visibility of `Database.Tcp` and
`Connections.Security` and runtime-only delivery of `Connections.Tcp`. The parent checks
authentication and Ping over plain TCP for KeyValuePair, Graph and Blob and over TLS
for Documents. It verifies the server certificate against the SHA-256 hash in `READY`.
