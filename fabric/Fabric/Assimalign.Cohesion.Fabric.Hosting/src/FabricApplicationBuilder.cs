using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Threading.Tasks;

using Assimalign.Cohesion.Configuration;
using Assimalign.Cohesion.Configuration.Json;
using Assimalign.Cohesion.DependencyInjection;
using Assimalign.Cohesion.Fabric.ResourceModel;
using Assimalign.Cohesion.FileSystem;
using Assimalign.Cohesion.Hosting;
using Assimalign.Cohesion.Logging;

namespace Assimalign.Cohesion.Fabric.Hosting;

/// <summary>
/// Records the declarations and dependencies of one application.
/// </summary>
public sealed class FabricApplicationBuilder : FabricApplicationResourceCollection, IFabricApplicationBuilder
{
    private readonly HostEnvironment _hostEnvironment;
    private readonly PhysicalFileSystem _contentRoot;

    internal FabricApplicationBuilder(string name, FabricApplicationTarget[] targetPlatforms)
    {
        Name = name;
        TargetPlatforms = Array.AsReadOnly(targetPlatforms);
        Environment = CreateEnvironmentSection();
        Authorization = CreateAuthorizationSection();
        Services = new ServiceProviderBuilder(new ServiceProviderOptions
        {
            EnableDynamicCode = false,
            ValidateOnBuild = true,
            ValidateScopes = true,
        });
        var root = FileSystemPath.Parse(AppEnvironment.GetValue(AppEnvironment.Variables.ContentRoot) ?? AppContext.BaseDirectory);
        _hostEnvironment = new HostEnvironment(AppEnvironment.GetValue(AppEnvironment.Variables.Environment) ?? "production")
        {
            ContentRootPath = root,
        };
        _contentRoot = new PhysicalFileSystem(new PhysicalFileSystemOptions { Root = root, IsReadOnly = true });
        Configuration = new ConfigurationManager();
        Logging = new LoggerFactoryBuilder();

        try
        {
            Configuration
                .AddJsonFile(_contentRoot, "appsettings.json", optional: true)
                .AddJsonFile(_contentRoot, $"appsettings.{_hostEnvironment.Name}.json", optional: true)
                .AddEnvironmentVariables("COHESION_CONFIG__");
        }
        catch
        {
            using (_contentRoot)
            {
                Configuration.Dispose();
            }
            throw;
        }
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public IReadOnlyList<FabricApplicationTarget> TargetPlatforms { get; }

    /// <inheritdoc />
    public EnvironmentSection Environment { get; }

    /// <inheritdoc />
    public AuthorizationSection Authorization { get; }

    /// <inheritdoc />
    protected override string ApplicationName => Name;

    /// <inheritdoc />
    protected override IReadOnlyList<FabricApplicationTarget> ApplicationTargets => TargetPlatforms;

    /// <inheritdoc />
    protected override AuthorizationSection ApplicationAuthorization => Authorization;

    ResourceIdentity IFabricApplicationBuilder.Declare(ResourceTypeName type, string name,
        ResourceDeclaration declaration, IResourceDeclarationInitializer? defaults, FabricApplicationTarget onlyOn, bool runsPrivileged)
        => Declare(type, name, declaration, defaults, onlyOn, runsPrivileged);

    /// <summary>
    /// Gets the application's service registrations. Register runners and their dependencies with
    /// factories or instances. Registration closes when the application is built.
    /// </summary>
    public ServiceProviderBuilder Services { get; }

    /// <summary>
    /// Gets the host configuration. Optional appsettings files are loaded from the content root,
    /// followed by variables prefixed with <c>COHESION_CONFIG__</c>.
    /// </summary>
    public ConfigurationManager Configuration { get; }

    /// <summary>
    /// Gets the logging builder used to create the application's logger factory.
    /// </summary>
    public LoggerFactoryBuilder Logging { get; }

    /// <summary>
    /// Reports a compiler error for a declaration made without a section.
    /// </summary>
    /// <param name="name">The name to use.</param>
    /// <param name="declaration">The declaration to apply.</param>
    [Obsolete("A resource is declared through its section: app.Web.Add<Projects.X>(name, new() { ... }), "
        + "app.Database.Add<Projects.X>(name, new() { ... }), app.Networking.AddExposure(name, new() { ... }).",
        true)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void Add(string name, object declaration)
    {
    }

    /// <summary>
    /// Validates the declarations, closes service registration, and builds the fabric application.
    /// </summary>
    /// <returns>The built application.</returns>
    /// <exception cref="InvalidOperationException">The builder has already built, a declaration was left unused, or a role grants nothing.</exception>
    public FabricApplication Build()
    {
        CloseDeclarations();
        IServiceProvider? provider = null;
        ILoggerFactory? loggerFactory = null;
        try
        {
            ValidateDeclarations();

            loggerFactory = Logging.Build();
            Services.AddSingleton<IHostEnvironment>(_hostEnvironment);
            Services.AddSingleton<IConfiguration>(Configuration);
            Services.AddSingleton<ILoggerFactory>(loggerFactory);
            (Services.Container as ServiceContainer)?.MakeReadOnly();
            provider = ((IServiceProviderBuilder)Services).Build();
            return new FabricApplication(new FabricApplicationContext(
                this, provider, _hostEnvironment, loggerFactory, _contentRoot, DescribeResources()));
        }
        catch (Exception failure)
        {
            (Services.Container as ServiceContainer)?.MakeReadOnly();
            try
            {
                Task.Run(async () => await FabricApplicationContext.DisposeCompositionAsync(
                    provider, loggerFactory, Configuration, _contentRoot).ConfigureAwait(false)).GetAwaiter().GetResult();
            }
            catch (Exception cleanupFailure)
            {
                throw new AggregateException(failure, cleanupFailure);
            }
            throw;
        }
    }

    IFabricApplication IFabricApplicationBuilder.Build() => Build();

    /// <summary>
    /// Gets the number of resources recorded by the builder.
    /// </summary>
    /// <remarks>For verification tools that inspect the builder’s recorded state.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public int Count => ResourceCount;

    /// <summary>
    /// Formats the recorded declaration for the named resource.
    /// </summary>
    /// <param name="name">The name to use.</param>
    /// <returns>The formatted description.</returns>
    /// <exception cref="InvalidOperationException">The name does not identify exactly one declaration.</exception>
    /// <remarks>For verification tools that inspect the builder’s recorded state.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public string Describe(string name) => DescribeResource(name);
}
