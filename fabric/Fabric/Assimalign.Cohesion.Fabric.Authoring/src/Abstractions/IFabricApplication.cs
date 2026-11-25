using System;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Runs the command selected for a built fabric application.
/// </summary>
public interface IFabricApplication : IDisposable, IAsyncDisposable
{
    /// <summary>
    /// Runs the requested command with the application's validated declarations.
    /// </summary>
    /// <param name="args">The command-line arguments.</param>
    /// <returns>A task with the command's exit code, or 2 for invalid arguments.</returns>
    /// <exception cref="InvalidOperationException">The application has already run.</exception>
    Task<int> RunAsync(string[]? args);
}
