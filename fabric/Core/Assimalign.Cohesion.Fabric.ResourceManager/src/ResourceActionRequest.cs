namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// Identifies the target resource, deployed revision, and typed input for an action.
/// </summary>
/// <param name="TenantId">The tenant that owns the deployed application.</param>
/// <param name="ApplicationId">The deployed application within the tenant.</param>
/// <param name="Resource">The resource within the application.</param>
/// <param name="Revision">The deployed revision against which the action was requested.</param>
/// <param name="Action">The name of the action declared for the resource.</param>
/// <param name="Input">The input matching the declared action contract.</param>
public sealed record ResourceActionRequest(TenantId TenantId, ApplicationId ApplicationId, ResourceId Resource,
    long Revision, string Action, object Input);
