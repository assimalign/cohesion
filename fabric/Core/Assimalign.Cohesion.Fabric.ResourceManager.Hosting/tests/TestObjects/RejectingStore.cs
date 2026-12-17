using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;
using Assimalign.Cohesion.Fabric.ResourceManager.Store;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;

internal sealed class RejectingStore : IResourceManagerStore, IDisposable
{
    private readonly IResourceManagerStore _inner;
    private bool _lostCompare;

    internal RejectingStore(IResourceManagerStore? inner = null)
    {
        _inner = inner ?? new InMemoryResourceManagerStore();
    }

    internal bool RejectCommit { get; set; }

    internal bool FailCommit { get; set; }

    internal Exception? CommitException { get; set; }

    internal bool RejectAmend { get; set; }

    internal int AmendAttempts { get; private set; }

    internal bool FailWinnerRead { get; set; }

    internal bool Disposed { get; private set; }

    public void Dispose() => Disposed = true;

    internal bool FailAmend { get; set; }

    internal bool FailWriterRelease { get; set; }

    public async ValueTask<IAsyncDisposable> AcquireWriterAsync(ResourceScope scope, CancellationToken cancellationToken = default)
    {
        var writer = await _inner.AcquireWriterAsync(scope, cancellationToken);
        return FailWriterRelease ? new ThrowingWriter(writer) : writer;
    }

    public ValueTask<long> GetLastRevisionAsync(ResourceScope scope, CancellationToken cancellationToken = default)
        => _inner.GetLastRevisionAsync(scope, cancellationToken);

    public ValueTask<ResourceManagerSnapshot?> GetAsync(ResourceScope scope, CancellationToken cancellationToken = default)
    {
        if (FailWinnerRead && _lostCompare)
        {
            throw new IOException();
        }
        return _inner.GetAsync(scope, cancellationToken);
    }

    public ValueTask<IReadOnlyList<ResourceManagerSnapshot>> ListAsync(TenantId tenant, CancellationToken cancellationToken = default)
        => _inner.ListAsync(tenant, cancellationToken);

    public ValueTask<bool> TryCommitAsync(ResourceManagerSnapshot snapshot, long expectedRevision, CancellationToken cancellationToken = default)
    {
        if (snapshot.Revision == expectedRevision)
        {
            AmendAttempts++;
            if (RejectAmend)
            {
                return ValueTask.FromResult(false);
            }
            if (FailAmend)
            {
                throw new IOException();
            }
        }
        else if (CommitException is not null)
        {
            throw CommitException;
        }
        else if (FailCommit)
        {
            throw new IOException();
        }
        else if (RejectCommit)
        {
            _lostCompare = true;
            return ValueTask.FromResult(false);
        }
        return _inner.TryCommitAsync(snapshot, expectedRevision, cancellationToken);
    }

    public ValueTask<bool> TryDeleteAsync(ResourceScope scope, long expectedRevision, CancellationToken cancellationToken = default)
        => _inner.TryDeleteAsync(scope, expectedRevision, cancellationToken);

    private sealed class ThrowingWriter : IAsyncDisposable
    {
        private readonly IAsyncDisposable _writer;

        internal ThrowingWriter(IAsyncDisposable writer) => _writer = writer;

        public async ValueTask DisposeAsync()
        {
            await _writer.DisposeAsync();
            throw new IOException();
        }
    }
}
