namespace Assimalign.Cohesion.Hosting.Agent.Internal;

internal sealed class NoControlPlaneConnection : IControlPlaneConnection
{
    internal static NoControlPlaneConnection Instance { get; } = new();

    private NoControlPlaneConnection() { }

    public void BeginConnect(IProgramRuntime runtime) { }
}
