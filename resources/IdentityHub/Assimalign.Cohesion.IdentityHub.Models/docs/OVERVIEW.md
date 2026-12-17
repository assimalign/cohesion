# Assimalign.Cohesion.IdentityHub.Models — Overview

This project contains IdentityHub's tenant-directory persistence DTOs and identifier value
types. See [identifier formatting](DESIGN.md#identifier-formatting-1472) for the string
representations of `Username` and `Domain`.

Authenticated principals and application credentials now point to the canonical
`Assimalign.Cohesion.IdentityModel`
contracts rather than introducing IdentityHub-local claim, session, token, credential, or JWK
families.

`User.Identity` and `ServicePrincipal.Identity` carry canonical `IIdentitySubject` values.
`ApplicationCredential.Credential` carries the canonical immutable `IdentityCredential`.
