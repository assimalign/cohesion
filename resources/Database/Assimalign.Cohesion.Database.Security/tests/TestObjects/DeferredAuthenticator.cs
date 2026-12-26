using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace Assimalign.Cohesion.Database.Security.Tests;

/// <summary>
/// An authenticator whose one verdict is pending until it is awaited.
/// </summary>
/// <remarks>
/// A core that only yields can be finished before its caller looks at the task, and the caller
/// then takes the path of a verdict that is already there.
/// </remarks>
internal sealed class DeferredAuthenticator : DatabaseAuthenticator, IValueTaskSource<ClaimsPrincipal?>
{
    private readonly ClaimsPrincipal? _result;
    private bool _isAwaited;

    /// <summary>
    /// Initializes a new instance of the <see cref="DeferredAuthenticator"/> class.
    /// </summary>
    /// <param name="result">Who the caller is, or null to refuse the attempt.</param>
    public DeferredAuthenticator(ClaimsPrincipal? result)
    {
        _result = result;
    }

    /// <inheritdoc />
    protected override ValueTask<ClaimsPrincipal?> AuthenticateCoreAsync(string database, string principal, ReadOnlyMemory<byte> evidence, CancellationToken cancellationToken)
        => new(this, token: 0);

    ValueTaskSourceStatus IValueTaskSource<ClaimsPrincipal?>.GetStatus(short token)
        => Volatile.Read(ref _isAwaited) ? ValueTaskSourceStatus.Succeeded : ValueTaskSourceStatus.Pending;

    void IValueTaskSource<ClaimsPrincipal?>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
    {
        Volatile.Write(ref _isAwaited, true);
        ThreadPool.QueueUserWorkItem(continuation, state, preferLocal: false);
    }

    ClaimsPrincipal? IValueTaskSource<ClaimsPrincipal?>.GetResult(short token) => _result;
}
