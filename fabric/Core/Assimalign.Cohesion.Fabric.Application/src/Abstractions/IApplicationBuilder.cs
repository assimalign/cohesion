using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Declares a fabric application and builds it for execution.
/// </summary>
public interface IApplicationBuilder
{
    /// <summary>
    /// 
    /// </summary>
    /// <param name="resource"></param>
    /// <returns></returns>
    IApplicationBuilder AddResource(IApplicationResource resource);

    /// <summary>
    /// 
    /// </summary>
    /// <param name="configure"></param>
    /// <returns></returns>
    IApplicationBuilder AddResource(Func<IApplicationContext, IApplicationResourceDeclaration> configure);


    /// <summary>
    /// Gets the fixed list of target platforms.
    /// </summary>
    //IReadOnlyList<FabricApplicationTarget> TargetPlatforms { get; }

    /// <summary>
    /// Registers a declaration for a single platform.
    /// </summary>
    /// <param name="type">The resource type identifier.</param>
    /// <param name="name">The name to use.</param>
    /// <param name="declaration">The declaration to apply.</param>
    /// <param name="defaults">The defaults provided by the resource type, when available.</param>
    /// <param name="onlyOn">The platform of the declaration.</param>
    /// <param name="runsPrivileged">Whether the platform can satisfy elevated requirements.</param>
    /// <returns>The identity of the registered resource.</returns>
    /// <exception cref="ArgumentException">A declaration argument is invalid.</exception>
    /// <exception cref="FabricDeclarationException">The resource name or a shared declaration value is invalid.</exception>
    /// <exception cref="InvalidOperationException">The declaration conflicts with the application, platform or another declaration.</exception>
    //protected internal ResourceIdentity Declare(
    //    ResourceTypeName type, 
    //    string name, 
    //    ResourceDeclaration declaration,
    //    IFabricResourceDeclarationInitializer? defaults, 
    //    FabricApplicationTarget onlyOn, 
    //    bool runsPrivileged);


    /*
     
     
     
     */
    /// <summary>
    /// Builds the application and closes it to further declarations.
    /// </summary>
    /// <returns>The built application.</returns>
    /// <exception cref="InvalidOperationException">The builder has already built, a declaration was left unused, or a role grants nothing.</exception>
    IApplication Build();
}
