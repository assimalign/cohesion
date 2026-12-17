namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// The successful output or reported error of a resource manager operation.
/// </summary>
/// <typeparam name="TOutput">The successful output type.</typeparam>
public union ResourceManagerResult<TOutput>(TOutput, ResourceManagerError) where TOutput : notnull;
