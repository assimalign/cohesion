namespace Assimalign.Cohesion.SourceGeneration.Fabric.Tests.TestObjects;

/// <summary>
/// A minimal source model of the fabric types the generator resolves by name.
/// </summary>
internal static class FabricModel
{
    internal const string WebResource = "Assimalign.Cohesion.Fabric.Web.WebResource";

    internal const string Source = """
        namespace Assimalign.Cohesion.Fabric
        {
            public interface IResource
            {
            }

            public interface IProgramProject<TResource> where TResource : IResource
            {
                static abstract string Path { get; }

                static virtual string? AssemblyName => null;
            }

            public sealed class NotAResource
            {
            }

            public sealed class GenericResource<T> : IResource
            {
            }
        }

        namespace Assimalign.Cohesion.Fabric.Web
        {
            public sealed class WebResource : Assimalign.Cohesion.Fabric.IResource
            {
            }
        }

        namespace AppHost
        {
            using Assimalign.Cohesion.Fabric;

            internal sealed class LocalResource : IResource
            {
            }

            internal static class Reader
            {
                internal static string Path<TProject, TResource>()
                    where TProject : IProgramProject<TResource>
                    where TResource : IResource
                    => TProject.Path;

                internal static string? AssemblyName<TProject, TResource>()
                    where TProject : IProgramProject<TResource>
                    where TResource : IResource
                    => TProject.AssemblyName;
            }
        }
        """;
}
