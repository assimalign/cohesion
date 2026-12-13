namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Identifies the tenant or application that owns a resource model.
/// </summary>
public union ResourceScope(TenantId, ApplicationId)
{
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
