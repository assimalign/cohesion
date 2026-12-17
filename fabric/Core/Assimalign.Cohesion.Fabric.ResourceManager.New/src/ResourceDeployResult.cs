using System.Collections.Generic;

using Assimalign.Cohesion.Fabric.Diagnostics;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// The outcome of deploying a scope's resource model.
/// </summary>
/// <param name="Scope">The deployment scope.</param>
/// <param name="Revision">The scope's revision after the deploy. It is unchanged when the deploy failed.</param>
/// <param name="Diagnostics">The diagnostics the deploy reported.</param>
public sealed record ResourceDeployResult(ResourceScope Scope, long Revision, IReadOnlyList<ResourceDiagnostic> Diagnostics);
