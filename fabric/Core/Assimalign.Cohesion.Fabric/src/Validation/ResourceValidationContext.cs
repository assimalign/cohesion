using System;
using System.Linq;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

using Assimalign.Cohesion.Fabric.Diagnostics;

/// <summary>
/// Collects the diagnostics a resource definition reports while its rules run.
/// </summary>
public sealed class ResourceValidationContext
{
    private readonly List<ResourceDiagnostic> _diagnostics;

    /// <summary>
    /// Creates a context with no diagnostics.
    /// </summary>
    public ResourceValidationContext()
    {
        _diagnostics = new List<ResourceDiagnostic>();
    }

    /// <summary>
    /// Gets whether a diagnostic of severity <see cref="ResourceDiagnosticSeverity.Error"/> was reported.
    /// </summary>
    public bool HasError => _diagnostics.Any(item => item.Severity == ResourceDiagnosticSeverity.Error);

    /// <summary>
    /// Gets the diagnostics reported so far, in the order they were added.
    /// </summary>
    public IReadOnlyList<ResourceDiagnostic> Diagnostics => _diagnostics;

    /// <summary>
    /// Reports a diagnostic.
    /// </summary>
    /// <param name="diagnostic">The diagnostic to add.</param>
    /// <exception cref="ArgumentNullException"><paramref name="diagnostic"/> is <see langword="null"/>.</exception>
    public void AddDiagnostic(ResourceDiagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);

        _diagnostics.Add(diagnostic);
    }
}
