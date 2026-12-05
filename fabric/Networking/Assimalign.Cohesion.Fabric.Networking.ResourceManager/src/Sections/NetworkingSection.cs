using System;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Fabric;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Declares networking resources in the current resource scope.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the authoring API exposes a concrete section to provide its typed verbs.
public sealed class NetworkingSection
{
    private readonly IFabricResourceCollection _scope;

    internal NetworkingSection(IFabricResourceCollection scope)
    {
        _scope = scope;
    }

    /// <summary>
    /// Declares an exposure.
    /// </summary>
    /// <param name="name">The name of the resource.</param>
    /// <param name="declaration">The declaration of the resource.</param>
    /// <returns>The declared exposure.</returns>
    /// <exception cref="ArgumentException">A declaration argument is invalid.</exception>
    /// <exception cref="FabricDeclarationException">The resource name or a shared declaration value is invalid.</exception>
    /// <exception cref="InvalidOperationException">The declaration is refused in this scope.</exception>
    [OverloadResolutionPriority(1)]
    public Exposure AddExposure(string name, ExposureDeclaration declaration)
        => new(_scope.Declare(Exposure.Type, name, DeclarationCallback.Object(name, declaration)));

    /// <summary>
    /// Declares an exposure.
    /// </summary>
    /// <param name="name">The name of the resource.</param>
    /// <param name="target">The program to expose.</param>
    /// <param name="configure">The callback that configures the resource before it is declared.</param>
    /// <returns>The declared exposure.</returns>
    /// <exception cref="ArgumentException">A declaration argument is invalid.</exception>
    /// <exception cref="FabricDeclarationException">The resource name or a shared declaration value is invalid.</exception>
    /// <exception cref="InvalidOperationException">The declaration is refused in this scope.</exception>
    public Exposure AddExposure(
        string name, ProgramResource target, Action<ExposureDeclaration>? configure = null)
        => new(_scope.Declare(Exposure.Type, name, DeclarationCallback.Run(name, new() { Target = target }, configure)));

    /// <summary>
    /// Declares a gateway.
    /// </summary>
    /// <param name="name">The name of the resource.</param>
    /// <param name="declaration">The declaration of the resource.</param>
    /// <returns>The declared gateway.</returns>
    /// <exception cref="ArgumentException">A declaration argument is invalid.</exception>
    /// <exception cref="FabricDeclarationException">The resource name or a shared declaration value is invalid.</exception>
    /// <exception cref="InvalidOperationException">The declaration is refused in this scope.</exception>
    [OverloadResolutionPriority(1)]
    public Gateway AddGateway(string name, GatewayDeclaration declaration)
        => new(_scope.Declare(Gateway.Type, name, DeclarationCallback.Object(name, declaration)));

    /// <summary>
    /// Declares a gateway.
    /// </summary>
    /// <param name="name">The name of the resource.</param>
    /// <param name="listeners">The gateway's named listeners.</param>
    /// <param name="configure">The callback that configures the resource before it is declared.</param>
    /// <returns>The declared gateway.</returns>
    /// <exception cref="ArgumentException">A declaration argument is invalid.</exception>
    /// <exception cref="FabricDeclarationException">The resource name or a shared declaration value is invalid.</exception>
    /// <exception cref="InvalidOperationException">The declaration is refused in this scope.</exception>
    public Gateway AddGateway(
        string name, DeclarationMap<GatewayListener> listeners, Action<GatewayDeclaration>? configure = null)
        => new(_scope.Declare(
            Gateway.Type, name, DeclarationCallback.Run(name, new() { Listeners = listeners }, configure)));

    /// <summary>
    /// Declares an egress gateway.
    /// </summary>
    /// <param name="name">The name of the resource.</param>
    /// <param name="declaration">The declaration of the resource.</param>
    /// <returns>The declared egress gateway.</returns>
    /// <exception cref="ArgumentException">A declaration argument is invalid.</exception>
    /// <exception cref="FabricDeclarationException">The resource name or a shared declaration value is invalid.</exception>
    /// <exception cref="InvalidOperationException">The declaration is refused in this scope.</exception>
    [OverloadResolutionPriority(1)]
    public EgressGateway AddEgressGateway(string name, EgressGatewayDeclaration declaration)
        => new(_scope.Declare(EgressGateway.Type, name, DeclarationCallback.Object(name, declaration)));

    /// <summary>
    /// Declares an egress gateway.
    /// </summary>
    /// <param name="name">The name of the resource.</param>
    /// <param name="configure">The callback that configures the resource before it is declared.</param>
    /// <returns>The declared egress gateway.</returns>
    /// <exception cref="ArgumentException">A declaration argument is invalid.</exception>
    /// <exception cref="FabricDeclarationException">The resource name or a shared declaration value is invalid.</exception>
    /// <exception cref="InvalidOperationException">The declaration is refused in this scope.</exception>
    public EgressGateway AddEgressGateway(string name, Action<EgressGatewayDeclaration>? configure = null)
        => new(_scope.Declare(EgressGateway.Type, name, DeclarationCallback.Run(name, new(), configure)));

    /// <summary>
    /// Declares an egress rule.
    /// </summary>
    /// <param name="name">The name of the resource.</param>
    /// <param name="declaration">The declaration of the resource.</param>
    /// <returns>The declared egress rule.</returns>
    /// <exception cref="ArgumentException">A declaration argument is invalid.</exception>
    /// <exception cref="FabricDeclarationException">The resource name or a shared declaration value is invalid.</exception>
    /// <exception cref="InvalidOperationException">The declaration is refused in this scope.</exception>
    [OverloadResolutionPriority(1)]
    public EgressRule AddEgressRule(string name, EgressRuleDeclaration declaration)
        => new(_scope.Declare(EgressRule.Type, name, DeclarationCallback.Object(name, declaration)));

    /// <summary>
    /// Declares an egress rule.
    /// </summary>
    /// <param name="name">The name of the resource.</param>
    /// <param name="from">The resource whose outbound traffic is allowed.</param>
    /// <param name="through">The gateway the traffic uses.</param>
    /// <param name="host">The destination host.</param>
    /// <param name="port">The destination port number.</param>
    /// <param name="configure">The callback that configures the resource before it is declared.</param>
    /// <returns>The declared egress rule.</returns>
    /// <exception cref="ArgumentException">A declaration argument is invalid.</exception>
    /// <exception cref="FabricDeclarationException">The resource name or a shared declaration value is invalid.</exception>
    /// <exception cref="InvalidOperationException">The declaration is refused in this scope.</exception>
    public EgressRule AddEgressRule(
        string name,
        PhysicalResource from,
        EgressGateway through,
        PortableValue<string> host,
        int port,
        Action<EgressRuleDeclaration>? configure = null)
        => new(_scope.Declare(
            EgressRule.Type,
            name,
            DeclarationCallback.Run(name, new() { From = from, Through = through, Host = host, Port = port }, configure)));
}
