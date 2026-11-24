using System;
using System.ComponentModel;
using System.Threading;

using Assimalign.Cohesion.Fabric.Internal;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Registers the SDK's application runner for the process.
/// </summary>
public static class FabricApplicationRunner
{
    private static readonly IFabricApplicationRunner _defaultRunner = new DefaultFabricApplicationRunner();
    private static IFabricApplicationRunner? _runner;

    /// <summary>
    /// Registers the application runner once during SDK initialization.
    /// </summary>
    /// <param name="runner">The SDK's runner.</param>
    /// <exception cref="ArgumentNullException"><paramref name="runner"/> is null.</exception>
    /// <exception cref="InvalidOperationException">An application runner is already registered.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void Register(IFabricApplicationRunner runner)
    {
        ArgumentNullException.ThrowIfNull(runner);
        if (Interlocked.CompareExchange(ref _runner, runner, null) is not null)
        {
            throw new InvalidOperationException(ErrorMessages.ApplicationRunnerAlreadyRegistered);
        }
    }

    internal static IFabricApplicationRunner Current => Volatile.Read(ref _runner) ?? _defaultRunner;

    internal static void ResetForTests() => Volatile.Write(ref _runner, null);
}
