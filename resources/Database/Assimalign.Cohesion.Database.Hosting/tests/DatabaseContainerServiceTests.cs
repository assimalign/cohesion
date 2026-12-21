using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Hosting.Internal;
using Assimalign.Cohesion.DependencyInjection;
using Assimalign.Cohesion.Hosting;

namespace Assimalign.Cohesion.Database.Hosting.Tests;

public sealed class DatabaseContainerServiceTests
{
    private const string displayPrefix = "Cohesion Test [Database.Hosting] - Container services: ";

    [Theory(DisplayName = displayPrefix + "Null factory products fail Build before duplicate detection")]
    [InlineData(1)]
    [InlineData(2)]
    public void Build_WithNullContainerFactories_ShouldRefuseTheNullProduct(int registrations)
    {
        // Arrange
        var builder = DatabaseApplication.CreateBuilder();
        for (int index = 0; index < registrations; index++)
        {
            builder.Services.AddSingleton<IHostService>(_ => null!);
        }

        // Act
        var failure = Should.Throw<InvalidOperationException>(() => builder.Build());

        // Assert
        failure.Message.ShouldBe(ErrorMessages.BuilderBuildCompositionFailure6);
    }

    [Theory(DisplayName = displayPrefix + "Non-singleton lifecycle registrations fail Build and name the registration")]
    [InlineData(ServiceLifetime.Scoped)]
    [InlineData(ServiceLifetime.Transient)]
    public void Build_WithNonSingletonContainerService_ShouldNameTheRegistration(ServiceLifetime lifetime)
    {
        // Arrange
        var builder = DatabaseApplication.CreateBuilder();
        var descriptor = new ServiceDescriptor(typeof(IHostService), _ => new DisposableHostService(), lifetime);
        builder.Services.Container.Register(descriptor);

        // Act
        var failure = Should.Throw<InvalidOperationException>(() => builder.Build());

        // Assert
        failure.Message.ShouldContain(descriptor.ToString(), Case.Sensitive);
        failure.Message.ShouldContain("singleton", Case.Sensitive);
    }

    [Theory(DisplayName = displayPrefix + "A duplicate lifecycle factory product is disposed once")]
    [InlineData(true)]
    [InlineData(false)]
    public void Build_WithLifecycleFactoryAlias_ShouldRefuseWithoutDoubleDisposal(bool secondIsFactory)
    {
        // Arrange
        var service = new DisposableHostService();
        var builder = DatabaseApplication.CreateBuilder();
        builder.Services.AddSingleton<IHostService>(_ => service);
        if (secondIsFactory)
        {
            builder.Services.AddSingleton<IHostService>(_ => service);
        }
        else
        {
            builder.Services.AddSingleton<IHostService>(service);
        }

        // Act
        var failure = Should.Throw<InvalidOperationException>(() => builder.Build());

        // Assert
        failure.Message.ShouldBe(ErrorMessages.BuilderBuildCompositionFailure8);
        service.DisposeCount.ShouldBe(1);
    }

    [Theory(DisplayName = displayPrefix + "Disposal stops a running container service once and disposes owned products before engines")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisposeAsync_WithRunningContainerService_ShouldStopThenDisposeBeforeEngine(bool factory)
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var engine = new RecordingEngine();
        var service = new DisposableHostService
        {
            OnDispose = () => engine.TryGetDatabase("orders", out _).ShouldBeFalse(),
        };
        var builder = DatabaseApplication.CreateBuilder();
        builder.AddEngine("recording-engine", _ => engine);
        if (factory)
        {
            builder.Services.AddSingleton<IHostService>(_ => service);
        }
        else
        {
            builder.Services.AddSingleton<IHostService>(service);
        }
        DatabaseApplication application = builder.Build();
        await ((IHost)application).StartAsync(guard.Token);

        // Act
        await ((IAsyncDisposable)application).DisposeAsync();
        await ((IAsyncDisposable)application).DisposeAsync();

        // Assert
        service.StopCount.ShouldBe(1);
        service.DisposeCount.ShouldBe(factory ? 1 : 0);
        engine.DisposeCount.ShouldBe(1);
    }

    [Fact(DisplayName = displayPrefix + "Stop and disposal reverse the complete lifecycle and dependency order")]
    public async Task DisposeAsync_WithAllServiceKinds_ShouldReverseCreationOrder()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var events = new List<string>();
        DatabaseReopenService? reopen = null;
        var engine = new RecordingEngine { OnDispose = () => events.Add("engine:dispose") };
        engine.AddServer(owner => new RecordingServer(events, "server", owner));
        var builder = DatabaseApplication.CreateBuilder();
        builder.Services.AddSingleton(_ => new DisposalRecorder(() => events.Add("provider:dispose")));
        builder.AddEngine("recording-engine", context =>
        {
            context.Services.GetRequiredService<DisposalRecorder>();
            return engine;
        });
        builder.Services.AddSingleton<IHostService>(_ => new DisposableHostService(events, "first"));
        builder.Services.AddSingleton<IHostService>(_ => new DisposableHostService(events, "second"));
        builder.Services.AddSingleton<IHostService>(_ => new DisposableHostService(events, "third"));
        builder.Services.AddSingleton<IHostService>(_ => new DisposableHostService(events, "fourth")
        {
            OnDispose = () => Should.Throw<ObjectDisposedException>(() => reopen.ShouldNotBeNull().StartAsync()),
        });
        DatabaseApplication application = builder.Build();
        reopen = application.Context.ReopenService.ShouldNotBeNull();
        application.Context.HostedServices.ElementAt(4).ShouldBeSameAs(reopen);
        await ((IHost)application).StartAsync(guard.Token);

        // Act
        await ((IAsyncDisposable)application).DisposeAsync();

        // Assert
        events.ShouldBe([
            "first:start", "second:start", "third:start", "fourth:start", "server:start",
            "server:stop", "fourth:stop", "third:stop", "second:stop", "first:stop",
            "fourth:dispose", "third:dispose", "second:dispose", "first:dispose",
            "engine:dispose", "provider:dispose"]);
    }

    [Fact(DisplayName = displayPrefix + "Build invokes factories once after the engines and starts services in registration order")]
    public async Task Build_WithContainerServices_ShouldInvokeFactoriesOnceAndStartInRegistrationOrder()
    {
        // Arrange
        var events = new List<string>();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var builder = DatabaseApplication.CreateBuilder();
        DatabaseApplicationContext? context = null;
        builder.Services.AddSingleton<IHostService>(services =>
        {
            var resolved = services.GetRequiredService<DatabaseApplicationContext>();
            resolved.Engines.ShouldHaveSingleItem().Name.ShouldBe("sql");
            resolved.Servers.Count.ShouldBe(2);
            events.Add("first:create");
            return new RecordingService(events, "first");
        });
        builder.Services.AddSingleton<IHostService>(services =>
        {
            context = services.GetRequiredService<DatabaseApplicationContext>();
            events.Add("second:create");
            return new RecordingService(events, "second");
        });
        builder.Services.AddSingleton<IHostService>(new RecordingService(events, "third"));
        builder.AddEngine("sql", _ =>
        {
            var engine = new RecordingEngine("sql");
            engine.AddServer(owner => new RecordingServer(events, "server-first", owner));
            engine.AddServer(owner => new RecordingServer(events, "server-second", owner));
            events.Add("engine:create");
            return engine;
        });
        builder.Services.AddSingleton<IHostService>(new RecordingService(events, "fourth"));

        // Act
        await using DatabaseApplication application = builder.Build();
        application.Context.HostedServices.ElementAt(4).ShouldBeOfType<DatabaseReopenService>();
        await ((IHost)application).StartAsync(guard.Token);
        await ((IHost)application).StopAsync(guard.Token);

        // Assert
        context.ShouldBeSameAs(application.Context);
        events.ShouldBe([
            "engine:create", "first:create", "second:create",
            "first:start", "second:start", "third:start", "fourth:start",
            "server-first:start", "server-second:start", "server-second:stop", "server-first:stop",
            "fourth:stop", "third:stop", "second:stop", "first:stop"]);
    }

    [Theory(DisplayName = displayPrefix + "Factory products are disposed once and instances remain borrowed")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisposeAsync_WithContainerService_ShouldFollowRegistrationOwnership(bool factory)
    {
        // Arrange
        var service = new DisposableHostService();
        var builder = DatabaseApplication.CreateBuilder();
        if (factory)
        {
            builder.Services.AddSingleton<IHostService>(_ => service);
        }
        else
        {
            builder.Services.AddSingleton<IHostService>(service);
        }
        DatabaseApplication application = builder.Build();

        // Act
        await ((IAsyncDisposable)application).DisposeAsync();
        await ((IAsyncDisposable)application).DisposeAsync();

        // Assert
        service.DisposeCount.ShouldBe(factory ? 1 : 0);
    }

    [Fact(DisplayName = displayPrefix + "Duplicate lifecycle instances fail Build and remain caller-owned")]
    public void Build_WithDuplicateContainerService_ShouldRefuse()
    {
        // Arrange
        var service = new DisposableHostService();
        var builder = DatabaseApplication.CreateBuilder();
        builder.Services.AddSingleton<IHostService>(service);
        builder.Services.AddSingleton<IHostService>(service);

        // Act
        var failure = Should.Throw<InvalidOperationException>(() => builder.Build());

        // Assert
        failure.Message.ShouldBe(ErrorMessages.BuilderBuildCompositionFailure8);
        service.DisposeCount.ShouldBe(0);
    }

    [Fact(DisplayName = displayPrefix + "A server registered as a container service fails Build")]
    public void Build_WithServerAsContainerService_ShouldRefuse()
    {
        // Arrange
        var builder = DatabaseApplication.CreateBuilder();
        var engine = new RecordingEngine();
        var server = new HostServer(engine);
        engine.AddServer(_ => server);
        builder.AddEngine("recording-engine", _ => engine);
        builder.Services.AddSingleton<IHostService>(server);

        // Act
        var failure = Should.Throw<InvalidOperationException>(() => builder.Build());

        // Assert
        failure.Message.ShouldBe(ErrorMessages.BuilderBuildCompositionFailure8);
        engine.DisposeCount.ShouldBe(1);
    }

    [Theory(DisplayName = displayPrefix + "A throwing container factory rolls back all owned roots and aggregates cleanup failures")]
    [InlineData(false)]
    [InlineData(true)]
    public void Build_WhenContainerFactoryThrows_ShouldRollbackAndPreserveFailures(bool cleanupThrows)
    {
        // Arrange
        var construction = new InvalidOperationException("container factory failed");
        var cleanup = new InvalidOperationException("service cleanup failed");
        var engine = new RecordingEngine();
        var owned = new DisposableHostService { DisposeFailure = cleanupThrows ? cleanup : null };
        var containerService = new DisposableHostService();
        var builder = DatabaseApplication.CreateBuilder();
        builder.AddEngine("recording-engine", _ => engine);
        builder.Services.AddSingleton<IHostService>(_ => owned);
        builder.Services.AddSingleton<IHostService>(_ => containerService);
        builder.Services.AddSingleton<IHostService>(_ => throw construction);

        // Act
        Exception failure = Should.Throw<Exception>(() => builder.Build());

        // Assert
        if (cleanupThrows)
        {
            var aggregate = failure.ShouldBeOfType<AggregateException>();
            aggregate.InnerExceptions[0].ShouldBeSameAs(construction);
            aggregate.Flatten().InnerExceptions.ShouldContain(cleanup);
        }
        else
        {
            failure.ShouldBeSameAs(construction);
        }
        owned.DisposeCount.ShouldBe(1);
        engine.DisposeCount.ShouldBe(1);
        containerService.DisposeCount.ShouldBe(1);
    }

    private sealed class DisposableHostService : IHostService, IDisposable
    {
        private readonly List<string>? _events;
        private readonly string? _name;

        public DisposableHostService(List<string>? events = null, string? name = null)
        {
            _events = events;
            _name = name;
        }

        public ServiceId Id { get; } = ServiceId.New();
        public int DisposeCount { get; private set; }
        public int StopCount { get; private set; }
        public Exception? DisposeFailure { get; init; }
        public Action? OnDispose { get; init; }
        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            _events?.Add($"{_name}:start");
            return Task.CompletedTask;
        }
        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            StopCount++;
            _events?.Add($"{_name}:stop");
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            DisposeCount++;
            StopCount.ShouldBe(_events is not null || OnDispose is not null ? 1 : 0);
            _events?.Add($"{_name}:dispose");
            OnDispose?.Invoke();
            if (DisposeFailure is { } failure)
            {
                throw failure;
            }
        }
    }

    private sealed class DisposalRecorder : IDisposable
    {
        private readonly Action _dispose;
        public DisposalRecorder(Action dispose) => _dispose = dispose;
        public void Dispose() => _dispose();
    }

    private sealed class HostServer : DatabaseServer, IHostService
    {
        public HostServer(DatabaseEngine engine) : base(engine) { }
        public ServiceId Id { get; } = ServiceId.New();
        public override IReadOnlyCollection<DatabaseServerSession> Sessions => [];
        protected override Task StartCoreAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        protected override Task StopCoreAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
