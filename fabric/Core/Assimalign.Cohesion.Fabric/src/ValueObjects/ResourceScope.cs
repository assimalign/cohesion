using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Identifies the tenant or application that owns a resource model.
/// </summary>
public union ResourceScope(TenantId, ApplicationId)
{
    /// <summary>
    /// Parses a canonical tenant or application path.
    /// </summary>
    /// <param name="value">The path of the scope.</param>
    /// <param name="scope">The parsed scope, or the default value when parsing fails.</param>
    /// <returns>Whether the path identifies a scope.</returns>
    public static bool TryParse(string? value, out ResourceScope scope)
    {
        scope = default;
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }
        try
        {
            switch (value.AsSpan().Count('/'))
            {
                case 1:
                    scope = TenantId.ParsePath(value);
                    return true;
                case 3:
                    scope = ApplicationId.ParsePath(value);
                    return true;
                default:
                    return false;
            }
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Gets the tenant ID when a tenant owns this scope.
    /// </summary>
    /// <param name="tenant">The owning tenant on success, or the default ID otherwise.</param>
    public bool IsTenant(out TenantId tenant)
    {
        tenant = this is TenantId id ? id : default;
        return tenant.Value is not null;
    }

    /// <summary>
    /// Gets the application ID when an application owns this scope.
    /// </summary>
    /// <param name="application">The owning application on success, or the default ID otherwise.</param>
    public bool IsApplication(out ApplicationId application)
    {
        application = this is ApplicationId id ? id : default;
        return application.Value is not null;
    }

    /// <summary>
    /// Gets the canonical path of the owning tenant or application, or an empty string for a default scope.
    /// </summary>
    public string GetPath() => this switch
    {
        TenantId tenant => tenant.ToString(),
        ApplicationId application => application.ToString(),
        _ => string.Empty
    };
}
