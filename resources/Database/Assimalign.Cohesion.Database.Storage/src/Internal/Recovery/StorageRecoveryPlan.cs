using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Storage.Internal;

/// <summary>
/// What recovery is going to write, known before it writes anything.
/// </summary>
/// <param name="Analysis">What the scan of the journal found.</param>
/// <param name="Pages">The pages to rebuild, with the records each of them needs.</param>
/// <param name="ReplayToken">Lets the next replay of the journal reuse the checksums that the scan verified.</param>
internal readonly record struct StorageRecoveryPlan(StorageRecoveryAnalysis Analysis, Dictionary<long, StorageRecoveryPagePlan> Pages, object ReplayToken)
{
    internal StorageRecoveryResult ToResult() => new(Analysis.MaxSequence, Analysis.CheckpointLsn, new HashSet<long>(Pages.Keys));
}
