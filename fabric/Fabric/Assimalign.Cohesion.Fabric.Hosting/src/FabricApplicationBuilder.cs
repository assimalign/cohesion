using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceModel;
using Assimalign.Cohesion.Configuration;
using Assimalign.Cohesion.Configuration.Json;
using Assimalign.Cohesion.DependencyInjection;
using Assimalign.Cohesion.FileSystem;
using Assimalign.Cohesion.Hosting;
using Assimalign.Cohesion.Logging;

using ErrorMessages = Assimalign.Cohesion.Fabric.Hosting.ErrorMessages;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Records the declarations and dependencies of one application.
/// </summary>
public sealed class FabricApplicationBuilder : IFabricApplicationBuilder
{
    private readonly List<DeclarationContext> _resources = new();
    private readonly Dictionary<ResourceDeclaration, string> _waiting = new();
    private readonly Dictionary<string, string> _claims = new();
    private readonly HostEnvironment _hostEnvironment;
    private readonly PhysicalFileSystem _contentRoot;
    private int _isBuilt;

    internal FabricApplicationBuilder(string name, Platform[] targetPlatforms)
    {
        Services = new ServiceProviderBuilder(new ServiceProviderOptions
        {
            EnableDynamicCode = false,
            ValidateOnBuild = true,
            ValidateScopes = true,
        });
        Name = name;
        TargetPlatforms = Array.AsReadOnly(targetPlatforms);
        Environment = new EnvironmentSection(this);
        Authorization = new AuthorizationSection(this);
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
    /// Gets the application name.
    /// </summary>
    public string Name { get; }
    /// <summary>
    /// Gets the fixed list of target platforms.
    /// </summary>
    public IReadOnlyList<Platform> TargetPlatforms { get; }

    /// <summary>
    /// Gets the section that declares environment and application dependencies.
    /// </summary>
    public EnvironmentSection Environment { get; }

    /// <summary>
    /// Gets the section for application-level roles and assignments.
    /// </summary>
    public AuthorizationSection Authorization { get; }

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
        if (Interlocked.Exchange(ref _isBuilt, 1) != 0)
        {
            throw new InvalidOperationException(ErrorMessages.ApplicationAlreadyBuilt);
        }
        IServiceProvider? provider = null;
        ILoggerFactory? loggerFactory = null;
        try
        {
            if (_waiting.Count > 0)
            {
                var (declaration, resource) = _waiting.First();
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.UnusedDeclaration, declaration.GetDeclarationTypeName(), resource));
            }
            Authorization.RefuseRolesOfAbsentAreas([.. _resources.Select(resource => resource.Identity.Type)]);

            loggerFactory = Logging.Build();
            Services.AddSingleton<IHostEnvironment>(_hostEnvironment);
            Services.AddSingleton<IConfiguration>(Configuration);
            Services.AddSingleton<ILoggerFactory>(loggerFactory);
            (Services.Container as ServiceContainer)?.MakeReadOnly();
            provider = ((IServiceProviderBuilder)Services).Build();
            return new FabricApplication(new FabricApplicationContext(this, provider, _hostEnvironment, loggerFactory, _contentRoot));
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

    internal (ResourceIdentity Identity, string Description)[] DescribeResources()
        => _resources.Select(resource => (resource.Identity, resource.Describe())).ToArray();

    /// <summary>
    /// Gets the number of resources recorded by the builder.
    /// </summary>
    /// <remarks>For verification tools that inspect the builder’s recorded state.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public int Count => _resources.Count;
    /// <summary>
    /// Formats the recorded declaration for the named resource.
    /// </summary>
    /// <param name="name">The name to use.</param>
    /// <returns>The formatted description.</returns>
    /// <exception cref="InvalidOperationException">The name does not identify exactly one declaration.</exception>
    /// <remarks>For verification tools that inspect the builder’s recorded state.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public string Describe(string name) => _resources.Single(r => r.Identity.Name.Value == name).Describe();

    void IFabricApplicationBuilder.RefuseAfterBuild(string what)
    {
        if (Volatile.Read(ref _isBuilt) != 0)
        {
            throw new InvalidOperationException(
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.DeclarationAfterBuild, what));
        }
    }

    void IFabricApplicationBuilder.Wait(ResourceDeclaration declaration, string resource)
    {
        ((IFabricApplicationBuilder)this).RefuseAfterBuild($"The declaration that refers to '{resource}'");
        _waiting.TryAdd(declaration, resource);
    }

    void IFabricApplicationBuilder.Arrived(ResourceDeclaration declaration) => _waiting.Remove(declaration);

    string? IFabricApplicationBuilder.Claim(string key, string holder) => _claims.TryAdd(key, holder) ? null : _claims[key];

    ResourceIdentity IResourceScope.Declare(
        ResourceTypeName type, string name, ResourceDeclaration declaration, IResourceDeclarationDefaults? defaults)
        => Declare(type, name, declaration, defaults, onlyOn: null, runsPrivileged: false);

    ResourceIdentity IFabricApplicationBuilder.Declare(ResourceTypeName type, string name,
        ResourceDeclaration declaration, IResourceDeclarationDefaults? defaults, Platform onlyOn, bool runsPrivileged)
        => Declare(type, name, declaration, defaults, onlyOn, runsPrivileged);

    private ResourceIdentity Declare(ResourceTypeName type, string name, ResourceDeclaration declaration,
        IResourceDeclarationDefaults? defaults, Platform? onlyOn, bool runsPrivileged)
    {
        ((IFabricApplicationBuilder)this).RefuseAfterBuild($"The declaration of '{name}'");
        Names.Check(name, "a resource name");
        if (declaration is null)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.NullDeclaration, name));
        }
        declaration.Arrived();
        if (_resources.Exists(other => other.Identity.Type == type && other.Identity.Name.Value == name))
        {
            throw new InvalidOperationException(
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateResourceDeclaration, type, name, Name));
        }
        var identity = new ResourceIdentity(this, null, type, new ResourceName(name), onlyOn);
        var context = new DeclarationContext(this, identity, defaults, runsPrivileged);
        declaration.Declare(context);
        _resources.Add(context);
        return identity;
    }
}
