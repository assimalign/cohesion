# Assimalign.Cohesion.IdentityModel.Token.JsonWebToken — Design

## Design intent

The JOSE/JWT layer extends `IdentityToken` with typed JOSE headers, registered and OpenID
Connect claims, compact JWS parsing, ES256 writing, document validation, and HMAC, RSA, and
ECDSA signature verification. OpenID Connect flows and key management belong to callers.

The load-bearing rationale — the JWT/OIDC validation split, claim-name mirror,
`Claims`-as-authoritative materialized model, and fail-closed parsing rules — is recorded in the
family keystone,
[`Assimalign.Cohesion.IdentityModel/docs/DESIGN.md`](../../Assimalign.Cohesion.IdentityModel/docs/DESIGN.md).
This document records the project-boundary specifics.

The writer and validator support only ES256. Each public sealed implementation has a
private constructor and a single `Create` method that returns the concrete type (owner
decision 59, #1465). Callers can depend on `IJsonWebTokenWriter` and `IJsonWebTokenValidator`.

## The cryptographic boundary is format execution versus key management

Design item 25b (#970) placed ES256 writing and RSA/ECDSA verification here so headless
resources could use them without depending on Web. On 2026-12-16 the owner reversed
the part of 25b that kept a separate Bearer verifier contract. HMAC verification now sits
alongside RSA and ECDSA, which gives `Web.Authentication.Bearer` and headless callers the
same contract for key selection and signature verification.

- **This package executes format-specific BCL primitives.** `JsonWebTokenWriter` signs compact
  JWS values using `ECDsa.SignData` with SHA-256 and the IEEE P1363 fixed-field `r||s` format.
  `HmacJsonWebTokenSignatureVerifier.Create`, `RsaJsonWebTokenSignatureVerifier.Create`, and
  `EcdsaJsonWebTokenSignatureVerifier.Create` each return a public sealed implementation of
  `IJsonWebTokenSignatureVerifier`.
- **Callers own keys and trust policy.** The writer and asymmetric verifiers borrow key
  instances for their lifetime; they never generate, persist, rotate, dispose, or publish keys.
  The HMAC verifier copies the supplied secret at creation. Public JWK parsing, RFC 7638
  thumbprints, and the ES256 validator (below) live here. JWKS retrieval,
  trusted-issuer storage, and revocation remain outside this package. The validator resolves an
  issuer's keys through a caller-supplied delegate, so the trust store stays with the caller.
- **`JsonWebToken.Validate` remains document-only.** It composes issuer, audience, temporal,
  algorithm, critical-header, and hash rules, but never invokes a signature verifier. A caller
  verifies the exact received `header.payload` and decoded signature before trusting claims.
  A successful `Validate` still means “data and hash rules passed,” not “signature verified.”

## Compact writing

Compact segment parsing locates delimiters before allocating the three owned segment strings,
avoiding a temporary split array (#1698). Received text and signing input are unchanged, and
an empty signature remains accepted by the parts carrier. `TryParse` now returns false for a
whitespace-only header or payload instead of throwing through the three-argument constructor
(#1699). Direct constructors retain their existing validation and exception behavior. This is
a malformed-input failure-behavior correction with no public signature change.

`JsonWebTokenWriter.Create(privateKey, keyId)` requires a NIST P-256 ECDSA private key and a
nonblank key identifier. The writer sets both `alg=ES256` and `kid`, rejects those parameters if
the descriptor also supplies them, and never mutates the descriptor.

Payloads use the existing `JsonWebTokenDescriptor` model rather than an object-valued or
serializer-specific claim bag:

- `Issuer`, `Subject`, `Audiences`, `ExpiresAt`, `NotBefore`, `IssuedAt`, and `Id` project to
  `iss`, `sub`, `aud`, `exp`, `nbf`, `iat`, and `jti`.
- NumericDate helpers are emitted as integer Unix seconds; one audience is a string and multiple
  audiences are an array, matching RFC 7519.
- Remaining `IIdentityClaim` values are written through the closed `IdentityClaimValue` kind
  switch. Repeated non-singleton claim types become one JSON array, because duplicate JSON object
  members are forbidden. A registered claim supplied through both a typed helper and `Claims` is
  rejected instead of silently choosing precedence.
- Header and payload JSON are written directly with `Utf8JsonWriter`; there is no runtime type
  discovery or reflection-based serialization. The unencoded-payload (`b64:false`) variant is
  rejected.

JSON property order is deterministic for the typed registered members and preserves input order
for remaining descriptor members, but it is not a canonicalization contract. Verification always
uses the exact compact segments received; claim `Canonicalize` is name normalization and is
unrelated to JWS signing.

## Signature verification

`IJsonWebTokenSignatureVerifier.CanVerify(alg, kid)` selects a candidate by algorithm and
key identifier. A configured `kid` must match ordinally. A null configured value accepts
any identifier, including an absent one. For eligible keys the caller invokes
`Verify(alg, signingInput, decodedSignature)` over the exact received ASCII `header.payload`
and the base64url-decoded signature. Each implementation also checks the algorithm in
`Verify` so an incompatible key type cannot validate a signature.

- **HMAC** — `HMACSHA256.HashData`, `HMACSHA384.HashData`, or `HMACSHA512.HashData` for
  `HS256/384/512`. Creation rejects null and empty secrets. Verification computes the MAC
  in a stack buffer and compares it with `CryptographicOperations.FixedTimeEquals`.
- **RSA** — `RSA.VerifyData`, supporting `RS256/384/512` with PKCS#1 v1.5 and
  `PS256/384/512` with PSS.
- **ECDSA** — `ECDsa.VerifyData` with
  `DSASignatureFormat.IeeeP1363FixedFieldConcatenation`, because JWS carries raw `r||s`, never
  DER. Algorithm and named-curve OID are bound (`ES256`↔P-256, `ES384`↔P-384,
  `ES512`↔P-521), and P1363 lengths are enforced (64/96/132 octets), so a token cannot relabel a
  P-256 signature as `ES384` or substitute a same-size non-JOSE curve.

Unsupported algorithms and invalid signatures return `false`. RSA and ECDSA verifiers
also return `false` when the underlying `VerifyData` throws a `CryptographicException`.

## Public keys and the ES256 validator

JWK parsing, thumbprint, ECDSA import, and claim rules live once, in three shared types, so no
consumer carries its own copy:

- **`JsonWebKey`** — a structural parse of one public JWK (`TryParse` from UTF-8 JSON or a
  `JsonElement`). It captures the string-valued `kty`, `crv`, `x`, `y`, `n`, `e`, `kid`, `alg`, and
  `use` members and never captures private members. `ComputeThumbprint` implements RFC 7638 for EC
  (`crv`, `kty`, `x`, `y`) and RSA (`e`, `kty`, `n`) keys; `CreateECDsa` returns a caller-owned
  public ECDSA key for P-256/384/521. Policy is a separate call with two strengths:
  `TryValidateEcdsaVerificationKey(curve)` is the lenient rule for application trust keys
  (`kty=EC`, the named `crv`, a string `kid`, and a usable public point; other members,
  `alg`, `use`, and the `kid`/thumbprint relation are not examined), and `TryValidateEs256SigningKey`
  applies the strict profile Cohesion trusted issuers publish (exactly `kty=EC`, `crv=P-256`,
  `alg=ES256`, `use=sig`, `x`, `y`, `kid`; 32-byte coordinates on the curve; `kid` equal to the
  thumbprint). Keeping parse and policy apart lets a lenient application-trust-key reader
  and a strict trusted-issuer store share one type without either changing which keys it accepts.
- **`JsonWebKeySet`** — an issuer's keys; `Find(kid)` selects by exact `kid` and never matches a
  missing `kid`, so every accepted token names its key.
- **`JsonWebTokenValidator.Create(profile)`** returns an ES256 validator whose `TryValidate`
  method verifies the signature and validates claims in one call.
  `JsonWebTokenValidationProfile` supplies the issuer-to-key-set resolver,
  the lifetime ceiling, the clock skew (default five minutes), and the subject rule (an exact
  expected `sub`, a non-empty `sub`, or none when the caller applies a scope-dependent rule).

```mermaid
flowchart TD
    Parse["Parse compact JWS"] --> Issuer["Resolve iss through the profile"]
    Issuer --> Key["Select key by kid"]
    Key --> Signature["Verify ES256 signature"]
    Signature --> Document["Document rules: alg, required claims, exp and nbf with skew"]
    Document --> Profile["Profile rules: subject, jti, iat skew, lifetime ceiling"]
    Profile --> Caller["Caller: audience and scope decisions"]
```

The diagram shows the order: parse, issuer resolution, `kid` selection, signature, document rules,
and profile rules all yield a single `false`, so a caller cannot probe which rule failed. Every
profile requires `iss`, `sub`, `aud`, `exp`, `nbf`, `iat`, and `jti`, a non-blank `jti`, `iat` no
later than now plus the skew, `exp` after both `iat` and `nbf`, and `exp - iat` within the ceiling.
Audience is deliberately **not** part of the profile: a caller distinguishes an unauthenticated token
(401) from an authentic token for another audience (403), so it calls
`token.HasAudience(audience)` from IdentityModel.Token after validation. This extension requires
a nonblank audience. The validator creates the ECDSA key per call and disposes it before
returning, so neither `JsonWebKey` nor the validator holds disposable state. An unusable trusted
key causes validation to return `false`.

The stateless `Es256JsonWebTokenValidation` helper in this project's `shared/` folder holds these
rules in one source location (#1412). The public validator compiles that helper with its existing
per-call key ownership. Web.Hosting also compiles it and supplies an
`IJsonWebTokenSignatureVerifier` over a middleware-owned ECDSA handle while an explicit lifetime
owner is present. The helper still resolves the issuer, selects the trusted `kid`, enforces ES256,
and applies the same document and profile rules before accepting a token. Its caller must bind a
borrowed verifier to the selected trusted key and coordinate verification with disposal. The helper
has no mutable static state, no handle ownership, and no public API.

No Cohesion-specific claim names or lifetime ceilings are defined here: a caller that needs them
owns them and passes them into its profile.

## The JWT / OpenID Connect validation split

The JWT package cannot reference the OpenID Connect protocol branch (branch independence,
enforced by architecture tests), and the two are complementary:

| Concern | Owner |
|---|---|
| JOSE `alg` presence / `none` / allowed-set; `b64`; `crit` | JWT package |
| `at_hash`/`c_hash` presence-plus-value (keyless hash) | JWT package |
| Required-claim presence (a caller-supplied set) | JWT package |
| Issuer / audience / temporal (neutral) | Token base (composed by both) |
| Compact ES256 writing and HMAC, RSA, and ECDSA signature verification | JWT package |
| Public JWK parsing, RFC 7638 thumbprints, ES256 verify-and-validate profiles | JWT package |
| Key generation, persistence, trust stores, revocation, JWKS retrieval | Calling service / future key-management packages |
| `nonce` match, `azp`-equals-client, `max_age`, additional-audience trust | OpenID Connect branch |

When one physical JWT is also materialized as an `OpenIdConnectIdToken`, issuer/audience/temporal
checks run in both validators by design — document substrate versus protocol profile.

## Fidelity and fail-closed parsing

- Duplicate JSON members are rejected (RFC 8725 §2.3), never last-wins-resolved.
- NumericDate values stay wire-shaped in `Claims`; bounded typed projections degrade an
  out-of-range value to null rather than throwing.
- `aud` accepts one string or an array of strings and folds both into the audience list and
  canonical claims.
- Numbers map integral→`Integer`, otherwise→`Double`; objects/arrays are recursive and bounded by
  `IdentityClaimValue.MaxDepth`.
- Typed header and claim accessors project from their authoritative materialized records.

## Compatibility matrix

| Capability | Status |
|---|---|
| Compact JWS parsing (header/payload/signature) | Implemented |
| Compact ES256 writing (`alg`/`kid`, descriptor claims) | Implemented |
| HMAC (`HS*`), RSA (`RS*`/`PS*`), and ECDSA (`ES*`) signature verification | Implemented |
| Public JWK parsing and RFC 7638 thumbprints (EC, RSA) | Implemented |
| ES256 verify-and-validate with issuer-resolved key sets | Implemented |
| JWKS documents and retrieval | Out of scope |
| JOSE header params and registered/OIDC claims | Implemented |
| Algorithm / required-claim / `at_hash` / `c_hash` validation | Implemented |
| Duplicate-member / malformed / over-deep rejection | Implemented |
| HMAC writing | Out of scope |
| Unencoded payload (`b64:false`, RFC 7797) | Rejected (unsupported) |
| JWE (encrypted tokens, RFC 7516) | Deferred |
| OIDC protocol rules (nonce/azp/`max_age`) | OpenID Connect branch |

## AOT posture

`<IsAotCompatible>true</IsAotCompatible>`. Parsing and writing use reflection-free
`JsonDocument`/`Utf8JsonWriter`; hashing and signatures use BCL one-shot
`HashData`/`SignData`/`VerifyData`; base64url uses `System.Buffers.Text.Base64Url`. There are no
package references, reflection, runtime code generation, or serializer metadata graphs.

## Non-goals

Key generation/storage/rotation, JWKS documents and retrieval, trust-grant policy, HMAC writing,
JWE, SAML cryptography, and OpenID Connect protocol-flow validation are out of scope. The ES256
validator is deliberately single-algorithm: it exists to verify Cohesion application-key
credentials, and a general multi-algorithm validator would reopen algorithm-confusion questions
this package does not need to answer.
