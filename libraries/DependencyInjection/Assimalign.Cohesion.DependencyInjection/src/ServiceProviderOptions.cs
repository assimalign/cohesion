using System;

namespace Assimalign.Cohesion.DependencyInjection;

/// <summary>
/// Options for configuring various behaviors of the default <see cref="IServiceProvider"/> implementation.
/// </summary>
public class ServiceProviderOptions
{
    // Avoid allocating objects in the default case
    internal static readonly ServiceProviderOptions Default = new();

    /// <summary>
    /// Gets or sets whether service resolvers may be compiled when the runtime supports dynamic code.
    /// </summary>
    /// <remarks>
    /// Defaults to <c>false</c>. The provider interprets service call sites without scheduling
    /// expression or IL compilation. Set this option to <c>true</c> before building the provider
    /// to allow compilation on runtimes that support it. Constructor activation can still use
    /// reflection. Register explicit factories or instances for reflection-free construction.
    /// </remarks>
    public bool EnableDynamicCode { get; set; }

    /// <summary>
    /// <c>true</c> to perform check verifying that scoped services never gets resolved from root provider; otherwise <c>false</c>. Defaults to <c>false</c>.
    /// </summary>
    public bool ValidateScopes { get; set; }
    /// <summary>
    /// <c>true</c> to perform check verifying that all services can be created during <c>BuildServiceProvider</c> call; otherwise <c>false</c>. Defaults to <c>false</c>.
    /// NOTE: this check doesn't verify open generics services.
    /// </summary>
    public bool ValidateOnBuild { get; set; }
}
