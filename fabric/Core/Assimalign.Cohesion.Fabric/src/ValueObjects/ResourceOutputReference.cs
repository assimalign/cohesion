namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Identifies a named output of a resource in a tenant or application scope.
/// </summary>
/// <param name="Address">The address of the resource that publishes the output.</param>
/// <param name="OutputName">The output name defined by the resource category.</param>
public sealed record ResourceOutputReference(ResourceAddress Address, string OutputName);
