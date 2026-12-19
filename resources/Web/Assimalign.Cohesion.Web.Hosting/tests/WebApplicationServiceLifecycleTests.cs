using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.DependencyInjection;
using Assimalign.Cohesion.Hosting;
using Assimalign.Cohesion.Web;
using Assimalign.Cohesion.Web.Testing;

namespace Assimalign.Cohesion.Web.Hosting.Tests;

public class WebApplicationServiceLifecycleTests
{
    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - Application services: Should start before Web servers in registration order")]
    public async Task AddSingleton_WithInterleavedInstanceAndFactory_ShouldRunBeforeServersInRegistrationOrder()
    {
        // Arrange
        List<string> events = new();
        RecordingHostService firstService = new("first", events);
        RecordingHostService secondService = new("second", events);
        RecordingApplicationServer server = new(events);
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        IWebApplicationContext? factoryContext = null;
        int factoryCount = 0;

        builder.Services.AddSingleton<IHostService>(firstService);
        ((IWebApplicationBuilder)builder).AddServer(server);
        builder.Services.AddSingleton<IHostService>(services =>
        {
            factoryCount++;
            factoryContext = services.GetRequiredService<IWebApplicationContext>();
            return secondService;
        });

        await using WebApplication application = builder.Build();

        // Act
        await ((IWebApplication)application).StartAsync();
        await ((IWebApplication)application).StopAsync();

        // Assert
        factoryCount.ShouldBe(1);
        factoryContext.ShouldBeSameAs(application.Context);
        application.Context.HostedServices.Take(2).ShouldBe(
            new IHostService[] { firstService, secondService });
        events.ShouldBe(new[]
        {
            "first:start",
            "second:start",
            "server:start",
            "server:stop",
            "second:stop",
            "first:stop",
        });
    }

    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - Application services: Null registrations should fail explicitly")]
    public void AddSingleton_WithNullRegistration_ShouldRejectRegistration()
    {
        // Arrange
        WebApplicationBuilder builder = WebApplication.CreateBuilder();

        // Act and assert
        Should.Throw<ArgumentNullException>(() => builder.Services.AddSingleton<IHostService>((IHostService)null!));
        Should.Throw<ArgumentNullException>(() => builder.Services.AddSingleton<IHostService>(
            (Func<IServiceProvider, IHostService>)null!));
    }

    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - Application services: Null factory result should fail at build")]
    public void Build_WithNullServiceFactoryResult_ShouldRejectService()
    {
        // Arrange
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton<IHostService>(_ => null!);

        // Act
        InvalidOperationException exception = Should.Throw<InvalidOperationException>(
            () => builder.Build());

        // Assert
        exception.Message.ShouldBe(ErrorMessages.ApplicationServiceFactoryResultNull);
    }

    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - Startup: A pipeline composition failure fails the start before any service starts")]
    public async Task StartAsync_WhenPipelineCompositionFails_ShouldFailBeforeAnyServiceStarts()
    {
        // Arrange — a middleware factory runs when the pipeline is built, which is how routing
        // builds its route table (#1051); the in-memory default server resolves that pipeline.
        List<string> events = new();
        await using WebApplicationTestFactory factory = new();
        factory.Builder.Services.AddSingleton<IHostService>(new RecordingHostService("service", events));
        WebApplication application = factory.Application;
        ((IWebApplicationPipelineBuilder)application).Use(
            (WebApplicationMiddleware next) => throw new InvalidOperationException("composition failed"));

        // Act
        InvalidOperationException exception = await Should.ThrowAsync<InvalidOperationException>(
            () => ((IWebApplication)application).StartAsync());

        // Assert — nothing started, the host is Failed rather than stuck in Starting, and a
        // retry fails the same way instead of returning as though the host were running.
        exception.Message.ShouldBe("composition failed");
        events.ShouldBeEmpty();
        application.Context.State.ShouldBe(HostState.Failed);
        await Should.ThrowAsync<InvalidOperationException>(() => ((IWebApplication)application).StartAsync());
    }

    private sealed class RecordingHostService : IHostService
    {
        private readonly string _name;
        private readonly ICollection<string> _events;

        /// <summary>
        /// Initializes a new instance of the <see cref="RecordingHostService"/> class.
        /// </summary>
        /// <param name="name">The name that prefixes each recorded lifecycle event.</param>
        /// <param name="events">The collection that receives the recorded lifecycle events.</param>
        public RecordingHostService(
            string name,
            ICollection<string> events)
        {
            _name = name;
            _events = events;
        }

        public ServiceId Id { get; } = ServiceId.New();

        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _events.Add($"{_name}:start");
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            _events.Add($"{_name}:stop");
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingApplicationServer : IWebApplicationServer
    {
        private readonly ICollection<string> _events;

        /// <summary>
        /// Initializes a new instance of the <see cref="RecordingApplicationServer"/> class.
        /// </summary>
        /// <param name="events">The collection that receives the recorded lifecycle events.</param>
        public RecordingApplicationServer(
            ICollection<string> events)
        {
            _events = events;
        }

        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _events.Add("server:start");
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            _events.Add("server:stop");
            return Task.CompletedTask;
        }
    }
}
