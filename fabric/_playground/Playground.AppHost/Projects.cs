using System.Linq;
using System.Reflection;

using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Fabric.Web;
using Assimalign.Cohesion.Generated.Playground.Web;

namespace Playground.AppHost;

internal static class Projects
{
    internal sealed class PlaygroundWeb : IProgramProject<WebResource>
    {
        private static readonly Assembly _assembly = typeof(ProgramBridge).Assembly;

        public static string Path => _assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == "CohesionProgramProjectPath").Value!;

        public static string? AssemblyName => _assembly.GetName().Name;
    }
}
