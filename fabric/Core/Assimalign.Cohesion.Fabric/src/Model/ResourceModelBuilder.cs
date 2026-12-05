using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Builds a resource model from ordered declarations and bindings.
/// </summary>
public sealed class ResourceModelBuilder : IResourceModelBuilder
{
    private readonly Lock _gate = new();
    private readonly List<Registration> _registrations = [];
    private readonly TenantInfo _tenant;
    private readonly ApplicationInfo _application;

    /// <summary>
    /// Creates a builder for the owning tenant and application.
    /// </summary>
    /// <param name="tenant">The owning tenant.</param>
    /// <param name="application">The owning application.</param>
    /// <exception cref="ArgumentNullException">The tenant or application is <see langword="null"/>.</exception>
    public ResourceModelBuilder(TenantInfo tenant, ApplicationInfo application)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(application);
        _tenant = tenant;
        _application = application;
    }

    /// <inheritdoc />
    public ResourceModelBuilder AddResource(IResource resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return AddResource(_ => resource);
    }

    /// <inheritdoc />
    public ResourceModelBuilder AddResource(Func<IResourceModelContext, IResource> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        return Register(new Registration(build => build.AddResource(configure)));
    }

    /// <inheritdoc />
    public ResourceModelBuilder Configure(Action<IResourceModelContext, IResourceModelBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        return Register(new Registration(build =>
        {
            var step = new ResourceModelBuilder(_tenant, _application);
            configure(build.Context, step);
            Apply(step.Snapshot(), build);
        }));
    }

    /// <inheritdoc />
    public ResourceModelBuilder AddExternalModel(IResourceModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return AddExternalModel(_ => model);
    }

    /// <inheritdoc />
    public ResourceModelBuilder AddExternalModel(Func<IResourceModelContext, IResourceModel> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        return Register(new Registration(build => build.Context.AddExternalModel(configure(build.Context)), IsExternalModel: true));
    }

    /// <inheritdoc />
    public ResourceModel Build()
    {
        var build = new BuildState(new ResourceModelContext(_tenant, _application));
        Apply(Snapshot(), build);
        return build.Complete();
    }

    IResourceModelBuilder IResourceModelBuilder.AddResource(IResource resource) => AddResource(resource);
    IResourceModelBuilder IResourceModelBuilder.AddResource(Func<IResourceModelContext, IResource> configure) => AddResource(configure);
    IResourceModelBuilder IResourceModelBuilder.Configure(Action<IResourceModelContext, IResourceModelBuilder> configure) => Configure(configure);
    IResourceModelBuilder IResourceModelBuilder.AddExternalModel(IResourceModel model) => AddExternalModel(model);
    IResourceModelBuilder IResourceModelBuilder.AddExternalModel(Func<IResourceModelContext, IResourceModel> configure) => AddExternalModel(configure);
    IResourceModel IResourceModelBuilder.Build() => Build();

    private ResourceModelBuilder Register(Registration registration)
    {
        lock (_gate)
        {
            _registrations.Add(registration);
        }
        return this;
    }

    private Registration[] Snapshot()
    {
        lock (_gate)
        {
            return [.. _registrations];
        }
    }

    private static void Apply(Registration[] registrations, BuildState build)
    {
        foreach (var registration in registrations)
        {
            if (registration.IsExternalModel)
            {
                registration.Apply(build);
            }
        }

        foreach (var registration in registrations)
        {
            if (!registration.IsExternalModel)
            {
                registration.Apply(build);
            }
        }
    }

    private readonly record struct Registration(Action<BuildState> Apply, bool IsExternalModel = false);

    private sealed class BuildState
    {
        private readonly Dictionary<ResourceId, List<ResourceId>> _dependencies = [];

        internal BuildState(ResourceModelContext context)
        {
            Context = context;
        }

        internal ResourceModelContext Context { get; }

        internal void AddResource(Func<IResourceModelContext, IResource> configure)
        {
            var required = new List<ResourceId>();
            var resource = Context.Configure(() => configure(Context), required);
            Add(resource).AddRange(required);
        }

        internal ResourceModel Complete()
        {
            for (var index = 0; index < Context.Resources.Count; index++)
            {
                if (Context.Resources[index] is not IBindableResource resource)
                {
                    continue;
                }

                IResourceBinding[] bindings = [.. resource.Bindings];
                foreach (var binding in bindings)
                {
                    ExpandBinding(resource, binding);
                }
            }

            var model = new ResourceModel(Context.Tenant, Context.Application,
                [.. Context.Resources.Select(resource => new ResourceModelEntry(resource, [.. _dependencies[resource.Id].Distinct()]))]);
            model.GetApplyOrder();
            return model;
        }

        private void ExpandBinding(IBindableResource resource, IResourceBinding binding)
        {
            var required = new List<ResourceId>();
            var reference = Context.Configure(() =>
            {
                binding.Configure(Context);
                return binding.Reference;
            }, required);
            var referenceDependencies = Add(reference);
            referenceDependencies.AddRange(required);
            switch (binding.Order)
            {
                case ResourceBindingOrder.ReferenceFirst:
                    _dependencies[resource.Id].Add(reference.Id);
                    break;
                case ResourceBindingOrder.OwnerFirst:
                    referenceDependencies.Add(resource.Id);
                    break;
                default:
                    throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                        ErrorMessages.BindingDeploymentOrderInvalid, binding.GetType().Name, resource.Id));
            }
        }

        private List<ResourceId> Add(IResource resource)
        {
            if (Context.AddResource(resource))
            {
                _dependencies.Add(resource.Id, []);
            }
            return _dependencies[resource.Id];
        }
    }
}
