using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric.Internal;

internal class IdentityRoleAssignmentResourceBinding : ResourceBinding<IdentityRoleAssignmentResource>
{
    private readonly IdentityRoleAssignmentResource _init;


    public IdentityRoleAssignmentResourceBinding(IdentityRoleAssignmentResource reference) : base()
    {
    }


    public override IdentityRoleAssignmentResource Reference => base.Reference;


    protected override void Configure(IResourceModelContext context)
    {
        
    }


    public static IdentityRoleAssignmentResourceBinding Create<TState>(
        Func<TState, IResourceModelContext, IdentityRoleAssignmentResource> configure,
        TState state)
    {

    }
}
