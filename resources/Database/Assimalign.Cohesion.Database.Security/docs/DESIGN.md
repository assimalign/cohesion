# Assimalign.Cohesion.Database.Security — Design

Security contracts shared by all five models (area architecture:
[docs/resources/Database/DESIGN.md](../../../../docs/resources/Database/DESIGN.md)). This project stays a leaf of
contracts: mechanisms (key storage, token validation, credential stores) belong
to implementations composed by the host, never here. Its tests
(`tests/DatabaseAuthenticatorTests.cs`) pin what the base checks before an
implementation's core runs.

## Why-this-not-that decisions

- **`DatabaseAuthenticator` is an abstract class, not an interface.** The Database
  area is concrete-first (`.claude/rules/database-area.md`), and this base is an
  inverted seam: the model servers in other assemblies call it, and the application
  implements it, so its constructor is `protected`. The public `AuthenticateAsync` is
  non-virtual. Owner decision 28 (2026-10-06) puts the null database/principal guards and
  cancellation check before the call to `protected abstract AuthenticateCoreAsync`, so an implementation never
  sees a null name or an already-canceled call. `AllowAll` is a static property on the
  base that returns an internal leaf (the `Aes.Create()` shape). The base replaced the
  `IDatabaseAuthenticator` interface and the static `DatabaseAuthenticator` factory
  class in #1258.
- **The authenticator lives here, not with the server runtime
  (`Database.Hosting`).** The server
  *drives* the handshake, but who-is-this is a security question that embedded
  hosts, replication peers, and future admin surfaces also need to answer. Homing
  the seam in the security contract project lets implementations ship without a
  dependency on the network front-end.
- **Evidence is opaque bytes, not a credential model.** The wire protocol's
  authenticate exchange carries method-specific payloads; typing them here would
  force every method (password, token, mTLS-derived proof) into one shape.
  Implementations parse the bytes they expect; the contract stays stable as
  methods are added. Structured challenge/response methods (SCRAM-style) will
  extend the seam rather than replace it — a multi-round contract is a
  deliberate later addition once a real method demands it.
- **`AllowAll` accepts every claimed principal without checking evidence.**
  For local development, an unset `Authenticator` selects `DatabaseAuthenticator.AllowAll`
  on TCP loopback (`localhost`, `127.0.0.0/8`, `::1`) and on listeners without a
  network address (in-memory, named pipe, Unix domain socket).
  Changing the bind address to a wildcard
  or another non-loopback IP requires an explicit choice. Server creation fails
  with [CK07103](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md#kernel)
  unless the application supplies an authenticator. Setting
  `options.Authenticator = DatabaseAuthenticator.AllowAll` explicitly accepts
  every caller on that address.
- **Authentication and authorization stay separate seams.** The authenticator runs
  once per session; an authorization decision (principal/resource/action) is made
  per operation. Collapsing them invites session-scoped caching bugs. No
  authorization seam exists yet: the `IAuthorizationService` placeholder had no
  implementer and no caller, and was deleted with #1257 instead of being kept for
  later (`database-area.md`: no abstraction "for later").

## Error model

None of its own yet: authenticators return false rather than throw for a failed
attempt (the server maps false to the wire's `AuthenticationFailed` error);
throwing is reserved for infrastructure failures, which surface as the
implementation's own exceptions. The base throws only `ArgumentNullException` and
`OperationCanceledException`, before the core runs.

## Diagnostics

The project reports through one internal event source named for its assembly,
`Assimalign.Cohesion.Database.Security` (`src/Internal/EventSource/DatabaseSecurityEventSource.cs`).
The public, non-virtual `AuthenticateAsync` writes every event, so one source covers the built-in
authenticator and every application's.

| Id | Event | Level | Payload |
| --- | --- | --- | --- |
| 1 | `AuthenticationSucceeded` | Verbose | `authenticator` (the leaf's type name), `database`, `principal` |
| 2 | `AuthenticationRejected` | Verbose | `authenticator`, `database`, `principal` |
| 3 | `AuthenticationFailed` | Error | `authenticator`, `database`, `principal`, `exceptionType` (full name), `exceptionMessage` |

A verdict is Verbose: the model server's own refused-handshake warning is the operator-facing
record of a rejection. A core that throws is an infrastructure failure, so an Error. Cancellation
during authentication writes no Security event. The model server reports its own handshake timeout.
Authentication events identify the principal and omit the evidence (#1343 Q4). The database and
principal come from the peer's startup frame, so each is cut to 256
characters and marked with `...`, as the model servers cut the same names in `HandshakeRefused`
and the root cuts the principal in `ServerSessionAuthenticated`. An authenticator's failure is an
infrastructure failure, so event 3 keeps the exception's `Message` (the area's failure rule in
[`docs/resources/Database/DESIGN.md`](../../../../docs/resources/Database/DESIGN.md#diagnostics-one-event-source-per-assembly)).
No counters.

**Nothing changes for the caller, and nothing is paid while nobody listens.** While the source is
off, `AuthenticateAsync` returns the core's task unchanged. While it is on, a verdict that completed
synchronously is reported at once and returned as a new completed task; otherwise a wrapper on a
pooling builder awaits it. A failure is captured by an exception filter that declines it, so it
reaches the caller unchanged, and is written from the `finally` of the same `try`, once the core's
own `finally` blocks released what they held: an application's core that throws synchronously
inside its own lock no longer runs every listener under that lock (the root's capture pattern). A
core that throws before it returns a task still throws from the call itself.

`DatabaseSecurityEventSourceTests` checks the name, the strict manifest, one event per verdict and
failure with its payload, the synchronous throw, a synchronous throw inside the core's lock written
after the lock is released, 300-character names written at 259 characters, the silent cancellation,
and that `AllowAll.AuthenticateAsync` allocates nothing while nobody listens (measured without an
await, so the per-thread count sees all of it).

## AOT posture

One abstract base plus one branch-free internal implementation — nothing to trim.

## Non-goals

- No principal/role/permission model here yet — when one arrives, its model-specific
  parts live in each model's engine project (`Database.{Model}`), not in separate
  security satellites, which were removed in the model consolidation.
- No credential storage or key material (see `Security.DataProtection` at the
  platform level for that machinery).
- No transport security. TLS belongs to the server's listener, whose options also request
  and validate client certificates. The authenticator receives no certificate and still
  decides whether to accept the principal.
