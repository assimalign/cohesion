using System;
using System.Threading;

namespace Assimalign.Cohesion.Database.Transactions;

/// <summary>
/// The caller canceled a checkpoint admission wait or requested immediate refusal during a pause.
/// </summary>
/// <remarks>
/// A canceled wait preserves the caller's token and the cancellation that ended the wait.
/// A non-waiting writer can release its guards and call
/// <see cref="TransactionCheckpointInterlock.WaitForAdmissionAsync"/> before retrying.
/// </remarks>
public sealed class TransactionAdmissionCanceledException : OperationCanceledException
{
    private static readonly string _message = ErrorMessages.JournalAdmissionCanceled;

    internal TransactionAdmissionCanceledException(CancellationToken cancellationToken, Exception? cause = null)
        : base(_message, cause, cancellationToken)
    {
    }
}
