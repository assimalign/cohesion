using System;

using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Creates typed program sections for resource providers.
/// </summary>
public static class ProgramSectionExtensions
{
    extension(IFabricApplicationResourceCollection scope)
    {
        /// <summary>
        /// Creates a section that declares project-backed resources in this scope.
        /// </summary>
        /// <typeparam name="TDeclaration">The declaration type accepted by the section.</typeparam>
        /// <typeparam name="TResource">The resource handle type.</typeparam>
        /// <param name="type">The resource type identifier.</param>
        /// <param name="predefined">The program descriptor, if available.</param>
        /// <param name="create">The factory that constructs the resource handle.</param>
        /// <returns>The section for this scope.</returns>
        public ProgramSection<TResource, TDeclaration> CreateProgramSection<TDeclaration, TResource>(
            ResourceTypeName type, ProgramDescriptor? predefined, Func<ResourceIdentity, TResource> create)
            where TDeclaration : ResourceDeclaration, IProgramDeclaration, new()
            where TResource : PhysicalResource
            => new(scope, type, predefined, create);
    }
}
