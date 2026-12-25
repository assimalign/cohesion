# Assimalign.Cohesion.Database.Security — Overview

The model-agnostic security contracts of the Data Platform: who a connection is
(`DatabaseAuthenticator`, `DatabaseIdentity`) and what it may do in a database
(`DatabaseRole`). Model-specific security features (SQL grants,
document-collection ACLs, …) belong to each model's own engine project
(`Database.{Model}`) and build on this seam. The former per-model `*.Security`
satellites were empty and were removed in the model consolidation.

## Scope

- **Authentication** — `DatabaseAuthenticator` verifies the principal a client
  claims during the wire-protocol handshake, given whatever evidence bytes the
  client's authentication response carries. It is an abstract class: an
  application derives from it and implements `AuthenticateCoreAsync`, which returns
  a `DatabaseIdentity` (subject, issuer, name for people and groups), or null to
  refuse. `DatabaseAuthenticator.AllowAll` is the built-in trust-everything
  implementation (MVP/development posture).
- **Authorization** — `DatabaseRole` names what a principal may do in one database:
  `Reader`, `Writer` and `Owner`, each with the rights of the ones before it. The
  server session of every model checks the role before each request. Every accepted
  identity is an owner, because a database stores no principals yet.

## Dependencies

None — a leaf contract project.

## Consumers

The model servers call `DatabaseAuthenticator` during the session handshake.
An unset `Authenticator` selects `AllowAll` on loopback and on listeners without
a network address (in-memory, named pipe, Unix domain socket).
For other TCP addresses, including wildcards, set an authenticator
explicitly before creating the server.

See [DESIGN.md](DESIGN.md) for the seam decisions and the MVP posture.
