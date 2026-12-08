using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Configures and builds a Fabric application.
/// </summary>
public interface IApplicationBuilder
{
    /// <summary>
    /// Registers model configuration to run with the application context at its declaration position during build.
    /// </summary>
    /// <param name="configure">The model configuration callback.</param>
    /// <returns>The application builder.</returns>
    IApplicationBuilder ConfigureModel(Action<IApplicationContext, IResourceModelBuilder> configure);

    /// <summary>
    /// Builds the resource model and creates an application ready to start.
    /// </summary>
    /// <returns>The built application.</returns>
    IApplication Build();
}
