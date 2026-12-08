using System.Collections.Generic;

using Assimalign.Cohesion.Fabric.Diagnostics;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// The outcome of deploying an application's resource model.
/// </summary>
/// <param name="Revision">The application's revision after the deploy. It is unchanged when the deploy failed.</param>
/// <param name="Diagnostics">The diagnostics the deploy reported.</param>
public sealed record ResourceDeployResult(long Revision, IReadOnlyList<ResourceDiagnostic> Diagnostics);
