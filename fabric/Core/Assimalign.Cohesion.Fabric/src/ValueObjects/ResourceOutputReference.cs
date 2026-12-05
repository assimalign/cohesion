namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Identifies a named output in the scope of its owning application.
/// </summary>
/// <param name="Tenant">The owning application's tenant.</param>
/// <param name="Application">The owning application's name.</param>
/// <param name="Resource">The resource identifier within that application.</param>
/// <param name="OutputName">The output name defined by the resource category.</param>
public sealed record ResourceOutputReference(
    TenantName Tenant, 
    ApplicationName Application, 
    ResourceId Resource, 
    string OutputName);
