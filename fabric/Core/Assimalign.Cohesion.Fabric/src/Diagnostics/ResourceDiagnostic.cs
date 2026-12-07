namespace Assimalign.Cohesion.Fabric.Diagnostics;

public sealed record class ResourceDiagnostic(
    ResourceDiagnosticSeverity Severity, 
    string Code,
    string Message,
    string? Path = null);
