# Assimalign.Cohesion.IdentityHub.Models — Design

## Directory model

The mutable tenant, user, group, application and role DTOs use generated ULID identifiers. Users
and service principals expose `IIdentitySubject`, while application credential records
expose `IdentityCredential`.

## Identifier formatting (#1472)

`Username.ToString()` and `Domain.ToString()` return the stored text or an empty string for
`default`.

## Canonical identity ownership

IdentityModel owns subjects, identifiers, claims, credentials, authentication sessions and
results. Its token and protocol branches own JWT, JOSE/JWK, OIDC, and SAML contracts. This
project does not mirror those types. IdentityHub persistence and workflow code composes the
canonical immutable objects alongside its service-specific tenant identifiers.

## Dependencies and AOT posture

Core remains required by the generated ULID-backed legacy identifiers. IdentityModel supplies
the canonical identity contracts. Both are AOT-compatible; this project adds no reflection,
runtime discovery, or reflection-based serialization.

## Non-goals

- Defining token, claim, authentication-session, validation, or JWK models.
- Implementing IdentityHub storage or protocol behavior.
