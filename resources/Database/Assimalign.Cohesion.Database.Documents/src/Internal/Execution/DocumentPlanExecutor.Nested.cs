using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal static partial class DocumentPlanExecutor
{
    internal static ValueTask<DatabaseResult> ExecuteNestedQueryAsync(DocumentDatabase database, DocumentOperation operation,
        DocumentStatementPlan plan, IReadOnlyDictionary<string, object?>? parameters, CancellationToken cancellationToken,
        DocumentNestedExecutionContext nested, string? writeVerb = null)
        => plan is DocumentSetOperationPlan compound
            ? ExecuteSetOperationAsync(database, operation, compound, parameters, cancellationToken, nested)
            : ExecuteSelectAsync(database, operation, plan, parameters, cancellationToken, nested, writeVerb);

    private static async ValueTask<DatabaseResult> ExecuteNestedStatementAsync(DocumentDatabase database, DocumentOperation operation,
        DocumentNestedPlan plan, IReadOnlyDictionary<string, object?>? parameters, CancellationToken cancellationToken)
    {
        using var nested = new DocumentNestedExecutionContext(database, operation, plan.Queries, parameters, cancellationToken);
        var memory = operation.GetStatementMemory(cancellationToken);
        long before = memory.Bytes - nested.RetainedBytes;
        try { return plan.Root switch
        {
            DocumentMergePlan merge => await ExecuteMergeAsync(database, operation, merge, parameters, cancellationToken, nested).ConfigureAwait(false),
            DocumentUpdatePlan update => await ExecuteUpdateAsync(database, operation, update, parameters, cancellationToken, nested).ConfigureAwait(false),
            DocumentDeletePlan delete => await ExecuteDeleteAsync(database, operation, delete, parameters, cancellationToken, nested).ConfigureAwait(false),
            DocumentInsertPlan insert => await ExecuteWriteAsync(database, operation, insert.Collection, insert.Statement, insert.Statement.Values, null, true, insert.Returning, parameters, cancellationToken, nested).ConfigureAwait(false),
            DocumentInsertSelectPlan insert => await ExecuteWriteAsync(database, operation, insert.Collection, insert.Statement, insert.Statement.Values, (insert.Source, insert.KeyOrdinal, insert.ValueOrdinal), true, insert.Returning, parameters, cancellationToken, nested).ConfigureAwait(false),
            DocumentUpsertPlan upsert => await ExecuteWriteAsync(database, operation, upsert.Collection, upsert.Statement, upsert.Statement.Values,
                upsert.Source is { } source ? (source, upsert.KeyOrdinal, upsert.ValueOrdinal) : null, false, upsert.Returning, parameters, cancellationToken, nested).ConfigureAwait(false),
            _ => await ExecuteNestedQueryAsync(database, operation, plan.Root, parameters, cancellationToken, nested).ConfigureAwait(false),
        }; }
        catch { memory.Release(memory.Bytes - nested.RetainedBytes - before); throw; }
    }
}
