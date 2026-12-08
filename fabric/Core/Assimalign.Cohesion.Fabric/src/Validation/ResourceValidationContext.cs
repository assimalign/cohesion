using System;
using System.Linq;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

using Assimalign.Cohesion.Fabric.Diagnostics;

public sealed class ResourceValidationContext
{
    private readonly List<ResourceDiagnostic> _diagnostics;

    public ResourceValidationContext()
    {
        _diagnostics = new List<ResourceDiagnostic>();
    }

    public bool HasError => _diagnostics.Any(item => item.Severity == ResourceDiagnosticSeverity.Error);

    /// <summary>
    /// 
    /// </summary>
    public IReadOnlyList<ResourceDiagnostic> Diagnostics => _diagnostics;

    /// <summary>
    /// 
    /// </summary>
    /// <param name="diagnostic"></param>
    public void AddDiagnostic(ResourceDiagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);

        _diagnostics.Add(diagnostic);
    }
}
