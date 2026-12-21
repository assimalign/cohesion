using System;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // Retry only an admission boundary, never the whole operation. Each operation
    // rechecks its protected state after reacquiring its own gates. The delegate must
    // unwind those gates before this catch runs (especially publication's snapshot gate).
    private async ValueTask<T> WithCheckpointAdmissionAsync<T>(Func<ValueTask<T>> operation,
        bool catalogStorage, SqlStatementContext statement, CancellationToken token, Action? onRefusal = null,
        bool retryIndexAdmission = false)
    {
        while (true)
        {
            try { return await operation().ConfigureAwait(false); }
            catch (TransactionAdmissionCanceledException) when (!token.IsCancellationRequested && retryIndexAdmission)
            {
                onRefusal?.Invoke();
                // The failed bracket unwound every apply/page gate. The logical
                // writer lock survives while checkpoint admission waits here.
                using var deadline = !catalogStorage || statement.MetadataLockTimeout == TimeSpan.Zero ? null
                    : CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline?.CancelAfter(statement.MetadataLockTimeout);
                var waitingToken = deadline?.Token ?? token;
                try { await Task.Run(() =>
                {
                    if (catalogStorage) { _catalog.WaitForIndexAdmission(waitingToken); return; }
                    using var lease = TransactionCheckpointInterlock.ForStorage(_storage)
                        .Enter("SqlIndexBuild", cancellationToken: waitingToken);
                }, CancellationToken.None).ConfigureAwait(false); }
                catch (OperationCanceledException failure) when (!token.IsCancellationRequested && deadline?.IsCancellationRequested == true)
                { throw SqlTimeoutException.Admission(failure); }
            }
        }
    }

    private ValueTask<T> WithCatalogCheckpointAdmissionAsync<T>(Func<T> operation, SqlStatementContext statement,
        CancellationToken token, Action? onRefusal = null)
        => WithCheckpointAdmissionAsync(() => new ValueTask<T>(operation()), true, statement, token, onRefusal,
            retryIndexAdmission: true);
}
