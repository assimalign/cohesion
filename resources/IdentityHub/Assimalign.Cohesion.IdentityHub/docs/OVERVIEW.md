# Assimalign.Cohesion.IdentityHub

## Summary

The IdentityHub area root. IdentityHub is a code-first identity server: its identity objects are
defined in code, and the same objects can be created at run time through an API. The root defines
the two seams the rest of the area builds against, and the identity objects every other part of
the hub reads:

- **The application seam**: the code-first composition and lifecycle contracts of an IdentityHub
  resource. The concrete issuer is supplied by `Assimalign.Cohesion.IdentityHub.Hosting`.
- **The store seam**: `IIdentityHubStore`, the one contract between the hub and the data layer
  that keeps its state. The hub depends on no concrete store.
- **App registrations**: `IdentityApp`, an application the hub knows as a client, as an API,
  or as both, and `IIdentityAppRegistry`, which serves the registrations defined in code
  (locked) over the ones kept in the store.
- **The directory**: `IdentityUser` and `IdentityGroup`, and `IIdentityHubDirectory`, which
  serves the users and groups defined in code (locked) over the ones kept in the store.

The reasoning behind all four is in [DESIGN.md](./DESIGN.md), which also holds the identity
object catalog: every family of identity object the hub is meant to hold (applications, users,
groups, assignments, authentication methods, identity providers, sign-in flows, conditional
access, claims policy), what each is called in Microsoft Entra and in other identity providers,
its builder verb, and the order the families are built in.

## Dependencies

`Assimalign.Cohesion.Core`, `Assimalign.Cohesion.IdentityModel`, and
`Assimalign.Cohesion.IdentityHub.Models`. No `Assimalign.Cohesion.Hosting*` library (COHRES004) and
never `Assimalign.Cohesion.IdentityHub.Hosting` (COHRES001).

## Public surface

### Application seam

- `AddStore(IIdentityHubStore)` and `AddStore(Func<IIdentityHubApplicationContext, IIdentityHubStore>)` set the store that holds what is created at run time. An application with neither keeps those objects in memory.
- `AddUser(IdentityUser)` and `AddGroup(IdentityGroup)` define a user and a group in code. The application serves them locked.
- `AddUser(name, configure)`, `AddUser(id, configure)`, `AddGroup(name, configure)`, and `AddGroup(id, configure)` are extension members (`IdentityHubApplicationBuilderExtensions`) that fill a descriptor, create the object, and call the member above.
- `AddAudience(string)` declares an exact access-token audience.
- `AddApp(string appId, Action<IdentityHubAppOptions> configure)` configures an app's client credentials, device authorization, token lifetime, and allowed audiences.
- `Build()` produces an `IIdentityHubApplication`, which exposes `Context`, `StartAsync`, and `StopAsync`. `Context.Directory` is the directory.

```csharp
IdentityHubApplicationBuilder builder = IdentityHubApplication.CreateBuilder(args);

builder
    .AddAudience("api://orders")
    .AddApp(IdentityAppId.FromName("orders-cli").ToString(), app =>
    {
        app.AllowDeviceAuthorization = true;
        app.Audiences.Add("api://orders");
    })
    .AddGroup("orders-admins", group => group.DisplayName = "Orders administrators")
    .AddUser("ada@contoso.example", user =>
    {
        user.DisplayName = "Ada Lovelace";
        user.Email = "ada@contoso.example";
    });

await using IdentityHubApplication application = builder.Build();
IdentityUser? ada = await application.Context.Directory.Users.FindByNameAsync("ada@contoso.example");   // ada.IsLocked is true
```

A builder verb exists for a kind of identity object once the hub serves that kind, so nothing can
be declared that the hub would then ignore. Users and groups are served by the directory today;
no endpoint signs a user in yet.

Each app needs at least one grant and one declared audience. The token endpoint matches
`client_id` against the exact string passed to `AddApp`. To use a registration's GUID,
pass `app.Id.ToString()`. The `orders-cli` app above can use device authorization on a
Local loopback issuer.

### App registrations

| Type | Role |
| --- | --- |
| `IdentityApp` | A registration: a concrete, immutable type with no interface, created by `IdentityApp.Create(descriptor)`, which checks every rule |
| `IdentityAppDescriptor` | The mutable definition: set it with an object initializer, or copy one with `From` to edit a stored registration |
| `IIdentityAppRegistry`, `IdentityAppRegistry` | Find by identifier or audience, list, and the conditional writes. Created over a store and the registrations defined in code |
| `IdentityAppPage` | One page of registrations in `Apps`, with a `Continuation` token for the next page |
| `IdentityAppWriteResult`, `IdentityAppWriteStatus` | A write can return `Written`, `Removed`, `Locked`, `IdConflict`, `VersionConflict`, or `AudienceConflict` |
| `IdentityAppGrants` | The grants an application may use |
| `IdentityAppRedirect`, `IdentityAppPlatform` | A redirect URI, matched exactly, and the kind of application it returns to |
| `IdentityAppCredential` and `IdentityAppSecretCredential`, `IdentityAppCertificateCredential`, `IdentityAppFederatedCredential` | What an application proves its identity with. A secret is kept only as a salted PBKDF2 verifier |
| `IdentityAppScope`, `IdentityAppRole`, `IdentityAppRoleMembers` | What a registration's API exposes: delegated scopes, and roles for users or applications |
| `IdentityAppPermission`, `IdentityAppPermissionKind` | A scope or role, of another registration or its own, that a registration may be issued |
| `IdentityAppId` | A registration's identifier and OAuth `client_id`: a GUID. `FromName` derives it from a name, the same on every machine; `New` makes a random one |
| `IdentityAppName`, `IdentityAppCredentialId`, `IdentityAppPermissionName`, `IdentityAppAudience` | Generated value objects; each carries its grammar in `IsValid`. An app name compares without regard to case |

```csharp
IdentityAppRegistry registry = IdentityAppRegistry.Create(store,
[
    IdentityApp.Create(new()
    {
        Id = IdentityAppId.FromName("orders-api"),
        DisplayName = "Orders API",
        Audiences = { "api://orders" },
        Scopes = { IdentityAppScope.Create("orders.read") },
    }),
    IdentityApp.Create(new()
    {
        Id = IdentityAppId.FromName("orders-web"),
        DisplayName = "Orders web",
        Grants = IdentityAppGrants.AuthorizationCode | IdentityAppGrants.RefreshToken,
        Redirects = { IdentityAppRedirect.Web("https://orders.example/signin") },
        Permissions = { IdentityAppPermission.Delegated(IdentityAppId.FromName("orders-api"), "orders.read") },
    }),
]);

IdentityApp? web = await registry.FindAsync(IdentityAppId.FromName("orders-web"), cancellationToken);   // web.IsLocked is true
IdentityAppWriteResult result = await registry.TryAddAsync(runtimeApp, cancellationToken);
```

A registration defined in code is locked: it is never written to the store, and every write that
names it is answered `Locked`. The registry stores run-time registrations in the `apps` record
set, keyed by the lowercase, hyphenated GUID. Each change requires the version that was read.

`FromName` derives the same identifier from a name everywhere (`orders-api` is always
`bec0a3ee-3f3c-599e-bd0b-3b7194e035ba`), so a registration created at run time under a name is
adopted by code that later defines that name: from that deployment it is served from the code,
locked, and whole. What the stored registration held and the code does not define, credentials
included, is no longer served.

### Directory

| Type | Role |
| --- | --- |
| `IdentityUser`, `IdentityUserDescriptor` | One person's account: the name the person signs in with, display and person names, an email address, and whether the account is enabled. Concrete and immutable, created by `IdentityUser.Create(descriptor)`. A user holds no credential |
| `IdentityGroup`, `IdentityGroupDescriptor` | A named set of users that other objects point at. A group does not list its members |
| `IIdentityHubDirectory`, `IdentityHubDirectory`, `IdentityHubDirectoryDescriptor` | The directory: `Users` and `Groups`, created over a store and the objects defined in code |
| `IIdentityUserRegistry`, `IIdentityGroupRegistry` | Find by identifier or by name, list, and the conditional writes for one kind |
| `IIdentityObjectRegistry<TObject, TId>` | The registry contract every kind of identity object shares |
| `IdentityObjectPage<TObject>`, `IdentityObjectWriteResult`, `IdentityObjectWriteStatus` | A page of a listing, and the outcome of a write: `Written`, `Removed`, `Locked`, `IdConflict`, `VersionConflict`, `NameConflict` |
| `IdentityUserId`, `IdentityGroupId` | A GUID. `FromName` derives it from a name, the same on every machine and different for a user and a group of one name; `New` makes a random one |
| `IdentityUserName`, `IdentityGroupName` | Generated value objects. A name is unique within its kind and compares without regard to case |

A user or a group defined in code is locked, and one added through its registry is stored and
changes only at the version that was read, exactly as for a registration. A stored one may be
renamed; its identifier never changes. A user or a group created at run time under a name is
adopted by code that later defines that name.

```csharp
IdentityHubDirectory directory = IdentityHubDirectory.Create(store);

IdentityObjectWriteResult added = await directory.Users.TryAddAsync(
    IdentityUser.Create(new() { Name = "grace@contoso.example" }),
    cancellationToken);

IdentityUser grace = (await directory.Users.FindByNameAsync("grace@contoso.example", cancellationToken))!;
IdentityUserDescriptor change = IdentityUserDescriptor.From(grace);
change.IsEnabled = false;
await directory.Users.TryReplaceAsync(IdentityUser.Create(change), grace.Version!.Value, cancellationToken);
```

### Store seam

| Type | Role |
| --- | --- |
| `IIdentityHubStore` | The contract: `FindAsync`, `QueryAsync`, `TryAddAsync`, `TryReplaceAsync`, `TryRemoveAsync` over named record sets |
| `IdentityHubStore` | The guided base a store derives from. It refuses `default` and `null` arguments and observes cancellation before the store's own code runs |
| `InMemoryIdentityHubStore` | The reference store: for tests, and for a hub on one node that may forget everything on restart |
| `IIdentityHubRecordCodec<TRecord>` | Written by the package that owns a value: names the record set and maps the value to and from a record |
| `IdentityHubRecordSet<TRecord>` | The typed view hub code holds: a store and a codec, with `FindByIndexAsync` for unique lookups |
| `IdentityHubRecord`, `IdentityHubStoredRecord`, `IdentityHubRecordIndex` | A record (key, opaque payload, optional expiry, index entries), a record with the version the store issued, and one index entry |
| `IdentityHubRecordQuery`, `IdentityHubRecordPage` | Every record of a set or index equality, a page at a time with an opaque continuation |
| `IdentityHubEntry<TRecord>`, `IdentityHubEntryPage<TRecord>` | The decoded forms a record set returns |
| `IdentityHubWriteResult`, `IdentityHubWriteStatus` | The outcome of a conditional write: `Written` with the new version, or `KeyConflict`, `VersionConflict`, `IndexConflict` |
| `IdentityHubRecordSetName`, `IdentityHubRecordIndexName`, `IdentityHubRecordKey`, `IdentityHubRecordVersion` | Generated value objects; each carries its grammar in `IsValid` |
| `IdentityHubException`, `IdentityHubStoreException`, `IdentityHubErrorCode` | The area's exception root, the store's exception, and the stable error codes |

Every write is conditional and a refused write is a result, never an exception. That is how the
hub enforces its rules without locks: a device code is redeemed by removing its record at the
version that was read, and of two concurrent redemptions the store grants exactly one.

```csharp
IIdentityHubStore store = new InMemoryIdentityHubStore();
IdentityHubRecordSet<DeviceGrant> grants = IdentityHubRecordSet<DeviceGrant>.Create(store, new DeviceGrantCodec());

IdentityHubWriteResult added = await grants.TryAddAsync(grant, cancellationToken);
IdentityHubEntry<DeviceGrant>? found = await grants.FindAsync(grant.DeviceCodeDigest, cancellationToken);
bool redeemed = found is not null && await grants.TryRemoveAsync(found.Key, found.Version, cancellationToken);
```

Keys and index values are never secrets, and a payload never holds a secret in the clear: a bearer
value is hashed before it becomes a key (DESIGN.md, "Security rules").

### What is not here yet

The app registry and directory both use the store. A built application exposes the directory.
`IdentityHub.Hosting` keeps its own device authorizations, signing key, and apps. It issues
tokens for apps configured with `AddApp`. Adding an `IdentityApp` to the registry alone does
not enable token issuance.

A user defined today can be read and cannot sign in: the hub issues tokens to applications only.
Group membership and assignments, authentication methods and user sign-in, identity providers,
sign-in flows, and conditional access are planned in that order, each with its builder verb
(DESIGN.md, "The identity object catalog"). No web API manages stored objects, and durable stores
are separate packages that do not exist yet. Each is tracked as a follow-up work item, and
DESIGN.md lists the decisions that are still open, tenancy in the record address first among
them.

## Hosting-free application contract (O34)

The root contracts are hosting-free (O34): `IIdentityHubApplication` exposes `Context`, `StartAsync`, and `StopAsync`; `IIdentityHubApplicationContext` exposes `ContentRootPath` and `Directory`. `IIdentityHubApplicationBuilder` owns area declarations and `Build()`. The root and feature packages reference no `Assimalign.Cohesion.Hosting*` library; COHRES004 enforces the boundary.

`IdentityHubApplication.CreateBuilder(args)` returns the public concrete `IdentityHubApplicationBuilder`; its `Build()` returns the public `IdentityHubApplication : Host<IdentityHubApplicationContext>`. The public `IdentityHubApplicationContext` implements `IIdentityHubApplicationContext`, reading `ContentRootPath` from the host environment. The application explicitly forwards the root lifecycle contract to `IHost`, and consumers use the concrete application for `RunAsync` and `await using`. Runtime options and supporting services remain internal.

Background-work registration (`AddService`) is available only on the concrete Hosting builder.
