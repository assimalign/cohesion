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
public sealed class AuthoringPropertyTests
{
    private readonly ITestOutputHelper _output;

    /// <summary>Initializes the test with xUnit output.</summary>
    /// <param name="output">The test output.</param>
    public AuthoringPropertyTests(ITestOutputHelper output)
    {
        _output = output;
    }

    // guards #193 no-property-an-apphost-assigns-can-be-read
    [Fact(DisplayName = "Cohesion Test [Fabric] - GetProperties: Assignable AppHost properties should have no getter")]
    public void GetProperties_PublicAssignableSurface_ShouldRefuseReads()
    {
        // Arrange
        Assembly[] assemblies =
        [
            typeof(FabricReference).Assembly,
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
            .Select(property => (Name: $"{property.DeclaringType!.Name}.{property.Name}", Getter: property.GetMethod));

        // Extension property accessors are exposed as static methods on the extension container.
        var extensions = publicTypes.SelectMany(type =>
        {
            var methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly);
            return methods.Where(method => method.IsPublic && method.Name.StartsWith("set_", StringComparison.Ordinal))
                .Select(setter => (
                    Name: $"{type.Name}.{setter.Name[4..]}",
                    Getter: methods.FirstOrDefault(getter =>
                        getter.Name == $"get_{setter.Name[4..]}"
                        && getter.GetParameters().Select(parameter => parameter.ParameterType)
                            .SequenceEqual(setter.GetParameters().SkipLast(1).Select(parameter => parameter.ParameterType)))));
        });

        var assignable = properties.Concat(extensions).ToArray();
        var withGetter = assignable.Where(property => property.Getter is not null).Select(property => property.Name).ToArray();

        _output.WriteLine($"{assignable.Length} assignable properties, {assignable.Length - withGetter.Length} without a getter, {withGetter.Length} with a getter.");

        // Assert
        withGetter.ShouldBeEmpty();
        assignable.Length.ShouldBeGreaterThanOrEqualTo(43);
    }
}
