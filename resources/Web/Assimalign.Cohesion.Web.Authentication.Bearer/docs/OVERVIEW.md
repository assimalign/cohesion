# Bearer authentication

`Assimalign.Cohesion.Web.Authentication.Bearer` validates JWT credentials through
IdentityModel and implements the Web.Authentication scheme contract. Configure
issuers, audiences, and signing keys through `auth.AddJwtBearer(options => ...)`.
The [project README](../README.md) shows registration.

`JwtBearerOptions.SigningKeys` accepts `IJsonWebTokenSignatureVerifier` instances from
`Assimalign.Cohesion.IdentityModel.Token.JsonWebToken`. Add an HMAC, RSA, ECDSA, or
custom verifier for each trusted key. The handler checks the token's algorithm and
key identifier before trying a verifier, then validates the document and applies
the scheme's issuer and audience rules.

`JwtBearerOptions.Realm` is an optional `HttpFieldValue`. String assignments are
checked immediately: every control character and leading/trailing SP or HTAB is
refused. A null string or empty value omits the realm parameter. Interior spaces
remain valid, and quotes and backslashes are escaped when emitted:

```csharp
options.Realm = "Example API";
string? configuredRealm = options.Realm?.Value;
```

See [DESIGN.md](DESIGN.md) for key selection, validation order, and challenge rules.
