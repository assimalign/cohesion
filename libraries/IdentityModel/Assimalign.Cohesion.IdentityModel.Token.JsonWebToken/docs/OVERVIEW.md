# Assimalign.Cohesion.IdentityModel.Token.JsonWebToken

## Summary

The concrete JSON Web Token (JOSE/JWT) document layer of the Cohesion IdentityModel family. It
takes the neutral token base (`…Token`) to OIDC-grade JWT document fidelity:

- **`JoseHeader`** — a typed JOSE header (RFC 7515 §4.1: `alg`, `typ`, `cty`, `kid`, `crit`,
  `b64`, …) projecting a single authoritative `IdentityClaimValue` `Parameters` record.
- **`JsonWebToken`** — the token materialized onto the canonical model, with computed accessors
  for the registered and OpenID Connect ID-token claims (`nonce`, `azp`, `auth_time`,
  `at_hash`, `c_hash`, `sid`, `acr`, `amr`) read from the authoritative `Claims`.
- **Parsing** — `JsonWebToken.Parse` / `TryParse`: reflection-free compact-serialization
  parsing (base64url + `System.Text.Json` readers) that rejects the RFC 8725 §2.3
  duplicate-member ambiguity, bounds NumericDate conversion, and folds string-or-array `aud`.
- **Writing** — `JsonWebTokenWriter.Create(privateKey, keyId)` creates an ES256 writer that
  borrows the caller's NIST P-256 key. `Write` turns a `JsonWebTokenDescriptor` into a compact
  JWS with `alg` and `kid` headers, registered claims, and an IEEE P1363 signature from
  `ECDsa.SignData`.
- **Signature verification** — `IJsonWebTokenSignatureVerifier` selects a key by `alg` and
  optional `kid` and verifies the decoded signature over the original compact signing input.
  `HmacJsonWebTokenSignatureVerifier.Create` copies a shared secret for `HS*`.
  `RsaJsonWebTokenSignatureVerifier.Create` and `EcdsaJsonWebTokenSignatureVerifier.Create`
  borrow caller-owned keys for `RS*`/`PS*` and `ES*`, respectively.
- **Public keys** — `JsonWebKey` (`TryParse` from UTF-8 JSON, RFC 7638 `ComputeThumbprint`,
  `CreateECDsa`, the lenient `TryValidateEcdsaVerificationKey` rule, and the strict
  `TryValidateEs256SigningKey` profile) and `JsonWebKeySet`
  (`Keys`, `Find(kid)`).
- **Verify-and-validate** — `JsonWebTokenValidator.Create(profile)` creates an ES256 validator
  from a `JsonWebTokenValidationProfile`. `TryValidate` resolves the issuer's key set, selects
  the key by `kid`, verifies the signature, and applies the required-claim, temporal, lifetime,
  and subject rules. Callers use `token.HasAudience(...)` in IdentityModel.Token to distinguish
  authentication failures (401) from audience mismatches (403).
- **Validation** — `JsonWebToken.Validate(JsonWebTokenValidationOptions)`: algorithm presence /
  `none` rejection (RFC 8725) / allowed-set membership, required-claim presence, `b64`/`crit`
  constraints, and the **keyless** `at_hash`/`c_hash` value comparison (OIDC Core §3.1.3.6 /
  §3.3.2.11), composing the neutral issuer/audience/temporal base rules.
- **Constants** — `JoseAlgorithms`, `JoseHeaderParameterNames`, `JsonWebTokenClaimTypes`,
  `JsonWebTokenValidationCodes`.

The writer, validator and verifiers are public sealed types with private constructors.
Each `Create` method returns the concrete type. Consumers can depend on the corresponding interfaces.

## Status

Document parsing and validation were delivered by feature `[L01.01.12.07]` (#608). Compact
ES256 writing and reusable asymmetric signature verification were delivered by design item 25b,
`[L01.01.12.16]` (#970), before the bootstrap-credential feature. HMAC verification moved here from
Web.Authentication.Bearer on 2026-12-16, and Bearer now uses this package's verifier contract.

## Dependencies

- `Assimalign.Cohesion.IdentityModel.Token` (and transitively the root canonical model). BCL
  otherwise (`System.Text.Json`, `System.Security.Cryptography`, `System.Buffers.Text` — all
  in-box for `net11.0`, reflection-free, AOT-safe). No `Microsoft.Extensions.*`. It does **not**
  reference the OpenID Connect protocol branch.

## Scope

The package covers compact JWT/JWS documents, ES256 writing, signature verification, public JWK
parsing, and document validation. `JsonWebToken.Validate` checks document and hash rules only.
Before trusting claims, callers verify the decoded `Parts.Signature` over `SigningInput` separately
or use the ES256 `IJsonWebTokenValidator`, which performs both checks against caller-resolved
issuer keys. The package does not persist keys or trust grants, enforce OpenID Connect protocol
rules (nonce/azp/`max_age`), or handle JWE. See the family
[DESIGN.md](../../Assimalign.Cohesion.IdentityModel/docs/DESIGN.md) — "Token normalization
decisions" — and this project's [DESIGN.md](DESIGN.md) for the boundary and compatibility
matrix.
