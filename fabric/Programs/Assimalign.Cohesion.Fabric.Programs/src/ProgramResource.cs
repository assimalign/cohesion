using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>Provides the desired state common to project-backed resources.</summary>
public abstract class ProgramResource : IProgramResource
{
    /// <summary>Creates a resource backed by a program project.</summary>
    /// <param name="name">The resource name.</param>
    /// <param name="category">The resource category.</param>
    /// <param name="projectPath">The path to the program project.</param>
    /// <param name="assemblyName">The program assembly name, when known.</param>
    protected ProgramResource(ResourceName name, ResourceCategory category, string projectPath, string? assemblyName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(category);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);
        Name = name;
        Category = category;
        Id = GetResourceId(category, name);
        ProjectPath = projectPath;
        AssemblyName = assemblyName;
    }

    /// <inheritdoc />
    public ResourceId Id { get; }

    /// <inheritdoc />
    public ResourceName Name { get; }

    /// <inheritdoc />
    public ResourceCategory Category { get; }

    /// <inheritdoc />
    public IResourceBindingCollection Bindings { get; } = new ResourceBindingCollection();

    /// <inheritdoc />
    public string ProjectPath { get; }

    /// <inheritdoc />
    public string? AssemblyName { get; }

    /// <summary>Creates the resource ID used by declarations and references.</summary>
    /// <param name="category">The resource category.</param>
    /// <param name="name">The resource name.</param>
    /// <returns>The resource ID.</returns>
    protected static ResourceId GetResourceId(ResourceCategory category, ResourceName name)
        => (ResourceId)$"{category.Value}/{name.Value}";
}
