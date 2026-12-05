namespace Assimalign.Cohesion.Fabric.Internal;

/// <summary>
/// Attaches an identity to the resource that runs as it; the identity is applied first.
/// </summary>
internal sealed class IdentityResourceBinding : ResourceBinding<IdentityResource>
{
    internal IdentityResourceBinding(IdentityResource identity) : base(identity)
    {
    }

    protected override void Configure(IResourceModelContext context) => Reference.AssignPrincipal(context);
}
