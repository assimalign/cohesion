using System;
using System.Linq;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides Identity declarations on model builders and bindable resources.
/// </summary>
public static class IdentityModelExtensions
{

    extension(ResourceCategory)
    {
        public static ResourceCategory Identity => new ResourceCategory("cohesion.identity", "identity");
        public static ResourceCategory IdentityRoleAssignment => new ResourceCategory("cohesion.identity", "roleAssignment");
        public static ResourceCategory IdentityRoleDefinition => new ResourceCategory("cohesion.identity", "roleDefinition");
    }
}
