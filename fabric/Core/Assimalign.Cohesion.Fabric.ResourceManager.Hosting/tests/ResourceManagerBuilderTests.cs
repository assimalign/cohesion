using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;
using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;
using Assimalign.Cohesion.Fabric.Web;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests;

/// <summary>
/// Verifies that a completed manager cannot be reconfigured.
/// </summary>
public sealed class ResourceManagerBuilderTests
{
    private const string Prefix = "Cohesion Test [Fabric.ResourceManager.Hosting] - ";

    [Fact(DisplayName = Prefix + "Build: Should dispose factory results in reverse order and reject a second build")]
    public void Build_WithDuplicateProviders_ShouldDisposeCreatedInstancesAndPreventRetry()
    {
        var log = new List<string>();
        var builder = ResourceManagerApplication.CreateBuilder().UseTenant("contoso")
            .AddPlatform(_ => new TestPlatform { Disposing = () => log.Add("platform") })
            .AddProvider(_ => Create("first"))
            .AddProvider(_ => Create("second"));

        var failure = Should.Throw<InvalidOperationException>(() => builder.Build());

        failure.Message.ShouldContain("More than one provider");
        log.ShouldBe(["created first", "created second", "disposed second", "disposed first", "platform"]);
        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldBe(ResourceManagerErrorMessages.BuilderAlreadyBuilt);
        Should.Throw<InvalidOperationException>(() => builder.UseTenant("other")).Message.ShouldBe(ResourceManagerErrorMessages.BuilderAlreadyBuilt);
        log.Count.ShouldBe(5);

        RecordingProvider Create(string name)
        {
            log.Add("created " + name);
            return new RecordingProvider(TestResource.Owners, [])
            {
                Disposing = async () =>
                {
                    await Task.Yield();
                    log.Add("disposed " + name);
                    if (name == "second")
                    {
                        throw new IOException();
                    }
                }
            };
        }
    }

    [Fact(DisplayName = Prefix + "Build: Should dispose only platforms supplied by factories if selection fails")]
    public void Build_WithAmbiguousSelection_ShouldDisposeFactoryPlatformsOnly()
    {
        var log = new List<string>();
        var builder = ResourceManagerApplication.CreateBuilder().UseTenant("contoso")
            .AddPlatform(new TestPlatform { Disposing = () => log.Add("caller") })
            .AddPlatform(_ => new TestPlatform { Name = "other", Disposing = () => log.Add("other") });

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldContain("UsePlatform");

        log.ShouldBe(["other"]);
        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldBe(ResourceManagerErrorMessages.BuilderAlreadyBuilt);
    }

    [Theory(DisplayName = Prefix + "Build: Should identify a null factory result and close the builder")]
    [InlineData(true)]
    [InlineData(false)]
    public void Build_WithNullFactoryResult_ShouldIdentifyTheFactory(bool platform)
    {
        var builder = ResourceManagerApplication.CreateBuilder().UseTenant("contoso");
        if (platform)
        {
            builder.AddPlatform(_ => null!);
        }
        else
        {
            builder.AddPlatform(new TestPlatform()).AddProvider(_ => null!);
        }

        var exception = Should.Throw<InvalidOperationException>(() => builder.Build());

        exception.Message.ShouldBe(platform ? ResourceManagerErrorMessages.PlatformFactoryNull : ResourceManagerErrorMessages.ProviderFactoryNull);
        exception.Message.ShouldContain(platform ? "platform" : "provider");
        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldBe(ResourceManagerErrorMessages.BuilderAlreadyBuilt);
    }

    [Theory(DisplayName = Prefix + "DisposeAsync: Should dispose a shared factory result once and preserve a borrowed registration")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task DisposeAsync_WithSharedInstance_ShouldPreferAsyncAndRespectBorrowedRoles(bool borrowedPlatform, bool borrowedProvider)
    {
        var log = new List<string>();
        var shared = new RecordingProvider(TestResource.Owners, log)
        {
            Disposing = () => { log.Add("asynchronous disposal"); return ValueTask.CompletedTask; }
        };
        var builder = ResourceManagerApplication.CreateBuilder().UseTenant("contoso");
        if (borrowedPlatform)
        {
            builder.AddPlatform(shared);
        }
        else
        {
            builder.AddPlatform(_ => shared);
        }
        if (borrowedProvider)
        {
            builder.AddProvider(shared);
        }
        else
        {
            builder.AddProvider(_ => shared);
        }

        await ((IAsyncDisposable)builder.Build()).DisposeAsync();

        string[] expected = borrowedPlatform || borrowedProvider ? [] : ["asynchronous disposal"];
        log.ShouldBe(expected);
    }

    [Theory(DisplayName = Prefix + "DisposeAsync: Should stop HTTP then dispose owned instances in reverse order and surface all failures")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task DisposeAsync_WithFactoryAndBorrowedInstances_ShouldReleaseOnlyOwnedInstancesAndSurfaceFailures(int failures)
    {
        var log = new List<string>();
        var providerFailure = new IOException();
        var platformFailure = new InvalidOperationException();
        var store = new RejectingStore();
        ResourceManagerApplication? manager = null;
        var borrowed = new RecordingProvider(TestResource.Platforms, [])
        {
            Disposing = () => { log.Add("borrowed provider"); return ValueTask.CompletedTask; }
        };
        manager = ResourceManagerApplication.CreateBuilder().UseTenant("contoso").UseStore(store)
            .UseHttp(new IPEndPoint(IPAddress.Loopback, 0))
            .AddPlatform(new TestPlatform { Name = "borrowed", Disposing = () => log.Add("borrowed platform") })
            .AddPlatform(_ => new TestPlatform
            {
                Disposing = () =>
                {
                    log.Add("platform");
                    if (failures == 2)
                    {
                        throw platformFailure;
                    }
                }
            })
            .UsePipeline(pipeline => pipeline.UsePlatform("test"))
            .AddProvider(_ => new RecordingProvider(TestResource.Owners, [])
            {
                Disposing = () => { log.Add("first"); return ValueTask.CompletedTask; }
            })
            .AddProvider(borrowed)
            .AddProvider(_ => new RecordingProvider(TestResource.Children, [])
            {
                Disposing = async () =>
                {
                    await Task.Yield();
                    log.Add(manager!.HttpEndpoint is null ? "second" : "HTTP still running");
                    if (failures > 0)
                    {
                        throw providerFailure;
                    }
                }
            }).Build();
        await manager.StartAsync();
        manager.HttpEndpoint.ShouldNotBeNull();

        var disposal = ((IAsyncDisposable)manager).DisposeAsync().AsTask();

        if (failures == 0)
        {
            await disposal;
        }
        else if (failures == 1)
        {
            (await Should.ThrowAsync<IOException>(() => disposal)).ShouldBeSameAs(providerFailure);
        }
        else
        {
            var aggregate = await Should.ThrowAsync<AggregateException>(() => disposal);
            aggregate.InnerExceptions.ShouldBe([providerFailure, platformFailure]);
        }
        await ((IAsyncDisposable)manager).DisposeAsync();
        log.ShouldBe(["second", "first", "platform"]);
        store.Disposed.ShouldBeFalse();
    }

    [Fact(DisplayName = Prefix + "UseFileStore: Should create the selected directory only during Build")]
    public async Task UseFileStore_WithNewPath_ShouldDeferCreationUntilBuild()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "store");
            var builder = ResourceManagerApplication.CreateBuilder().UseTenant("contoso")
                .AddPlatform(new TestPlatform()).UseFileStore(path);
            Directory.Exists(path).ShouldBeFalse();

            await using var manager = builder.Build();

            Directory.Exists(path).ShouldBeTrue();
            manager.Context.Store.ShouldBeOfType<FileResourceManagerStore>();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact(DisplayName = Prefix + "Builder: Should reject default tenant and category values at registration")]
    public void Register_WithDefaultValues_ShouldRefuseInvalidNamesAndCategories()
    {
        var builder = ResourceManagerApplication.CreateBuilder();
        var pipeline = new ResourceManagerPipeline();

        Should.Throw<ArgumentException>(() => builder.UseTenant(default)).ParamName.ShouldBe("tenant");
        Should.Throw<ArgumentException>(() => builder.AddPatchContract<WebResourceProperties>(default!)).ParamName.ShouldBe("category");
        Should.Throw<ArgumentException>(() => pipeline.UseTenantAction(default!, "act", (_, _) => throw new InvalidOperationException()))
            .ParamName.ShouldBe("category");
        Should.Throw<ArgumentException>(() => pipeline.UseApplicationAction(default!, "act", (_, _) => throw new InvalidOperationException()))
            .ParamName.ShouldBe("category");
        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldBe(ResourceManagerErrorMessages.TenantMissing);
        Should.Throw<InvalidOperationException>(() => builder.UseTenant("contoso")).Message.ShouldBe(ResourceManagerErrorMessages.BuilderAlreadyBuilt);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - Build: Should close every registration and configuration method")]
    public async Task Build_AfterSuccess_ShouldRejectEveryAddAndUseMethod()
    {
        var platform = new TestPlatform();
        var provider = new RecordingProvider(TestResource.Owners, []);
        var builder = ResourceManagerApplication.CreateBuilder().UseTenant("contoso").AddPlatform(platform);
        await using var manager = builder.Build();
        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        IResourceManagerApplicationBuilder registration = builder;

        Action[] calls =
        [
            () => builder.UseTenant("other"),
            () => builder.UseHttp(new IPEndPoint(IPAddress.Loopback, 0)),
            () => builder.UsePipeline(_ => { }),
            () => builder.UseReadinessTimeout(TimeSpan.Zero),
            () => builder.UseStore(new InMemoryResourceManagerStore()),
            () => builder.UseFileStore(path),
            () => builder.AddPlatform(platform),
            () => builder.AddPlatform(_ => platform),
            () => builder.AddProvider(provider),
            () => builder.AddProvider(_ => provider),
            () => builder.AddPatchContract<WebResourceProperties>(ResourceCategory.WebApp),
            () => builder.AddAccessProvider(new TestAccessProvider(true)),
            () => registration.AddPlatform(platform),
            () => registration.AddPlatform(_ => platform),
            () => registration.AddProvider(provider),
            () => registration.AddProvider(_ => provider),
            () => registration.AddPatchContract<WebResourceProperties>(ResourceCategory.WebApp),
            () => registration.AddAccessProvider(new TestAccessProvider(true)),
            () => builder.Build()
        ];

        foreach (var call in calls)
        {
            Should.Throw<InvalidOperationException>(call).Message.ShouldBe(ResourceManagerErrorMessages.BuilderAlreadyBuilt);
        }
        Directory.Exists(path).ShouldBeFalse();
        manager.Context.Providers.ShouldBeEmpty();
    }
}
