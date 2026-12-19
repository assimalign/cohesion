using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

namespace Assimalign.Cohesion.Configuration.Tests;

public class ConfigurationManagerTests
{
    [Fact(DisplayName = "Cohesion Test [Configuration] - Manager: AddProvider loads provider and gets value")]
    public void Manager_AddProvider_ShouldAllowGetValue()
    {
        var options = new ConfigurationOptions();
        var manager = new ConfigurationManager(options);

        manager.AddProvider(_ => new MockConfigurationProvider(entries =>
        {
            entries["key1"] = "value1";
        }));

        Assert.Equal("value1", manager["key1"]);
    }

    [Fact(DisplayName = "Cohesion Test [Configuration] - Manager: Indexer set updates value")]
    public void Manager_IndexerSet_ShouldUpdateValue()
    {
        var options = new ConfigurationOptions();
        var manager = new ConfigurationManager(options);

        manager.AddProvider(_ => new MockConfigurationProvider(entries =>
        {
            entries["key1"] = "original";
        }));

        manager["key1"] = "updated";

        Assert.Equal("updated", manager["key1"]);
    }

    [Fact(DisplayName = "Cohesion Test [Configuration] - Manager: GetEntry returns entry")]
    public void Manager_GetEntry_ShouldReturnEntry()
    {
        var options = new ConfigurationOptions();
        var manager = new ConfigurationManager(options);

        manager.AddProvider(_ => new MockConfigurationProvider(entries =>
        {
            entries["key1"] = "value1";
        }));

        var entry = manager.GetEntry("key1");

        Assert.NotNull(entry);
        Assert.IsAssignableFrom<IConfigurationValue>(entry);
    }

    [Fact(DisplayName = "Cohesion Test [Configuration] - Manager: GetValue returns IConfigurationValue")]
    public void Manager_GetValue_ShouldReturnValue()
    {
        var options = new ConfigurationOptions();
        var manager = new ConfigurationManager(options);

        manager.AddProvider(_ => new MockConfigurationProvider(entries =>
        {
            entries["key1"] = "value1";
        }));

        var value = manager.GetValue("key1");

        Assert.NotNull(value);
        Assert.Equal("value1", value!.Value);
    }

    [Fact(DisplayName = "Cohesion Test [Configuration] - Manager: GetSection returns section")]
    public void Manager_GetSection_ShouldReturnSection()
    {
        var options = new ConfigurationOptions();
        var manager = new ConfigurationManager(options);

        manager.AddProvider(_ => new MockConfigurationProvider(entries =>
        {
            entries["section:key1"] = "value1";
        }));

        var section = manager.GetSection("section");

        Assert.NotNull(section);
    }

    [Fact(DisplayName = "Cohesion Test [Configuration] - Manager: GetSection throws for missing")]
    public void Manager_GetSection_MissingPath_ShouldThrow()
    {
        var options = new ConfigurationOptions();
        var manager = new ConfigurationManager(options);

        Assert.Throws<ConfigurationException>(() => manager.GetSection("missing"));
    }

    [Fact(DisplayName = "Cohesion Test [Configuration] - Manager: Providers returns registered providers")]
    public void Manager_Providers_ShouldReturnAll()
    {
        var options = new ConfigurationOptions();
        var manager = new ConfigurationManager(options);

        manager.AddProvider(_ => new MockConfigurationProvider("P1", _ => { }));
        manager.AddProvider(_ => new MockConfigurationProvider("P2", _ => { }));

        Assert.Equal(2, manager.Providers.Count());
    }

    [Fact(DisplayName = "Cohesion Test [Configuration] - Manager: Enumeration returns entries")]
    public void Manager_Enumeration_ShouldReturnEntries()
    {
        var options = new ConfigurationOptions();
        var manager = new ConfigurationManager(options);

        manager.AddProvider(_ => new MockConfigurationProvider(entries =>
        {
            entries["key1"] = "value1";
            entries["key2"] = "value2";
        }));

        var all = manager.ToList();

        Assert.Equal(2, all.Count);
    }

    [Fact(DisplayName = "Cohesion Test [Configuration] - Manager: Constructor loads configured providers")]
    public void Manager_Constructor_ShouldLoadConfiguredProviders()
    {
        var options = new ConfigurationOptions();
        options.Providers.Add(new MockConfigurationProvider(entries =>
        {
            entries["key1"] = "value1";
        }));

        var manager = new ConfigurationManager(options);

        Assert.Equal("value1", manager["key1"]);
        Assert.Single(manager.Providers);
        Assert.Single(options.Providers);
    }

    [Fact(DisplayName = "Cohesion Test [Configuration] - Manager: Async add loads provider")]
    public void Manager_AddProviderAsync_ShouldLoadProvider()
    {
        var manager = new ConfigurationManager();

        manager.AddProvider(_ => Task.FromResult<IConfigurationProvider>(
            new MockConfigurationProvider(entries =>
            {
                entries["key1"] = "value1";
            })));

        Assert.Equal("value1", manager["key1"]);
    }

    [Fact(DisplayName = "Cohesion Test [Configuration] - Manager: Interface async add loads provider")]
    public async Task Manager_InterfaceAddProviderAsync_ShouldLoadProvider()
    {
        IConfigurationManager manager = new ConfigurationManager();

        manager.AddProvider(_ => Task.FromResult<IConfigurationProvider>(
            new MockConfigurationProvider(entries =>
            {
                entries["key1"] = "value1";
            })));

        Assert.Equal("value1", manager["key1"]);
    }

    [Fact(DisplayName = "Cohesion Test [Configuration] - Manager: Timeout throws TimeoutException")]
    public void Manager_AddProviderAsync_LoadTimeout_ShouldThrowTimeoutException()
    {
        var manager = new ConfigurationManager(new ConfigurationOptions
        {
            LoadTimeout = TimeSpan.FromMilliseconds(20)
        });

        var exception = Assert.Throws<TimeoutException>(() =>
            manager.AddProvider(_ => Task.FromResult<IConfigurationProvider>(
                new DelayedConfigurationProvider(
                    "Provider1",
                    TimeSpan.FromMilliseconds(200),
                    entries => entries["key1"] = "value1"))));

        Assert.Contains("Provider1", exception.Message);
        Assert.Empty(manager.Providers);
    }

    //[Fact(DisplayName = "Cohesion Test [Configuration] - Manager: Cancellation token cancels add")]
    //public async Task Manager_AddProviderAsync_Cancellation_ShouldCancel()
    //{
    //    using var cancellationTokenSource = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));

    //    var manager = new ConfigurationManager();

    //    Assert.Throws<OperationCanceledException>(() =>
    //        manager.AddProvider(
    //            _ => Task.FromResult<IConfigurationProvider>(
    //                new DelayedConfigurationProvider(
    //                    "Provider1",
    //                    TimeSpan.FromMilliseconds(200),
    //                    entries => entries["key1"] = "value1")),
    //            cancellationTokenSource.Token));

    //    Assert.Empty(manager.Providers);
    //}

    [Fact(DisplayName = "Cohesion Test [Configuration] - Manager: Load failure is surfaced and provider is not registered")]
    public void Manager_AddProvider_LoadFailure_ShouldNotRegisterProvider()
    {
        var manager = new ConfigurationManager();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            manager.AddProvider(_ => new ThrowingConfigurationProvider(
                "Provider1",
                new NotSupportedException("boom"))));

        Assert.Contains("Provider1", exception.Message);
        Assert.Empty(manager.Providers);
        Assert.Null(manager["key1"]);
    }

    [Fact(DisplayName = "Cohesion Test [Configuration] - Manager: Failed provider is disposed")]
    public void Manager_AddProvider_LoadFailure_ShouldDisposeProvider()
    {
        var manager = new ConfigurationManager();
        var provider = new TrackingThrowingConfigurationProvider(
            "Provider1",
            new NotSupportedException("boom"));

        Assert.Throws<InvalidOperationException>(() => manager.AddProvider(_ => provider));
        Assert.True(provider.WasDisposed);
    }

    [Fact(DisplayName = "Cohesion Test [Configuration] - Manager: Duplicate provider name throws")]
    public void Manager_AddProvider_DuplicateProviderName_ShouldThrow()
    {
        var manager = new ConfigurationManager();

        manager.AddProvider(_ => new MockConfigurationProvider("Provider1", _ => { }));

        Assert.Throws<InvalidOperationException>(() =>
            manager.AddProvider(_ => new MockConfigurationProvider("Provider1", _ => { })));
    }

    [Fact(DisplayName = "Cohesion Test [Configuration] - Manager: Dispose is safe")]
    public void Manager_Dispose_ShouldBeSafe()
    {
        var manager = new ConfigurationManager();

        manager.Dispose();
        manager.Dispose();
    }

    [Fact(DisplayName = "Cohesion Test [Configuration] - Manager: DisposeAsync is safe")]
    public async Task Manager_DisposeAsync_ShouldBeSafe()
    {
        var manager = new ConfigurationManager();

        await manager.DisposeAsync();
        await manager.DisposeAsync();
    }

    [Fact(DisplayName = "Cohesion Test [Configuration] - Manager: Null options throws")]
    public void Manager_NullOptions_ShouldThrow()
    {
        Assert.Throws<ArgumentNullException>(() => new ConfigurationManager(null!));
    }

    [Fact(DisplayName = "Cohesion Test [Configuration] - Manager: Build rejects provider instances without loading or disposing them")]
    public void AddProvider_AfterBuild_ShouldLeaveRejectedProviderWithCaller()
    {
        // Arrange
        var manager = new ConfigurationManager();
        IConfigurationBuilder builder = manager;
        using var provider = new TrackingConfigurationProvider();

        // Act
        builder.Build();

        // Assert
        Should.Throw<InvalidOperationException>(() => manager.AddProvider(provider));
        Should.Throw<InvalidOperationException>(() => builder.AddProvider(provider));
        provider.WasLoaded.ShouldBeFalse();
        provider.WasDisposed.ShouldBeFalse();
        manager.Providers.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Configuration] - Manager: Build rejects synchronous and asynchronous factories without invoking them")]
    public void AddProvider_AfterBuild_ShouldRejectFactoriesWithoutInvokingThem()
    {
        // Arrange
        var manager = new ConfigurationManager();
        IConfigurationBuilder builder = manager;
        bool invoked = false;
        Func<IConfigurationBuilderContext, IConfigurationProvider> factory = _ =>
        {
            invoked = true;
            return new MockConfigurationProvider(_ => { });
        };
        Func<IConfigurationBuilderContext, Task<IConfigurationProvider>> asyncFactory =
            context => Task.FromResult(factory(context));

        // Act
        builder.Build();

        // Assert
        Should.Throw<InvalidOperationException>(() => manager.AddProvider(factory));
        Should.Throw<InvalidOperationException>(() => manager.AddProvider(asyncFactory));
        Should.Throw<InvalidOperationException>(() => builder.AddProvider(factory));
        Should.Throw<InvalidOperationException>(() => builder.AddProvider(asyncFactory));
        invoked.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Configuration] - Manager: AddProvider still validates null arguments first after Build")]
    public void AddProvider_NullArgumentAfterBuild_ShouldThrowArgumentNullException()
    {
        // Arrange
        var manager = new ConfigurationManager();
        IConfigurationBuilder builder = manager;
        IConfigurationProvider provider = null!;
        Func<IConfigurationBuilderContext, IConfigurationProvider> factory = null!;
        Func<IConfigurationBuilderContext, Task<IConfigurationProvider>> asyncFactory = null!;

        // Act
        builder.Build();

        // Assert
        Should.Throw<ArgumentNullException>(() => manager.AddProvider(provider));
        Should.Throw<ArgumentNullException>(() => manager.AddProvider(factory));
        Should.Throw<ArgumentNullException>(() => manager.AddProvider(asyncFactory));
        Should.Throw<ArgumentNullException>(() => builder.AddProvider(provider));
        Should.Throw<ArgumentNullException>(() => builder.AddProvider(factory));
        Should.Throw<ArgumentNullException>(() => builder.AddProvider(asyncFactory));
    }

    [Fact(DisplayName = "Cohesion Test [Configuration] - Manager: BuildAsync closes provider registration")]
    public async Task BuildAsync_WhenCalled_ShouldCloseRegistration()
    {
        // Arrange
        await using var manager = new ConfigurationManager();
        IConfigurationBuilder builder = manager;
        using var provider = new TrackingConfigurationProvider();

        // Act
        var configuration = await builder.BuildAsync(CancellationToken.None);

        // Assert
        configuration.ShouldBeSameAs(manager);
        Should.Throw<InvalidOperationException>(() => manager.AddProvider(provider));
        Should.Throw<InvalidOperationException>(() => builder.AddProvider(_ => provider));
    }

    [Fact(DisplayName = "Cohesion Test [Configuration] - Manager: BuildAsync waits for a registration in progress")]
    public async Task BuildAsync_DuringRegistration_ShouldWaitForProvider()
    {
        // Arrange
        await using var manager = new ConfigurationManager();
        IConfigurationBuilder builder = manager;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource<IConfigurationProvider>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = Task.Run(() => manager.AddProvider(_ =>
        {
            started.SetResult();
            return ready.Task.WaitAsync(timeout.Token);
        }), timeout.Token);
        await started.Task.WaitAsync(timeout.Token);

        // Act
        var build = builder.BuildAsync(timeout.Token);
        bool completedDuringRegistration = build.IsCompleted;
        ready.SetResult(new MockConfigurationProvider(entries => entries["key1"] = "value1"));
        await registration;
        var configuration = await build;

        // Assert
        completedDuringRegistration.ShouldBeFalse();
        configuration["key1"].ShouldBe("value1");
    }

    [Fact(DisplayName = "Cohesion Test [Configuration] - Manager: Canceled BuildAsync leaves registration open")]
    public async Task BuildAsync_WithCanceledToken_ShouldLeaveRegistrationOpen()
    {
        // Arrange
        await using var manager = new ConfigurationManager();
        IConfigurationBuilder builder = manager;
        var token = new CancellationToken(canceled: true);

        // Act
        var build = builder.BuildAsync(token).AsTask();

        // Assert
        await Should.ThrowAsync<OperationCanceledException>(build);
        manager.AddProvider(new MockConfigurationProvider(entries => entries["key1"] = "value1"));
        manager["key1"].ShouldBe("value1");
    }

    [Fact(DisplayName = "Cohesion Test [Configuration] - Manager: Repeated builds return the same manager and preserve loaded values")]
    public void Build_WhenCalledTwice_ShouldReturnSameManagerWithLoadedValues()
    {
        // Arrange
        var manager = new ConfigurationManager();
        IConfigurationBuilder builder = manager;
        manager.AddProvider(new MockConfigurationProvider(entries => entries["section:key1"] = "value1"));

        // Act
        var first = builder.Build();
        var second = builder.Build();

        // Assert
        first.ShouldBeSameAs(manager);
        second.ShouldBeSameAs(manager);
        second["section:key1"].ShouldBe("value1");
        manager.GetValue("section:key1").ShouldNotBeNull().Value.ShouldBe("value1");
        manager.GetEntry("section:key1").ShouldNotBeNull();
        manager.GetSection("section").ShouldNotBeNull();
        manager.ShouldHaveSingleItem();
    }

    [Fact(DisplayName = "Cohesion Test [Configuration] - Manager: Indexer updates existing values after Build")]
    public void Indexer_AfterBuild_ShouldUpdateExistingValue()
    {
        // Arrange
        var manager = new ConfigurationManager();
        manager.AddProvider(new MockConfigurationProvider(entries => entries["key1"] = "original"));
        var configuration = ((IConfigurationBuilder)manager).Build();

        // Act
        manager["key1"] = "updated";

        // Assert
        configuration["key1"].ShouldBe("updated");
    }

    [Fact(DisplayName = "Cohesion Test [Configuration] - Manager: Build throws after disposal")]
    public void Build_AfterDispose_ShouldThrowObjectDisposedException()
    {
        // Arrange
        var manager = new ConfigurationManager();
        IConfigurationBuilder builder = manager;
        manager.Dispose();

        // Act
        Action build = () => builder.Build();

        // Assert
        Should.Throw<ObjectDisposedException>(build);
    }

    [Fact(DisplayName = "Cohesion Test [Configuration] - Manager: BuildAsync throws after disposal")]
    public async Task BuildAsync_AfterDisposeAsync_ShouldThrowObjectDisposedException()
    {
        // Arrange
        var manager = new ConfigurationManager();
        IConfigurationBuilder builder = manager;
        await manager.DisposeAsync();

        // Act
        Func<Task> build = () => builder.BuildAsync(CancellationToken.None).AsTask();

        // Assert
        await Should.ThrowAsync<ObjectDisposedException>(build);
    }

    [Fact(DisplayName = "Cohesion Test [Configuration] - Manager: Build preserves providers loaded from options")]
    public void Build_WithPreconfiguredProviders_ShouldKeepProvidersAndValuesVisible()
    {
        // Arrange
        var options = new ConfigurationOptions();
        var provider = new MockConfigurationProvider(entries => entries["key1"] = "value1");
        options.Providers.Add(provider);
        var manager = new ConfigurationManager(options);

        // Act
        var configuration = ((IConfigurationBuilder)manager).Build();

        // Assert
        configuration.Providers.ShouldHaveSingleItem().ShouldBeSameAs(provider);
        configuration["key1"].ShouldBe("value1");
    }

    private sealed class TrackingConfigurationProvider : ConfigurationProvider
    {
        public override string Name => nameof(TrackingConfigurationProvider);
        public bool WasLoaded { get; private set; }
        public bool WasDisposed { get; private set; }

        protected override Task OnLoadAsync(IDictionary<Path, string?> entries, CancellationToken cancellationToken = default)
        {
            WasLoaded = true;
            return Task.CompletedTask;
        }

        protected override ValueTask OnDisposeAsync(IEnumerable<IConfigurationEntry> entries)
        {
            WasDisposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowingConfigurationProvider : ConfigurationProvider
    {
        private readonly Exception _exception;

        public ThrowingConfigurationProvider(string name, Exception exception)
        {
            Name = name;
            _exception = exception;
        }

        public override string Name { get; }

        protected override Task OnLoadAsync(IDictionary<Path, string?> entries, CancellationToken cancellationToken = default)
        {
            throw _exception;
        }
    }

    private sealed class TrackingThrowingConfigurationProvider : ConfigurationProvider
    {
        private readonly Exception _exception;

        public TrackingThrowingConfigurationProvider(string name, Exception exception)
        {
            Name = name;
            _exception = exception;
        }

        public override string Name { get; }
        public bool WasDisposed { get; private set; }

        protected override Task OnLoadAsync(IDictionary<Path, string?> entries, CancellationToken cancellationToken = default)
        {
            throw _exception;
        }

        protected override ValueTask OnDisposeAsync(IEnumerable<IConfigurationEntry> entries)
        {
            WasDisposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class DelayedConfigurationProvider : ConfigurationProvider
    {
        private readonly TimeSpan _delay;
        private readonly Action<IDictionary<Path, string?>> _onLoad;

        public DelayedConfigurationProvider(string name, TimeSpan delay, Action<IDictionary<Path, string?>> onLoad)
        {
            Name = name;
            _delay = delay;
            _onLoad = onLoad;
        }

        public override string Name { get; }

        protected override async Task OnLoadAsync(IDictionary<Path, string?> entries, CancellationToken cancellationToken = default)
        {
            await Task.Delay(_delay).ConfigureAwait(false);
            _onLoad.Invoke(entries);
        }
    }
}
