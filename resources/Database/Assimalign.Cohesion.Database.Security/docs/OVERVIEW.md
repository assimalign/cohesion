# Assimalign.Cohesion.Database.Security — Overview

The model-agnostic security contracts of the Data Platform: who a connection is
(`DatabaseAuthenticator`) and what it may do in a database
(`DatabaseRole`). Model-specific security features (SQL grants,
document-collection ACLs, …) belong to each model's own engine project
(`Database.{Model}`) and build on this seam. The former per-model `*.Security`
satellites were empty and were removed in the model consolidation.

## Scope

- **Authentication** — `DatabaseAuthenticator` verifies the principal a client
  claims during the wire-protocol handshake, given whatever evidence bytes the
  client's authentication response carries. It is an abstract class: an
  application derives from it and implements `AuthenticateCoreAsync`, which returns
  the caller as a `System.Security.Claims.ClaimsPrincipal`, or null to
  refuse. `DatabaseAuthenticator.AllowAll` is the built-in trust-everything
  implementation (MVP/development posture).
- **Authorization** — `DatabaseRole` names what a principal may do in one database:
  `Reader`, `Writer` and `Owner`, each with the rights of the ones before it. The
  server session of every model checks the role before each request. Role claims do
  not count. A caller gets its role from the principals that the database stores.
  Every model still refuses all requests of a `Reader` or a `Writer`.

## Principals of a database

An authenticator answers who a caller is. The builder of a database declares who may use it. This
Key-Value program lets a deployment job in as an owner and a group of people as readers:

```csharp
builder.AddKeyValueEngine("sessions", engine =>
{
    engine.AddDatabase("Sessions", database => database
        .AddPrincipal("ci-deploy", DatabaseRole.Owner,
            principal => principal.FromExternal("https://id.example", "svc-deploy"))
        .AddPrincipal("analysts", DatabaseRole.Reader,
            principal => principal.FromExternalGroup("https://id.example", "data-analysts")));
    engine.AddServer(server =>
    {
        server.Listen(endpoint, tlsOptions);
        server.Authenticator = new TokenAuthenticator();
    });
});
```

The other four engines have the same `AddPrincipal`. The authenticator has to say three things about
a caller that it accepts: a subject, the issuer of the subject, and the groups with their issuer.

```csharp
var caller = new ClaimsPrincipal(new ClaimsIdentity(
[
    new Claim("sub", "svc-deploy", ClaimValueTypes.String, "https://id.example"),
    new Claim("groups", "data-analysts", ClaimValueTypes.String, "https://id.example"),
], authenticationType: "Token"));
```

- **Give each claim its issuer.** The runtime writes `LOCAL AUTHORITY` for a claim without one, and
  then a principal with the issuer `https://id.example` does not stand for this caller.
- **One claim for each group**, not one claim with a list. The bearer handler of the Web area makes
  its callers in this form (`Web.Authentication.Bearer`).
- **A caller with several principals gets the highest role.** A caller with none is refused with
  `CK07107`. A server with `AllowAll` asks for no principal: every caller is an owner.

A principal can have a password in place of an outside identity. The server then needs no
authenticator:

```csharp
engine.AddDatabase("Sessions", database => database
    .AddPrincipal("orders-api", DatabaseRole.Owner,
        principal => principal.FromPassword(builder.Configuration["Sessions:Password"]!)));
engine.AddServer(server =>
{
    server.Listen(endpoint, tlsOptions);
    server.AcceptPasswords = true;
});
```

The client names both in its settings, for example
`Database=Sessions;Principal=orders-api;Password="...";Endpoint=db.example.com:5740`.

- **Read the password from the configuration or a secret store.** It has 15 to 1,024 characters, and
  there is no other rule. The database stores only keys that can check it.
- **Outside loopback the listener needs TLS**, or `Build()` fails with `CK07109`.
- **Another password in the program replaces the stored one** at the next start.
- **An authenticator can stand beside passwords.** The client chooses. `AllowAll` cannot
  (`CK07108`).

Each build stores what the program declares. Removing a line does not remove the stored principal:
it keeps its role, and the root's event `PrincipalUndeclared` names it at every start. See
[Principals stored in a
database](../../Assimalign.Cohesion.Database/docs/DESIGN.md#principals-stored-in-a-database) and
[Passwords of principals](../../Assimalign.Cohesion.Database/docs/DESIGN.md#passwords-of-principals)
for the rules.

## Dependencies

None — a leaf contract project.

## Consumers

The model servers call `DatabaseAuthenticator` during the session handshake. An unset
`Authenticator` selects `AllowAll` on loopback and on listeners without a network address
(in-memory, named pipe, Unix domain socket), unless the server accepts passwords. For other TCP
addresses, including wildcards, set an authenticator or accept passwords before creating the server.
The engines read the claims of a caller through `shared/CallerClaims`, which this project compiles
too, so the event of a login and the role that the login gives come from the same claims.

See [DESIGN.md](DESIGN.md) for the seam decisions and the MVP posture.
