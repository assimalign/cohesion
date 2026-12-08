namespace Assimalign.Cohesion.Fabric.Diagnostics;

/// <summary>
/// The severity of a <see cref="ResourceDiagnostic"/>.
/// </summary>
public enum ResourceDiagnosticSeverity
{
    /// <summary>
    /// Informational; never blocks.
    /// </summary>
    Info,

    /// <summary>
    /// Accepted, but reported, such as a deprecated API version.
    /// </summary>
    Warning,

    /// <summary>
    /// Refused: emit exits non-zero, admission returns <c>ValidationFailed</c>, preflight fails the step.
    /// </summary>
    Error,
}
