using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Lets a chain of nested readers go on with a fresh stack before the current one is used up.
/// </summary>
internal static class SqlExecutionStack
{
    // The smallest stack that .NET gives to a thread by itself is 1.5 MB. The frames of one query
    // take up to about 120 KB, so what is left is enough for a query with many operators.
    private const int deep = 256 * 1024;

    // The highest place on this thread's stack where a reader has been. A stack grows downwards.
    [ThreadStatic]
    private static nuint _top;

    /// <summary>
    /// Gets how many bytes of this thread's stack lie between the highest reader and the caller.
    /// </summary>
    internal static long Used
    {
        get
        {
            byte marker = 0;
            nuint place = (nuint)Unsafe.ByteOffset(ref Unsafe.NullRef<byte>(), ref marker);
            if (place > _top) { _top = place; }
            return (long)(_top - place);
        }
    }

    private static bool IsUsedUp => Used > deep || !RuntimeHelpers.TryEnsureSufficientExecutionStack();

    /// <summary>
    /// Goes on with a thread of the pool, whose stack is fresh, when a chain of readers has used
    /// 256 KB of this thread's stack or when the runtime finds too little of it left.
    /// </summary>
    internal static ConfiguredTaskAwaitable RefreshAsync()
        => Task.CompletedTask.ConfigureAwait(IsUsedUp ? ConfigureAwaitOptions.ForceYielding : ConfigureAwaitOptions.None);

    // A chain stacks its readers on the way down and inlines their continuations on the way back,
    // so reading and closing can move on in both directions. The state for it stays out of the
    // readers' own objects.

    /// <summary>
    /// Takes the next row of a nested reader.
    /// </summary>
    internal static ValueTask<bool> MoveNextAsync(IAsyncEnumerator<object?[]> reader)
    {
        if (IsUsedUp) { return ReadOnFreshStackAsync(reader); }
        var next = reader.MoveNextAsync();
        // A reader that has its row at once has given its part of the stack back.
        return next.IsCompleted ? next : ReturnAsync(next);
    }

    private static async ValueTask<bool> ReadOnFreshStackAsync(IAsyncEnumerator<object?[]> reader)
    {
        await RefreshAsync();
        return await ReturnAsync(reader.MoveNextAsync()).ConfigureAwait(false);
    }

    private static async ValueTask<bool> ReturnAsync(ValueTask<bool> next)
    {
        try { return await next.ConfigureAwait(false); }
        finally { await RefreshAsync(); }
    }

    /// <summary>
    /// Closes a nested reader, which closes the readers it has: one early stop can close a whole list.
    /// </summary>
    internal static async ValueTask CloseAsync(IAsyncEnumerator<object?[]> reader)
    {
        try
        {
            await RefreshAsync();
            await reader.DisposeAsync().ConfigureAwait(false);
        }
        finally { await RefreshAsync(); }
    }
}
