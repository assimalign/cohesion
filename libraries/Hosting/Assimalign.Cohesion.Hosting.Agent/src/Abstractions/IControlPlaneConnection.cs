namespace Assimalign.Cohesion.Hosting.Agent;

/// <summary>
/// Starts control-plane work for a managed program.
/// </summary>
public interface IControlPlaneConnection
{
    /// <summary>
    /// Requests a connection. Implementations schedule network work in the background so host
    /// startup can proceed independently of control-plane availability.
    /// </summary>
    /// <param name="runtime">The managed program's validated runtime information.</param>
    void BeginConnect(IProgramRuntime runtime);
}
