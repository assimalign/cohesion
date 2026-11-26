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
        /// <summary>Gets the in-process platform target.</summary>
        public static FabricApplicationTarget InProcess => InProcessPlatform.AuthoringPlatform;
    }

    extension(IFabricApplicationBuilder app)
    {
        /// <summary>Gets the section for declarations scoped to the in-process platform.</summary>
        /// <exception cref="InvalidOperationException">The application does not target the in-process platform.</exception>
        public InProcessSection InProcess => new(app);
    }

    extension(FabricApplicationTargetSection section)
    {
        /// <summary>Rejects nesting the in-process section inside a platform section.</summary>
        /// <exception cref="NotSupportedException">The diagnostic-only getter is invoked.</exception>
        [Obsolete("A platform's section has no platform sections of its own. Write app.InProcess: what is "
            + "declared through it exists in process only.", true)]
        public InProcessSection InProcess => throw DeclarationObsoleteMessages.Never();
    }

    extension(WorkloadHatch hatch)
    {
        /// <summary>Sets the in-process configuration of the workload hatch.</summary>
        /// <exception cref="FabricDeclarationException">The assigned block is null.</exception>
        /// <exception cref="InvalidOperationException">A block for this platform is already assigned or the hatch is sealed.</exception>
        /// <exception cref="NotSupportedException">The getter is called.</exception>
        public InProcessWorkloadOptions InProcess
        {
            [Obsolete(DeclarationObsoleteMessages.ObjectInitializer, true)]
            get => throw DeclarationObsoleteMessages.Never();
            set => hatch.SetPlatformOptions(InProcessPlatform.AuthoringPlatform, value);
        }
    }

    extension(WorkloadDeclaration workload)
    {
        /// <summary>Sets the in-process configuration of the workload.</summary>
        /// <exception cref="FabricDeclarationException">The assigned block is null.</exception>
        /// <exception cref="InvalidOperationException">A block for this platform is already assigned or the declaration is sealed.</exception>
        /// <exception cref="NotSupportedException">The getter is called.</exception>
        public InProcessWorkloadOptions InProcess
        {
            [Obsolete(DeclarationObsoleteMessages.ObjectInitializer, true)]
            get => throw DeclarationObsoleteMessages.Never();
            set => workload.SetPlatformOptions(InProcessPlatform.AuthoringPlatform, value);
        }
    }

    extension(ProgramDeclaration declaration)
    {
        /// <summary>Rejects an in-process block written directly on a predefined program.</summary>
        [Obsolete("A program's InProcess block is written in its hatch: WorkloadHatch = new() { InProcess = "
            + "new() { ... } }.", true)]
        public InProcessWorkloadOptions InProcess
        {
            set
            {
            }
        }
    }
}
