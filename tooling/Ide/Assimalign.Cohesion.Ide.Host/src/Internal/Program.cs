using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

using Assimalign.Cohesion.Ide.Database;
using Assimalign.Cohesion.Ide.Web;

namespace Assimalign.Cohesion.Ide.Host.Internal;

internal static class Program
{
    private static async Task<int> Main()
    {
        try
        {
            using var input = new BufferedStream(Console.OpenStandardInput());
            using Stream output = Console.OpenStandardOutput();
            // Keep incidental console writes out of the JSON-RPC frame stream.
            Console.SetOut(Console.Error);
            var tools = new List<ITool>();
            tools.Add(new DatabaseTool());
            tools.Add(new WebTool());
            await ToolServer.RunAsync(input, output, tools).ConfigureAwait(false);
            return 0;
        }
        catch (IOException exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 1;
        }
    }
}
