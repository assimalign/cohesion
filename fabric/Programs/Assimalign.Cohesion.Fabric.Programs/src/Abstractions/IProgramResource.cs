namespace Assimalign.Cohesion.Fabric;

/// <summary>Exposes the project details of a program-backed resource.</summary>
public interface IProgramResource : IResource
{
    /// <summary>Gets the path to the program project.</summary>
    string ProjectPath { get; }

    /// <summary>Gets the program assembly name, when known.</summary>
    string? AssemblyName { get; }
}
