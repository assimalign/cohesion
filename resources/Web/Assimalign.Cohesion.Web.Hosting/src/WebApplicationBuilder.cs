using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;

using Assimalign.Cohesion.Configuration;
using Assimalign.Cohesion.Configuration.CommandLine;
using Assimalign.Cohesion.Configuration.Json;
using Assimalign.Cohesion.DependencyInjection;
using Assimalign.Cohesion.FileSystem;
using Assimalign.Cohesion.Hosting;
using Assimalign.Cohesion.Hosting.Internal;
using Assimalign.Cohesion.Http;
using Assimalign.Cohesion.Http.Connections;
using Assimalign.Cohesion.Logging;
using Assimalign.Cohesion.Web.Hosting.Internal;

namespace Assimalign.Cohesion.Web.Hosting;

/// <summary>
/// Composes a Web application. Every dependency the application runs with is a registration in
/// <see cref="Services"/>: lifecycle services (<see cref="IHostService"/>), servers
/// (<see cref="IWebApplicationServer"/>), request features (<see cref="IHttpFeature"/>), HTTP exchange
/// interceptors (<see cref="IHttpExchangeInterceptor"/>), middleware (<see cref="IWebApplicationMiddleware"/>),
/// and settings (<see cref="IWebApplicationSetting"/>).
/// </summary>
/// <remarks>
/// The explicit <see cref="IWebApplicationBuilder"/> members let feature libraries compose the
/// application without a dependency on the container. Register lifecycle services with
/// <c>builder.Services.AddSingleton&lt;IHostService&gt;(...)</c>.
/// <see cref="Build"/> closes service and configuration provider registration, logging, server
/// configuration, pipeline replacement and the event forwarding flag. It creates the provider
/// once and resolves the lifecycle services. Servers resolve at host start and features at
/// pipeline build. The default server resolves HTTP exchange interceptors once when it is created.
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("WebApplicationBuilder")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
public sealed class WebApplicationBuilder : IWebApplicationBuilder, IHostBuilder
{
    private readonly WebApplicationOptions _options;
    private readonly WebApplicationContext _context;
    private IWebApplicationPipeline? _pipeline;
    private bool _isBuilt;

    // CreateBuilder(args) is the application entry point: it composes the default configuration
    // and, for a plain application, the default listener (see ApplyDefaultEndpoints).
    private readonly bool _isEntryPoint;

    internal bool IsBuilt => _isBuilt;

    internal void OwnEndpointCertificate(X509Certificate2 certificate) => _context.EndpointCertificates.Add(certificate);

    /// <summary>
    /// Gets the number of application features the built pipeline stamps onto every exchange; zero
    /// until the pipeline is built (see <see cref="WebApplicationContext.StampedFeatureCount"/>).
    /// </summary>
    internal int StampedFeatureCount => _context.StampedFeatureCount;

    /// <summary>
    /// Gets or sets the endpoint a plain entry-point application binds when neither its code nor
    /// its configuration declares a listener. Tests substitute an ephemeral port.
    /// </summary>
    internal IPEndPoint DevelopmentEndPoint { get; set; } = HttpServerConfiguration.DevelopmentEndPoint;

    // Tests isolate publication and the stale folder sweep from the user's run directory.
    internal string? DevelopmentFilesDirectory { get; set; }

    internal WebDevelopmentFilePublisher? DevelopmentFilePublisher { get; private set; }

    /// <summary>
    /// Creates a builder with the supplied host options and an empty configuration.
    /// </summary>
    /// <param name="options">The host options.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    public WebApplicationBuilder(WebApplicationOptions options)
        : this(options, args: null)
    {
    }

    internal WebApplicationBuilder(WebApplicationOptions options, string[]? args)
    {
        ArgumentNullException.ThrowIfNull(options);

        _options = options;
        string contentRootPath = ResolveContentRoot(options.ContentRootPath);
        Environment = new HostEnvironment(options.Environment!)
        {
            ContentRootPath = FileSystemPath.Parse(contentRootPath),
        };
        Configuration = new ConfigurationManager();
        if (args is not null)
        {
            _isEntryPoint = true;
            AddDefaultConfiguration(args, contentRootPath);
        }

        Logging = new LoggerFactoryBuilder();
        Services = new ServiceProviderBuilder(new ServiceProviderOptions
        {
            EnableDynamicCode = false,
            ValidateOnBuild = true,
            ValidateScopes = true,
        });
        Server = new WebApplicationServerBuilder(this);

        _context = new WebApplicationContext
        {
            ContentRootPath = Environment.ContentRootPath,
            WebRootPath = ResolveWebRoot(contentRootPath, options.WebRootPath),
        };
    }

    /// <summary>
    /// Gets the host environment shared with the built application.
    /// </summary>
    public HostEnvironment Environment { get; }

    /// <summary>
    /// Gets the builder for the application's servers and default listener.
    /// </summary>
    /// <remarks>
    /// After <see cref="Build"/>, changing server settings or adding a server throws
    /// <see cref="InvalidOperationException"/>.
    /// </remarks>
    public WebApplicationServerBuilder Server { get; }

    /// <summary>
    /// Gets the application's service registrations.
    /// </summary>
    /// <remarks>
    /// <see cref="Build"/> closes registration. A later registration throws <see cref="InvalidOperationException"/>.
    /// Register factories or instances because the provider runs without dynamic code.
    /// The application disposes factory products. Callers retain ownership of instances.
    /// <see cref="Build"/> resolves lifecycle services once, in registration order. Their
    /// factories can resolve <see cref="IWebApplicationContext"/> from the provider.
    /// </remarks>
    public ServiceProviderBuilder Services { get; }

    /// <summary>
    /// Gets the configuration manager that loads each provider as it is added.
    /// </summary>
    /// <remarks>
    /// <see cref="Build"/> closes provider registration. A later <c>AddProvider</c> call throws
    /// <see cref="InvalidOperationException"/>. Values remain readable through the same manager.
    /// </remarks>
    public ConfigurationManager Configuration { get; }

    /// <summary>
    /// Gets the builder for the application's logger factory.
    /// </summary>
    /// <remarks>
    /// <see cref="Build"/> creates the logger factory once and registers it as <see cref="ILoggerFactory"/>.
    /// The <see cref="LoggerFactoryBuilder"/> refuses further changes.
    /// </remarks>
    public LoggerFactoryBuilder Logging { get; }

    /// <summary>
    /// Gets or sets whether an entry-point application forwards Web and HTTP transport events
    /// to its configured logging providers. Defaults to true.
    /// </summary>
    /// <remarks>
    /// Applies only to CreateBuilder(args). An application-registered forwarder takes precedence.
    /// Forwarding adds no provider or filter rule. EventSource listeners observe the whole process;
    /// concurrent entry-point applications can therefore forward the same event more than once.
    /// Set this flag before calling <see cref="Build"/>.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The flag is set after the builder has been consumed.</exception>
    public bool EnableEventSourceForwarding
    {
        get;
        set
        {
            InvalidOperationException.ThrowIf(_isBuilt, ErrorMessages.ApplicationAlreadyBuilt);
            field = value;
        }
    } = true;

    /// <summary>
    /// Closes registration and builds the application.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Once validation and default endpoint selection succeed, this call consumes the builder
    /// even if construction fails. It closes service and configuration provider registration,
    /// logging, the server builder, pipeline replacement and <see cref="EnableEventSourceForwarding"/>.
    /// Middleware can still be added to the application until its pipeline is built.
    /// </para>
    /// <para>
    /// Every request feature must be registered as an <see cref="IHttpFeature"/> singleton, the way
    /// <c>IWebApplicationBuilder.AddFeature</c> and the feature packages' <c>builder.Services.Add&lt;Feature&gt;</c>
    /// verbs register it: the host stamps the same instances onto every exchange, and middleware reads
    /// them while the pipeline is composed. A scoped or transient <see cref="IHttpFeature"/> registration,
    /// a registration under a contract derived from <see cref="IHttpFeature"/>, or an
    /// <see cref="IHttpFeature"/> instance or implementation type that is <see cref="IDisposable"/> or
    /// <see cref="IAsyncDisposable"/> fails the build. A disposable feature a factory registration produces
    /// is rejected when the pipeline is built, because the product exists only once it is resolved.
    /// HTTP exchange interceptors must be registered as <see cref="IHttpExchangeInterceptor"/> singletons:
    /// the default listener shares each instance across all connections. A scoped or transient
    /// registration, or a registration under a narrower interceptor service type, fails the build.
    /// </para>
    /// </remarks>
    /// <returns>The built application.</returns>
    /// <exception cref="InvalidOperationException">
    /// The builder was already consumed, the options request concurrent service start or stop,
    /// or a lifecycle service registration produced <see langword="null"/>. A request feature
    /// registration also fails if it is not a singleton, uses a narrower service type than
    /// <see cref="IHttpFeature"/> or has a disposable instance or implementation type. Each feature
    /// error names the registration's position in <see cref="Services"/>. An
    /// <see cref="IHttpExchangeInterceptor"/> registration with a non-singleton lifetime or a narrower
    /// service type is also rejected with its registration position.
    /// </exception>
    /// <exception cref="AggregateException">Construction and disposal of owned services both failed.</exception>
    public WebApplication Build()
    {
        InvalidOperationException.ThrowIf(_isBuilt, ErrorMessages.ApplicationAlreadyBuilt);
        InvalidOperationException.ThrowIf(
            _options.StartServicesConcurrently || _options.StopServicesConcurrently,
            ErrorMessages.ConcurrentLifecycleUnsupported);

        ValidateFeatureRegistrations();
        ValidateInterceptorRegistrations();

        ApplyDefaultEndpoints();

        _isBuilt = true;
        try
        {
            IConfiguration configuration = ((IConfigurationBuilder)Configuration).Build();
            var applicationOptions = new WebApplicationOptions
            {
                Environment = _options.Environment,
                ShutdownTimeout = _options.ShutdownTimeout,
                StartupTimeout = _options.StartupTimeout,
            };
            DevelopmentFilePublisher = _isEntryPoint && Environment.IsLocal()
                && HttpServerConfiguration.IsDevelopmentFilesEnabled(configuration)
                && (DevelopmentFilesDirectory ?? DevelopmentDirectory.DefaultRoot) is { } directory
                ? new WebDevelopmentFilePublisher(directory) : null;
            WebApplication app = new WebApplication(_context, applicationOptions, DevelopmentFilePublisher);

            Services.AddSingleton<IHostEnvironment>(Environment);
            Services.AddSingleton<IConfiguration>(configuration);
            if (_isEntryPoint && EnableEventSourceForwarding && !Logging.HasForwarders)
            {
                var forwarding = new EventSourceForwardingOptions();
                forwarding.Sources.Clear();
                forwarding.Sources.Add("Assimalign.Cohesion.Web.");
                forwarding.Sources.Add("Assimalign.Cohesion.Http.Connections");
                Logging.AddEventSourceForwarding(forwarding);
            }

            if (_isEntryPoint && Environment.IsLocal() && AppEnvironment.Current is null && !Logging.HasProviders)
            {
                Logging.AddProvider(new ConsoleLoggerProvider());
                Logging.AddRule("Assimalign.Cohesion.Web.Routing", LogLevel.Debug);
            }

            ILoggerFactory loggerFactory = Logging.Build();
            _context.RegisterForDisposal(loggerFactory);
            Services.AddSingleton<ILoggerFactory>(loggerFactory);
            Services.AddSingleton<IWebApplicationContext>(_context);
            Services.AddSingleton<IWebApplicationPipelineBuilder>(app);
            Services.AddSingleton<IWebApplicationPipeline>(serviceProvider => _pipeline is null
                ? serviceProvider.GetRequiredService<IWebApplicationPipelineBuilder>().Build()
                : new BorrowedWebApplicationPipeline(_pipeline));

            _context.SetServiceProvider(((IServiceProviderBuilder)Services).Build());
            // Materializes the lifecycle services once, in registration order, against the final
            // context. Servers resolve later, at host start, after the pipeline is composed.
            _context.ResolveApplicationServices();
            return app;
        }
        catch (Exception exception)
        {
            // A failure before the provider build must also close service registration.
            ((ServiceContainer)Services.Container).MakeReadOnly();

            // The provider owns every service a factory created before the failure.
            try
            {
                Task.Run(() => _context.DisposeServiceProviderAsync().AsTask()).GetAwaiter().GetResult();
            }
            catch (Exception disposalException)
            {
                throw new AggregateException(exception, disposalException);
            }

            throw;
        }
    }

    // An entry-point application (CreateBuilder(args)) that configured no listener and registered
    // no custom server serves the Http:Endpoints section, or, when that section is empty, the http
    // endpoint its platform assigned it in the runtime contract (an in-process gateway assigns each
    // resource its own port), else the loopback development endpoint, so `dotnet run` answers
    // instead of running without a listener. Explicit compositions (CreateBuilder(options), a
    // UseServer/UseConfiguration call, a custom server) are left exactly as composed.
    private void ApplyDefaultEndpoints()
    {
        if (!_isEntryPoint || Server.HasListenerConfiguration)
        {
            return;
        }

        int servers = 0;
        foreach (ServiceDescriptor descriptor in Services.Container)
        {
            if (descriptor.ServiceType == typeof(IWebApplicationServer))
            {
                servers++;
            }
        }

        // The first registration is the default server itself.
        if (servers > 1)
        {
            return;
        }

        Server.UseDefaultEndpoints(Configuration, HttpServerConfiguration.GetPlatformEndPoint() ?? DevelopmentEndPoint);
    }

    // Owner decision 35 (#1380): a request feature is an IHttpFeature singleton. The pipeline stamps
    // one snapshot of the IHttpFeature aggregate onto every exchange, and composition-time readers
    // (UseRouting, UseAntiforgery, the OpenAPI document) resolve the aggregate from the root provider.
    // One scoped item makes the whole aggregate unresolvable from the root, and a transient item hands
    // each reader its own instance, so routes mapped into one router are served by another. A
    // registration under a narrower contract (IRouterFeature, say) never joins the aggregate, so it is
    // never stamped. An exchange disposes the disposable features it carries when it ends, so a
    // disposable feature, stamped as one shared instance, would be disposed after its first request.
    // The provider's own validation sees none of these: this module registers factories and
    // instances, whose lifetimes and products it does not inspect. The disposal check here covers the
    // registrations that carry their product's type in the descriptor (an instance, as AddFeature(instance)
    // and every static-factory verb register, or an implementation type); a factory's product exists only
    // once it is resolved, so WebApplication's pipeline build checks it. Checked before the build adds its
    // own registrations, so a rejected build leaves the builder as the caller composed it.
    private void ValidateFeatureRegistrations()
    {
        int index = 0;
        foreach (ServiceDescriptor descriptor in Services.Container)
        {
            if (descriptor.ServiceType == typeof(IHttpFeature))
            {
                if (descriptor.Lifetime != ServiceLifetime.Singleton)
                {
                    throw new InvalidOperationException(
                        string.Format(CultureInfo.CurrentCulture, ErrorMessages.RequestFeatureLifetimeInvalid, DescribeRegistration(descriptor, index), descriptor.Lifetime));
                }

                if (IsDisposableImplementation(descriptor))
                {
                    string name = descriptor.ImplementationInstance is IHttpFeature feature ? $" '{feature.Name}'" : string.Empty;
                    throw new InvalidOperationException(
                        string.Format(CultureInfo.CurrentCulture, ErrorMessages.RequestFeatureRegistrationDisposable, name, DescribeRegistration(descriptor, index)));
                }
            }
            else if (typeof(IHttpFeature).IsAssignableFrom(descriptor.ServiceType))
            {
                throw new InvalidOperationException(
                    string.Format(CultureInfo.CurrentCulture, ErrorMessages.RequestFeatureServiceTypeInvalid, DescribeRegistration(descriptor, index), descriptor.ServiceType.FullName));
            }

            index++;
        }
    }

    // A listener shares stateless interceptor instances across every connection. Only registrations
    // under the aggregate's exact contract reach it, and factory lifetimes escape DI validation.
    // Check before adding build-owned registrations or making the container read-only.
    private void ValidateInterceptorRegistrations()
    {
        int index = 0;
        foreach (ServiceDescriptor descriptor in Services.Container)
        {
            if (descriptor.ServiceType == typeof(IHttpExchangeInterceptor))
            {
                if (descriptor.Lifetime != ServiceLifetime.Singleton)
                {
                    throw new InvalidOperationException(
                        string.Format(CultureInfo.CurrentCulture, ErrorMessages.HttpInterceptorLifetimeInvalid, DescribeRegistration(descriptor, index), descriptor.Lifetime));
                }
            }
            else if (typeof(IHttpExchangeInterceptor).IsAssignableFrom(descriptor.ServiceType))
            {
                throw new InvalidOperationException(
                    string.Format(CultureInfo.CurrentCulture, ErrorMessages.HttpInterceptorServiceTypeInvalid, DescribeRegistration(descriptor, index), descriptor.ServiceType.FullName));
            }

            index++;
        }
    }

    private static bool IsDisposableImplementation(ServiceDescriptor descriptor)
    {
        if (descriptor.ImplementationInstance is { } instance)
        {
            return instance is IDisposable or IAsyncDisposable;
        }

        return descriptor.ImplementationType is { } type
            && (typeof(IDisposable).IsAssignableFrom(type) || typeof(IAsyncDisposable).IsAssignableFrom(type));
    }

    private static string DescribeRegistration(ServiceDescriptor descriptor, int index)
    {
        string implementation = descriptor.ImplementationType?.FullName
            ?? descriptor.ImplementationInstance?.GetType().FullName
            ?? "created by a factory";

        return $"builder.Services[{index}] ({descriptor.Lifetime} {descriptor.ServiceType.Name}, implementation {implementation})";
    }

    // The explicit option wins, then the application's base directory (where the SDK copies
    // appconfig*.json and wwwroot).
    private static string ResolveContentRoot(FileSystemPath? configured)
    {
        if (configured is { IsEmpty: false } contentRoot)
        {
            return System.IO.Path.GetFullPath(contentRoot.ToString());
        }

        return AppContext.BaseDirectory;
    }

    // A configured web root is resolved against the content root and kept even when it does not
    // exist yet (the static-files middleware then serves nothing). Without one, wwwroot under the
    // content root is the web root only when that directory exists. The content root itself is
    // never a web root: it holds appconfig*.json and the application's binaries.
    private static FileSystemPath? ResolveWebRoot(string contentRootPath, FileSystemPath? configured)
    {
        if (configured is { IsEmpty: false } webRoot)
        {
            string path = webRoot.ToString();
            return FileSystemPath.Parse(System.IO.Path.IsPathRooted(path)
                ? System.IO.Path.GetFullPath(path)
                : System.IO.Path.GetFullPath(System.IO.Path.Combine(contentRootPath, path)));
        }

        // Explicit branches: FileSystemPath converts implicitly from string, so "cond ? path : null"
        // would type as FileSystemPath and turn the null into an empty (non-null) path.
        string defaultWebRoot = System.IO.Path.Combine(contentRootPath, "wwwroot");
        if (!Directory.Exists(defaultWebRoot))
        {
            return null;
        }

        return FileSystemPath.Parse(defaultWebRoot);
    }

    private void AddDefaultConfiguration(string[] args, string contentRootPath)
    {
        var contentRoot = new PhysicalFileSystem(new PhysicalFileSystemOptions
        {
            Root = contentRootPath,
            IsReadOnly = true,
        });

        Configuration
            .AddJsonFile(contentRoot, "appconfig.json", optional: true)
            .AddJsonFile(
                contentRoot,
                $"appconfig.{Environment.Name}.json",
                optional: true)
            .AddEnvironmentVariables("COHESION_CONFIG__")
            .AddCommandLine(args);
    }

    IWebApplication IWebApplicationBuilder.Build()
    {
        return Build();
    }
    IHost IHostBuilder.Build()
    {
        return Build();
    }
    IWebApplicationBuilder IWebApplicationBuilder.AddServer(IWebApplicationServer server)
    {
        ArgumentNullException.ThrowIfNull(server);

        Services.AddSingleton<IWebApplicationServer>(server);
        return this;
    }

    IWebApplicationBuilder IWebApplicationBuilder.AddServer(Func<IWebApplicationContext, IWebApplicationServer> server)
    {
        ArgumentNullException.ThrowIfNull(server);

        Services.AddSingleton<IWebApplicationServer>(_ => server.Invoke(_context)
            ?? throw new InvalidOperationException(ErrorMessages.ApplicationServerFactoryResultNull));
        return this;
    }

    IWebApplicationBuilder IWebApplicationBuilder.AddPipeline(IWebApplicationPipeline pipeline)
    {
        InvalidOperationException.ThrowIf(_isBuilt, ErrorMessages.ApplicationAlreadyBuilt);
        ArgumentNullException.ThrowIfNull(pipeline);

        // A single replacement for the default pipeline, not a registration: the hosted
        // IWebApplicationPipeline registered at Build serves it.
        _pipeline = pipeline;
        return this;
    }

    IWebApplicationBuilder IWebApplicationBuilder.AddFeature(IHttpFeature feature)
    {
        ArgumentNullException.ThrowIfNull(feature);

        Services.AddSingleton<IHttpFeature>(feature);
        return this;
    }

    IWebApplicationBuilder IWebApplicationBuilder.AddFeature(Func<IWebApplicationContext, IHttpFeature> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        Services.AddSingleton<IHttpFeature>(_ => configure.Invoke(_context)
            ?? throw new InvalidOperationException(ErrorMessages.ApplicationFeatureFactoryResultNull));
        return this;
    }

    IWebApplicationBuilder IWebApplicationBuilder.AddSetting(IWebApplicationSetting setting)
    {
        ArgumentNullException.ThrowIfNull(setting);

        Services.AddSingleton<IWebApplicationSetting>(setting);
        return this;
    }

    IWebApplicationBuilder IWebApplicationBuilder.AddSetting(Func<IWebApplicationContext, IWebApplicationSetting> setting)
    {
        ArgumentNullException.ThrowIfNull(setting);

        Services.AddSingleton<IWebApplicationSetting>(_ => setting.Invoke(_context)
            ?? throw new InvalidOperationException(ErrorMessages.ApplicationSettingFactoryResultNull));
        return this;
    }

    private sealed class DebugView
    {
        private readonly WebApplicationBuilder _target;

        public DebugView(WebApplicationBuilder value)
        {
            _target = value;
        }

        public HostEnvironment Environment => _target.Environment;
        public WebApplicationServerBuilder Server => _target.Server;
        public ServiceProviderBuilder Services => _target.Services;
        public ConfigurationManager Configuration => _target.Configuration;
        public LoggerFactoryBuilder Logging => _target.Logging;
        public bool EnableEventSourceForwarding => _target.EnableEventSourceForwarding;
    }
}
