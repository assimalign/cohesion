using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Assimalign.Cohesion.IdentityHub.Internal;

/// <summary>
/// Stores app registrations in the <c>apps</c> record set: the text of the registration's
/// identifier is the record's key, each audience it exposes is a unique <c>audience</c> index
/// entry, and the rest is a JSON payload laid out by <see cref="IdentityAppPayload"/>.
/// </summary>
/// <remarks>
/// <para>
/// The unique index is what makes "no two registrations expose one audience" hold when two
/// writers race: the store refuses the second write.
/// </para>
/// <para>
/// A record is decoded by rebuilding a descriptor and creating the registration from it, so a
/// stored registration passes every check a new one does. A secret is stored as its verifier,
/// never in the clear.
/// </para>
/// <para>
/// An identifier is written in one spelling, the 36-character lowercase form with hyphens, and
/// read back only in that spelling. Record keys compare ordinally, so a second spelling of one
/// GUID would be a second record with the same identifier.
/// </para>
/// </remarks>
internal sealed class IdentityAppCodec : IIdentityHubRecordCodec<IdentityApp>
{
    private const int layout = 1;

    private const string authorizationCode = "authorization_code";
    private const string clientCredentials = "client_credentials";
    private const string deviceCode = "urn:ietf:params:oauth:grant-type:device_code";
    private const string refreshToken = "refresh_token";

    private const string web = "web";
    private const string singlePage = "spa";
    private const string native = "native";

    private const string secret = "secret";
    private const string certificate = "certificate";
    private const string federated = "federated";

    private const string delegated = "delegated";
    private const string application = "application";
    private const string user = "user";

    private const string idFormat = "D";

    // The payload is never placed in markup, so only what JSON itself requires is escaped. That
    // keeps a registration at its limits well inside the store's payload limit.
    private static readonly JsonWriterOptions _writerOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private IdentityAppCodec()
    {
    }

    public static IdentityAppCodec Instance { get; } = new();

    public static IdentityHubRecordIndexName AudienceIndex { get; } = new("audience");

    public IdentityHubRecordSetName Set { get; } = new("apps");

    /// <summary>
    /// Returns the key a registration is stored under: the text of its identifier.
    /// </summary>
    public static IdentityHubRecordKey KeyOf(IdentityAppId id)
    {
        return new IdentityHubRecordKey(WriteId(id));
    }

    public IdentityHubRecord Encode(IdentityApp value)
    {
        ArgumentNullException.ThrowIfNull(value);

        var payload = new IdentityAppPayload
        {
            Layout = layout,
            DisplayName = value.DisplayName,
            Description = value.Description,
            Grants = WriteGrants(value.Grants),
            AccessTokenLifetime = value.AccessTokenLifetime,
            Redirects = WriteRedirects(value.Redirects),
            Credentials = WriteCredentials(value.Credentials),
            Audiences = WriteAudiences(value.Audiences),
            Scopes = WriteScopes(value.Scopes),
            Roles = WriteRoles(value.Roles),
            Permissions = WritePermissions(value.Permissions),
        };

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, _writerOptions))
        {
            JsonSerializer.Serialize(writer, payload, IdentityAppPayloadContext.Default.IdentityAppPayload);
        }

        var indexes = new IdentityHubRecordIndex[value.Audiences.Count];
        for (int index = 0; index < indexes.Length; index++)
        {
            indexes[index] = new IdentityHubRecordIndex(
                AudienceIndex,
                new IdentityHubRecordKey(value.Audiences[index].Value),
                isUnique: true);
        }

        return new IdentityHubRecord(
            KeyOf(value.Id),
            buffer.WrittenMemory,
            expiresAt: null,
            indexes);
    }

    public IdentityApp Decode(IdentityHubRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        IdentityAppPayload payload =
            JsonSerializer.Deserialize(record.Payload.Span, IdentityAppPayloadContext.Default.IdentityAppPayload)
            ?? throw new FormatException(ErrorMessages.AppPayloadInvalid);

        if (payload.Layout is not layout)
        {
            throw new FormatException(
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.AppLayoutUnknown, payload.Layout));
        }

        var descriptor = new IdentityAppDescriptor
        {
            Id = ReadId(record.Key.Value),
            DisplayName = Require(payload.DisplayName),
            Description = payload.Description,
            Grants = ReadGrants(payload.Grants),
            AccessTokenLifetime = payload.AccessTokenLifetime,
        };

        if (payload.Redirects is not null)
        {
            foreach (IdentityAppPayload.Redirect? redirect in payload.Redirects)
            {
                IdentityAppPayload.Redirect stored = Require(redirect);
                descriptor.Redirects.Add(new IdentityAppRedirect(Require(stored.Uri), ReadPlatform(stored.Platform)));
            }
        }

        if (payload.Credentials is not null)
        {
            foreach (IdentityAppPayload.Credential? credential in payload.Credentials)
            {
                descriptor.Credentials.Add(ReadCredential(Require(credential)));
            }
        }

        if (payload.Audiences is not null)
        {
            foreach (string? audience in payload.Audiences)
            {
                descriptor.Audiences.Add(new IdentityAppAudience(Require(audience)));
            }
        }

        if (payload.Scopes is not null)
        {
            foreach (IdentityAppPayload.Scope? scope in payload.Scopes)
            {
                IdentityAppPayload.Scope stored = Require(scope);
                descriptor.Scopes.Add(IdentityAppScope.Create(
                    new IdentityAppPermissionName(Require(stored.Name)),
                    Require(stored.DisplayName),
                    stored.Description));
            }
        }

        if (payload.Roles is not null)
        {
            foreach (IdentityAppPayload.Role? role in payload.Roles)
            {
                IdentityAppPayload.Role stored = Require(role);
                descriptor.Roles.Add(IdentityAppRole.Create(
                    new IdentityAppPermissionName(Require(stored.Name)),
                    ReadMembers(stored.Members),
                    Require(stored.DisplayName),
                    stored.Description));
            }
        }

        if (payload.Permissions is not null)
        {
            foreach (IdentityAppPayload.Permission? permission in payload.Permissions)
            {
                IdentityAppPayload.Permission stored = Require(permission);
                descriptor.Permissions.Add(new IdentityAppPermission(
                    ReadId(stored.Resource),
                    new IdentityAppPermissionName(Require(stored.Name)),
                    ReadPermissionKind(stored.Kind)));
            }
        }

        return IdentityApp.Create(descriptor);
    }

    private static List<string>? WriteGrants(IdentityAppGrants grants)
    {
        if (grants is IdentityAppGrants.None)
        {
            return null;
        }

        var names = new List<string>(4);
        if ((grants & IdentityAppGrants.AuthorizationCode) is not IdentityAppGrants.None)
        {
            names.Add(authorizationCode);
        }

        if ((grants & IdentityAppGrants.ClientCredentials) is not IdentityAppGrants.None)
        {
            names.Add(clientCredentials);
        }

        if ((grants & IdentityAppGrants.DeviceCode) is not IdentityAppGrants.None)
        {
            names.Add(deviceCode);
        }

        if ((grants & IdentityAppGrants.RefreshToken) is not IdentityAppGrants.None)
        {
            names.Add(refreshToken);
        }

        return names;
    }

    private static IdentityAppGrants ReadGrants(List<string>? names)
    {
        var grants = IdentityAppGrants.None;
        if (names is null)
        {
            return grants;
        }

        foreach (string? name in names)
        {
            grants |= name switch
            {
                authorizationCode => IdentityAppGrants.AuthorizationCode,
                clientCredentials => IdentityAppGrants.ClientCredentials,
                deviceCode => IdentityAppGrants.DeviceCode,
                refreshToken => IdentityAppGrants.RefreshToken,
                _ => throw new FormatException(ErrorMessages.AppPayloadInvalid),
            };
        }

        return grants;
    }

    private static List<IdentityAppPayload.Redirect>? WriteRedirects(IReadOnlyList<IdentityAppRedirect> redirects)
    {
        if (redirects.Count is 0)
        {
            return null;
        }

        var stored = new List<IdentityAppPayload.Redirect>(redirects.Count);
        for (int index = 0; index < redirects.Count; index++)
        {
            IdentityAppRedirect redirect = redirects[index];
            stored.Add(new IdentityAppPayload.Redirect
            {
                Uri = redirect.Uri,
                Platform = redirect.Platform switch
                {
                    IdentityAppPlatform.Web => web,
                    IdentityAppPlatform.SinglePage => singlePage,
                    IdentityAppPlatform.Native => native,
                    _ => throw new UnreachableException(),
                },
            });
        }

        return stored;
    }

    private static IdentityAppPlatform ReadPlatform(string? name)
    {
        return name switch
        {
            web => IdentityAppPlatform.Web,
            singlePage => IdentityAppPlatform.SinglePage,
            native => IdentityAppPlatform.Native,
            _ => throw new FormatException(ErrorMessages.AppPayloadInvalid),
        };
    }

    private static List<IdentityAppPayload.Credential>? WriteCredentials(IReadOnlyList<IdentityAppCredential> credentials)
    {
        if (credentials.Count is 0)
        {
            return null;
        }

        var stored = new List<IdentityAppPayload.Credential>(credentials.Count);
        for (int index = 0; index < credentials.Count; index++)
        {
            IdentityAppCredential credential = credentials[index];
            var entry = new IdentityAppPayload.Credential
            {
                Id = credential.Id.Value,
                DisplayName = credential.DisplayName,
                NotBefore = credential.NotBefore,
                ExpiresAt = credential.ExpiresAt,
            };

            switch (credential)
            {
                case IdentityAppSecretCredential known:
                    entry.Kind = secret;
                    entry.Salt = known.Salt.ToArray();
                    entry.Verifier = known.Verifier.ToArray();
                    entry.Iterations = known.Iterations;
                    break;

                case IdentityAppCertificateCredential known:
                    entry.Kind = certificate;
                    entry.Certificate = known.Certificate.ToArray();
                    break;

                case IdentityAppFederatedCredential known:
                    entry.Kind = federated;
                    entry.Issuer = known.Issuer;
                    entry.Subject = known.Subject;
                    entry.Audiences = WriteAudiences(known.Audiences);
                    break;

                default:
                    // The credential family is closed: its base constructor is private protected.
                    throw new UnreachableException();
            }

            stored.Add(entry);
        }

        return stored;
    }

    private static IdentityAppCredential ReadCredential(IdentityAppPayload.Credential stored)
    {
        var id = new IdentityAppCredentialId(Require(stored.Id));
        switch (stored.Kind)
        {
            case secret:
                if (stored.Certificate is not null || stored.Issuer is not null ||
                    stored.Subject is not null || stored.Audiences is not null)
                {
                    break;
                }

                return IdentityAppSecretCredential.Restore(
                    id,
                    stored.DisplayName,
                    stored.NotBefore,
                    stored.ExpiresAt,
                    stored.Salt,
                    stored.Verifier,
                    stored.Iterations ?? 0);

            case certificate:
                if (stored.Salt is not null || stored.Verifier is not null || stored.Iterations is not null ||
                    stored.Issuer is not null || stored.Subject is not null || stored.Audiences is not null)
                {
                    break;
                }

                return IdentityAppCertificateCredential.Restore(
                    id,
                    stored.DisplayName,
                    stored.NotBefore,
                    stored.ExpiresAt,
                    stored.Certificate);

            case federated:
                if (stored.Salt is not null || stored.Verifier is not null || stored.Iterations is not null ||
                    stored.Certificate is not null)
                {
                    break;
                }

                var audiences = new List<IdentityAppAudience>();
                foreach (string? audience in Require(stored.Audiences))
                {
                    audiences.Add(new IdentityAppAudience(Require(audience)));
                }

                return IdentityAppFederatedCredential.Create(
                    id,
                    Require(stored.Issuer),
                    Require(stored.Subject),
                    audiences,
                    stored.DisplayName,
                    stored.NotBefore,
                    stored.ExpiresAt);
        }

        throw new FormatException(ErrorMessages.AppPayloadInvalid);
    }

    private static List<string>? WriteAudiences(IReadOnlyList<IdentityAppAudience> audiences)
    {
        if (audiences.Count is 0)
        {
            return null;
        }

        var stored = new List<string>(audiences.Count);
        for (int index = 0; index < audiences.Count; index++)
        {
            stored.Add(audiences[index].Value);
        }

        return stored;
    }

    private static List<IdentityAppPayload.Scope>? WriteScopes(IReadOnlyList<IdentityAppScope> scopes)
    {
        if (scopes.Count is 0)
        {
            return null;
        }

        var stored = new List<IdentityAppPayload.Scope>(scopes.Count);
        for (int index = 0; index < scopes.Count; index++)
        {
            IdentityAppScope scope = scopes[index];
            stored.Add(new IdentityAppPayload.Scope
            {
                Name = scope.Name.Value,
                DisplayName = scope.DisplayName,
                Description = scope.Description,
            });
        }

        return stored;
    }

    private static List<IdentityAppPayload.Role>? WriteRoles(IReadOnlyList<IdentityAppRole> roles)
    {
        if (roles.Count is 0)
        {
            return null;
        }

        var stored = new List<IdentityAppPayload.Role>(roles.Count);
        for (int index = 0; index < roles.Count; index++)
        {
            IdentityAppRole role = roles[index];
            var members = new List<string>(2);
            if ((role.Members & IdentityAppRoleMembers.Users) is not IdentityAppRoleMembers.None)
            {
                members.Add(user);
            }

            if ((role.Members & IdentityAppRoleMembers.Applications) is not IdentityAppRoleMembers.None)
            {
                members.Add(application);
            }

            stored.Add(new IdentityAppPayload.Role
            {
                Name = role.Name.Value,
                Members = members,
                DisplayName = role.DisplayName,
                Description = role.Description,
            });
        }

        return stored;
    }

    private static IdentityAppRoleMembers ReadMembers(List<string>? names)
    {
        var members = IdentityAppRoleMembers.None;
        foreach (string? name in Require(names))
        {
            members |= name switch
            {
                user => IdentityAppRoleMembers.Users,
                application => IdentityAppRoleMembers.Applications,
                _ => throw new FormatException(ErrorMessages.AppPayloadInvalid),
            };
        }

        return members;
    }

    private static List<IdentityAppPayload.Permission>? WritePermissions(IReadOnlyList<IdentityAppPermission> permissions)
    {
        if (permissions.Count is 0)
        {
            return null;
        }

        var stored = new List<IdentityAppPayload.Permission>(permissions.Count);
        for (int index = 0; index < permissions.Count; index++)
        {
            IdentityAppPermission permission = permissions[index];
            stored.Add(new IdentityAppPayload.Permission
            {
                Resource = WriteId(permission.Resource),
                Name = permission.Name.Value,
                Kind = permission.Kind switch
                {
                    IdentityAppPermissionKind.Delegated => delegated,
                    IdentityAppPermissionKind.Application => application,
                    _ => throw new UnreachableException(),
                },
            });
        }

        return stored;
    }

    private static IdentityAppPermissionKind ReadPermissionKind(string? name)
    {
        return name switch
        {
            delegated => IdentityAppPermissionKind.Delegated,
            application => IdentityAppPermissionKind.Application,
            _ => throw new FormatException(ErrorMessages.AppPayloadInvalid),
        };
    }

    private static string WriteId(IdentityAppId id)
    {
        return id.Value.ToString(idFormat, CultureInfo.InvariantCulture);
    }

    private static IdentityAppId ReadId(string? text)
    {
        if (!Guid.TryParseExact(text, idFormat, out Guid value) ||
            value == Guid.Empty ||
            !string.Equals(value.ToString(idFormat, CultureInfo.InvariantCulture), text, StringComparison.Ordinal))
        {
            throw new FormatException(ErrorMessages.AppPayloadInvalid);
        }

        return new IdentityAppId(value);
    }

    private static T Require<T>(T? value)
        where T : class
    {
        return value ?? throw new FormatException(ErrorMessages.AppPayloadInvalid);
    }
}
