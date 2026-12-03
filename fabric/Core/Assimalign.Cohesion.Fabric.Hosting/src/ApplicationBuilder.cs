using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;

using Assimalign.Cohesion.Fabric.Hosting.Internal;

namespace Assimalign.Cohesion.Fabric.Hosting;

/// <summary>Collects application resources and records their prerequisites.</summary>
public sealed class ApplicationBuilder : IApplicationBuilder
{
    private readonly Lock _buildLock = new();
    private readonly List<Func<IApplicationContext, ApplicationManifest>> _applications = [];
    private readonly List<Func<IApplicationContext, IResource>> _resources = [];
    private readonly TenantName _tenantName;
    private readonly ApplicationName _applicationName;
    private readonly IApplicationRunner _runner;
    private bool _isBuilding;

    private ApplicationBuilder(TenantName tenantName, ApplicationName applicationName, IApplicationRunner runner)
    {
        _tenantName = tenantName;
        _applicationName = applicationName;
        _runner = runner;
    }

    /// <summary>Creates a builder for an application and selects its startup runner.</summary>
    /// <param name="tenantName">The tenant the application belongs to.</param>
    /// <param name="applicationName">The application name.</param>
    /// <param name="runner">The runner supplied by the host.</param>
    /// <returns>The application builder.</returns>
    public static ApplicationBuilder Create(TenantName tenantName, ApplicationName applicationName, IApplicationRunner runner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantName);
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationName);
        ArgumentNullException.ThrowIfNull(runner);
        return new ApplicationBuilder(tenantName, applicationName, runner);
    }

    /// <inheritdoc />
    public IApplicationBuilder AddApplication(ApplicationManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return AddApplication(_ => manifest);
    }

    /// <inheritdoc />
    public IApplicationBuilder AddApplication(Func<IApplicationContext, ApplicationManifest> resolve)
    {
        ArgumentNullException.ThrowIfNull(resolve);
        lock (_buildLock)
        {
            ThrowIfBuilding();
            _applications.Add(resolve);
        }
        return this;
    }

    /// <inheritdoc />
    public IApplicationBuilder AddResource(IResource resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return AddResource(_ => resource);
    }

    /// <inheritdoc />
    public IApplicationBuilder AddResource(Func<IApplicationContext, IResource> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        lock (_buildLock)
        {
            ThrowIfBuilding();
            _resources.Add(configure);
        }
        return this;
    }

    /// <inheritdoc />
    public IApplication Build()
    {
        lock (_buildLock)
        {
            ThrowIfBuilding();
            _isBuilding = true;
        }

        try
        {
            return BuildApplication();
        }
        finally
        {
            lock (_buildLock)
            {
                _isBuilding = false;
            }
        }
    }

    private void ThrowIfBuilding()
    {
        if (_isBuilding)
        {
            throw new InvalidOperationException(ApplicationErrorMessages.ApplicationBuildInProgress);
        }
    }

    private Application BuildApplication()
    {
        var entries = new List<(IResource Resource, List<ResourceId> Requires)>(_resources.Count);
        var indicesById = new Dictionary<ResourceId, int>();
        var context = new ApplicationContext(_tenantName, _applicationName, _runner,
            id => indicesById.TryGetValue(id, out var index) ? entries[index].Resource : null);

        foreach (var resolve in _applications)
        {
            var manifest = resolve(context);
            context.AddApplication(manifest);
        }

        foreach (var configure in _resources)
        {
            var prerequisites = new List<ResourceId>();
            var resource = context.ConfigureResource(configure, prerequisites);
            Add(resource).AddRange(prerequisites);
        }

        for (var index = 0; index < entries.Count; index++)
        {
            var (resource, requires) = entries[index];
            foreach (var binding in resource.Bindings)
            {
                var prerequisite = binding.Bind(resource);
                Add(prerequisite);
                requires.Add(prerequisite.Id);
            }
        }

        var manifestEntries = new ApplicationManifestEntry[entries.Count];
        for (var index = 0; index < entries.Count; index++)
        {
            var (resource, requires) = entries[index];
            manifestEntries[index] = new ApplicationManifestEntry(resource, requires);
        }

        return new Application(context, new ApplicationManifest(_tenantName, _applicationName, manifestEntries));

        List<ResourceId> Add(IResource resource)
        {
            ArgumentNullException.ThrowIfNull(resource);
            var id = resource.Id;
            if (indicesById.TryAdd(id, entries.Count))
            {
                var requires = new List<ResourceId>();
                entries.Add((resource, requires));
                return requires;
            }

            var entry = entries[indicesById[id]];
            if (!ReferenceEquals(entry.Resource, resource))
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                    ApplicationErrorMessages.DuplicateManifestResource, id));
            }

            return entry.Requires;
        }
    }
}
