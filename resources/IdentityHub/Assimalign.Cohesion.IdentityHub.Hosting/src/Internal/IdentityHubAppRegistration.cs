using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Assimalign.Cohesion.IdentityHub.Hosting.Internal;

[global::System.Diagnostics.DebuggerDisplay("IdentityHubAppRegistration")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
internal sealed class IdentityHubAppRegistration
{
    private readonly byte[]? _secretHash;

    private IdentityHubAppRegistration(
        string appId,
        byte[]? secretHash,
        bool allowDeviceAuthorization,
        TimeSpan accessTokenLifetime,
        IReadOnlyList<string> audiences)
    {
        AppId = appId;
        _secretHash = secretHash;
        AllowDeviceAuthorization = allowDeviceAuthorization;
        AccessTokenLifetime = accessTokenLifetime;
        Audiences = audiences;
    }

    internal string AppId { get; }

    internal bool AllowsClientCredentials => _secretHash is not null;

    internal bool AllowDeviceAuthorization { get; }

    internal TimeSpan AccessTokenLifetime { get; }

    internal IReadOnlyList<string> Audiences { get; }

    internal bool VerifySecret(string secret)
    {
        if (_secretHash is null)
        {
            return false;
        }

        byte[] secretBytes = Encoding.UTF8.GetBytes(secret);
        byte[] candidate = SHA256.HashData(secretBytes);
        try
        {
            return CryptographicOperations.FixedTimeEquals(_secretHash, candidate);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secretBytes);
            CryptographicOperations.ZeroMemory(candidate);
        }
    }

    internal bool AllowsAudience(string audience)
    {
        for (int index = 0; index < Audiences.Count; index++)
        {
            if (string.Equals(Audiences[index], audience, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    internal static IdentityHubAppRegistration Create(
        string appId,
        IdentityHubAppOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.ClientSecret is { Length: 0 } ||
            (options.ClientSecret is not null && string.IsNullOrWhiteSpace(options.ClientSecret)))
        {
            throw new ArgumentException(ErrorMessages.ClientSecretInvalid, nameof(options));
        }

        if (options.AccessTokenLifetime <= TimeSpan.Zero ||
            options.AccessTokenLifetime > TimeSpan.FromHours(24))
        {
            throw new ArgumentOutOfRangeException(nameof(options), ErrorMessages.AccessTokenLifetimeInvalid);
        }

        var audiences = new List<string>(options.Audiences.Count);
        var unique = new HashSet<string>(StringComparer.Ordinal);
        for (int index = 0; index < options.Audiences.Count; index++)
        {
            string audience = options.Audiences[index];
            ArgumentException.ThrowIfNullOrWhiteSpace(audience, nameof(options));
            if (!unique.Add(audience))
            {
                throw new ArgumentException(
                    string.Format(CultureInfo.CurrentCulture, ErrorMessages.AppAudienceDuplicate, appId, audience),
                    nameof(options));
            }

            audiences.Add(audience);
        }

        byte[]? secretHash = null;
        if (options.ClientSecret is not null)
        {
            byte[] secretBytes = Encoding.UTF8.GetBytes(options.ClientSecret);
            try
            {
                secretHash = SHA256.HashData(secretBytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(secretBytes);
            }
        }

        return new IdentityHubAppRegistration(
            appId,
            secretHash,
            options.AllowDeviceAuthorization,
            options.AccessTokenLifetime,
            new ReadOnlyCollection<string>(audiences));
    }

    private sealed class DebugView
    {
        public DebugView(IdentityHubAppRegistration value)
        {
        }
    }
}
