using System;
using System.Collections.Generic;
using System.Globalization;

namespace Assimalign.Cohesion.IdentityHub.Hosting.Internal;

/// <summary>
/// The declared audiences and apps, resolved once from their registrations and validated
/// against each other.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("IdentityHubRegistrations")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
internal sealed class IdentityHubRegistrations
{
    private IdentityHubRegistrations(
        HashSet<string> audiences,
        Dictionary<string, IdentityHubAppRegistration> apps)
    {
        Audiences = audiences;
        Apps = apps;
    }

    internal IReadOnlyCollection<string> Audiences { get; }

    internal IReadOnlyDictionary<string, IdentityHubAppRegistration> Apps { get; }

    /// <summary>
    /// Validates the registered audiences and apps.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// An audience or app is registered twice, or an app enables no grant, has no audiences,
    /// or allows an undeclared audience.
    /// </exception>
    internal static IdentityHubRegistrations Create(
        IEnumerable<IdentityHubAudience> audiences,
        IEnumerable<IdentityHubAppRegistration> apps)
    {
        var declaredAudiences = new HashSet<string>(StringComparer.Ordinal);
        foreach (IdentityHubAudience audience in audiences)
        {
            if (!declaredAudiences.Add(audience.Value))
            {
                throw new InvalidOperationException(
                    string.Format(CultureInfo.CurrentCulture, ErrorMessages.AudienceAlreadyDeclared, audience.Value));
            }
        }

        var registeredApps = new Dictionary<string, IdentityHubAppRegistration>(StringComparer.Ordinal);
        foreach (IdentityHubAppRegistration app in apps)
        {
            if (!registeredApps.TryAdd(app.AppId, app))
            {
                throw new InvalidOperationException(
                    string.Format(CultureInfo.CurrentCulture, ErrorMessages.AppAlreadyRegistered, app.AppId));
            }

            if (!app.AllowsClientCredentials && !app.AllowDeviceAuthorization)
            {
                throw new InvalidOperationException(
                    string.Format(CultureInfo.CurrentCulture, ErrorMessages.AppGrantRequired, app.AppId));
            }

            if (app.Audiences.Count is 0)
            {
                throw new InvalidOperationException(
                    string.Format(CultureInfo.CurrentCulture, ErrorMessages.AppAudienceRequired, app.AppId));
            }

            for (int index = 0; index < app.Audiences.Count; index++)
            {
                string audience = app.Audiences[index];
                if (!declaredAudiences.Contains(audience))
                {
                    throw new InvalidOperationException(
                        string.Format(CultureInfo.CurrentCulture, ErrorMessages.AppAudienceUndeclared, app.AppId, audience));
                }
            }
        }

        return new IdentityHubRegistrations(declaredAudiences, registeredApps);
    }

    private sealed class DebugView
    {
        public DebugView(IdentityHubRegistrations value)
        {
        }
    }
}
