using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Configuration;
using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Blob;
using Assimalign.Cohesion.Database.Documents;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.DependencyInjection;
using Assimalign.Cohesion.Hosting;
using Assimalign.Cohesion.Logging;

namespace Assimalign.Cohesion.Database.Hosting.Tests;

/// <summary>
/// Verifies the one-shot composition, infrastructure, and ownership boundary.
/// </summary>
public sealed class DatabaseCompositionTests
{
    /// <summary>
    /// Verifies the root's cross-area Build seam remains a parameterless member.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Build: the root seam is parameterless and supplies no construction token")]
    public async Task Build_ThroughParameterlessRootDelegate_ShouldUseNoCancellationToken()
    {
        // Arrange
        IDatabaseApplicationBuilder builder = DatabaseApplication.CreateBuilder();
        int factoryCalls = 0;
        CancellationToken observed = new(canceled: true);
        builder.AddEngine("root", context =>
        {
            factoryCalls++;
            observed = context.BuildCancellationToken;
            return new RecordingEngine("root");
        });
        Func<IDatabaseApplication> build = builder.Build;

        // Act
        await using IDatabaseApplication application = build();

        // Assert
        factoryCalls.ShouldBe(1);
        observed.ShouldBe(CancellationToken.None);
        application.Context.BuildCancellationToken.ShouldBe(CancellationToken.None);
        application.Context.GetEngine("root").Name.ShouldBe("root");
    }

    /// <summary>
    /// Verifies the concrete builder preserves cancellation for both engine-factory contexts.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Build: the concrete token reaches root and hosting engine factories")]
    public async Task Build_WithCancellationToken_ShouldPropagateToBothFactoryContexts()
    {
        // Arrange
        using var cancellation = new CancellationTokenSource();
        DatabaseApplicationBuilder builder = DatabaseApplication.CreateBuilder();
        CancellationToken rootToken = default;
        CancellationToken hostingToken = default;
        ((IDatabaseApplicationBuilder)builder).AddEngine("root", context =>
        {
            rootToken = context.BuildCancellationToken;
            return new RecordingEngine("root");
        });
        builder.AddEngine("hosting", context =>
        {
            hostingToken = context.CancellationToken;
            return new RecordingEngine("hosting");
        });

        // Act
        await using DatabaseApplication application = builder.Build(cancellation.Token);

        // Assert
        rootToken.ShouldBe(cancellation.Token);
        hostingToken.ShouldBe(cancellation.Token);
        application.Context.BuildCancellationToken.ShouldBe(cancellation.Token);
        application.Context.Engines.Count.ShouldBe(2);
    }

    /// <summary>
    /// Verifies hosting composes repeated and unrelated engine models without model-specific branches.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Build: accepts two engines of one model and another model")]
    public async Task Build_WithRepeatedAndDifferentModels_ShouldRetainEveryNamedEngine()
    {
        var builder = DatabaseApplication.CreateBuilder();
        builder.AddSqlEngine("orders", _ => { });
        builder.AddSqlEngine("analytics", _ => { });
        builder.AddDocumentsEngine("catalog", _ => { });

        await using var application = builder.Build();

        application.Context.Engines.Count.ShouldBe(3);
        application.Context.GetEngine("orders").Model.ShouldBe(EngineModel.Sql);
        application.Context.GetEngine("analytics").Model.ShouldBe(EngineModel.Sql);
        application.Context.GetEngine("catalog").Model.ShouldBe(EngineModel.Document);
        foreach (DatabaseEngine engine in application.Context.Engines)
        {
            DatabaseInstance database = await engine.CreateDatabaseAsync("app");
            database.Engine.ShouldBeSameAs(engine);
            engine.TryGetDatabase("app", out DatabaseInstance? found).ShouldBeTrue();
            found.ShouldBeSameAs(database);
        }
    }

    /// <summary>
    /// Verifies that providers load when added, engine factories run once at Build and
    /// registration closes while configuration values remain readable.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Build: Defers engine construction and closes engine, service, provider and logging registration")]
    public async Task Build_WithDeferredFactories_ShouldConstructOnceAndCloseRegistrations()
    {
        // Arrange
        var builder = DatabaseApplication.CreateBuilder([]);
        ConfigurationManager configuration = builder.Configuration;
        ServiceProviderBuilder services = builder.Services;
        LoggerFactoryBuilder logging = builder.Logging;
        var container = (ServiceContainer)services.Container;
        int engineCalls = 0;
        int configurationCalls = 0;
        configuration.AddProvider(_ =>
        {
            configurationCalls++;
            return new TestConfigurationProvider();
        });
        builder.AddEngine("recording-engine", _ =>
        {
            engineCalls++;
            Should.Throw<InvalidOperationException>(() => builder.Build());
            Should.Throw<InvalidOperationException>(() => builder.AddEngine(new RecordingEngine("late")));
            return new RecordingEngine();
        });
        engineCalls.ShouldBe(0);
        configurationCalls.ShouldBe(1);
        configuration["Phase29:Custom"].ShouldBe("custom");
        container.IsReadOnly.ShouldBeFalse();

        // Act
        await using var application = builder.Build();

        // Assert
        engineCalls.ShouldBe(1);
        Should.Throw<InvalidOperationException>(() => configuration.AddProvider(_ =>
        {
            configurationCalls++;
            return new TestConfigurationProvider();
        }));
        configurationCalls.ShouldBe(1);
        container.IsReadOnly.ShouldBeTrue();
        Should.Throw<InvalidOperationException>(() => builder.Build());
        Should.Throw<InvalidOperationException>(() => builder.AddEngine("late", _ => new RecordingEngine("late")));
        Should.Throw<InvalidOperationException>(() => builder.Services.AddSingleton<IHostService>(new RecordingService([])));
        Should.Throw<InvalidOperationException>(() => services.AddSingleton(new Marker()));
        Should.Throw<InvalidOperationException>(() => container.Clear());
        Should.Throw<InvalidOperationException>(() => logging.SetMinimumLevel(LogLevel.Debug));
        application.Context.Configuration.ShouldBeSameAs(configuration);
        application.Configuration["Phase29:Custom"].ShouldBe("custom");
    }

    /// <summary>
    /// Verifies that even the first engine factory sees a configuration closed to new providers.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Build: An engine factory cannot add a configuration provider")]
    public void Build_WhenEngineFactoryAddsProvider_ShouldRejectRegistration()
    {
        // Arrange
        var builder = DatabaseApplication.CreateBuilder();
        using var provider = new TestConfigurationProvider();
        ConfigurationManager? observed = null;
        builder.AddEngine("recording-engine", context =>
        {
            observed = context.Configuration;
            context.Configuration.AddProvider(provider);
            return new RecordingEngine();
        });

        // Act
        Should.Throw<InvalidOperationException>(() => builder.Build());

        // Assert
        observed.ShouldBeSameAs(builder.Configuration);
        provider.LoadCount.ShouldBe(0);
        Should.Throw<InvalidOperationException>(() => builder.Build());
    }

    /// <summary>
    /// Verifies that the application exposes the host objects shared by its context and provider.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Build: The application exposes the host instances used by its context and provider")]
    public async Task Build_WithHostServices_ShouldExposeTheBuiltInstances()
    {
        // Arrange
        var builder = DatabaseApplication.CreateBuilder();

        // Act
        await using DatabaseApplication application = builder.Build();

        // Assert
        application.Environment.ShouldBeSameAs(builder.Environment);
        application.Services.ShouldBeSameAs(application.Context.Services);
        application.Logging.ShouldBeSameAs(application.Services.GetRequiredService<ILoggerFactory>());
        application.Configuration.ShouldBeSameAs(builder.Configuration);
    }

    /// <summary>
    /// Verifies the application reserves the host-level service types it registers itself: a
    /// registration of the environment, the configuration or the logger factory fails Build.
    /// </summary>
    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - Services: rejects registrations of the reserved host-level types")]
    [InlineData(typeof(IHostEnvironment))]
    [InlineData(typeof(IConfiguration))]
    [InlineData(typeof(DatabaseApplicationContext))]
    [InlineData(typeof(IDatabaseApplicationContext))]
    [InlineData(typeof(ILoggerFactory))]
    public void Build_WithReservedServiceRegistration_ShouldReject(Type reserved)
    {
        var builder = DatabaseApplication.CreateBuilder();
        builder.Services.Add(new ServiceDescriptor(reserved, _ => new object(), ServiceLifetime.Singleton));

        var failure = Should.Throw<InvalidOperationException>(() => builder.Build());

        failure.Message.ShouldStartWith($"{reserved.Name} is reserved for the application's own");
        ((ServiceContainer)builder.Services.Container).IsReadOnly.ShouldBeTrue();
    }

    /// <summary>
    /// Verifies that failed construction compensates accepted products and consumes Build.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Build: failure disposes owned products and preserves borrowed inputs")]
    public void Build_WhenLaterFactoryFails_ShouldRollbackOwnedProductsAndRejectRetry()
    {
        var borrowed = new RecordingEngine("borrowed");
        var owned = new RecordingEngine("owned");
        var server = new RecordingServer([], engine: owned);
        owned.AddServer(_ => server);
        var failure = new InvalidOperationException("construction failed");
        var builder = DatabaseApplication.CreateBuilder();
        var configuration = new TestConfigurationProvider();
        var dependency = new DisposableService();
        builder.Configuration.AddProvider(_ => configuration);
        builder.Services.AddSingleton(_ => dependency);
        builder.AddEngine(borrowed);
        builder.AddEngine("owned", context =>
        {
            context.Services.GetRequiredService<DisposableService>().ShouldBeSameAs(dependency);
            return owned;
        });
        builder.AddEngine("failing", _ => throw failure);

        Should.Throw<InvalidOperationException>(() => builder.Build()).ShouldBeSameAs(failure);

        borrowed.DisposeCount.ShouldBe(0);
        owned.DisposeCount.ShouldBe(1);
        server.Stops.ShouldBe(1);
        dependency.DisposeCount.ShouldBe(1);
        configuration.DisposeCount.ShouldBe(1);
        Should.Throw<InvalidOperationException>(() => builder.Build());
        Should.Throw<InvalidOperationException>(() => builder.AddEngine(new RecordingEngine("late")));
    }

    /// <summary>
    /// Verifies compensation retains construction and cleanup errors and continues cleanup.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Build: rollback preserves failures and continues cleanup")]
    public void Build_WhenRollbackAlsoFails_ShouldPreserveBothFailures()
    {
        var first = new RecordingEngine("first");
        var cleanupFailure = new InvalidOperationException("cleanup failed");
        var second = new RecordingEngine("second") { DisposeException = cleanupFailure };
        var constructionFailure = new InvalidOperationException("construction failed");
        var builder = DatabaseApplication.CreateBuilder();
        builder.AddEngine("first", _ => first);
        builder.AddEngine("second", _ => second);
        builder.AddEngine("failing", _ => throw constructionFailure);

        var actual = Should.Throw<AggregateException>(() => builder.Build());

        // The engine base reports a failure of its own disposal inside its aggregate, so the
        // cleanup failure is one level down.
        actual.InnerExceptions.ShouldContain(constructionFailure);
        actual.Flatten().InnerExceptions.ShouldContain(cleanupFailure);
        first.DisposeCount.ShouldBe(1);
        second.DisposeCount.ShouldBe(1);
    }

    /// <summary>
    /// Verifies ordinal engine identity and named-factory compensation.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Build: rejects mismatched named engines and disposes their products")]
    public void Build_WhenNamedFactoryReturnsWrongName_ShouldDisposeRejectedProduct()
    {
        var engine = new RecordingEngine("actual");
        var builder = DatabaseApplication.CreateBuilder();
        builder.AddEngine("expected", _ => engine);

        Should.Throw<InvalidOperationException>(() => builder.Build());

        engine.DisposeCount.ShouldBe(1);
    }

    /// <summary>
    /// Verifies a duplicate name is refused when it is registered, before any factory runs (owner
    /// decision 52 of 2026-10-09): a model's factory opens and provisions databases, so a second
    /// engine of the name must never be built. Names compare ordinally, as at Build.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Registration: a duplicate engine name is refused at registration, before any factory runs")]
    public void AddEngine_DuplicateName_ShouldBeRefusedBeforeAnyFactoryRuns()
    {
        var borrowed = new RecordingEngine("same");
        int factories = 0;
        var builder = DatabaseApplication.CreateBuilder();
        builder.AddEngine(borrowed);

        var factory = Should.Throw<InvalidOperationException>(() => builder.AddEngine("same", _ => { factories++; return new RecordingEngine("same"); }));
        var instance = Should.Throw<InvalidOperationException>(() => builder.AddEngine(new RecordingEngine("same")));
        var verb = Should.Throw<InvalidOperationException>(() => builder.AddSqlEngine("same", _ => factories++));
        var root = Should.Throw<InvalidOperationException>(() => ((IDatabaseApplicationBuilder)builder).AddEngine("same", _ => { factories++; return new RecordingEngine("same"); }));
        builder.AddSqlEngine("other", _ => factories++);
        builder.AddEngine("SAME", _ => { factories++; return new RecordingEngine("SAME"); });

        factories.ShouldBe(0);
        foreach (var refusal in new[] { factory, instance, verb, root })
        {
            refusal.Message.ShouldBe("Duplicate database engine name 'same'.");
        }
        borrowed.DisposeCount.ShouldBe(0);
    }

    /// <summary>
    /// Verifies the document and blob verbs (B3) open or create the databases their engine builders
    /// declare inside application Build, before any server starts, and that each built engine
    /// refuses to drop a declared database (owner decision 56 of 2026-10-09).
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Build: the model verbs open their declared databases, and the engines refuse to drop them")]
    public async Task Build_WithDeclaredDocumentAndBlobDatabases_ShouldOpenThemAndRefuseTheirDrop()
    {
        var builder = DatabaseApplication.CreateBuilder();
        builder.AddDocumentsEngine("docs", documents => documents.AddDatabase("catalog"));
        builder.AddBlobEngine("files", blob =>
        {
            blob.AddDatabase("assets");
            blob.AddServer(server => server.Listener = new InMemoryConnectionListener());
        });

        await using var application = builder.Build();
        var documents = (DocumentDatabaseEngine)application.Context.GetEngine("docs");
        var blobs = (BlobDatabaseEngine)application.Context.GetEngine("files");
        var documentDrop = await Should.ThrowAsync<DatabaseObjectLockedException>(async () => await documents.DropDatabaseAsync("CATALOG"));
        var blobDrop = await Should.ThrowAsync<DatabaseObjectLockedException>(async () => await blobs.DropDatabaseAsync("assets"));

        documents.TryGetDatabase("catalog", out DocumentDatabase? _).ShouldBeTrue();
        blobs.TryGetDatabase("assets", out BlobDatabase? _).ShouldBeTrue();
        application.Context.Servers.ShouldHaveSingleItem().ShouldBeOfType<BlobDatabaseServer>().Engine.ShouldBeSameAs(blobs);
        documentDrop.Message.ShouldStartWith("Document engine 'docs' declares database 'catalog'", Case.Sensitive);
        blobDrop.Message.ShouldStartWith("Blob engine 'files' declares database 'assets'", Case.Sensitive);
    }

    /// <summary>
    /// Verifies a declared database name the model refuses fails application Build at the
    /// declaration, before the verb's engine exists, and the engines built before it are disposed.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Build: a declared name the model refuses fails Build and disposes the engines built before it")]
    public void Build_WithInvalidDeclaredName_ShouldFailAndDisposeEarlierEngines()
    {
        DocumentDatabaseEngine? documents = null;
        var builder = DatabaseApplication.CreateBuilder();
        builder.AddEngine("docs", _ => documents = DocumentDatabaseEngine.CreateBuilder("docs").AddDatabase("catalog").Build());
        builder.AddBlobEngine("files", blob => blob.AddDatabase("../escaped"));

        var failure = Should.Throw<ArgumentException>(() => builder.Build());

        failure.ParamName.ShouldBe("name");
        failure.Message.ShouldStartWith("A database name must be 1 to 128 ASCII letters, digits, underscores, hyphens and dots,", Case.Sensitive);
        documents.ShouldNotBeNull().State.ShouldBe(EngineState.Disposed);
    }

    /// <summary>
    /// Verifies a factory that returns a borrowed engine is refused without disposing it.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Build: rejects a borrowed engine returned by a factory")]
    public void Build_WhenFactoryReturnsBorrowedEngine_ShouldPreserveBorrowedOwnership()
    {
        var borrowed = new RecordingEngine("same");
        var collision = DatabaseApplication.CreateBuilder();
        collision.AddEngine(borrowed);
        collision.AddEngine("other", _ => borrowed);

        Should.Throw<InvalidOperationException>(() => collision.Build())
            .Message.ShouldBe("Engine factory 'other' returned an already registered product.");
        borrowed.DisposeCount.ShouldBe(0);
    }

    /// <summary>
    /// Verifies a nested server cannot also be registered as an independent lifecycle service.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Build: rejects one object registered as both nested server and service")]
    public void Build_WhenServerAlsoRegisteredAsService_ShouldRejectLifecycleAlias()
    {
        var engine = new RecordingEngine();
        var alias = new ServerService(engine);
        engine.AddServer(_ => alias);
        var builder = DatabaseApplication.CreateBuilder();
        builder.AddEngine(engine.Name, _ => engine);
        builder.Services.AddSingleton<IHostService>(alias);

        Should.Throw<InvalidOperationException>(() => builder.Build());
    }

    /// <summary>
    /// Verifies application disposal owns factories, including nested servers, and borrows instances.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Dispose: owned engines dispose nested servers once and borrowed inputs survive")]
    public async Task Dispose_WithOwnedAndBorrowedProducts_ShouldRespectOwnership()
    {
        var owned = new RecordingEngine("owned");
        var borrowed = new RecordingEngine("borrowed");
        var ownedServer = new RecordingServer([], engine: owned);
        var borrowedServer = new RecordingServer([], engine: borrowed);
        owned.AddServer(_ => ownedServer);
        borrowed.AddServer(_ => borrowedServer);
        var ownedService = new DisposableService();
        var borrowedService = new DisposableService();
        var builder = DatabaseApplication.CreateBuilder();
        var configuration = new TestConfigurationProvider();
        builder.Configuration.AddProvider(_ => configuration);
        builder.AddEngine("owned", _ => owned);
        builder.AddEngine(borrowed);
        builder.Services.AddSingleton<IHostService>(_ => ownedService);
        builder.Services.AddSingleton<IHostService>(borrowedService);
        var application = builder.Build();

        await ((IAsyncDisposable)application).DisposeAsync();
        await ((IAsyncDisposable)application).DisposeAsync();

        owned.DisposeCount.ShouldBe(1);
        ownedServer.Stops.ShouldBe(1);
        ownedService.DisposeCount.ShouldBe(1);
        borrowed.DisposeCount.ShouldBe(0);
        borrowedServer.Stops.ShouldBe(0);
        borrowedService.DisposeCount.ShouldBe(0);
        configuration.DisposeCount.ShouldBe(1);
    }

    /// <summary>
    /// Verifies built registries retain snapshots even if the options or fake engines mutate.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Context: nested servers and options are frozen snapshots")]
    public async Task Build_WhenRetainedInputsMutate_ShouldPreserveRuntimeRegistries()
    {
        var log = new List<string>();
        var engine = new RecordingEngine("built");
        var first = new RecordingServer(log, "first", engine);
        engine.AddServer(_ => first);
        var builder = DatabaseApplication.CreateBuilder();
        builder.AddEngine(engine);
        await using var application = builder.Build();
        engine.AddServer(owner => new RecordingServer(log, "late", owner));
        builder.Options.StartServicesConcurrently = true;

        await ((IHost)application).StartAsync(DatabaseHostTestHarness.Timeout());
        await ((IHost)application).StopAsync(DatabaseHostTestHarness.Timeout());

        application.Context.Engines.ShouldBe([engine]);
        application.Context.Servers.ShouldBe([first]);
        application.Context.GetEngine("built").ShouldBeSameAs(engine);
        Should.Throw<KeyNotFoundException>(() => application.Context.GetEngine("BUILT"));
        log.ShouldBe(["first:start", "first:stop"]);
    }

    /// <summary>
    /// Verifies the default configuration sources the builder adds when it is created with
    /// arguments (JSON, environment-specific JSON, environment variables, then arguments), a
    /// provider registered after them, and the built host-level pieces an owned engine factory
    /// receives: the builder's environment and configuration, and the application's one provider
    /// and logger factory, each registered in that provider.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Configuration: defaults and the built host-level pieces reach named engine construction")]
    public async Task Build_WithConfigurationAndServices_ShouldApplyDefaultsAndBuildTimeFactory()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("cohesion-phase29-");
        const string environmentKey = "COHESION_CONFIG__Phase29__Environment";
        string? oldValue = Environment.GetEnvironmentVariable(environmentKey);
        try
        {
            File.WriteAllText(System.IO.Path.Combine(directory.FullName, "appconfig.json"),
                """{"Phase29":{"Json":"base","Environment":"json","Arguments":"json"}}""");
            File.WriteAllText(System.IO.Path.Combine(directory.FullName, "appconfig.Testing.json"),
                """{"Phase29":{"Json":"environment-json"}}""");
            Environment.SetEnvironmentVariable(environmentKey, "environment");
            string[] args = ["--Phase29:Arguments=arguments"];

            // The environment and content root are read when the builder is created, as Web's are.
            var options = new DatabaseApplicationOptions
            {
                ContentRootPath = FileSystemPath.Parse(directory.FullName),
                Environment = "Testing",
            };
            var builder = new DatabaseApplicationBuilder(options, args);
            args[0] = "--Phase29:Arguments=mutated";
            var provider = new TestConfigurationProvider();
            builder.Configuration.AddProvider(_ => provider);
            builder.Services.AddSingleton(services => new Marker(services.GetRequiredService<IConfiguration>()["Phase29:Custom"]));
            DatabaseApplicationBuildContext? observed = null;
            builder.AddEngine("custom", context =>
            {
                observed = context;
                context.Services.GetRequiredService<Marker>().Value.ShouldBe("custom");
                var engine = SqlDatabaseEngine.CreateBuilder(context.Services.GetRequiredService<Marker>().Value!);
                engine.AddServer(server => server.Listener = new InMemoryConnectionListener());
                return engine.Build();
            });
            provider.LoadCount.ShouldBe(1);
            builder.Environment.Name.ShouldBe("Testing");
            builder.Environment.ContentRootPath.ShouldBe(FileSystemPath.Parse(directory.FullName));

            await using var application = builder.Build();

            provider.LoadCount.ShouldBe(1);
            application.Context.Configuration["Phase29:Json"].ShouldBe("environment-json");
            application.Context.Configuration["Phase29:Environment"].ShouldBe("environment");
            application.Context.Configuration["Phase29:Arguments"].ShouldBe("arguments");
            DatabaseApplicationBuildContext built = observed.ShouldNotBeNull();
            built.Configuration.ShouldBeSameAs(builder.Configuration);
            built.Configuration.ShouldBeSameAs(application.Context.Configuration);
            built.Environment.ShouldBeSameAs(builder.Environment);
            built.Environment.ShouldBeSameAs(application.Context.Environment);
            built.Services.ShouldBeSameAs(application.Context.Services);
            built.LoggerFactory.ShouldNotBeNull();
            application.Context.Services.GetRequiredService<IConfiguration>().ShouldBeSameAs(application.Context.Configuration);
            application.Context.Services.GetRequiredService<IHostEnvironment>().ShouldBeSameAs(builder.Environment);
            application.Context.Services.GetRequiredService<ILoggerFactory>().ShouldBeSameAs(built.LoggerFactory);
            application.Context.GetEngine("custom").ShouldBeOfType<SqlDatabaseEngine>();
            application.Context.Servers.ShouldHaveSingleItem().Engine
                .ShouldBeSameAs(application.Context.GetEngine("custom"));
            application.Context.GetEngine<SqlDatabaseEngine>("custom")
                .ShouldBeSameAs(application.Context.GetEngine("custom"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(environmentKey, oldValue);
            directory.Delete(recursive: true);
        }
    }

    /// <summary>
    /// Verifies the options Build copies take the environment and content root from the builder's
    /// <see cref="DatabaseApplicationBuilder.Environment"/>, read when the builder was created: a
    /// later change to <see cref="DatabaseApplicationBuilder.Options"/> reaches neither the
    /// application's environment nor its options, so the two never disagree.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Build: the options snapshot keeps the environment the builder read at creation")]
    public async Task Build_EnvironmentChangedAfterCreation_ShouldSnapshotTheBuildersEnvironment()
    {
        // Arrange
        FileSystemPath root = FileSystemPath.Parse(AppContext.BaseDirectory);
        var builder = new DatabaseApplicationBuilder(new DatabaseApplicationOptions
        {
            Environment = "Testing",
            ContentRootPath = root,
        });

        // Act
        builder.Options.Environment = "Mutated";
        builder.Options.ContentRootPath = FileSystemPath.Parse(System.IO.Path.GetTempPath());
        var composition = builder.BuildComposition();
        await using var application = new DatabaseApplication(composition);

        // Assert
        composition.Options.Environment.ShouldBe("Testing");
        composition.Options.ContentRootPath.ShouldBe(root);
        application.Context.Environment.ShouldBeSameAs(builder.Environment);
        application.Context.Environment.Name.ShouldBe("Testing");
        application.Context.Environment.ContentRootPath.ShouldBe(root);
    }

    /// <summary>
    /// Verifies hosting rejects reflective activation and open generic service descriptors.
    /// </summary>
    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - Services: rejects constructor activation and open generic registrations")]
    [InlineData(false)]
    [InlineData(true)]
    public void Build_WithUnsupportedServiceDescriptors_ShouldRejectActivation(bool openGeneric)
    {
        var builder = DatabaseApplication.CreateBuilder();
        builder.Services.Add(openGeneric
            ? new ServiceDescriptor(typeof(List<>), _ => new object(), ServiceLifetime.Transient)
            : new ServiceDescriptor(typeof(Marker), typeof(Marker), ServiceLifetime.Transient));

        Should.Throw<InvalidOperationException>(() => builder.Build());
    }

    /// <summary>
    /// Verifies the hosting provider enforces scopes and remains independent per application.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Services: validates scopes and isolates each application")]
    public async Task Build_WithScopedServices_ShouldRejectRootResolutionAndIsolateProviders()
    {
        var first = DatabaseApplication.CreateBuilder();
        var second = DatabaseApplication.CreateBuilder();
        first.Services.AddScoped(_ => new Marker());
        second.Services.AddScoped(_ => new Marker());
        await using var firstApplication = first.Build();
        await using var secondApplication = second.Build();

        Should.Throw<InvalidOperationException>(() => firstApplication.Context.Services.GetRequiredService<Marker>());
        using var firstScope = firstApplication.Context.Services.CreateScope();
        using var secondScope = secondApplication.Context.Services.CreateScope();
        firstScope.ServiceProvider.GetRequiredService<Marker>()
            .ShouldNotBeSameAs(secondScope.ServiceProvider.GetRequiredService<Marker>());
        firstApplication.Context.Configuration.ShouldNotBeSameAs(secondApplication.Context.Configuration);
    }

    /// <summary>
    /// Verifies that the hosting provider emits no resolver compilation events on a JIT runtime.
    /// </summary>
    /// <returns>A task that completes when the compilation check finishes.</returns>
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Services: repeated JIT resolution emits no dynamic code")]
    public async Task Resolve_OnJit_ShouldKeepHostingProviderInterpreted()
    {
        if (!RuntimeFeature.IsDynamicCodeCompiled)
        {
            return;
        }
        using var listener = new CompilationListener();
        var controlBuilder = new ServiceProviderBuilder(new ServiceProviderOptions { EnableDynamicCode = true });
        controlBuilder.AddTransient(_ => new Marker());
        using var control = (ServiceProvider)((IServiceProviderBuilder)controlBuilder).Build();
        var builder = DatabaseApplication.CreateBuilder();
        builder.Services.AddTransient(_ => new Marker());
        await using var application = builder.Build();
        for (int index = 0; index < 128; index++)
        {
            application.Context.Services.GetRequiredService<Marker>().ShouldNotBeNull();
            control.GetRequiredService<Marker>().ShouldNotBeNull();
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (listener.Count(control) == 0)
        {
            await Task.Delay(10, timeout.Token);
        }

        listener.Count(application.Context.Services).ShouldBe(0);
    }

    private sealed record Marker(string? Value = null);

    private sealed class DisposableService : IHostService, IAsyncDisposable
    {
        internal int DisposeCount { get; private set; }
        public ServiceId Id { get; } = ServiceId.New();
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() { DisposeCount++; return ValueTask.CompletedTask; }
    }

    // A server that is also a lifecycle service: the base's public start and stop implement both.
    private sealed class ServerService : DatabaseServer, IHostService
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="ServerService"/> class.
        /// </summary>
        /// <param name="engine">The engine the server fronts.</param>
        public ServerService(DatabaseEngine engine)
            : base(engine)
        {
        }

        public ServiceId Id { get; } = ServiceId.New();
        public override IReadOnlyCollection<DatabaseServerSession> Sessions => [];
        protected override Task StartCoreAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        protected override Task StopCoreAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class TestConfigurationProvider : ConfigurationProvider
    {
        internal int LoadCount { get; private set; }
        internal int DisposeCount { get; private set; }
        public override string Name => "phase29";
        protected override Task OnLoadAsync(
            IDictionary<Assimalign.Cohesion.Configuration.Path, string?> entries,
            CancellationToken cancellationToken = default)
        {
            LoadCount++;
            entries["Phase29:Custom"] = "custom";
            return Task.CompletedTask;
        }

        protected override ValueTask OnDisposeAsync(IEnumerable<IConfigurationEntry> entries)
        {
            DisposeCount++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CompilationListener : EventListener
    {
        private readonly ConcurrentDictionary<int, int> _compilations = new();

        internal int Count(IServiceProvider provider) => _compilations.GetValueOrDefault(provider.GetHashCode());

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == "Assimalign.Cohesion.DependencyInjection")
            {
                EnableEvents(eventSource, EventLevel.Verbose, EventKeywords.All);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (eventData.EventId is 3 or 4 && eventData.Payload is { Count: >= 3 } payload && payload[2] is int providerId)
            {
                _compilations?.AddOrUpdate(providerId, 1, (_, count) => count + 1);
            }
        }
    }
}
