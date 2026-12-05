using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Builds a resource model from ordered declarations and bindings.
/// </summary>
public sealed class ResourceModelBuilder : IResourceModelBuilder
{
    private readonly Lock _gate = new();
    private readonly List<Func<IResourceModelContext, IResource>> _resources = [];
    private readonly List<Func<IResourceModelContext, IResourceModel>> _externalModels = [];
    private readonly TenantInfo _tenant;
    private readonly ApplicationInfo _application;

    public ResourceModelBuilder(TenantInfo tenant, ApplicationInfo application)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(application);
        _tenant = tenant;
        _application = application;
    }

    public ResourceModelBuilder AddResource(IResource resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return AddResource(_ => resource);
    }

    public ResourceModelBuilder AddResource(Func<IResourceModelContext, IResource> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        lock (_gate)
        {
            _resources.Add(configure);
        }
        return this;
    }

    public ResourceModelBuilder AddExternalModel(IResourceModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return AddExternalModel(_ => model);
    }

    public ResourceModelBuilder AddExternalModel(Func<IResourceModelContext, IResourceModel> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        lock (_gate)
        {
            _externalModels.Add(configure);
        }
        return this;
    }

    public ResourceModel Build()
    {
        Func<IResourceModelContext, IResource>[] resources;
        Func<IResourceModelContext, IResourceModel>[] externalModels;
        lock (_gate)
        {
            resources = [.. _resources];
            externalModels = [.. _externalModels];
        }

        var context = new ResourceModelContext(_tenant, _application);
        var dependencies = new Dictionary<ResourceId, List<ResourceId>>();
        foreach (var resolve in externalModels)
        {
            context.AddExternalModel(resolve(context));
        }

        foreach (var configure in resources)
        {
            var required = new List<ResourceId>();
            var resource = context.Configure(() => configure(context), required);
            Add(resource).AddRange(required);
        }

        for (var index = 0; index < context.Resources.Count; index++)
        {
            if (context.Resources[index] is not IBindableResource resource)
            {
                continue;
            }
            foreach (var binding in resource.Bindings)
            {
                var required = new List<ResourceId>();
                var reference = context.Configure(() =>
                {
                    binding.Configure(context);
                    return binding.Reference;
                }, required);
                var referenceDependencies = Add(reference);
                referenceDependencies.AddRange(required);
                switch (binding.Order)
                {
                    case ResourceBindingOrder.ReferenceFirst:
                        dependencies[resource.Id].Add(reference.Id);
                        break;
                    case ResourceBindingOrder.OwnerFirst:
                        referenceDependencies.Add(resource.Id);
                        break;
                    default:
                        throw new InvalidOperationException(
                            $"Binding '{binding.GetType().Name}' on resource '{resource.Id}' specifies an unsupported deployment order.");
                }
            }
        }

        return new ResourceModel(_tenant, _application,
            [.. context.Resources.Select(resource => new ResourceModelEntry(resource, [.. dependencies[resource.Id].Distinct()]))]);

        List<ResourceId> Add(IResource resource)
        {
            if (context.AddResource(resource))
            {
                dependencies.Add(resource.Id, []);
            }
            return dependencies[resource.Id];
        }
    }

    /// <summary>
    /// Builds from the current registrations and additional configuration for this build.
    /// </summary>
    public ResourceModel Build(Action<IResourceModelBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var builder = new ResourceModelBuilder(_tenant, _application);
        lock (_gate)
        {
            builder._resources.AddRange(_resources);
            builder._externalModels.AddRange(_externalModels);
        }
        configure(builder);
        return builder.Build();
    }

    IResourceModelBuilder IResourceModelBuilder.AddResource(IResource resource) => AddResource(resource);
    IResourceModelBuilder IResourceModelBuilder.AddResource(Func<IResourceModelContext, IResource> configure) => AddResource(configure);
    IResourceModelBuilder IResourceModelBuilder.AddExternalModel(IResourceModel model) => AddExternalModel(model);
    IResourceModelBuilder IResourceModelBuilder.AddExternalModel(Func<IResourceModelContext, IResourceModel> configure) => AddExternalModel(configure);
    IResourceModel IResourceModelBuilder.Build() => Build();
}
