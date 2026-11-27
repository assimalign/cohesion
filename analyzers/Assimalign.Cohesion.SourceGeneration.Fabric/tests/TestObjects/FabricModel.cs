namespace Assimalign.Cohesion.SourceGeneration.Fabric.Tests;

internal static class FabricModel
{
    internal const string Source = """
        using System;
        using System.Collections;
        using System.Collections.Generic;
        using System.Runtime.CompilerServices;

        namespace Assimalign.Cohesion.Fabric
        {
            public abstract class Declaration { }
            public abstract class ProgramDeclaration : Declaration { }
            public abstract class TierDeclaration { }
            public abstract class FabricApplicationTargetSection { }
            public interface IFabricApplicationBuilder { }
            public interface IPlatformOptions { }
            public class WorkloadHatch : Declaration { }

            [CollectionBuilder(typeof(DeclarationListFactory), nameof(DeclarationListFactory.Create))]
            public sealed class DeclarationList<T> : IEnumerable<T>
            {
                internal DeclarationList(ReadOnlySpan<T> values) { }
                public IEnumerator<T> GetEnumerator() => throw new NotImplementedException();
                IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
            }

            public static class DeclarationListFactory
            {
                public static DeclarationList<T> Create<T>(ReadOnlySpan<T> values) => new(values);
            }

            public class DeclarationMap<T> { public T this[string key] { set { } } }
            public sealed class Settings : DeclarationMap<int> { }

            public sealed class Example : ProgramDeclaration
            {
                public Settings Settings { init { } }
                public DeclarationList<int> List { init { } }
                public Ignition Options { init { } }
                public int Count { set { } }
                public Example Chained { set { } }
            }

            public sealed class Ignition : IPlatformOptions { public int Value { init { } } }
            public sealed class Tier : TierDeclaration { }
            public sealed class Portable : Declaration { }
            public sealed class ExternalSection { public int WriteOnly { set { } } }
            public sealed class CustomBuilder : IFabricApplicationBuilder { public void Add(string name, object value) { } }

            public static class PlatformExtensions
            {
                extension(IFabricApplicationBuilder builder)
                {
                    public string Storage => string.Empty;
                }

                extension(WorkloadHatch hatch)
                {
                    public Ignition Ignition { set { } }
                }
            }
        }

        namespace Assimalign.Cohesion.Fabric.Providers
        {
            public sealed class KubernetesSection : FabricApplicationTargetSection { public int Kubernetes { get; set; } }
            public sealed class OffsiteSection : FabricApplicationTargetSection { }
            public sealed class NetworkingSection { }
            public sealed class WorkloadDeclaration : Declaration { public Ignition Kubernetes { init { } } }
            public sealed class IdentityHubDeclaration : Declaration { }
            public sealed class PodTemplatePatches : DeclarationMap<int> { }
        }
        """;
}
