using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Http;
using Assimalign.Cohesion.IdentityModel.Token.JsonWebToken;

namespace Assimalign.Cohesion.Web.Authentication.Bearer;

/// <summary>
/// Configures the issuers, audiences, signing keys, algorithms, clock skew, and claim mapping
/// for a JWT bearer authentication scheme.
/// </summary>
/// <remarks>
/// The handler uses IdentityModel for signature verification and document validation.
/// The scheme applies its issuer and audience policies before mapping validated claims
/// to a <see cref="System.Security.Claims.ClaimsPrincipal"/>.
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("JwtBearerOptions")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
public sealed class JwtBearerOptions
{
    private HttpFieldValue? _realm;

    /// <summary>
    /// Gets or sets the scheme's human-readable display name.
    /// </summary>
    public string? DisplayName { get; set; }

    /// <summary>
    /// Gets the issuers the token's <c>iss</c> must match (any-of).
    /// </summary>
    /// <remarks>
    /// At least one issuer is required while <see cref="ValidateIssuer"/> is <see langword="true"/>
    /// (the default): registering or creating the scheme fails otherwise, rather than silently
    /// accepting a token from any issuer that holds a trusted key.
    /// </remarks>
    public IList<string> ValidIssuers { get; } = new List<string>();

    /// <summary>
    /// Gets or sets whether the token's <c>iss</c> must match one of <see cref="ValidIssuers"/>.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    /// <remarks>
    /// Set it to <see langword="false"/> only when a trusted key identifies the issuer on its own
    /// (a key shared with exactly one issuer); the opt-out is deliberate and visible here.
    /// </remarks>
    public bool ValidateIssuer { get; set; } = true;

    /// <summary>
    /// Gets the audiences the token's <c>aud</c> must include (any-of).
    /// </summary>
    /// <remarks>
    /// At least one audience is required while <see cref="ValidateAudience"/> is
    /// <see langword="true"/> (the default): registering or creating the scheme fails otherwise,
    /// rather than silently accepting a token minted for another service (RFC 8725 §3.9).
    /// </remarks>
    public IList<string> ValidAudiences { get; } = new List<string>();

    /// <summary>
    /// Gets or sets whether the token's <c>aud</c> must include one of <see cref="ValidAudiences"/>.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool ValidateAudience { get; set; } = true;

    /// <summary>
    /// Gets the algorithms the token's <c>alg</c> must be among.
    /// </summary>
    /// <remarks>
    /// When empty, the accepted algorithms are exactly those the configured
    /// <see cref="SigningKeys"/> accept: every verifier is bound to its key type, so an HMAC key
    /// accepts only <c>HS256</c>/<c>HS384</c>/<c>HS512</c> and an RSA or ECDSA key only its
    /// asymmetric family, which is the algorithm-confusion defense of RFC 8725 §3.1. The unsecured
    /// <c>none</c> algorithm is always rejected. Add entries to narrow the set further.
    /// </remarks>
    public IList<string> AllowedAlgorithms { get; } = new List<string>();

    /// <summary>
    /// Gets the signature verifiers for the scheme. At least one is required unless
    /// <see cref="RequireSignedTokens"/> is <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// The handler tries verifiers in order until one accepts the token's algorithm, key
    /// identifier, and signature. Use <see cref="HmacJsonWebTokenSignatureVerifier"/>,
    /// <see cref="RsaJsonWebTokenSignatureVerifier"/>, <see cref="EcdsaJsonWebTokenSignatureVerifier"/>,
    /// or a custom <see cref="IJsonWebTokenSignatureVerifier"/>.
    /// </remarks>
    public IList<IJsonWebTokenSignatureVerifier> SigningKeys { get; } = new List<IJsonWebTokenSignatureVerifier>();

    /// <summary>
    /// Gets or sets the permitted clock skew for the temporal (<c>exp</c>/<c>nbf</c>) checks.
    /// Defaults to five minutes.
    /// </summary>
    public TimeSpan ClockSkew { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Gets or sets whether a signature must be present and valid. Defaults to
    /// <see langword="true"/>; leave it so in production.
    /// </summary>
    public bool RequireSignedTokens { get; set; } = true;

    /// <summary>
    /// Gets or sets the claim type mapped to <see cref="System.Security.Claims.ClaimsIdentity.Name"/>.
    /// Defaults to <c>name</c>; set to <c>sub</c> for tokens that carry no display name.
    /// </summary>
    public string NameClaimType { get; set; } = "name";

    /// <summary>
    /// Gets or sets the claim type used for role checks
    /// (<see cref="System.Security.Claims.ClaimsPrincipal.IsInRole(string)"/>). Defaults to
    /// <c>roles</c> (RFC 9068).
    /// </summary>
    public string RoleClaimType { get; set; } = "roles";

    /// <summary>
    /// Gets or sets the realm advertised in the <c>WWW-Authenticate: Bearer</c> challenge, or
    /// <see langword="null"/> to omit the realm parameter.
    /// </summary>
    /// <remarks>
    /// Field-value conversion rejects RFC CTLs other than HTAB and boundary SP/HTAB. The
    /// setter additionally rejects HTAB and C1 controls because a realm must contain no control characters.
    /// Quotes and backslashes are escaped when the challenge is written. An absent or empty
    /// realm omits the parameter.
    /// </remarks>
    /// <exception cref="ArgumentException">The realm contains a control character.</exception>
    public HttpFieldValue? Realm
    {
        get => _realm;
        set
        {
            if (value is { } realm
                && (realm.Value.AsSpan().Contains('\t')
                    || realm.Value.AsSpan().ContainsAnyInRange('\u0080', '\u009f')))
            {
                throw new ArgumentException(ErrorMessages.BearerRealmInvalid, nameof(value));
            }

            _realm = value;
        }
    }

    /// <summary>
    /// Gets or sets the issuer stamped on mapped claims when a source claim carries none. Defaults
    /// to <see langword="null"/>, in which case the token's <c>iss</c> is used.
    /// </summary>
    public string? ClaimsIssuer { get; set; }

    /// <summary>
    /// Gets or sets the time source used for the temporal checks. Defaults to
    /// <see cref="TimeProvider.System"/>.
    /// </summary>
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    private sealed class DebugView
    {
        private readonly JwtBearerOptions _target;

        public DebugView(JwtBearerOptions value)
        {
            _target = value;
        }

        public string? DisplayName => _target.DisplayName;
        public IList<string> ValidIssuers => _target.ValidIssuers;
        public bool ValidateIssuer => _target.ValidateIssuer;
        public IList<string> ValidAudiences => _target.ValidAudiences;
        public bool ValidateAudience => _target.ValidateAudience;
        public IList<string> AllowedAlgorithms => _target.AllowedAlgorithms;
        public IList<IJsonWebTokenSignatureVerifier> SigningKeys => _target.SigningKeys;
        public TimeSpan ClockSkew => _target.ClockSkew;
        public bool RequireSignedTokens => _target.RequireSignedTokens;
        public string NameClaimType => _target.NameClaimType;
        public string RoleClaimType => _target.RoleClaimType;
        public HttpFieldValue? Realm => _target.Realm;
        public string? ClaimsIssuer => _target.ClaimsIssuer;
        public TimeProvider TimeProvider => _target.TimeProvider;
    }
}
