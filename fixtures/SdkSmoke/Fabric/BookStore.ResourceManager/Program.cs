using System;
using System.Linq;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Web;

namespace BookStore.ResourceManager;

internal static class Program
{
    private static async Task<int> Main()
    {
        var provider = InProcessResources.Providers.Single();
        var model = await provider.BuildModelAsync();
        var web = (WebResource)model.Definitions.Single().Resource;
        var path = web.Properties!.Program!.ProjectPath!;
        Console.WriteLine(model.Scope.GetPath());
        return await provider.Programs[path](null, [web.Name.ToString()]);
    }
}
