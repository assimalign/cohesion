using System;
using System.Linq;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.DependencyInjection.Tests;

public class ServiceProviderBuilderTests
{
    [Fact(DisplayName = "Cohesion Test [DependencyInjection] - Container: Should not be shared between builders")]
    public void Container_ForSeparateBuilders_ShouldNotShareAContainer()
    {
        // Arrange
        var first = new ServiceProviderBuilder();
        var second = new ServiceProviderBuilder();

        // Act
        first.AddSingleton<IMarkerService>(new FirstService());

        // Assert
        first.Container.ShouldNotBeSameAs(second.Container);
        first.Container.Count.ShouldBe(1);
        second.Container.Count.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [DependencyInjection] - Container: Should return the same container for the same builder")]
    public void Container_OnRepeatedAccess_ShouldReturnTheSameContainer()
    {
        // Arrange
        var builder = new ServiceProviderBuilder();

        // Act
        var container = builder.Container;

        // Assert
        builder.Container.ShouldBeSameAs(container);
    }

    [Fact(DisplayName = "Cohesion Test [DependencyInjection] - Build: Should resolve only the owning builder's registrations")]
    public void Build_ForSeparateBuilders_ShouldResolveOwnRegistrations()
    {
        // Arrange
        var first = new ServiceProviderBuilder();
        var second = new ServiceProviderBuilder();

        first.AddSingleton<IMarkerService>(new FirstService());
        second.AddSingleton<IMarkerService>(new SecondService());

        // Act
        var firstProvider = ((IServiceProviderBuilder)first).Build();
        var secondProvider = ((IServiceProviderBuilder)second).Build();

        // Assert
        firstProvider.GetRequiredService<IMarkerService>().ShouldBeOfType<FirstService>();
        secondProvider.GetRequiredService<IMarkerService>().ShouldBeOfType<SecondService>();
    }

    [Fact(DisplayName = "Cohesion Test [DependencyInjection] - Build: Should reject subsequent calls to Add")]
    public void Build_WhenAddIsCalledLater_ShouldThrowInvalidOperationException()
    {
        // Arrange
        IServiceProviderBuilder builder = new ServiceProviderBuilder();
        var descriptor = ServiceDescriptor.Singleton<IMarkerService>(new FirstService());
        using var provider = (ServiceProvider)builder.Build();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() => builder.Add(descriptor));

        // Assert
        exception.Message.ShouldBe(ErrorMessages.ServiceCollectionReadOnly);
    }

    [Fact(DisplayName = "Cohesion Test [DependencyInjection] - Build: Should reject subsequent calls to Container.Register")]
    public void Build_WhenContainerRegisterIsCalledLater_ShouldThrowInvalidOperationException()
    {
        // Arrange
        IServiceProviderBuilder builder = new ServiceProviderBuilder();
        var descriptor = ServiceDescriptor.Singleton<IMarkerService>(new FirstService());
        using var provider = (ServiceProvider)builder.Build();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() => builder.Container.Register(descriptor));

        // Assert
        exception.Message.ShouldBe(ErrorMessages.ServiceCollectionReadOnly);
    }

    [Fact(DisplayName = "Cohesion Test [DependencyInjection] - Build: Should keep registered descriptors readable")]
    public void Build_WithRegistrations_ShouldKeepDescriptorsReadable()
    {
        // Arrange
        IServiceProviderBuilder builder = new ServiceProviderBuilder();
        var first = ServiceDescriptor.Singleton<IMarkerService>(new FirstService());
        var second = ServiceDescriptor.Singleton<IMarkerService>(new SecondService());
        builder.Add(first);
        builder.Add(second);

        // Act
        using var provider = (ServiceProvider)builder.Build();

        // Assert
        builder.Container.Count.ShouldBe(2);
        builder.Container[0].ShouldBeSameAs(first);
        builder.Container.ToArray().ShouldBe([first, second]);
    }

    [Fact(DisplayName = "Cohesion Test [DependencyInjection] - Build: Should return a new provider on each call")]
    public void Build_WhenCalledTwice_ShouldReturnDistinctProvidersWithTheSameRegistrations()
    {
        // Arrange
        IServiceProviderBuilder builder = new ServiceProviderBuilder();
        var service = new FirstService();
        builder.AddSingleton<IMarkerService>(service);

        // Act
        using var first = (ServiceProvider)builder.Build();
        using var second = (ServiceProvider)builder.Build();

        // Assert
        second.ShouldNotBeSameAs(first);
        first.GetRequiredService<IMarkerService>().ShouldBeSameAs(service);
        second.GetRequiredService<IMarkerService>().ShouldBeSameAs(service);
    }

    [Fact(DisplayName = "Cohesion Test [DependencyInjection] - Build: Should preserve the provider when a later Add is rejected")]
    public void Build_WhenLaterAddIsRejected_ShouldStillResolveTheOriginalService()
    {
        // Arrange
        IServiceProviderBuilder builder = new ServiceProviderBuilder();
        var service = new FirstService();
        builder.AddSingleton<IMarkerService>(service);
        using var provider = (ServiceProvider)builder.Build();
        var replacement = ServiceDescriptor.Singleton<IMarkerService>(new SecondService());

        // Act
        Should.Throw<InvalidOperationException>(() => builder.Add(replacement));

        // Assert
        provider.GetRequiredService<IMarkerService>().ShouldBeSameAs(service);
    }

    [Fact(DisplayName = "Cohesion Test [DependencyInjection] - Build: Should not require disposing the builder")]
    public void Build_WithServiceProviderBuilder_ShouldNotRequireBuilderDisposal()
    {
        // Arrange
        var builderType = typeof(ServiceProviderBuilder);

        // Act
        bool isDisposable = typeof(IDisposable).IsAssignableFrom(builderType);

        // Assert
        isDisposable.ShouldBeFalse();
    }

    private interface IMarkerService
    {
    }

    private sealed class FirstService : IMarkerService
    {
    }

    private sealed class SecondService : IMarkerService
    {
    }
}
