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
    private readonly ApplicationId _application;

    /// <summary>
    /// Creates a builder for the owning application.
    /// </summary>
    /// <param name="application">The owning application, which names its tenant.</param>
    /// <exception cref="ArgumentException">The application ID has no value.</exception>
    public ResourceModelBuilder(ApplicationId application)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(application.Value, nameof(application));
        _application = application;
    }



    /// <summary>
    /// Registers a callback that runs during build and declares registrations at this position.
    /// </summary>
    /// <param name="configure">The callback that receives a builder for the step's registrations.</param>
    /// <returns>The model builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// The callback runs on every build, before any external model or resource declaration runs. Its
    /// registrations take the step's position: its resources keep their place among local declarations,
    /// and its external models resolve with every other external model, before the first local declaration.
    /// </remarks>
    public ResourceModelBuilder Configure(Action<IResourceModelBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        return Register(Registration.ForStep(configure));
    }

    /// <inheritdoc cref="IResourceModelBuilder.AddResource(IResource)" />
    public ResourceModelBuilder AddResource(IResource resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return AddResource(_ => resource);
    }

    /// <inheritdoc cref="IResourceModelBuilder.AddResource(Func{IResourceModelContext, IResource})" />
    public ResourceModelBuilder AddResource(Func<IResourceModelContext, IResource> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        return Register(Registration.ForResource(configure));
    }

    /// <inheritdoc cref="IResourceModelBuilder.AddRemoteModel(IResourceModel)" />
    public ResourceModelBuilder AddRemoteModel(IResourceModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return AddRemoteModel(_ => model);
    }

    /// <inheritdoc cref="IResourceModelBuilder.AddRemoteModel(Func{IResourceModelContext, IResourceModel})" />
    public ResourceModelBuilder AddRemoteModel(Func<IResourceModelContext, IResourceModel> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        return Register(Registration.ForExternalModel(configure));
    }

    /// <inheritdoc cref="IResourceModelBuilder.Build" />
    public ResourceModel Build()
    {
        var registrations = new List<Registration>();
        Expand(Snapshot(), registrations);

        var build = new BuildState(new ResourceModelContext(_application));
        foreach (var registration in registrations)
        {
            if (registration.ExternalModel is { } externalModel)
            {
                build.Context.AddExternalModel(externalModel(build.Context));
            }
        }

        foreach (var registration in registrations)
        {
            if (registration.Resource is { } resource)
            {
                build.AddResource(resource);
            }
        }

        return build.Complete();
    }

    IResourceModelBuilder IResourceModelBuilder.AddResource(IResource resource) => AddResource(resource);
    IResourceModelBuilder IResourceModelBuilder.AddResource(Func<IResourceModelContext, IResource> configure) => AddResource(configure);
    IResourceModelBuilder IResourceModelBuilder.AddRemoteModel(IResourceModel model) => AddRemoteModel(model);
    IResourceModelBuilder IResourceModelBuilder.AddRemoteModel(Func<IResourceModelContext, IResourceModel> configure) => AddRemoteModel(configure);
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

    private void Expand(Registration[] registrations, List<Registration> flattened)
    {
        foreach (var registration in registrations)
        {
            if (registration.Step is { } step)
            {
                var builder = new ResourceModelBuilder(_application);
                step(builder);
                Expand(builder.Snapshot(), flattened);
            }
            else
            {
                flattened.Add(registration);
            }
        }
    }

    private readonly record struct Registration(
        Func<IResourceModelContext, IResource>? Resource,
        Func<IResourceModelContext, IResourceModel>? ExternalModel,
        Action<IResourceModelBuilder>? Step)
    {
        internal static Registration ForResource(Func<IResourceModelContext, IResource> configure) => new(configure, null, null);
        internal static Registration ForExternalModel(Func<IResourceModelContext, IResourceModel> configure) => new(null, configure, null);
        internal static Registration ForStep(Action<IResourceModelBuilder> configure) => new(null, null, configure);
    }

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
            var expanded = new List<(IBindableResource Resource, int BindingCount)>();
            for (var index = 0; index < Context.Resources.Count; index++)
            {
                if (Context.Resources[index] is not IBindableResource resource)
                {
                    continue;
                }

                IResourceBinding[] bindings = [.. resource.Bindings];
                expanded.Add((resource, bindings.Length));
                foreach (var binding in bindings)
                {
                    ExpandBinding(resource, binding);
                }
            }

            foreach (var (resource, bindingCount) in expanded)
            {
                if (resource.Bindings.Count != bindingCount)
                {
                    throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                        ErrorMessages.BindingsChangedDuringBuild, resource.Id));
                }
            }

            return new ResourceModel(Context.Application,
                [.. Context.Resources.Select(resource => Define(resource, [.. _dependencies[resource.Id].Distinct()]))]);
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

        private static ResourceDefinition Define(IResource resource, IReadOnlyList<ResourceId> dependsOn)
        {
            var definition = resource is Resource typed
                ? typed.CreateDefinition(dependsOn)
                : new ResourceDefinition(resource, dependsOn);
            if (definition is null || !ReferenceEquals(definition.Resource, resource))
            {
                throw new InvalidOperationException(
                    string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.ResourceDefinitionInvalid, resource.Id));
            }
            return definition;
        }
    }
}
