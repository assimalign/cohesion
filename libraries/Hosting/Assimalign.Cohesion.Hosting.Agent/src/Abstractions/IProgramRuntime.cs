using System;

namespace Assimalign.Cohesion.Hosting.Agent;

/// <summary>
/// The runtime information supplied to a program by its platform.
/// </summary>
/// <remarks>All values are null for a plain program.</remarks>
public interface IProgramRuntime
{
    /// <summary>Gets whether the program has a control-plane endpoint.</summary>
    bool IsManaged { get; }

    /// <summary>Gets the absolute control-plane endpoint.</summary>
    Uri? ControlPlaneEndpoint { get; }

    /// <summary>Gets the path to the bootstrap credential file, when supplied.</summary>
    string? BootstrapTokenPath { get; }

    /// <summary>Gets the path to the trust bundle, when supplied.</summary>
    string? TrustBundlePath { get; }

    /// <summary>Gets the full resource identifier.</summary>
    string? Resource { get; }

    /// <summary>Gets the platform running the program.</summary>
    string? Platform { get; }

    /// <summary>Gets the program's tier, when supplied.</summary>
    string? Tier { get; }

    /// <summary>Gets the tier revision, when supplied.</summary>
    string? Revision { get; }

    /// <summary>Gets the application name supplied by the platform.</summary>
    string? Application { get; }

    /// <summary>Gets the environment name resolved by <see cref="AppEnvironment"/>.</summary>
    string? Environment { get; }
}
