using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;

using Assimalign.Cohesion.Fabric.ResourceModel;
using Assimalign.Cohesion.Fabric.Providers;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Assimalign.Cohesion.Fabric.Hosting.Tests;

[UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "The xUnit host inspects the untrimmed product assemblies.")]
[UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "The xUnit host inspects the untrimmed product assemblies.")]
public sealed class AuthoringPropertyTests(ITestOutputHelper output)
{
    // guards #193 no-property-an-apphost-assigns-can-be-read
    [Fact(DisplayName = "Cohesion Test [Fabric] - GetProperties: AppHost assignments should have no readable getter")]
    public void GetProperties_PublicAssignableSurface_ShouldRefuseReads()
    {
        // Arrange
        Assembly[] assemblies =
        [
            typeof(FabricRef).Assembly,
            typeof(IFabricApplicationBuilder).Assembly,
            typeof(ProgramResource).Assembly,
            typeof(FabricApplication).Assembly,
            typeof(Workload).Assembly,
            typeof(NetworkingSection).Assembly,
            typeof(Volume).Assembly,
            typeof(InProcessSection).Assembly,
        ];
        Type[] providerMetadata = [typeof(ProgramDescriptor), typeof(ProgramPortDescriptor), typeof(ProgramPrivileges), typeof(PlatformOptionsContext)];

        // Act
        var publicTypes = assemblies.SelectMany(assembly => assembly.GetExportedTypes())
            .Where(type => type.Namespace == typeof(IFabricApplicationBuilder).Namespace
                || type.Namespace == typeof(FabricApplication).Namespace
                || type.Namespace == typeof(Workload).Namespace)
            .Except(providerMetadata)
            .ToArray();

        var properties = publicTypes
            .SelectMany(type => type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Where(property => property.SetMethod is { IsPublic: true })
            .Select(property => (Name: $"{property.DeclaringType!.Name}.{property.Name}", Getter: property.GetGetMethod()));

        // Extension property accessors are exposed as static methods on the extension container.
        var extensions = publicTypes.SelectMany(type =>
        {
            var methods = type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
            return methods.Where(method => method.Name.StartsWith("set_", StringComparison.Ordinal))
                .Select(setter => (
                    Name: $"{type.Name}.{setter.Name[4..]}",
                    Getter: methods.FirstOrDefault(getter =>
                        getter.Name == $"get_{setter.Name[4..]}"
                        && getter.GetParameters().Select(parameter => parameter.ParameterType)
                            .SequenceEqual(setter.GetParameters().SkipLast(1).Select(parameter => parameter.ParameterType)))));
        });

        var assignable = properties.Concat(extensions).ToArray();
        var withoutGetter = assignable.Count(property => property.Getter is null);
        var errorGetters = assignable.Count(property => property.Getter?.GetCustomAttribute<ObsoleteAttribute>() is { IsError: true });

        output.WriteLine($"Assignable properties {assignable.Length}, no public getter {withoutGetter}, error getter {errorGetters}.");

        // Assert
        assignable.Where(property => property.Getter is not null
            && property.Getter.GetCustomAttribute<ObsoleteAttribute>() is not { IsError: true })
            .Select(property => property.Name).ShouldBeEmpty();
        // The fabric assemblies contribute 31 setter-only properties and 15 error getters.
        withoutGetter.ShouldBeGreaterThanOrEqualTo(31);
        errorGetters.ShouldBeGreaterThanOrEqualTo(15);
        assignable.Length.ShouldBe(withoutGetter + errorGetters);
    }
}
