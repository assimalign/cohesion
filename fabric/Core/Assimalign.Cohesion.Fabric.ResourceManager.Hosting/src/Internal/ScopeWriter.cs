using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

// All caller views and hosts sharing a store must serialize the effects as well as the commit.
internal sealed class ScopeWriter : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate;
    private readonly FileStream? _file;
    private int _disposed;

    private ScopeWriter(SemaphoreSlim gate, FileStream? file)
    {
        _gate = gate;
        _file = file;
    }

    internal static async ValueTask<IAsyncDisposable> AcquireAsync(SemaphoreSlim gate, string? lockPath,
        CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (lockPath is null)
            {
                return new ScopeWriter(gate, null);
            }

            // Keep the path linked for the lifetime of the store. Every waiter must lock the same inode.
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var file = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1);
                    return new ScopeWriter(gate, file);
                }
                catch (IOException exception) when (IsLockConflict(exception))
                {
                    await Task.Delay(15, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch
        {
            gate.Release();
            throw;
        }
    }

    internal static bool IsLockConflict(IOException exception)
    {
        // Windows wraps ERROR_SHARING_VIOLATION (32) or ERROR_LOCK_VIOLATION (33) in an HRESULT.
        // Unix supplies raw EWOULDBLOCK, 11 on Linux and 35 on macOS and BSD.
        return OperatingSystem.IsWindows()
            ? (exception.HResult & 0xffff) is 32 or 33
            : exception.HResult == (OperatingSystem.IsLinux() ? 11 : 35);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try
            {
                if (_file is not null)
                {
                    await _file.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                _gate.Release();
            }
        }
    }
}
