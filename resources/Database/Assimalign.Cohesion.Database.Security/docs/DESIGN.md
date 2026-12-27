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
  methods are added. An implementation gets one answer of the client and no more rounds.
- **The login with a password uses the same base.** It has several rounds. The model servers
  exchange them and hand the client's last message to an authenticator of their own, so such a login
  has the events of every other one. That authenticator needs the keys that a database stores, so it
  lies with the engines ([Passwords of
  principals](../../Assimalign.Cohesion.Database/docs/DESIGN.md#passwords-of-principals)).
- **`AllowAll` accepts every claimed principal without checking evidence.**
  For local development, an unset `Authenticator` selects `DatabaseAuthenticator.AllowAll`
  on TCP loopback (`localhost`, `127.0.0.0/8`, `::1`) and on listeners without a
  network address (in-memory, named pipe, Unix domain socket), unless the server accepts passwords.
  Changing the bind address to a wildcard
  or another non-loopback IP requires an explicit choice. Server creation fails
  with [CK07103](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md#kernel)
  unless the application supplies an authenticator or accepts passwords. Setting
  `options.Authenticator = DatabaseAuthenticator.AllowAll` explicitly accepts
  every caller on that address. It cannot stand beside passwords (`CK07108`).
- **An authenticator returns who the caller is, not a yes or no.** The principal in
  the startup frame is only a name that the client claims. The authenticator answers
  with the caller that the evidence proved. A null result refuses the attempt.
- **The caller is the runtime's `ClaimsPrincipal`, not a type of this project.** Its claims
  carry what a mapping to principals of the database needs: the subject, the issuer
  that vouches for it (`Claim.Issuer`) and the groups. `Web.Authentication` describes its
  callers in the same way, so code that turns a token or a certificate into claims can
  serve both. An `IPrincipal` alone says nothing about the issuer or the groups.
- **One place reads the claims.** `shared/CallerClaims` finds the subject and the groups of a
  caller. This project compiles it for its events, and the five engines for the role of the caller.
  It is source and no public type, because an application has no use for it.
- **A principal that is not authenticated is a refusal.** The runtime also has principals
  that prove nobody: one without an identity, and one whose `ClaimsIdentity` was created
  without an authentication type. `AuthenticateAsync` returns null for them, so a server
  has one case to refuse. Of several identities, the one that `ClaimsPrincipal.Identity`
  returns decides.
- **Authentication and authorization stay separate.** The authenticator runs once per
  session and never decides a role: what a caller may do is decided by the
  database that it opens, so one caller can have different roles in two databases. The
  database finds the role among the principals that it stores
  ([Principals stored in a database](../../Assimalign.Cohesion.Database/docs/DESIGN.md#principals-stored-in-a-database)).
  A role claim is what the issuer says about the caller, also when it is spelled like
  a role of this enum. The database does not read role claims, and nothing asks
  `ClaimsPrincipal.IsInRole`. The server session holds the `DatabaseRole` and checks
  it before every request
  ([Principals and roles](../../Assimalign.Cohesion.Database/docs/DESIGN.md#principals-and-roles)).
- **Three fixed roles, the same in all five models.** `Reader` reads data, `Writer`
  also changes it, and `Owner` has all rights in the database. Each includes the
  rights of the ones before it, so a check is one comparison. `None` is the default
  value and is refused everything, so a role that nobody assigned admits nobody. Which
  role a request needs is up to its model. SQL assigns roles to parsed statements, checks
  sequence writes and reads of user metadata during execution, and ends a stale login with
  `CK07110`. Its server checks the effective role and, for a password login, the verifier
  identity on a change of the principal image. The other models require Owner for requests.

## Error model

None of its own yet: authenticators return null rather than throw for a failed
attempt (the server maps null to the wire's `AuthenticationFailed` error);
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
| 1 | `AuthenticationSucceeded` | Verbose | `authenticator` (the leaf's type name), `database`, `principal`, `issuer`, `subject` |
| 2 | `AuthenticationRejected` | Verbose | `authenticator`, `database`, `principal` |
| 3 | `AuthenticationFailed` | Error | `authenticator`, `database`, `principal`, `exceptionType` (full name), `exceptionMessage` |

The `authenticator` of a login with a password is `DatabasePasswordLogin`.

A verdict is Verbose: the model server's own refused-handshake warning is the operator-facing
record of a rejection. A core that throws is an infrastructure failure, so an Error. Cancellation
during authentication writes no Security event. The model server reports its own handshake timeout.
Authentication events identify the principal and omit the evidence (#1343 Q4). The database and
principal come from the peer's startup frame, so each is cut to 256
characters and marked with `...`, as the model servers cut the same names in `HandshakeRefused`
and the root cuts the principal in `ServerSessionAuthenticated`. The issuer and the subject are cut
in the same way. The subject is the caller's claim `sub`, or `ClaimTypes.NameIdentifier` when it has
no such claim, and the issuer is the one of that claim. Both are empty for a caller without either,
such as one that `AllowAll` accepted. An authenticator's failure is an
infrastructure failure, so event 3 keeps the exception's `Message` (the area's failure rule in
[`docs/resources/Database/DESIGN.md`](../../../../docs/resources/Database/DESIGN.md#diagnostics-one-event-source-per-assembly)).
No counters.

**Nothing changes for the caller, and the trace costs nothing while nobody listens.** A verdict that
completed synchronously is reported at once and returned as a completed task; otherwise a wrapper on
a pooling builder awaits it. A failure is captured by an exception filter that declines it, so it
reaches the caller unchanged, and is written from the `finally` of the same `try`, once the core's
own `finally` blocks released what they held: an application's core that throws synchronously
inside its own lock no longer runs every listener under that lock (the root's capture pattern). A
core that throws before it returns a task still throws from the call itself.

`DatabaseSecurityEventSourceTests` checks the name, the strict manifest, one event per verdict and
failure with its payload, the synchronous throw, a synchronous throw inside the core's lock written
after the lock is released, 300-character names written at 259 characters, the silent cancellation,
and that the trace allocates nothing while nobody listens (measured with an authenticator that
refuses, because the runtime allocates when it is asked for the identity of a principal, and without
an await, so the per-thread count sees all of it).

## AOT posture

One abstract base, one internal implementation and an enum: nothing to trim. `ClaimsPrincipal`
needs no reflection.

## Non-goals

- No store of principals. Each database keeps its own, in its own storage. The engines
  read and write them, and this project knows only the roles.
- No model-specific rules. Which role a statement needs, and grants on single objects,
  belong to each model's engine project (`Database.{Model}`), not to separate security
  satellites, which were removed in the model consolidation.
- No credential storage or key material. The keys of a password lie with its principal in the
  database, and `Security.DataProtection` has the machinery of the platform.
- No transport security. TLS belongs to the server's listener, whose options also request
  and validate client certificates. The authenticator receives no certificate and still
  decides whether to accept the principal.
