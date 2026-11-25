using System;
using System.Globalization;

using Assimalign.Cohesion.Hosting.Agent.Internal;

namespace Assimalign.Cohesion.Hosting.Agent;

/// <summary>
/// Captures a program's environment contract and activates its control-plane connection seam.
/// </summary>
public sealed class KernelAgent : IProgramRuntime
{
    private static readonly KernelAgent _plain = new();

    private KernelAgent() { }

    /// <inheritdoc />
    public bool IsManaged => ControlPlaneEndpoint is not null;

    /// <inheritdoc />
    public Uri? ControlPlaneEndpoint { get; private init; }

    /// <inheritdoc />
    public string? BootstrapTokenPath { get; private init; }

    /// <inheritdoc />
    public string? TrustBundlePath { get; private init; }

    /// <inheritdoc />
    public string? Resource { get; private init; }

    /// <inheritdoc />
    public string? Platform { get; private init; }

    /// <inheritdoc />
    public string? Tier { get; private init; }

    /// <inheritdoc />
    public string? Revision { get; private init; }

    /// <inheritdoc />
    public string? Application { get; private init; }

    /// <inheritdoc />
    public string? Environment { get; private init; }

    /// <summary>
    /// Reads the active program environment through <see cref="AppEnvironment"/>.
    /// </summary>
    /// <returns>The program's immutable runtime information.</returns>
    /// <exception cref="InvalidOperationException">
    /// The control-plane endpoint is malformed or the managed program has no resource identifier.
    /// </exception>
    public static KernelAgent ReadEnvironment()
    {
        string? endpointValue = AppEnvironment.GetValue(AppEnvironment.Variables.ControlPlaneEndpoint);
        if (endpointValue is null)
        {
            return _plain;
        }

        if (!Uri.TryCreate(endpointValue, UriKind.Absolute, out Uri? endpoint) || !endpoint.IsWellFormedOriginalString())
        {
            throw new InvalidOperationException(string.Format(
                CultureInfo.CurrentCulture, ErrorMessages.ControlPlaneEndpointInvalid, AppEnvironment.Variables.ControlPlaneEndpoint));
        }

        string? resource = AppEnvironment.GetValue(AppEnvironment.Variables.Resource);
        if (string.IsNullOrWhiteSpace(resource))
        {
            throw new InvalidOperationException(string.Format(
                CultureInfo.CurrentCulture, ErrorMessages.ManagedResourceMissing, AppEnvironment.Variables.Resource));
        }

        return new KernelAgent
        {
            ControlPlaneEndpoint = endpoint,
            BootstrapTokenPath = AppEnvironment.GetValue(AppEnvironment.Variables.BootstrapTokenPath),
            TrustBundlePath = AppEnvironment.GetValue(AppEnvironment.Variables.TrustBundlePath),
            Resource = resource,
            Platform = AppEnvironment.GetValue(AppEnvironment.Variables.Platform),
            Tier = AppEnvironment.GetValue(AppEnvironment.Variables.Tier),
            Revision = AppEnvironment.GetValue(AppEnvironment.Variables.Revision),
            Application = AppEnvironment.GetValue(AppEnvironment.Variables.Application),
            Environment = AppEnvironment.GetEnvironmentName(),
        };
    }

    /// <summary>
    /// Invokes the control-plane connection seam when the program is managed.
    /// </summary>
    /// <param name="connection">The connection to begin. The default performs no work.</param>
    public void StartConnection(IControlPlaneConnection? connection = null)
    {
        if (IsManaged)
        {
            (connection ?? NoControlPlaneConnection.Instance).BeginConnect(this);
        }
    }
}
