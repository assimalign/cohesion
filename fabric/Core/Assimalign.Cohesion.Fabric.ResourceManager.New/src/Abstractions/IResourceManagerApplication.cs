using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/*
 * Hosting code flow:
 * 
 * ResourceManagerApplicationBuilder builder = ResourceManagerApplication.CreateBuilder(args);
 * 
 * // Add Plaforms
 * builder.Platforms.AddInProcess();
 * builder.Platforms.AddKubernetes();
 * 
 * // Add Providers
 * builder.Providers.AddWebProvider();
 * builder.Providers.AddDatabaseProvider();
 * builder.Providers.AddIdentityHubProvider();
 * 
 * // Addd Foundation - foundation is the root resource model building block resources use
 * builder.Foundation.
 * 
 * builder.Services.
 * builder.Configuration.
 * builder.Logging
 * 
 * ResourceManagerApplication app = builder.Build();
 * 
 * 
 * 
 * // This should pull the platform from either `args` or MSBuild Property. MSBuild example below
 * // <PropertyGroup>
 * //      <CohesionPlatform Condition="'$(Configuraiton)' == 'Debug'">InProcess</CohesionPlatform>
 * //      <CohesionPlatform Condition="'$(Configuraiton)' != 'Debug'">Kubernetes</CohesionPlatform>
 * // </PropertyGroup>
 * app.UsePlatform(); 
 * 
 * 
 * await app.RunAsync();
 * 
 * Start Up Process
 * 1. Identify platform.
 * 2. Deploy foundationaly resources
 * 
 */

/// <summary>
/// Runs the manager and exposes scoped deployment operations.
/// </summary>
public interface IResourceManagerApplication : IResourceManagerOperations
{
    /// <summary>
    /// Gets the state shared by the running resource manager.
    /// </summary>
    IResourceManagerApplicationContext Context { get; }

    /// <summary>
    /// Creates a caller view bound to a credential for the configured access provider.
    /// </summary>
    /// <param name="credential">The credential to check for each operation.</param>
    /// <returns>The operations available to the caller.</returns>
    IResourceManagerOperations AsCaller(string credential);

    /// <summary>
    /// Starts the resource manager.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the start.</param>
    /// <returns>A task that completes when the resource manager has started.</returns>
    Task StartAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Stops the resource manager.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the stop.</param>
    /// <returns>A task that completes when the resource manager has stopped.</returns>
    Task StopAsync(CancellationToken cancellationToken = default);
}
