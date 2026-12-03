using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric;

/// <summary>The typed desired resources and their apply prerequisites.</summary>
public sealed class ApplicationManifest
{
    /// <summary>Creates a manifest from its resource entries.</summary>
    /// <param name="tenant">The application's tenant.</param>
    /// <param name="application">The application name.</param>
    /// <param name="entries">The entries in declaration order.</param>
    /// <param name="tenantId">The tenant ID, which defaults to the ID derived from its name.</param>
    /// <param name="applicationId">The application ID, which defaults to the ID derived from its name.</param>
    public ApplicationManifest(TenantName tenant, ApplicationName application, IReadOnlyList<ApplicationManifestEntry> entries,
        TenantId? tenantId = null, ApplicationId? applicationId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenant);
        ArgumentException.ThrowIfNullOrWhiteSpace(application);
        ArgumentNullException.ThrowIfNull(entries);
        Tenant = tenant;
        Application = application;
        TenantId = tenantId ?? TenantId.FromName(tenant);
        ApplicationId = applicationId ?? new ApplicationId(application);
        ArgumentOutOfRangeException.ThrowIfEqual(TenantId.Value, Guid.Empty, nameof(tenantId));
        ArgumentOutOfRangeException.ThrowIfEqual(ApplicationId.Value, Guid.Empty, nameof(applicationId));
        Entries = Array.AsReadOnly<ApplicationManifestEntry>([.. entries]);
    }

    /// <summary>Gets the application's tenant.</summary>
    public TenantName Tenant { get; }

    /// <summary>Gets the application name.</summary>
    public ApplicationName Application { get; }

    /// <summary>Gets the application's tenant ID.</summary>
    public TenantId TenantId { get; }

    /// <summary>Gets the application ID within the tenant.</summary>
    public ApplicationId ApplicationId { get; }

    /// <summary>Gets the entries in declaration order.</summary>
    public IReadOnlyList<ApplicationManifestEntry> Entries { get; }
}
