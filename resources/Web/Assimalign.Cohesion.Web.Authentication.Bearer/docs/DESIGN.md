# Assimalign.Cohesion.Web.Authentication.Bearer &mdash; Design

## Design intent

The JWT bearer authentication scheme: read an `Authorization: Bearer`
credential, validate the token, and materialize a `ClaimsPrincipal`. It is
the `IAuthenticationHandler` implementation of the scheme model in
`Assimalign.Cohesion.Web.Authentication`, and it is stateless &mdash; every
request re-validates the caller-supplied token, so the handler is *not* an
`IAuthenticationSignInHandler` (there is no session to establish).

## Signature verification

On 2026-12-16 the owner reversed the decision in design item 25b (#970) to keep a
separate Bearer verifier contract. Web and headless callers now share
`IJsonWebTokenSignatureVerifier` from `Assimalign.Cohesion.IdentityModel.Token.JsonWebToken`.
IdentityModel owns the cryptography. Bearer selects trusted keys, applies scheme policy,
and maps the authenticated claims.

`AddJwtBearer` exposes `JwtBearerOptions.SigningKeys` as an ordered list of
`IJsonWebTokenSignatureVerifier` instances. The handler calls `CanVerify(alg, kid)` on
each verifier. For each match it calls `Verify(alg, signingInput, signature)` with the
original ASCII `header.payload` and the decoded signature, stopping at the first success.
The built-in verifiers match a configured `kid` ordinally. An unspecified key identifier
accepts any `kid`, including an absent one.

The handler and all three built-in verifiers depend on the same IdentityModel contract.

```mermaid
flowchart LR
    Handler["JwtBearerHandler"] --> Options["JwtBearerOptions.SigningKeys"]
    Options --> Contract["IJsonWebTokenSignatureVerifier"]
    Hmac["HmacJsonWebTokenSignatureVerifier"] --> Contract
    Rsa["RsaJsonWebTokenSignatureVerifier"] --> Contract
    Ecdsa["EcdsaJsonWebTokenSignatureVerifier"] --> Contract
```

`HmacJsonWebTokenSignatureVerifier.Create` copies the secret for `HS256/384/512`.
`RsaJsonWebTokenSignatureVerifier.Create` (`RS*` and `PS*`) and
`EcdsaJsonWebTokenSignatureVerifier.Create` (`ES*`) borrow public keys, so the
caller keeps those keys alive for the scheme's lifetime. Custom verifiers implement
the same interface.

**Algorithm-confusion defense is structural.** Because a verifier is bound
to concrete key material, its accepted algorithms are bounded by its key
type: an RSA verifier never claims to verify `HS256`. So the classic attack
&mdash; take an `RS256` token, flip `alg` to `HS256`, and sign with the RSA
*public* key as an HMAC secret &mdash; finds no willing verifier when the
scheme is configured with an RSA key. `AllowedAlgorithms` can narrow the
set further, and `none` is always rejected.

## Validation order

1. Parse the `Authorization` header; a missing or non-`Bearer` header is
   `NoResult` (not this scheme's credential), not a failure.
2. `JsonWebToken.TryParse` &mdash; malformed &rarr; `Fail`.
3. **Signature** &mdash; when `RequireSignedTokens` is enabled (the default),
   reject a missing compact form, `none`, an invalid base64url signature, or
   a signature that no eligible verifier accepts.
4. **Document rules** via `JsonWebToken.Validate` (temporal, algorithm, and
   header constraints), with an injectable `TimeProvider` and configurable
   `ClockSkew`. This check does not verify signatures.
5. **Issuer / audience** &mdash; validated here (not through the single-value
   document options) so multiple valid issuers/audiences are accepted
   any-of.
6. Map claims onto a `ClaimsPrincipal`.

With the default settings, the handler verifies the signature and lifetime before
applying issuer and audience policy.

## Fail-closed defaults (#1046)

Issuer and audience validation are **on by default** (`ValidateIssuer` and
`ValidateAudience` default to `true`). A scheme with validation on and an
empty `ValidIssuers` or `ValidAudiences` is a configuration error:

- `AddJwtBearer` validates the options when the scheme is registered, so the
  application fails at startup where the misconfiguration is written.
- `JwtBearerHandler.Create` runs the same check, for composition
  roots that build handlers themselves.
- The handler treats an empty list with validation on as matching nothing,
  which covers options mutated after registration.

Until 2026-09 an empty list meant "skip this check", so an application that
configured only signing keys accepted a token minted for any audience by any
issuer holding a trusted key (RFC 8725 §3.9). The opt-outs are explicit
properties rather than empty collections so the choice is visible in the
options. Turning issuer validation off is reasonable only when a key is shared
with exactly one issuer; turning audience validation off is rarely right for a
service that accepts tokens from a shared authority.

The algorithm set needs no separate default: with `AllowedAlgorithms` empty,
the accepted algorithms are exactly those the configured keys' verifiers
accept, and `none` is always rejected (see the algorithm-confusion paragraph
above).

## JWT &rarr; ClaimsPrincipal mapping

`JwtClaimsPrincipalMapper` is the single place IdentityModel's claim model
meets `System.Security.Claims`. It projects each `IIdentityClaim` to a
`Claim(type, value, valueType, issuer)`, expanding array-valued claims (a
`roles` array) into one claim per element so `ClaimsPrincipal.IsInRole` and
multi-value reads behave normally. The identity's authentication type is the
scheme name; `NameClaimType`/`RoleClaimType` are configurable (default
`name`/`roles`, RFC 9068). The projection is reflection-free.

## Challenges (RFC 6750)

`ChallengeAsync` emits `401` with `WWW-Authenticate: Bearer` &mdash; adding
`realm` when configured and, after a failed authenticate, `error="invalid_token"`
with a sanitized `error_description`. `ForbidAsync` emits `403` with
`Bearer error="insufficient_scope"`. A configured realm uses `HttpFieldValue?`:
conversion refuses RFC CTLs other than HTAB and boundary SP/HTAB, and its setter
also refuses HTAB and C1 controls (`U+0080-U+009F`). The C1 restriction belongs to
the realm boundary; generic field content permits those obs-text characters.
Thus every control fails at configuration, before either
challenge path runs. Quotes and backslashes are preserved through quoted-pair
escaping. An absent (including a null string) or empty realm omits the parameter.
Error descriptions keep their existing sanitization. The bearer scheme never
redirects, so it needs no endpoint-metadata check.

Compared with 10.0.0-preview.1, `JwtBearerOptions.Realm` changes from `string?`
to `HttpFieldValue?`, a source/binary change requiring consumers to rebuild;
string assignment remains supported and reads use `Realm?.Value`. Invalid
realms now throw `ArgumentException` at assignment instead of failing response
encoding on a 401/403. Quoted realms now retain their quote/backslash characters
instead of silently losing them. These are intentional preview behavior changes
under decision 15 (#1476).

Both paths append their challenge, preserving challenges already added by other schemes
(RFC 9110 §11.6.1, #1450). This is a behavior change from 10.0.0-preview.1, which
replaced earlier challenges: multi-scheme policies now advertise every alternative on
401 and preserve other challenges on 403. Authentication decisions and public APIs
are unchanged; this corrects challenge discovery, not an authentication bypass.

## AOT posture

`<IsAotCompatible>true</IsAotCompatible>` is inherited. IdentityModel handles JWT
parsing and signature verification without reflection. Bearer decodes the signature
with `System.Buffers.Text.Base64Url`.

## Non-goals

- **Token acquisition / OAuth2 / OIDC client flows.** This handler only
  *validates* a presented token; obtaining one (authorization code, client
  credentials, refresh) is a follow-up behind the IdentityModel protocol
  packages.
- **JWKS / metadata discovery.** The application supplies verifiers directly.
  Bearer does not fetch or cache a signer's JWKS.
- **Token encryption (JWE).** Only signed (JWS) compact tokens are handled.

## Diagnostics

The internal `JwtBearerEventSource` provider is named
`Assimalign.Cohesion.Web.Authentication.Bearer`. It references
`Web.Server` for the request-id contract used by request correlation; the authentication dispatcher owns no source.

| Id | Event | Level | Payload |
| --- | --- | --- | --- |
| 1 | TokenRejected | Verbose | scheme, reason, algorithm (32 characters), keyId (128 characters), validationCode, requestId |

Reasons are EmptyCredential, Malformed, NotCompactJws, UnsecuredAlgorithm,
SignatureEncoding, NoMatchingKey, SignatureInvalid, ValidationFailed, IssuerRejected
and AudienceRejected. NoMatchingKey means no configured verifier accepts the
algorithm/key id; SignatureInvalid means an eligible verifier rejected the signature.
The authentication result and challenge text retain their existing semantics.

The lazily published PollingCounter `rejected-tokens` counts once per request and
scheme, including when no listener is attached. The per-scheme handler/result cache
prevents Authorization re-authentication and a subsequent challenge from counting again.
Missing/non-Bearer credentials and successful authentication produce neither event nor count.

All allocating payload work and request-id reads occur inside the Verbose enable check.
The request id comes from `IWebRequestIdFeature`, never an ambient Activity. Tokens,
Authorization headers, claim values and validation diagnostic messages never enter payloads.
The scope table's issuer field is deliberately omitted: JWT issuer is a claim and conflicts
with #1403's explicit no-claim-value acceptance criterion. Attacker-selected algorithm and
key id are untrusted text, truncated only when the event is enabled.

This adds diagnostics without changing public APIs or authentication decisions relative
to 10.0.0-preview.1. The separate #1450 challenge behavior change is described above.

## Exception messages (#1467, #1471)

Resource names are short PascalCase noun phrases naming the failure, at most 40 characters.
The internal naming cleanup preserves message text, placeholders and resource order.

Exception text lives in `src/Properties/ErrorMessages.resx`. The shared build targets generate
an internal `ErrorMessages` accessor in this project's root namespace under the intermediate
output directory; no designer is checked in. Formatted messages use
`string.Format(CultureInfo.CurrentCulture, ErrorMessages.<Name>, ...)`. Resource extraction
preserves the existing exception text and input-disclosure rules, including any diagnostic
type-only exclusions. EventSource templates, log messages and response bodies retain their
existing ownership. This is a conventions change with no public API or behavior break against
10.0.0-preview.1.

The expected rejection or cancellation messages are cached in static readonly fields: `BearerCredentialHasNoToken`, `BearerTokenAudienceRejected`, `BearerTokenIssuerRejected`, `BearerTokenMalformed`, `BearerTokenNotCompactJws`, `BearerTokenSignatureEncodingInvalid`, `BearerTokenSignatureInvalid`, `BearerTokenUsesUnsecuredAlgorithm`, `BearerTokenValidationFailed`. Their ordinary lifecycle paths perform no resource lookup per exception.
