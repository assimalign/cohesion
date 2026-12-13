using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Builds a resource model from ordered declarations and bindings.
/// </summary>
public class ResourceModelBuilder
{
    private readonly Lock _gate = new();
    private readonly List<Action<Declarations>> _registrations = [];
    private readonly ResourceScope _scope;

    /// <summary>
    /// Creates a builder for a tenant or application.
    /// </summary>
    public ResourceModelBuilder(ResourceScope scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.GetPath(), nameof(scope));
        _scope = scope;
    }

    /// <summary>
    /// Creates a builder for the owning application.
    /// </summary>
    /// <param name="application">The owning application, which names its tenant.</param>
    /// <exception cref="ArgumentException">The application ID has no value.</exception>
    public ResourceModelBuilder(ApplicationId application)
        : this((ResourceScope)application)
    {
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
    public ResourceModelBuilder Configure(Action<ResourceModelBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        return Register(declarations =>
        {
            var step = new ResourceModelBuilder(_scope);
            configure(step);
            step.Collect(declarations);
        });
    }

    public ResourceModelBuilder AddResource(Resource resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return AddResource(_ => resource);
    }

    public ResourceModelBuilder AddResource(Func<ResourceModelContext, Resource> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        return Register(declarations => declarations.Resources.Add(configure));
    }

    public ResourceModelBuilder AddRemoteModel(ResourceModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return AddRemoteModel(_ => model);
    }

    public ResourceModelBuilder AddRemoteModel(Func<ResourceModelContext, ResourceModel> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        return Register(declarations => declarations.RemoteModels.Add(configure));
    }

    /// <summary>
    /// Resolves remote models, creates the local resources and connects their bindings in declaration order.
    /// </summary>
    public ResourceModel Build()
    {
        var declarations = new Declarations();
        Collect(declarations);
        var build = new BuildState(new ResourceModelContext(_scope));
        foreach (var remote in declarations.RemoteModels)
        {
            build.Context.AddExternalModel(remote(build.Context));
        }
        foreach (var resource in declarations.Resources)
        {
            build.AddResource(resource);
        }
        return build.Complete();
    }

    private ResourceModelBuilder Register(Action<Declarations> register)
    {
        lock (_gate)
        {
            _registrations.Add(register);
        }
        return this;
    }

    private void Collect(Declarations declarations)
    {
        Action<Declarations>[] snapshot;
        lock (_gate)
        {
            snapshot = [.. _registrations];
        }
        foreach (var register in snapshot)
        {
            register(declarations);
        }
    }

    private sealed class Declarations
    {
        internal List<Func<ResourceModelContext, ResourceModel>> RemoteModels { get; } = [];
        internal List<Func<ResourceModelContext, Resource>> Resources { get; } = [];
    }

    private sealed class BuildState
    {
        private readonly Dictionary<ResourceId, List<ResourceId>> _dependencies = [];

        internal BuildState(ResourceModelContext context)
        {
            Context = context;
        }

        internal ResourceModelContext Context { get; }

        internal void AddResource(Func<ResourceModelContext, Resource> configure)
        {
            var required = new List<ResourceId>();
            Context.Configure(() =>
            {
                var resource = configure(Context);
                Context.AddResource(resource);
                Dependencies(resource.Id).AddRange(required);
            }, required);
        }

        internal ResourceModel Complete()
        {
            var expanded = new List<(Resource Resource, int BindingCount)>();
            for (var index = 0; index < Context.Resources.Count; index++)
            {
                var resource = Context.Resources[index];

                ResourceBinding[] bindings = [.. resource.Bindings];
                expanded.Add((resource, bindings.Length));
                foreach (var binding in bindings)
                {
                    Context.Configure(() => binding.Configure(Context), Dependencies(binding.Reference));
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

            foreach (var resource in Context.Resources)
            {
                foreach (var binding in resource.Bindings)
                {
                    binding.Resolve(Context.Require(binding.Reference));
                    if (binding.Order == ResourceBindingOrder.OwnerFirst)
                    {
                        Dependencies(binding.Reference).Add(resource.Id);
                    }
                }
            }
            foreach (var resource in Context.Resources)
            {
                resource.SetBuildDependencies(Dependencies(resource.Id));
            }
            return new ResourceModel(Context.Scope,
                [.. Context.Resources.Select(resource => new ResourceDefinition(resource, resource.Id.Category))]);
        }

        private List<ResourceId> Dependencies(ResourceId id)
        {
            if (!_dependencies.TryGetValue(id, out var dependencies))
            {
                _dependencies.Add(id, dependencies = []);
            }
            return dependencies;
        }
    }
}
