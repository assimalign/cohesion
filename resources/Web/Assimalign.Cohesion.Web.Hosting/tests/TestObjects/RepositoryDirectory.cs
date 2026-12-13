using System;
using System.IO;

namespace Assimalign.Cohesion.Web.Hosting.Tests.TestObjects;

/// <summary>
/// Finds the root of the repository the tests were built from: the nearest directory above the test
/// output that holds <c>global.json</c> and <c>assets/schemas</c>.
/// </summary>
internal static class RepositoryDirectory
{
    /// <summary>
    /// Finds the repository root.
    /// </summary>
    /// <returns>The root directory.</returns>
    /// <exception cref="DirectoryNotFoundException">Thrown when the tests do not run from inside the repository.</exception>
    public static string Find()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "global.json"))
                && Directory.Exists(Path.Combine(directory.FullName, "assets", "schemas")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException($"No repository root above {AppContext.BaseDirectory}.");
    }
}
