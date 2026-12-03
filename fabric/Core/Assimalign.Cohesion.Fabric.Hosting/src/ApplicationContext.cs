using System;
using System.Collections.Generic;
using System.Globalization;

using Assimalign.Cohesion.Fabric.Hosting.Internal;
using Assimalign.Cohesion.Hosting;

namespace Assimalign.Cohesion.Fabric.Hosting;

internal sealed class ApplicationContext : HostContext, IApplicationContext
{
    private readonly Func<ResourceId, IResource?> _findResource;
    private readonly List<ApplicationManifest> _applications = [];
    private List<ResourceId>? _prerequisites;

    internal ApplicationContext(TenantName tenantName, ApplicationName applicationName, IApplicationRunner runner,
        Func<ResourceId, IResource?> findResource)
    {
        Id = new ApplicationId(applicationName);
        Name = applicationName;
        TenantId = TenantId.FromName(tenantName);
        TenantName = tenantName;
        Runner = runner;
        _findResource = findResource;
        Applications = _applications.AsReadOnly();
    }

    public ApplicationId Id { get; }
    public ApplicationName Name { get; }
    public TenantId TenantId { get; }
    public TenantName TenantName { get; }
    public IApplicationRunner Runner { get; }
    public IReadOnlyList<ApplicationManifest> Applications { get; }
    public override IHostEnvironment Environment { get; } = new HostEnvironment(AppEnvironment.GetEnvironmentName());
    public override IEnumerable<IHostService> HostedServices => [];

    public TResource Require<TResource>(ResourceId id) where TResource : IResource
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id.Value, nameof(id));
        var resource = _findResource(id);
        if (resource is null)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                ApplicationErrorMessages.DeclarationUnavailable, id));
        }
        if (resource is not TResource typedResource)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                ApplicationErrorMessages.DeclarationTypeMismatch, id, resource.GetType().Name, typeof(TResource).Name));
        }

        _prerequisites?.Add(id);
        return typedResource;
    }

    internal void AddApplication(ApplicationManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var existing = _applications.Find(application =>
            application.TenantId.Equals(manifest.TenantId) && application.ApplicationId.Equals(manifest.ApplicationId));
        if (existing is null)
        {
            _applications.Add(manifest);
        }
        else if (!ReferenceEquals(existing, manifest))
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                ApplicationErrorMessages.DuplicateApplicationManifest, manifest.TenantId, manifest.ApplicationId));
        }
    }

    internal IResource ConfigureResource(Func<IApplicationContext, IResource> configure, List<ResourceId> prerequisites)
    {
        _prerequisites = prerequisites;
        try
        {
            return configure(this);
        }
        finally
        {
            _prerequisites = null;
        }
    }
}
