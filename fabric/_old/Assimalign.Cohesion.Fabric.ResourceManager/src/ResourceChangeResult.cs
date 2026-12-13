using System.Collections.Generic;

using Assimalign.Cohesion.Fabric.Diagnostics;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// The outcome of a property change.
/// </summary>
/// <param name="Revision">The application's revision after the change. It is unchanged when the change failed.</param>
/// <param name="Diagnostics">The diagnostics the change reported.</param>
public sealed record ResourceChangeResult(long Revision, IReadOnlyList<ResourceDiagnostic> Diagnostics);
