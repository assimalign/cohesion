using System;

using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Fabric.InProcess;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Adds in-process platform authoring members to the AppHost surface.
/// </summary>
public static partial class InProcessFabricApplicationExtensions
{
    extension(Platforms)
    {
        /// <summary>
        /// Gets the in-process platform target.
        /// </summary>
        public static FabricApplicationTarget InProcess => InProcessPlatform.AuthoringPlatform;
    }

    extension(IFabricApplicationBuilder app)
    {
        /// <summary>
        /// Gets the section for declarations scoped to the in-process platform.
        /// </summary>
        /// <exception cref="InvalidOperationException">The application does not target the in-process platform.</exception>
        public InProcessSection InProcess => new(app);
    }

    extension(WorkloadHatch hatch)
    {
        /// <summary>
        /// Sets the in-process configuration of the workload hatch.
        /// </summary>
        /// <exception cref="FabricDeclarationException">The assigned block is null.</exception>
        /// <exception cref="InvalidOperationException">A block for this platform is already assigned or the hatch is sealed.</exception>
        public InProcessWorkloadOptions InProcess
        {
            set => ((IFabricPlatformOptionsCollection)hatch).SetPlatformOptions(InProcessPlatform.AuthoringPlatform, value);
        }
    }

    extension(WorkloadDeclaration workload)
    {
        /// <summary>
        /// Sets the in-process configuration of the workload.
        /// </summary>
        /// <exception cref="FabricDeclarationException">The assigned block is null.</exception>
        /// <exception cref="InvalidOperationException">A block for this platform is already assigned or the declaration is sealed.</exception>
        public InProcessWorkloadOptions InProcess
        {
            set => ((IFabricPlatformOptionsCollection)workload).SetPlatformOptions(InProcessPlatform.AuthoringPlatform, value);
        }
    }
}
