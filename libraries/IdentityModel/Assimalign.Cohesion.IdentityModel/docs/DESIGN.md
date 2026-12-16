# Assimalign.Cohesion.IdentityModel — Design

## Design intent

One canonical authentication model for the whole platform. Every Cohesion
resource that authenticates a caller consumes the same subject, claim,
session, and authentication-result contracts, regardless of whether the
authentication was driven by OpenID Connect, SAML 2.0, or a protocol added
later. The root package is the **dependency anchor** of the family: protocol
contracts and the canonical domain model live here; descendant packages add
concrete token-document behavior on top and never define parallel
foundational abstractions.

This library is a shared blocker for IdentityHub and for every resource-layer
service that needs authentication. Getting the contracts right here is what
lets those services stay protocol-agnostic.

Three tenets shape everything in the family:

1. **Descriptive, not executable.** The root library models identity and
   protocol *data* — messages, metadata, descriptors, results. It does not
   open connections, parse wire formats, execute cryptography, or orchestrate
   protocol flows. Those belong to implementation packages and services that
   build on these contracts.
2. **Normalization preserves provenance.** Mapping protocol-specific data
   (OIDC claims, SAML attributes) into the canonical model never erases where
   the data came from. Canonical claims carry protocol provenance and original
   identifiers so auditing, interop, and provider-migration scenarios keep
   their source meaning.
3. **No protocol is primary.** The canonical model must represent an
   OIDC-authenticated principal and a SAML-asserted principal with equal
   fidelity. Anything that privileges one wire format over the other belongs
   in that protocol's branch, not in the shared model.

## Family map

| Package | Role | Cohesion dependencies |
|---------|------|-----------------------|
| `Assimalign.Cohesion.IdentityModel` | Canonical identity domain model (the dependency anchor) | none |
| `Assimalign.Cohesion.IdentityModel.Protocols` | Shared, transport-agnostic protocol abstractions the contract branches build on | `…IdentityModel` |
| `Assimalign.Cohesion.IdentityModel.Protocols.OpenIdConnect` | OpenID Connect contract branch | `…IdentityModel.Protocols` |
| `Assimalign.Cohesion.IdentityModel.Protocols.Saml` | SAML 2.0 contract branch | `…IdentityModel.Protocols` |
| `Assimalign.Cohesion.IdentityModel.Token` | Protocol-neutral token/assertion normalization layer | `…IdentityModel` |
| `Assimalign.Cohesion.IdentityModel.Token.JsonWebToken` | Concrete JOSE / JWT document behavior, ES256 writing, HMAC, RSA, and ECDSA verification | `…IdentityModel.Token` |
| `Assimalign.Cohesion.IdentityModel.Token.Saml` | Concrete SAML assertion token behavior | `…IdentityModel.Token` |

Two independent branches hang off the root anchor:

```
                    Assimalign.Cohesion.IdentityModel           (canonical model)
                   /                                  \
   …IdentityModel.Protocols                        …IdentityModel.Token
     /                 \                             /              \
 …Protocols.OpenIdConnect  …Protocols.Saml   …Token.JsonWebToken  …Token.Saml
```

The protocol branch (contracts: what a protocol *says*) and the token branch
(documents: what a token *is*) are deliberately independent — neither
references the other. Dependency direction is one-way toward the root; sibling
packages within a branch never reference each other. These rules are enforced
by architecture tests in `Assimalign.Cohesion.IdentityModel.Tests`
(`IdentityModelFamilyBoundaryTests`), which fail the build the moment a package
grows a reference that violates the direction, crosses branches, references a
sibling, or picks up any `Microsoft.Extensions.*` dependency.

Each protocol lives in its own project so protocols can expand — and new
identity protocols can be added — without touching the shared base or the
other protocols, and so each protocol is built and tested in isolation.

### Ownership boundaries

- **Root (`…IdentityModel`)** owns: the canonical identity domain model
  (subjects, application identities, actors, credentials, claims and
  attributes, sessions, authentication context, authentication results); the
  `IdentityModelException` error root; and the shared internal
  descriptor-materialization algorithm (`ModelSnapshot`), compiled from linked
  shared source into each family assembly that needs it.
- **`…IdentityModel.Protocols`** owns: the shared, transport-agnostic protocol
  abstractions — party roles, published-entity metadata, message envelopes,
  response status, validation results, logout semantics, binding and endpoint
  descriptors — plus the cross-protocol validation code vocabulary. Every
  protocol contract branch derives from these.
- **`…Protocols.OpenIdConnect`** owns: the OpenID Connect contract surface —
  discovery/client metadata, authorization/token/ID token/UserInfo/logout
  contracts, OIDC constants and validation codes.
- **`…Protocols.Saml`** owns: the SAML 2.0 contract surface — assertion
  content, protocol messages, entity metadata, bindings, SAML constants.
- **`…IdentityModel.Token`** owns: the protocol-neutral token/assertion
  normalization contracts — what it means to be "a token" (issuer, subject,
  audiences, temporal validity, authentication context, normalized claims,
  provenance) independent of wire format, expressed **in the root canonical
  types** (`SubjectIdentifier`, `IIdentityClaimCollection`,
  `AuthenticationContext`) — plus the one genuinely protocol-neutral
  behavior, a `Validate()` data-rule method on the token base. It ships no
  neutral reader or writer seam (parsing and serialization are inherently
  format-specific; see the Token normalization decisions).
- **`…Token.JsonWebToken`** owns: concrete JWT document fidelity — JOSE
  header shape, compact serialization, registered and OIDC ID-token claims,
  JWT-specific validation descriptors and negative-case behavior — plus the format-specific
  ES256 writer and HMAC, RSA, and ECDSA compact-JWS verifiers. Callers own keys and trust policy.
- **`…Token.Saml`** owns: concrete SAML assertion token fidelity — typed
  NameID, conditions, subject confirmation, and encrypted-element markers,
  normalized onto the root canonical model (subject via the re-minted recipe,
  attributes to claims, authentication statement to `AuthenticationContext`),
  plus token-substrate validation (composed neutral rules + the bearer
  confirmation-data window). It does not reference the SAML protocol branch.

Two placement rules resolve every "where does this type go?" question:

1. If a concept is a *protocol contract* (message shape, metadata shape,
   validation semantics), it lives in that protocol's branch project — or, if
   it is genuinely cross-protocol, in the shared `…Protocols` base.
2. If a concept is *concrete document behavior* for one token format, it
   lives in that format's token package.

### Adding a protocol package

A new identity protocol (say, WS-Federation or a future protocol) is a new
`…IdentityModel.Protocols.<Name>` project:

1. Create `libraries/IdentityModel/Assimalign.Cohesion.IdentityModel.Protocols.<Name>/`
   with `src/` and `tests/`, referencing `Assimalign.Cohesion.IdentityModel.Protocols`.
2. If the branch needs descriptor snapshots or endpoint-location validation, add
   the owning project's name as a `CohesionSharedSource` item **in the branch's own
   csproj** — `Assimalign.Cohesion.IdentityModel` for `ModelSnapshot`,
   `Assimalign.Cohesion.IdentityModel.Protocols` for `EndpointLocation`. The sources
   live in each owner's `shared/` folder beside `src/`; never grant another shipped
   assembly internal visibility or copy a helper body into the branch.
3. Add the project to `$script:CohesionReleaseLibrary` in
   `scripts/modules/CohesionPackaging.psm1`; protocol packages ship as
   ordinary NuGet packages. Only when an area framework should carry it, add a
   `CohesionFrameworkAssembly` line to that area's
   `resources/<Area>/Assimalign.Cohesion.<Area>.Runtime/Directory.Build.props` (the
   `App.Web` list keeps today's protocol packages as commented candidates). Add it
   to both `.slnx` files, and add a branch entry to
   `IdentityModelFamilyBoundaryTests` / `IdentityModelNamespaceAlignmentTests`.
4. Add `docs/OVERVIEW.md` + `docs/DESIGN.md`; the deep family-level rationale
   stays in this keystone document, which each project's `DESIGN.md` links to.

Execution stays with the narrowest concrete owner. Format-specific, transport-free execution can
live in a concrete token package: `…Token.JsonWebToken` writes compact ES256 JWS values and
verifies HMAC, RSA, and ECDSA signatures. Execution that needs transport or key management remains in
separate descendant projects (for example `…Protocols.OpenIdConnect.Metadata` retrieving
discovery documents over HTTP, or `…Protocols.Saml.Serialization` reading assertion XML), which
depend on the appropriate Security/transport areas.

### Shared implementation source

`ModelSnapshot` remains an internal static helper. One source file —
`Assimalign.Cohesion.IdentityModel/shared/ModelSnapshot.cs` — is linked into the root,
Protocols, OpenIdConnect, and Saml assemblies. Its inputs and results are BCL collection contracts and the public
`IdentityClaimValue` type. No helper instance exists or crosses an assembly
boundary, and no caller depends on the identity of its empty collection field.
Independent internal CLR types therefore preserve the snapshot behavior without
turning descriptor materialization into a public API commitment.

The static endpoint-location algorithm is likewise linked into Protocols and
OpenIdConnect as `Assimalign.Cohesion.IdentityModel.Protocols/shared/EndpointLocation.cs`.
`ProtocolEndpoint` itself is a public model
whose instances do cross assembly boundaries; it stays defined only in Protocols.
Only the stateless string-to-boolean validation logic is shared as source.

The two linked helpers deliberately retain their owning namespaces so their
family callers resolve the same internal names. This narrowly scoped deviation
from the namespace-matches-assembly rule is documented in both shared files; it
does not affect any public type. Each consuming assembly declares its own
`CohesionSharedSource` item — the repo-wide `shared/` convention in
`.claude/rules/general-rules.md` — so the csproj a reader opens is the csproj that
says which source it compiles. There is no area `Directory.Build.targets`: an
allowlist hidden a directory above the project was exactly the thing that made the
linkage hard to see. All family friend grants target test assemblies only.

## Namespace map

Each project's assembly name equals its root namespace (the repo rule), so the
project boundary and the namespace boundary coincide:

| Assembly / namespace | Contents |
|---|---|
| `Assimalign.Cohesion.IdentityModel` | Canonical identity domain model: subjects, application identity, actors, credentials, claims/attributes, sessions, authentication context and results; the `IdentityModelException` error root. |
| `Assimalign.Cohesion.IdentityModel.Protocols` | Cross-protocol abstractions: protocol parties and roles, protocol metadata, request/response envelopes, validation results and codes, logout semantics, binding and endpoint descriptors. |
| `Assimalign.Cohesion.IdentityModel.Protocols.OpenIdConnect` | OpenID Connect contracts: issuer/discovery metadata, client metadata and registration shape, authorization/token/ID token/UserInfo/logout message contracts, OIDC constants. |
| `Assimalign.Cohesion.IdentityModel.Protocols.Saml` | SAML 2.0 contracts: assertion content (subject, NameID, statements, conditions, confirmations), protocol messages (AuthnRequest, Response, Status, logout), entity metadata, binding descriptors, SAML constants. |

Within each project, `src/` uses the repo's standard `Abstractions/`,
`Extensions/`, `Internal/`, and `Exceptions/` folders where applicable. The
`IdentityModelNamespaceAlignmentTests` guardrail asserts every public type in
every family assembly lives under its assembly-name namespace.

## Modeling conventions

- **Interface-first public surface, with a deliberate carve-out.** Contracts
  where a second implementation is plausible are interfaces
  (`IIdentitySubject`, `IIdentityClaim`, `IIdentityClaimCollection` — lazy
  token-backed implementations are realistic for the token packages).
  Data-shaped types with exactly one meaningful shape ship as **sealed
  immutable classes with no interface** (`AuthenticationResult`,
  `AuthenticationContext`, `AuthenticationSession`, `AuthenticationFailure`,
  `IdentityCredential`, `IdentityAttribute`): an interface there would make
  every future member addition a breaking change for implementers, while a
  sealed class grows additively. This is the growth policy for the family —
  new members land on sealed classes freely; interface members are
  one-way doors and get scrutinized accordingly.
- **Descriptor → immutable model.** Non-trivial models follow the existing
  token pattern: a mutable descriptor for construction, an immutable model
  that snapshots the descriptor. Mutation after construction never leaks into
  a materialized model — including nested content (`IdentityClaimValue`
  factories defensively copy arrays, objects, and binary content, which also
  makes cyclic value graphs unconstructible). Materialization invariant
  violations throw `IdentityModelException`; malformed direct arguments throw
  the standard `Argument*` exceptions.
- **Validation failures are values, not exceptions.** Protocol validation
  produces `…ValidationResult` values carrying normalized diagnostics
  (severity, code, message) rich enough for compliance testing. Exceptions —
  rooted at the area-scoped `IdentityModelException` — are reserved for
  contract misuse (invalid arguments, invalid state transitions), not for
  "the token failed validation".
- **Constants over stringly-typed guesses.** Well-known protocol values
  (claim names, scopes, NameID formats, binding URIs, status codes) ship as
  constant classes in the owning protocol branch so consumers never
  hand-spell spec values.
- **Naming.** Family-owned nouns that would collide with neighboring areas
  carry the `Identity` prefix (`IdentityCredential`, not `Credential` — the
  Security area is the natural next owner of a credential-shaped type).
  `Authentication*` and `SubjectIdentifier` are unambiguous domain terms and
  stay unprefixed.

## Canonical domain model decisions

Feature `[L01.01.12.02]` replaced the thin identity markers with the canonical
model. The decisions below were stress-tested against OIDC Core / RFC 8693 /
SAML Core semantics before implementation and are load-bearing; changing any
of them is a breaking design change, not a refactor.

- **Canonical claim vocabulary = IANA JWT short names.** `IdentityClaimTypes`
  uses the IANA-registered names (`sub`, `email`, `given_name`, `roles`, …) —
  the only registry-governed cross-vendor vocabulary. SAML attribute names
  map onto them during normalization, with originals preserved in
  `IdentityClaimProvenance` (`OriginalType`, `OriginalNameFormat`,
  `OriginalValueType`, `OriginalFriendlyName` are distinct fields because
  real attributes carry them simultaneously). `cnf` is the canonical landing
  spot for proof-of-possession bindings (OIDC `cnf` / SAML holder-of-key).
- **Multi-value data canonically = duplicate claims.** One claim type, many
  claims. `IdentityValueKind.Array` is reserved for genuinely structured
  single values (for example the OIDC `address` object). Because wire data
  arrives in both shapes, `IIdentityClaimCollection.GetValues` flattens
  array-valued claims one level so consumers cannot tell the shapes apart —
  the fidelity tests pin this. `IdentityAttribute` is a standalone carrier
  constructed explicitly by protocol branches; the collection deliberately
  has no lossy claims→attributes grouping (it would merge cross-issuer
  provenance).
- **Both `Double` and `Decimal` value kinds exist from day one.** JSON claim
  numbers live in IEEE-754 double's domain (a valid JWT can carry `1e300`,
  which overflows `decimal`); SAML `xs:decimal` requires exactness double
  cannot give. `IdentityValueKind` ordinals are pinned by test because
  consumers switch exhaustively over them. Normalization rule: integral wire
  numbers → `Integer`, fractional JSON numbers → `Double`, exact decimal wire
  values → `Decimal`; `DateTime` is reserved for source-typed dates, never
  numeric epoch timestamps.
- **`SubjectIdentifier` equality = (Value, Format, Issuer,
  RelyingPartyQualifier), ordinal.** This is the SAML Core §8.3 matching
  scope for persistent identifiers and covers OIDC pairwise sector scoping;
  omitting the relying-party qualifier would conflate per-SP pseudonyms — a
  cross-relying-party identity collision. `Issuer` carries the SAML
  `NameQualifier` (defaulting to the assertion issuer) / OIDC `iss`;
  `SPProvidedID` is spec-defined as non-matching and rides in `Properties`,
  which never participates in equality. Absent formats normalize to the
  `Unspecified` constant at construction so matching is normalization-path
  independent.
- **One sealed `IdentitySubject`; kind is data.** `IdentityKind` gained
  `Unknown = 0` (the honest default): RFC 8693 `act` claims and SAML
  delegation entries identify actors without declaring user-vs-application,
  so normalizers must never fabricate a kind. Per-kind subject classes were
  rejected — they would make every future `IdentityKind` member a new public
  type and break generic materialization in the token-normalization feature.
- **Actor chains are single recursive pointers with pinned direction.**
  `Actor` is the current acting party, acting on behalf of the subject that
  carries it; `Actor.Actor` is the *prior* actor — the party that previously
  acted for the same subject before delegation passed on (RFC 8693 nested
  `act` history-trail semantics: deepest = least recent, informational).
  Chains are depth-capped at materialization
  (`IdentitySubject.MaxActorDepth`), which also terminates walks over cyclic
  third-party `IIdentitySubject` implementations *as seen at construction*.
  The snapshot guarantee is scoped honestly: descriptor collections and
  family-owned types are copied, but interface-typed inputs (a foreign
  `IIdentitySubject` actor, a foreign `IIdentityClaim`) own their own
  immutability — a hostile implementation that mutates after materialization
  is its author's defect, and consumers walking untrusted chains should bound
  their walks with the same depth cap. Per-link delegation metadata (SAML
  `DelegationInstant`, confirmation method) is represented as claims on the
  acting subject with provenance.
- **Sessions correlate; they do not own the principal.**
  `AuthenticationSession` holds the subject's `SubjectIdentifier` + kind, not
  the full subject graph — session stores persist and rehydrate sessions, and
  snapshotted claims would go stale. Single logout is the shaping scenario:
  a session carries `Protocol`, `Issuer`, and **plural** `ProviderSessionIds`
  (SAML allows several `SessionIndex` values per session; OIDC `sid` is the
  single-element case), because provider session ids are only unique per
  issuer.
- **`AuthenticationResult` is the platform seam, so it is audit-complete.**
  It carries provenance (`Protocol`, `Issuer`, `Audience`), evidence linkage
  (`EvidenceId` = JWT `jti` / SAML assertion id as a string — never a token
  type, which would invert the family dependency), credential linkage
  (`CredentialId`), and on failures the `AttemptedSubject` plus the original
  wire error (`AuthenticationFailure.OriginalCode`, `ErrorUri`). The
  success/failure invariant (exactly one of `Subject`/`Failure`) is enforced
  at materialization and surfaced to nullable flow analysis via
  `[MemberNotNullWhen]`. Provider session data flows through
  `AuthenticationContext` (`ProviderSessionIds`, `SessionExpiresAt`,
  `AuthenticatingAuthorities`) so IdentityHub can build the session from the
  result without side channels.
- **Expiry is computed, never stored — and states fail closed.** Neither
  `IdentityCredentialState` nor `AuthenticationSessionState` has an
  `Expired` member; `IsUsable(at)` / `IsActive(at)` combine administrative
  state with the temporal window, so there is a single source of truth.
  Both enums pin `Unknown = 0` as never-usable/never-active — a forgotten
  state assignment (or a store rehydration that fails to map state) cannot
  produce a live credential or session. Temporal cross-field guards differ
  deliberately: a credential's `NotBefore`/`ExpiresAt` come from one source
  (the credential itself), so a backwards window is a data invariant and
  materialization rejects it; a session's `ExpiresAt` may be wire-sourced
  from the *provider's* clock (SAML `SessionNotOnOrAfter`) while `CreatedAt`
  is local, so an at-or-before-creation expiry is legal, materializes
  normally, and is simply never active.
- **`AuthenticationProtocol` is an open vocabulary struct**, not an enum:
  new protocols must not break the family. Names normalize to trimmed
  lowercase at construction; `default` is a fully-functional `Unknown` whose
  `Name` is never null. Well-known values: `oidc`, `oauth2`
  (client-credentials and other OAuth-only events), `saml2`.
- **Claim lookup vocabulary is `Contains` / `TryGet` / `GetAll` /
  `GetValues`.** The token package's `TryGetClaim`/`GetClaims` members adopt
  this vocabulary verbatim when feature `[L01.01.12.06]` aligns it to the
  root model, so the family ships one spelling for "find claims by type".
  Convenience accessors (`GetString`, `HasClaim`) are `extension(…)` members,
  not interface members.
- **Aggregated/distributed OIDC claims.** `IIdentityClaim.Issuer` is the
  canonical carrier for *resolved* third-party-asserted claims. Unresolved
  `_claim_names`/`_claim_sources` references never enter the canonical
  collection as claims; the OIDC branch owns their representation.
- **Properties bags are `IReadOnlyDictionary<string, IdentityClaimValue>`**
  on models (`AuthenticationResult`, `AuthenticationSession`,
  `AuthenticationContext`, `IdentityCredential`) — the typed union avoids
  string-smuggling structured data. `SubjectIdentifier.Properties` is
  deliberately `string→string`: it carries wire qualifier leftovers only and
  keeps identifier equality trivially cheap.

## Shared protocol abstraction decisions

Feature `[L01.01.12.03]` created the `Assimalign.Cohesion.IdentityModel.Protocols`
project: the cross-protocol concepts the OIDC and SAML branch projects derive
from. These decisions were stress-tested against both branches' forward
requirements before implementation and are load-bearing.

- **Abstract envelope bases are data-only, with protocol pinned by the
  derived type.** `ProtocolMetadata` and `ProtocolMessage` (and the
  request/response/logout derivatives) are guided abstract bases: get-only
  properties snapshotted in a `protected` constructor, no virtual or abstract
  behavior members, so derivatives can never change base semantics. The
  `AuthenticationProtocol` is a constructor argument supplied by the derived
  type — never descriptor data — so an object can never claim a protocol that
  contradicts its type. Their descriptors are abstract too; branch types pair
  with branch descriptors. Growth flows through descriptors, not positional
  constructor parameters.
- **`ProtocolMetadata` models *published* entity metadata and `EntityId` is
  always required.** Shapes without an identifier — an OIDC dynamic client
  registration *request*, where the server assigns `client_id` in the
  response — are branch-owned request types and must not derive from the
  base. Endpoints and keys are flat lists carrying an optional
  `ProtocolRole` scope (null = entity-wide) so dual-role SAML entities keep
  key/endpoint role attribution without a SAML-shaped role-descriptor
  hierarchy in the base; role-grouped views are branch projections.
  `RawDocument` preserves the as-received document for later signature
  re-verification, mirroring `ProtocolMessage.RawMessage`. `CacheDuration`
  is a computed `TimeSpan` — SAML `xs:duration` calendar components are not
  exactly representable, so branches preserve the lexical form in
  `Properties` when inexact.
- **Locations and destinations are wire-exact strings, never `System.Uri`.**
  `Uri` normalizes (default-port dropping, host case folding, IDN encoding)
  and its equality is loose — but endpoint/destination comparison is a
  signed-value security control in SAML and an exact-match rule for OAuth
  redirect URIs. `ProtocolEndpoint.Location`/`ResponseLocation` are validated
  to parse as absolute URIs at materialization (validate with `Uri`, store
  the string); `ProtocolMessage.Destination` is unvalidated wire capture —
  judging it is a validator's job. All comparisons are ordinal.
- **Correlation semantics are pinned once.** `CorrelationState` carries the
  opaque round-trip value on both legs (OIDC `state`, SAML `RelayState`);
  `InResponseTo` is message-*identifier* correlation only (SAML) and is
  always null for OIDC, which has no message ids. `Issuer` on a message is
  the *sender*. `Reason` on a logout request is strictly the *why* category
  (SAML `Reason` URI) — subject hints like OIDC `logout_hint` are *who* and
  live on branch types.
- **`ProtocolResponse.Status` is required and has no default.**
  Absence-means-success is a wire-parsing rule for branch materializers; a
  response whose status was never mapped fails construction rather than
  reading as accepted. `ProtocolResponseStatus` stores `Succeeded`
  orthogonally to wire codes (SAML successes always carry the `Success` code;
  single logout can succeed with a `PartialLogout` sub-code) and carries the
  ordered `SubCodes` chain because SAML status nesting is unbounded.
- **The `ProtocolBinding` vocabulary is transport-shaped, one name per wire
  shape**: `http-redirect`, `http-post`, `http-fragment`, `http-artifact`,
  `soap`, `back-channel`. OIDC response modes map onto these
  (`query`→`http-redirect`, `form_post`→`http-post`,
  `fragment`→`http-fragment`) with the wire spellings as branch constants —
  two spellings for one shape in an open vocabulary would make stored
  metadata and routing silently mismatch. A binding names the transport
  shape only; message encoding differs per protocol, so dispatch is always
  on the (protocol, binding) pair. `ProtocolEndpointKind` is the same
  open-vocabulary shape with no root well-known values: endpoint kinds are
  protocol-spec vocabulary and live as typed values in the owning branch.
- **`ProtocolExchange` describes two legs** (request endpoint + optional
  response endpoint, each leg's binding on its endpoint; null response
  endpoint = back-channel same-connection). Both protocols' flagship
  front-channel flows terminate the two legs at different parties'
  endpoints; a SAML artifact flow is two exchanges.
- **`ProtocolKeyUse.Unspecified = 0` is deliberately not the fail-closed
  `Unknown`.** Both SAML and JWK define an absent `use` as valid-for-any-
  purpose; the descriptive model preserves that wire semantic, and the
  fail-closed rule applies to *usability gates*, not wire data. Consumers
  use `CanSign`/`CanEncrypt` (which treat `Unspecified` as unrestricted)
  instead of naive equality filters; whether an unrestricted key is trusted
  is downstream validator policy. Keys carry multiple `Algorithms` (SAML
  permits several `EncryptionMethod` entries).
- **Validation diagnostics are the family's shared currency.**
  `ProtocolValidationResult` is sealed; `Succeeded` is computed (no
  error-severity diagnostics) so "succeeded with errors" is
  unconstructible; `ProtocolValidationSeverity.Error = 0` so a defaulted
  severity reads as the most severe interpretation. Richer results within
  this branch *compose* the result or reuse `ProtocolValidationDiagnostic` —
  no result inheritance hierarchy. The **token branch cannot share this
  currency**: branch independence (enforced by the boundary tests) forbids
  `…Token` from referencing `…Protocols`, so `[L01.01.12.06]` defines a
  branch-local `TokenValidationResult`/`TokenValidationDiagnostic`/
  `TokenValidationSeverity` that *mirror* this contract (sealed, computed
  `Succeeded`, `Error = 0`, accumulate-then-materialize) rather than
  reference it. Two parallel copies is the deliberate cost of keeping the
  branches independent; promoting the type to the root was rejected because
  validation vocabulary is a protocol/token concern, not canonical-identity,
  and the anchor must reference no other assembly. Association with the
  validated artifact is the caller's composition concern. No builder:
  validators accumulate a `List<>` and materialize once.
- **`ProtocolParty` is a minimal reference** (trust-registry entries) with
  equality over (Identifier, Role) ordinal — `DisplayName`/`Properties`
  excluded, per the `SubjectIdentifier` precedent — and deliberately no
  protocol member: one entity identifier can serve both protocols; protocol
  provenance lives on metadata and messages.

## OpenID Connect branch decisions

Feature `[L01.01.12.04]` created the
`Assimalign.Cohesion.IdentityModel.Protocols.OpenIdConnect` project. The branch
was stress-tested against Discovery 1.0 / DCR 1.0 / Core 1.0 / RP-Initiated
Logout 1.0 / Back-Channel Logout 1.0 / RFC 7636 / RFC 9207 requirements and
against the JWT-package and cross-protocol features that build on it.

- **Guards stop at artifact identity; conformance is diagnostics.** The only
  branch hard guards are the members that make a *constructed request*
  recognizable as its artifact (authorization request: `client_id` +
  `response_type`; token request: `grant_type`) plus the base's settled
  guards (metadata `EntityId`, response `Status`). Everything RECEIVED from
  a counterparty — success artifacts, `token_type`, the ID token's required
  five, UserInfo's `sub` — is nullable and reported by `Validate()`:
  received documents are exactly what compliance suites must hold, and
  non-nullable members backed by guards are one-way nullability doors on
  sealed types.
- **`Validate()` methods are pure data rules** — functions of (artifact,
  explicit options) with no I/O, no clock ownership (`ValidateAt` is a
  required option), and no cryptography. The Core §3.1.3.7 split with the
  JWT package: this branch owns the data checks (issuer/audience/azp with
  the MUST-vs-SHOULD severity map, temporal windows, nonce, `auth_time`
  age); the JWT package owns the separately invoked signature primitive and
  `at_hash`/`c_hash` presence-plus-value checks. Additional audiences are
  untrusted by default (the spec's posture) with an explicit
  `AllowAdditionalAudiences` opt-out, on both the ID token and the logout
  token; an absent RFC 9207 `iss` from an advertising provider is an Error
  (the spec's MUST-reject). Skew arithmetic always applies to the
  caller-controlled instant so extreme wire timestamps diagnose instead of
  throwing. Cross-protocol diagnostic codes live in the shared `…Protocols`
  project's `ProtocolValidationCodes`; OIDC-minted codes in
  `OpenIdConnectValidationCodes`.
- **Envelope aliasing, not duplication.** `ClientId` on requests and the
  RFC 9207 `iss` on authorization responses are aliases of the base
  `ProtocolMessage.Issuer` (the sender), exactly as F3's descriptor docs
  pin — materializers set them only from wire data so RFC 9207 absence
  detection works, and `authorization_response_iss_parameter_supported`
  rides provider metadata to drive it.
- **Metadata: typed members are stored wire truth; the base endpoint list is
  the well-formed projection.** Materialization projects valid typed
  endpoint values into the base list with branch kinds and bindings;
  malformed values stay typed-only and `Validate()` reports them; the
  inherited descriptor list carries extension endpoints (revocation,
  introspection, …) with kind-collision guards. Client metadata projects
  its logout and JWK Set URIs (SLO fan-out enumerates the neutral list);
  redirect URIs are deliberately not endpoints. The registered client
  record derives from `ProtocolMetadata` (`EntityId` = `client_id`); the
  registration *request* is the standalone
  `OpenIdConnectClientRegistrationRequest` reusing the client descriptor
  with the identifier required absent.
- **Token contracts are single-source.** `OpenIdConnectIdToken` /
  `OpenIdConnectLogoutToken` / `OpenIdConnectUserInfo` build their claim
  collections from the typed members plus extension claims at
  materialization, stamping OIDC provenance; extension claims colliding
  with a typed member are rejected, so the validated surface and the
  claims the cross-protocol mapper reads cannot disagree. NumericDate
  claims keep their wire shape (integer seconds) in the collection while
  typed members expose `DateTimeOffset`. `RawToken`/`RawDocument` retain
  originals (the RP-initiated logout `id_token_hint` and signature
  re-verification need them); `JwtId` feeds
  `AuthenticationResult.EvidenceId`.
- **The subject-identifier recipe is pinned once** in
  `OpenIdConnectSubjectExtensions.GetSubjectIdentifier()`: value = `sub`,
  issuer = `iss`, unspecified format, no relying-party qualifier — wire
  fields only, used identically by the login leg and the back-channel
  logout leg so single-logout equality cannot fork. Sector enrichment is a
  consumer policy applied on both legs or neither. Subjects on token
  contracts are raw wire strings for the same reason.
- **Back-channel logout composes with the shared logout semantics**:
  `OpenIdConnectBackChannelLogoutRequestDescriptor.Apply(token)` populates
  the base issuer/subject/session members from the parsed logout token
  (the base envelope snapshots the descriptor, so population precedes
  materialization), and materialization guards agreement between the
  descriptor and the token — internal consistency is structural. A
  sub-only logout token maps onto the family's "empty session ids +
  subject = all sessions" pin. `Events` is a dictionary (event URI →
  payload) because the wire shape is a JSON object and §2.6's
  payload-is-an-object check must be expressible.
- **`response_type` is a single wire-exact string with computed parts and a
  set-comparison helper** (`OpenIdConnectResponseTypes.Matches`): the OAuth
  Multiple Response Types registry treats the combination as the unit but
  makes it order-insensitive, so only atomic constants ship and no ordinal
  comparison is ever correct. Every other space-delimited wire list
  (scopes, prompts, `acr_values`, `amr`, `ui_locales`) is modeled as a
  list, with the join/split as a transport concern.
- **Unresolved aggregated/distributed claims** ride
  `OpenIdConnectClaimsSource` entries on the ID token and UserInfo —
  never the claim collection, per the canonical-model pin. Resolution
  (HTTP, JWT parsing) stays out of scope; the mapping feature consumes
  resolved claims via `IIdentityClaim.Issuer`.
- **Scope notes**: every F4 type pins `AuthenticationProtocol.OpenIdConnect`
  (a type named OpenIdConnect\* must never claim another protocol; pure
  OAuth-only flows are representable as data but read `oidc` — a future
  OAuth branch would get its own types, and `oauth2` remains the
  `AuthenticationResult`-level provenance value). Client secrets are never
  modeled (client assertions are — they're signed public artifacts);
  JAR/`claims` parameters are carried as raw wire strings without object
  models.

## SAML branch decisions

Feature `[L01.01.12.05]` created the
`Assimalign.Cohesion.IdentityModel.Protocols.Saml` project. The branch was
stress-tested against SAML 2.0 Core, Bindings, Profiles (Web Browser SSO,
Single Logout), and Metadata before implementation, and against the SAML
token-package and cross-protocol features that build on it. It applies the same
guards-stop-at-artifact-identity and validation-is-diagnostics discipline the
OIDC branch settled.

- **The assertion is the branch's token contract, and its `Validate()` owns
  pure SAML data rules.** `SamlAssertion` is the SAML counterpart to the OIDC
  ID token: it materializes from a descriptor, builds its claim collection
  once, and validates issuer / subject presence / conditions window / audience
  restrictions / bearer confirmation / authn-context presence as functions of
  (assertion, explicit options). Signature verification and `EncryptedID` /
  `EncryptedAssertion` / `EncryptedAttribute` decryption are deliberately absent
  — they are the SAML token package's one crypto concern, so each SAML Core
  rule has exactly one owner. The only hard guards are the artifact-identity
  members (`SamlAssertion.Id`, message `MessageId`, metadata `EntityId`); every
  wire-received field is nullable and reported by `Validate()`, because received
  documents are exactly what compliance suites must hold.
- **Real SAML structure is preserved, never flattened.** The stress-test
  rejected a naive flat assertion. The branch models `SamlSubject`,
  `SamlSubjectConfirmation`, `SamlSubjectConfirmationData`, `SamlAuthnContext`,
  `SamlConditions`, and `SamlAuthnStatement` as distinct value objects; the
  `Issuer` is a `SamlNameId` (SAML Core types `Issuer` as a NameID with format
  and qualifiers), not a bare string. Content the descriptive layer cannot open
  is a typed `SamlEncryptedElement` marker (never silently dropped), and each
  signable element retains its own verbatim `RawXml` (the `<saml:Assertion>`
  subtree separately from the `<samlp:Response>` element) so the token package
  can re-verify an assertion-level signature independently of a response-level
  one.
- **Audience satisfaction is AND-across / OR-within, and fails closed.** An
  assertion satisfies its audience constraint when the relying party matches at
  least one audience of *every* `AudienceRestriction`. `SamlConditions.
  IsAudienceSatisfied` implements exactly that; an empty restriction set (a
  wire malformation) is treated as unsatisfiable, never vacuously true. The
  audience check runs only when the caller supplies `ExpectedAudience` and the
  assertion actually carries restrictions — an unrestricted assertion is
  unrestricted.
- **Bearer confirmation is existential and profile-shaped.** The Web Browser
  SSO profile is met when at least one `SubjectConfirmation` is `bearer` and its
  data has `NotOnOrAfter` present and in the future, no `NotBefore`, a
  `Recipient` matching the expected assertion-consumer URL when one is
  expected, and an `InResponseTo` equal to the sent request id (both-null is
  the legal identity-provider-initiated case). `RequireBearerConfirmation`
  defaults true; a holder-of-key-only subject fails the profile. The profile's
  authentication-statement requirement (Profiles §4.1.4.2) is enforced the same
  way: `RequireAuthnStatement` defaults true, so an assertion with zero
  authentication statements fails closed rather than being accepted with no
  asserted authentication context — the attribute-only assertions SAML Core
  §2.7.2 permits opt out by setting it false.
- **Clock skew is applied to the caller instant, once.** Every temporal rule
  (conditions window, bearer `NotOnOrAfter`) evaluates against
  `options.ValidateAt ± options.ClockSkew`, never per field, so a single skew
  source governs the whole assertion and extreme wire timestamps diagnose
  rather than throw — the same discipline as the OIDC branch. `ClockSkew`
  defaults to five minutes; the library never owns a clock (`ValidateAt` is
  required).
- **Claims keep raw SAML names; authentication data does not become claims.**
  `BuildClaims` emits `sub` from the subject NameID and one claim per attribute
  *value*, keyed by the **raw** SAML attribute name (`Canonicalize` remaps the
  strictly equivalent ones to canonical types), with provenance carrying the protocol
  (`saml2`), original name, name format, and friendly name so nothing is lost;
  multi-value and repeated attributes become duplicate claims, per the family's
  canonical multi-value rule. Authentication-statement data (authn instant,
  context class, session index) is deliberately *not* forced into the claim
  collection — it flows to session and authorization layers through the typed
  `SamlAuthnStatement`, kept SAML-native.
- **The NameID-to-`SubjectIdentifier` recipe is pinned once, and both SSO legs
  use it.** `SamlSubjectExtensions.GetSubjectIdentifier()` maps value = NameID
  value, format = NameID `Format` (normalized to unspecified when absent),
  issuer = `NameQualifier` or the message/assertion issuer fallback (SAML Core
  §2.2.3), relying-party qualifier = `SPNameQualifier`, with `SPProvidedID`
  riding `Properties` (non-matching, so excluded from equality). The login leg
  (assertion subject) and the logout leg (logout `NameID`) both derive
  identifiers through this one recipe, so single-logout correlation cannot fork
  — the SAML Core §3.7.3.2 obligation that the logout NameID be consistent with
  the login NameID is what makes the two legs converge, and identical field
  mapping is what makes the derived identifiers *equal*.
- **Single logout composes the shared logout semantics.**
  `SamlLogoutRequestDescriptor.Apply(nameId, sessionIndexes)` populates the base
  `Subject` (through the pinned recipe, defaulting the name qualifier to the
  message `Issuer`) and the base `ProviderSessionIds` (the `SessionIndex`
  values), so correlation joins on the `(Issuer, ProviderSessionIds)` pair
  *identically* to OIDC back-channel logout, and an empty session set means
  every session for the subject. The partial-logout outcome is a success status
  carrying a `PartialLogout` sub-code (`ProtocolResponseStatus.SuccessWith`),
  never a failure.
- **Response validation is envelope-scoped; assertions validate themselves.**
  `SamlResponse.Validate` checks the success status, the `InResponseTo` and
  `Destination` matches, and — on success — the presence of at least one
  assertion (cleartext or encrypted). Each contained assertion's data rules run
  through `SamlAssertion.Validate`, so the envelope and its assertions have
  separate, composable validators. A SAML success always carries the `Success`
  status code on the wire (`Status.Succeeded` is stored, not inferred).
- **Entity metadata: role descriptors are authoritative; the flat lists are a
  role-stamped projection.** `SamlEntityMetadata` derives `ProtocolMetadata`;
  materialization projects each `SamlRoleDescriptor`'s endpoints and keys into
  the inherited flat lists and **stamps `ProtocolEndpoint.Role` /
  `ProtocolKey.Role` from the enclosing role descriptor**, overwriting whatever
  the caller authored, so a role-scoped entity never surfaces a null-role entry
  and a dual-role entity (identity provider *and* service provider) keeps its
  per-role keys and endpoints distinguishable to protocol-neutral consumers.
  The typed policy the base cannot hold (NameID formats, protocol support
  enumeration, signing flags) stays on the role descriptor. Conformance
  (at least one role descriptor, SAML 2.0 protocol support, `validUntil`
  expiry) is `Validate()` diagnostics, not materialization guards.
- **Bindings and NameID formats map through single sources.** SAML binding
  URIs live in this branch; `SamlBindings.ToProtocolBinding` is the one place
  they map onto the transport-shaped `ProtocolBinding` vocabulary (SOAP and
  PAOS both collapse to `soap`), mirroring how the OIDC branch maps response
  modes. `SamlNameIdFormats` forwards to the root `SubjectIdentifierFormats`
  constants — one literal per URI, because the canonical `SubjectIdentifier.
  Format` participates in equality and a second copy would be a drift hazard.
- **Scope notes**: every SAML type pins `AuthenticationProtocol.Saml2`. Status
  codes are the exact OASIS URNs, consumed through `Status.Code` (top-level)
  and `Status.SubCodes` (nested, unbounded). XML serialization is out of scope:
  raw assertion/response XML is preserved as opaque context for the SAML token
  package, which owns reading and writing it.

## Token normalization decisions

Feature `[L01.01.12.06]` evolved `Assimalign.Cohesion.IdentityModel.Token` from
a self-contained model with its own parallel abstractions into the
protocol-neutral normalization layer, expressed in the root canonical types.
The decisions below were stress-tested against the OIDC ID token and SAML
assertion shapes and against the JWT/SAML token packages that build on it.

- **The token layer reuses the root canonical types; it no longer duplicates
  them.** The old branch carried its own `IIdentityTokenClaim` /
  `IdentityTokenClaim` / `IdentityTokenValueKind` and `object?` value bags.
  Those are deleted. A normalized token now exposes `SubjectIdentifier?
  Subject`, `IIdentityClaimCollection Claims`, `AuthenticationContext?
  AuthenticationContext`, `AuthenticationProtocol Protocol`, and
  `IReadOnlyDictionary<string, IdentityClaimValue> Properties` — the same
  types every other family member speaks. This is what makes a JWT-normalized
  and a SAML-normalized principal comparable, and it removes the AOT-hostile
  `object?` surface from the neutral layer. Claim lookup is the root
  `Contains`/`TryGet`/`GetAll`/`GetValues` on `Claims`, so the family ships
  one spelling; `HasAudience` and the temporal predicates (`IsActive`,
  `IsExpired`) are `extension(IIdentityToken)` members, not interface members.
- **`Claims` is the authoritative record; the typed members are its
  projection.** The complete normalized claim set lives in `Claims` with
  provenance. The first-class members (`Subject`, `Issuer`, `Audiences`, the
  temporal window, `AuthenticationContext`) are the convenience/normalized
  projection a concrete token package populates *consistently with* `Claims`.
  This mirrors how the OIDC ID token already materializes its claim collection
  from typed members; keeping one authoritative surface is what lets a
  compliance test assert a JWT and a SAML assertion resolve to the same
  canonical shape.
- **Two issuers, pinned.** `IIdentityToken.Issuer` is the *asserting* issuer
  (OIDC `iss` / SAML `Assertion/Issuer`) — the answer to "who issued this
  token". `Subject.Issuer` is the subject-*scoping* qualifier (SAML
  `NameQualifier`, defaulting to the assertion issuer) and MAY differ. Identity
  equality/lookup uses `SubjectIdentifier`; issuer trust uses
  `IIdentityToken.Issuer`. Concrete packages set them independently.
- **The document format and the protocol are distinct axes.**
  `IdentityTokenKind` (`Unknown = 0` fail-closed, `JsonWebToken`, `Saml`) is
  the wire shape, pinned by the concrete type through the constructor.
  `AuthenticationProtocol` is provenance carried as descriptor data, because a
  JWT may be an OIDC ID token (`oidc`) or an OAuth access token (`oauth2`)
  while a SAML assertion is always `saml2`.
- **Validation is a `Validate(options)` method on the token base, not a
  seam.** Every validator in the family is a data-rule method on the artifact
  (`OpenIdConnectIdToken.Validate`, `SamlAssertion.Validate`); there is no
  `IValidator` anywhere. The token layer follows suit: the neutral checks
  (issuer match, audience membership, the primary temporal window with skew
  applied to the caller instant) are a method on `IdentityToken`. An
  `IIdentityTokenValidator` interface + default implementation was rejected as
  a seam-for-its-own-sake with no second implementation. Format-specific rules
  (signature, a SAML bearer-confirmation window, per-restriction audiences)
  belong to the concrete package.
- **No neutral reader or writer seam.** Parsing (compact JWT vs assertion XML)
  and serialization are inherently format-specific with no protocol-neutral
  behavior and no polymorphic caller that holds the abstraction without knowing
  the format, so `[L01.01.12.06]` ships neither. Concrete readers/writers that
  return their concrete token types are the JWT/SAML packages' concern; a
  neutral entry point is introduced only if a real multi-format dispatch need
  appears.
- **`TokenValidationResult` is a branch-local mirror.** See the shared-currency
  decision above: branch independence forbids the token branch from referencing
  `…Protocols`, so the token validation result/diagnostic/severity mirror the
  protocol contract as independent types.
- **Scope of the AOT purge (complete).** `[L01.01.12.06]` removed `object?`
  from the neutral token base; `[L01.01.12.07]` replaced the JWT JOSE-header bag
  with a typed `JoseHeader` over an `IdentityClaimValue` record; `[L01.01.12.08]`
  replaced the SAML condition dictionary (`ISamlToken.Conditions`) with a typed
  `SamlConditions`. No `object?` remains on any shipped IdentityModel surface —
  `IdentityClaimValue` is now the single value currency family-wide.

## JSON Web Token package decisions

Feature `[L01.01.12.07]` brought `Assimalign.Cohesion.IdentityModel.Token.JsonWebToken`
to OIDC grade; design item 25b `[L01.01.12.16]` (#970) added compact ES256 writing and reusable
RSA/ECDSA verification. On 2026-12-16 HMAC verification joined the same
`IJsonWebTokenSignatureVerifier` contract and Bearer became a direct consumer of it.
The decisions below were stress-tested against RFC 7515/7517/7518/7519/
8725 and OpenID Connect Core before implementation.

- **The crypto line is format execution versus key/trust management.** The JWT package
  *executes* deterministic checks a JWT document owns —
  `alg=none` rejection (RFC 8725) and the `at_hash`/`c_hash` half-SHA-2
  base64url comparison (OIDC Core §3.1.3.6/§3.3.2.11), with the digest size
  read from the JWS `alg` name and `none`/EdDSA/unknown yielding a diagnostic
  rather than a silent pass. The package uses BCL primitives to write ES256 and verify
  JWS signatures over `SigningInput` (the exact ASCII `header.payload`) and decoded signature
  bytes. The HMAC verifier copies the secret. The asymmetric verifiers and writer borrow
  caller-owned keys. Key generation, storage, rotation, trust resolution, revocation,
  and JWKS retrieval stay outside the package. This placement supersedes the earlier assignment in #830 that
  put all keyed JWT cryptography in Security. A
  successful `Validate` means "data + hash rules passed", never "signature
  verified" — callers invoke verification separately before trusting claims.
- **The JWT/OIDC validation split has one owner per rule.** The JWT package
  owns JOSE `alg`/`b64`/`crit`, required-claim presence, and `at_hash`/`c_hash`
  value; the OpenID Connect branch owns the protocol rules (`nonce` match,
  `azp`-equals-client, `max_age`, additional-audience trust). Both compose the
  neutral issuer/audience/temporal base `Validate`. When one physical JWT is
  materialized as both a `JsonWebToken` and an `OpenIdConnectIdToken`, the
  shared checks run in both by design — document substrate vs protocol profile
  — and must not be consolidated.
- **The claim-name and validation-code vocabularies are branch-local
  mirrors.** The JWT package cannot reference the OpenID Connect branch, so it
  owns `JsonWebTokenClaimTypes` (the IANA-registered `nonce`/`azp`/`auth_time`/
  `at_hash`/`c_hash`/… names the document carries) and `JsonWebTokenValidationCodes`,
  mirroring `OpenIdConnectClaimTypes` / `OpenIdConnectValidationCodes`. A
  cross-branch test pins the claim-name strings equal so the mirrors cannot
  drift; cross-cutting codes reuse the shared string values (for example
  `missing_required_member`). This is the same branch-independence-mirror
  discipline as `TokenValidationResult`.
- **`JoseHeader` completes the object?-purge the neutral layer began.** The
  F6-deferred `object?` JOSE-header bag is replaced by a typed `JoseHeader`
  whose accessors (`Algorithm`, `Type`, `KeyId`, `Critical`, …) are computed
  projections of a single authoritative `IdentityClaimValue` `Parameters`
  record — RFC 7515 header params are a fixed, spec-governed vocabulary, so
  typed accessors are correct, and projecting one record keeps them from
  drifting. `IdentityClaimValue` is now the single value currency across the
  whole family; the SAML condition bag is the last `object?` surface, deferred
  to `[L01.01.12.08]`.
- **Parsing is reflection-free and fail-closed.** Compact parsing uses
  `System.Text.Json`'s `JsonDocument`/`Utf8JsonReader` (never `JsonSerializer`)
  with `System.Buffers.Text.Base64Url` and one-shot `SHA*.HashData` — all
  in-box, no package references, AOT-safe. It rejects RFC 8725 §2.3 duplicate
  members, bounds NumericDate so an extreme `exp` degrades to a null projection
  (the raw claim staying wire-shaped in `Claims`) instead of throwing, folds
  string-or-array `aud` into both surfaces consistently, and bounds claim-graph
  depth. Writing uses the same reflection-free JSON primitives, then `ECDsa.SignData` with NIST
  P-256 and IEEE P1363 output. RSA/ECDSA verification uses BCL `VerifyData`, binds every `ES*`
  algorithm to its named NIST curve and fixed P1363 length, and preserves the exact received
  signing input. HMAC verification uses `HMACSHA*.HashData` and a fixed-time comparison.
  JWE and the unencoded-payload (`b64:false`) variant remain out of scope. The
  compatibility matrix in the package
  `docs/DESIGN.md` records implemented-vs-deferred.

## SAML token package decisions

Feature `[L01.01.12.08]` brought `Assimalign.Cohesion.IdentityModel.Token.Saml`
to assertion grade. It is the SAML sibling of the JWT package's OIDC-grade work,
and shares its branch-independence discipline.

- **Re-model vs reuse is decided by who owns the concept.** The token branch
  cannot reference the protocol branch, which already models the assertion. It
  **reuses root** where root owns the concept — subject = `SubjectIdentifier`,
  attributes = `IdentityAttribute`→claims, authentication statement =
  `AuthenticationContext` (no parallel authn-statement type), NameID **formats**
  = `SubjectIdentifierFormats` (never a copy, because format participates in
  `SubjectIdentifier` equality) — and **mints a branch-local mirror** only where
  root cannot hold the SAML shape losslessly: `SamlNameId`, `SamlConditions`
  (the per-restriction AND-across audience grouping), `SamlSubjectConfirmation`/
  `SamlSubjectConfirmationData` (the bearer window), `SamlEncryptedElement`, and
  the bearer confirmation-**method** URI. The distinction: canonical-model
  vocabulary lives in root; SAML-protocol vocabulary root does not own gets a
  branch-local mirror.
- **Two drift hazards, both root-test-guarded.** The re-minted NameID→
  `SubjectIdentifier` recipe (field-for-field from `SamlSubjectExtensions`,
  including the `SPProvidedID` property key and the `NameQualifier ?? issuer`
  default) and the bearer confirmation-method URI are pinned equal to the
  protocol branch by a guard in the root test project — the only assembly that
  may reference both branches. A recipe divergence would silently break
  single-logout correlation, so the guard asserts recipe *output equivalence*,
  not just constant equality.
- **`Claims` materializes by the protocol branch's exact rule.** `sub` from the
  NameID + one claim per attribute value keyed by the raw SAML name with saml2
  provenance (`originalNameFormat`/`originalFriendlyName`); authentication/
  session data flows to `AuthenticationContext`, never the claim bag. "Don't
  collapse to a minimal claim bag" (the feature's ask) is answered by the typed
  `SamlConditions`/`SamlSubjectConfirmation`/`SamlNameId` accessors, not by
  widening `Claims` — so a JWT- and a SAML-normalized principal resolve to the
  same canonical shape.
- **The audience surface is `SamlConditions`, not base `Audiences`.** SAML's
  AND-across / OR-within audience-restriction rule cannot be expressed by a flat
  list, so base `Audiences` is only a lossy union projection; `SamlToken.Validate`
  evaluates the audience through `SamlConditions.IsAudienceSatisfied`, never the
  base's flat membership check. The base temporal window derives only from
  `Conditions` (never a bearer confirmation), and the bearer window lives only on
  `SamlSubjectConfirmationData`.
- **The validation split mirrors JWT/OIDC.** `SamlToken.Validate` owns the token
  substrate — composed neutral issuer/temporal + the bearer confirmation-data
  window (freshness, plus recipient/in-response-to when the caller expects them)
  — and deliberately does **not** impose the profile's require-a-bearer posture,
  which is `SamlAssertion.Validate`'s. The temporal overlap between the two is by
  design (document substrate vs SAML Core profile) and must not be consolidated.
  Encrypted markers are preserved (decryption is a deferred keyed seam); the
  verbatim `AssertionXml` is the signature-reverification seam.
- **The `object?` purge is complete.** Re-typing `ISamlToken.Conditions` to
  `SamlConditions` (and dropping `TryGetCondition(out object?)`) removed the last
  `object?` surface in the family.

## Cross-protocol normalization decisions

Feature `[L01.01.12.09]` delivered the cross-protocol claim mapping — the seam
that lets resources consume one normalized identity surface while protocols
evolve. It lives in the **root** (`IdentityClaimMappings`, `IdentityClaimMapper`,
and the `Canonicalize` extension on `IIdentityClaimCollection`): the mapping is
string-keyed over root claim types only, so the anchor stays dependency-free,
and both branches' outputs flow through it.

- **The default table holds strict equivalences only.** Wire names (LDAP/X.500
  OID URNs, WS-Federation claim URIs) map to a canonical type only when the
  meaning is the same on both sides: mail/emailAddress/emailaddress → `email`,
  givenName/givenname → `given_name`, sn/surname → `family_name`,
  displayName → `name`, telephoneNumber → `phone_number`,
  preferredLanguage → `locale`. OpenID Connect standard claims need no mapping —
  the canonical vocabulary *is* their IANA names.
- **No mapping may target a structural claim.** Nothing maps onto
  `sub`/`iss`/`aud`/`exp`/`iat`/`nbf`/`jti` — subject identity flows only
  through the family's pinned NameID recipes, never the mapper (a second `sub`
  claim would be a subject-correlation corruption). The mapper rejects custom
  mappings that resolve to a structural target at materialization, and a table
  invariant test pins the defaults.
- **Explicitly excluded, never forced equivalences**: `nameidentifier`,
  `eduPersonPrincipalName` (reassignable per eduPerson — never a `sub`),
  `eduPersonTargetedID`, `upn` (an identifier, not a display preference), the
  WS-Federation `…/claims/name` URI (a UPN/account name in practice), LDAP
  `cn`, vendor role/group URIs and `eduPersonAffiliation` (an affiliation
  vocabulary, not group membership), bare basic-format short names (`mail`,
  `givenName` — extension-claim collision space), and verification/structured
  concepts with no counterpart (`email_verified`, `phone_number_verified`, the
  OIDC `address` object). All are custom-mapping territory for deployments that
  know their provider's semantics; the cross-protocol fixtures pin each as an
  explicit non-equivalence.
- **Canonicalization is type-only, lossless, and idempotent.** Values pass
  byte-identical (no E.164 coercion, no boolean parsing, no object
  composition); unmapped claims pass through as the *same instances* (a
  no-change canonicalization returns the input collection reference); two wire
  names mapping to one type yield duplicate claims — the canonical multi-value
  form — with provenance disambiguating. Provenance is fill-if-null, never
  overwritten: a branch-recorded `OriginalType` is kept verbatim, a missing one
  is filled with the pre-mapping wire name, and a provenance-less claim gains an
  honest `Unknown`-protocol provenance. Idempotency is by construction: every
  mapping resolves to its transitive fixed point at mapper materialization, and
  cyclic chains fail with `IdentityModelException`.
- **Mapping is name-based and provenance-blind**, keyed ordinally on
  `IIdentityClaim.Type` with no friendly-name fallback (SAML defines
  `FriendlyName` as display-only; matching on it would be an aliasing vector)
  and no protocol gate (the key namespaces are disjoint by construction, and
  OIDC providers legitimately emit `urn:oid:…` claim names that should
  normalize identically). An `IIdentityClaimMapper` interface was rejected — no
  second implementation exists (the `IIdentityTokenValidator` precedent); the
  mapper is a sealed descriptor-materialized class with a `Default` singleton,
  and `Canonicalize` is the single verb (the collection is already "normalized"
  in the F6 sense; canonicalization is the claim-*vocabulary* step).
- **Custom mappings compose deterministically**: ordinal keys, custom wins over
  default on collision, an identity entry (name mapped to itself) suppresses a
  single default, and `IncludeDefaultMappings=false` opts out wholesale. Both
  layers feed the same fixed-point resolution.
- **Scope: claims only.** NameID/subject-format normalization is F5/F8's
  settled territory (the pinned recipes); the authentication statement flows
  through `AuthenticationContext`, never claims — so no `acr` claim ever
  materializes from a SAML authentication statement, and the fixtures pin that.

## Error model

`IdentityModelException` (root namespace) is the area-scoped exception root,
inheriting directly from `Exception` per the repo rule — no framework-wide
ancestry. Protocol branches add specific exception types only when a failure
is a programming error rather than a validation outcome. The bar for adding
an exception type: would a correct program ever catch it to make a decision?
If the answer is "no, it should have produced a validation result instead",
it's not an exception.

## AOT posture

`<IsAotCompatible>true</IsAotCompatible>` applies to the whole family via
`libraries/Directory.Build.props`. The contracts are deliberately:

- Plain-old CLR object models — no serializer dependencies in any shipped
  assembly, no reflection-based inference on public paths, no runtime code
  generation. Value-kind handling is `IdentityClaimValue`'s trim-safe type
  pattern matching, never runtime reflection.
- Free of open-generic factory patterns that would require reflection emit.
- Serialization-agnostic: consumers bring their own source-generated
  serializers. The JWT package may use `System.Text.Json`'s reader/document
  APIs (`Utf8JsonReader`, `JsonDocument`) for compact-serialization parsing —
  these are reflection-free and AOT-safe — but never
  `JsonSerializer` over unannotated object graphs.

### NativeAOT validation evidence

The family's NativeAOT evidence has two complementary layers, both delivered by
`[L01.01.12.09]`:

- **Continuous (analyzers as errors).** The family's `Directory.Build.props`
  promotes the trim/AOT analyzer diagnostics
  (`IL2026/IL2070/IL2072/IL2075/IL2087/IL3050/IL3051`) to errors in every
  family **src** project — `WarningsAsErrors` is project-scoped, so the gate
  lives where the family code compiles, and a reflection-based or trim-unsafe
  call on any shipped path fails that project's own build. The committed smoke
  project
  `libraries/IdentityModel/Assimalign.Cohesion.IdentityModel/samples/Assimalign.Cohesion.IdentityModel.AotSample/`
  references all seven assemblies and exercises their representative surfaces
  under the same promoted set; the IdentityModel CI workflow builds it (and all
  seven projects) on every push. The sample uses `JsonWebTokenWriter.Create` to write an
  ES256 token and exercises both `EcdsaJsonWebTokenSignatureVerifier.Create` and
  `RsaJsonWebTokenSignatureVerifier.Create`.
- **Point-in-time (publish and run).** Refreshed 2026-09-06, SDK `10.0.400`
  (`global.json` pin `10.0.300` with `latestFeature` roll-forward), Visual Studio 2026 (v18) MSVC toolchain,
  ARM64 host:

  ```
  dotnet publish libraries/IdentityModel/Assimalign.Cohesion.IdentityModel/samples/Assimalign.Cohesion.IdentityModel.AotSample/Assimalign.Cohesion.IdentityModel.AotSample.csproj -c Release -r win-arm64
  ```

  Result: 0 IL warnings (the promoted diagnostic set —
  `IL2026/IL2070/IL2072/IL2075/IL2087/IL3050/IL3051` — fails the build; other
  IL diagnostics surface as log warnings and the recorded run emitted none),
  a 2,693,120-byte native binary that runs to completion (exit 0) printing
  the deterministic check output (claim-value kinds, JWT parse + at_hash spec
  vector validation, ES256 writing plus ECDSA/RSA signature verification, SAML token
  materialization + validation, and cross-protocol canonicalization). Pick the RID matching the publishing host; on
  `LongPathsEnabled=0` machines run from a short path (the main checkout or a
  subst-mapped drive) because ILC intermediate paths are long.

  Scope honesty: JWT compact parsing/writing (`System.Text.Json` readers/writers +
  `Base64Url`) and the one-shot SHA-2/ECDSA/RSA operations are the family's executable
  trim-sensitive surfaces; the remaining checks are POCO construction. SAML
  XML parsing is out of scope because no XML parser exists in the family yet —
  when one lands, the smoke carries the obligation to exercise it.

## Standards references

The contract surfaces are shaped by, and compliance fixtures trace back to:

- **OpenID Connect**: Core 1.0, Discovery 1.0, Dynamic Client Registration
  1.0, RP-Initiated Logout 1.0.
- **OAuth 2.0**: RFC 6749, PKCE (RFC 7636), and the OAuth 2.0 Security Best
  Current Practice, informing authorization-flow and client contract design.
- **SAML 2.0**: Core, Bindings, Profiles, and Metadata (OASIS).
- **JOSE / JWT**: RFC 7515 (JWS), RFC 7517 (JWK), RFC 7518 (JWA), RFC 7519
  (JWT), RFC 8725 (JWT Best Current Practices).

Authorization Code with PKCE is the primary modeled OIDC flow; implicit-era
shapes are represented only where compatibility requires them.

## Consumption guidance

Downstream services (IdentityHub, Web, Database, …) should:

- Depend on the root contracts for identity decisions — never on a concrete
  token package directly, unless the service genuinely handles that wire
  format.
- Treat canonical claims as the authorization input surface; protocol
  provenance is available on every normalized claim when a decision must be
  protocol-aware.
- Never define service-local subject/claim/session types for concepts this
  family models. If the family is missing a concept, it gets added here (with
  a work item), not re-invented downstream.

## Non-goals

Explicitly out of scope for this family (deliberate, revisit only with a new
work item):

- **Protocol flow orchestration and transport execution.** No HTTP clients,
  redirect handling, or endpoint hosting. Binding descriptors describe
  transports; they never execute them.
- **Key management and non-JWT cryptographic suites.** The JWT package owns its compact ES256
  writer and reusable HMAC, RSA, and ECDSA verification primitives. It does not generate, store, rotate,
  resolve, revoke, or publish trust keys. HMAC writing, JWE, SAML XML-DSig/XML encryption, and
  broader algorithm-suite/key-management execution remain deferred to their concrete Security or
  format implementation packages.
- **Wire-format serialization for SAML.** The family preserves raw assertion
  XML as opaque context; XML readers/writers are a future implementation
  package.
- **Tenancy contracts.** The subject model leaves room for tenant scoping
  (extensible identifiers and attributes) but defines no tenant type; the
  earlier backlog's tenant/directory concepts were superseded and deferred.
- **An authorization model.** Roles, permissions, and policy are downstream
  concerns built on canonical claims; only protocol-defined authorization
  *data* (scopes, authorization context) is modeled.
- **SCIM 2.0 provisioning contracts.** Deferred; the claim/attribute model
  stays compatible with SCIM-style multi-value attributes so a future SCIM
  branch can map cleanly.
- **JWE (encrypted tokens).** RFC 7516 document shapes are deferred; the JWT
  package models signed compact serialization (JWS) and records JWE as a
  deferred row in its compatibility matrix.

## Delivery roadmap

The family is delivered through Epic `[L01.01.12]` (#105). Feature order is
dependency order; this document is updated whenever a landed feature refines
a decision recorded here:

| Feature | Scope |
|---|---|
| `[L01.01.12.01]` #584 | This document, namespace map, family boundaries, architecture validation. |
| `[L01.01.12.02]` #588 | Canonical identity domain model (subjects, credentials, sessions, results, claims). |
| `[L01.01.12.03]` #592 | Shared protocol abstractions — the `…Protocols` project. |
| `[L01.01.12.04]` #596 | OpenID Connect contract branch — the `…Protocols.OpenIdConnect` project. |
| `[L01.01.12.05]` #600 | SAML 2.0 contract branch — the `…Protocols.Saml` project. |
| `[L01.01.12.06]` #604 | Token normalization alignment with the root model. |
| `[L01.01.12.07]` #608 | JWT package to OIDC grade. |
| `[L01.01.12.08]` #612 | SAML token package to assertion grade. |
| `[L01.01.12.09]` #616 | Cross-protocol claim mapping, migration fixtures, compliance matrices, NativeAOT evidence, and the family's API reference pages in `cohesion-docs` (deferred from earlier features so the reference is written once against the settled surface). |
| `[L01.01.12.16]` #970 | Design item 25b: compact ES256 `JsonWebTokenWriter` and reusable RSA/ECDSA verifier moved below Web into the JWT package. |

## NativeAOT sample verification

The family NativeAOT sample constructs asymmetric verifiers with
`EcdsaJsonWebTokenSignatureVerifier.Create(...)` and `RsaJsonWebTokenSignatureVerifier.Create(...)`.
The Web AOT guard uses `HmacJsonWebTokenSignatureVerifier.Create(...)` to verify signed
bearer tokens through the authentication pipeline.
