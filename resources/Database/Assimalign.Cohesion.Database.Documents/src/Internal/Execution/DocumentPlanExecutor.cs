using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal static partial class DocumentPlanExecutor
{
    internal static async ValueTask<DatabaseResult> ExecuteAsync(DocumentDatabase database, DocumentOperation operation,
        OqlQueryStatement statement, IReadOnlyDictionary<string, object?>? parameters, CancellationToken cancellationToken,
        DocumentStatement? shared = null)
    {
        operation.EnsureActive();
        cancellationToken.ThrowIfCancellationRequested();
        var error = statement.Diagnostics.FirstOrDefault(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        if (error is not null) { throw new DatabaseParseException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.QueryRequestFromOqlDatabaseParse, error.Code, error.Message), statement.Diagnostics); }
        var plan = new DocumentPlanner(database.Catalog, operation.Context.Snapshot, parameters, cancellationToken, functions: database.Engine.Functions, inLists: operation.InLists, shared: shared).Plan(statement.OqlExpression, operation: operation);
        return plan switch
        {
            DocumentSetOperationPlan compound => await ExecuteSetOperationAsync(database, operation, compound, parameters, cancellationToken).ConfigureAwait(false),
            DocumentNestedPlan nested => await ExecuteNestedStatementAsync(database, operation, nested, parameters, cancellationToken).ConfigureAwait(false),
            DocumentDeletePlan delete => await ExecuteDeleteAsync(database, operation, delete, parameters, cancellationToken).ConfigureAwait(false),
            DocumentUpdatePlan update => await ExecuteUpdateAsync(database, operation, update, parameters, cancellationToken).ConfigureAwait(false),
            DocumentInsertPlan insert => await ExecuteWriteAsync(database, operation, insert.Collection, insert.Statement, insert.Statement.Values, null, true, insert.Returning, parameters, cancellationToken).ConfigureAwait(false),
            DocumentInsertSelectPlan insert => await ExecuteWriteAsync(database, operation, insert.Collection, insert.Statement, insert.Statement.Values, (insert.Source, insert.KeyOrdinal, insert.ValueOrdinal), true, insert.Returning, parameters, cancellationToken).ConfigureAwait(false),
            DocumentUpsertPlan upsert => await ExecuteWriteAsync(database, operation, upsert.Collection, upsert.Statement,
                upsert.Statement.Values, upsert.Source is { } source ? (source, upsert.KeyOrdinal, upsert.ValueOrdinal) : null,
                false, upsert.Returning, parameters, cancellationToken).ConfigureAwait(false),
            DocumentPlan or DocumentSystemCollectionPlan => await ExecuteSelectAsync(database, operation, plan, parameters, cancellationToken).ConfigureAwait(false),
            DocumentCreateCollectionPlan createCollection => await ExecuteCreateCollectionAsync(database, operation, createCollection, cancellationToken).ConfigureAwait(false),
            DocumentDropCollectionPlan dropCollection => await ExecuteDropCollectionAsync(database, operation, dropCollection, cancellationToken).ConfigureAwait(false),
            DocumentCreateIndexPlan createIndex => await ExecuteCreateIndexAsync(database, operation, createIndex, cancellationToken).ConfigureAwait(false),
            DocumentDropIndexPlan dropIndex => await ExecuteDropIndexAsync(database, operation, dropIndex, cancellationToken).ConfigureAwait(false),
            _ => throw new DocumentPlanningException("CD05001", ErrorMessages.PlanExecutorExecuteAsyncFailure, statement.OqlExpression.Location),
        };
    }

    private static void RetainSource(DocumentEvaluationContext source, DocumentAggregateMemory.Reservation reservation,
        DocumentAggregateMemory memory)
    {
        reservation.Charge(source.Content.ValueKind == JsonValueKind.Undefined ? 128L : memory.ValueBytes(source.Content) + source.RawContent.Length);
        if (source.Id is not null) { reservation.Retain(source.Id); }
    }

    private static async ValueTask<DatabaseResult> ExecuteCreateCollectionAsync(DocumentDatabase database, DocumentOperation operation,
        DocumentCreateCollectionPlan plan, CancellationToken cancellationToken)
    {
        var create = plan.Statement;
        await database.CreateCollectionCoreAsync(create.Name, create.IfNotExists, operation, cancellationToken, create.Location).ConfigureAwait(false);
        return DocumentCommandResult.Success;
    }

    private static async ValueTask<DatabaseResult> ExecuteDropCollectionAsync(DocumentDatabase database, DocumentOperation operation,
        DocumentDropCollectionPlan plan, CancellationToken cancellationToken)
    {
        var drop = plan.Statement;
        await database.DropCollectionCoreAsync(drop.Name, drop.IfExists, operation, cancellationToken, drop.Location).ConfigureAwait(false);
        return DocumentCommandResult.Success;
    }

    private static async ValueTask<DatabaseResult> ExecuteCreateIndexAsync(DocumentDatabase database, DocumentOperation operation,
        DocumentCreateIndexPlan plan, CancellationToken cancellationToken)
    {
        await PrepareIndexChangeAsync(database, operation, plan.Collection, "CREATE INDEX", cancellationToken).ConfigureAwait(false);
        if (plan.IfNotExists && database.Catalog.GetIndexes(plan.Collection.Id, operation.Context.Snapshot).Any(index => index.Name == plan.IndexName))
        { return DocumentCommandResult.Success; }
        await database.Catalog.CreateIndexAsync(plan.Collection.Id, plan.IndexName, plan.Keys, plan.IsUnique,
            plan.IncludeMissing, plan.AnalyzerId, operation.Context, cancellationToken, plan.Dimension, plan.Similarity, plan.Spatial).ConfigureAwait(false);
        return DocumentCommandResult.Success;
    }

    private static async ValueTask<DatabaseResult> ExecuteDropIndexAsync(DocumentDatabase database, DocumentOperation operation,
        DocumentDropIndexPlan plan, CancellationToken cancellationToken)
    {
        await PrepareIndexChangeAsync(database, operation, plan.Collection, "DROP INDEX", cancellationToken, plan.IfExists ? plan.IndexName : null).ConfigureAwait(false);
        if (plan.IfExists && !database.Catalog.GetIndexes(plan.Collection.Id, operation.Context.Snapshot).Any(index => index.Name == plan.IndexName))
        { return DocumentCommandResult.Success; }
        await database.Catalog.DeleteIndexAsync(plan.Collection.Id, plan.IndexName,
            operation.Context, cancellationToken).ConfigureAwait(false);
        return DocumentCommandResult.Success;
    }

    private static async ValueTask PrepareIndexChangeAsync(DocumentDatabase database, DocumentOperation operation,
        DocumentCollectionMetadata collection, string operationName, CancellationToken cancellationToken, string? absentNoOp = null)
    {
        await database.LockWriterAsync(operation.Context, cancellationToken).ConfigureAwait(false);
        if (collection != database.Catalog.FindCollection(collection.Name, database.LatestSnapshot(operation.Context)))
        {
            DatabaseTransactionAbortedException.ThrowCollectionChanged(collection.Name);
        }
        if (collection.Owner == DatabaseObjectOwner.Schema &&
            (absentNoOp is null || database.Catalog.GetIndexes(collection.Id, operation.Context.Snapshot).Any(index => index.Name == absentNoOp)))
        { throw new DatabaseObjectLockedException(collection.Name, collection.OwningSchema!, operationName); }
        if (!database.Catalog.SeesSameDocuments(collection.Id, operation.Context.Snapshot, database.LatestSnapshot(operation.Context), cancellationToken))
        {
            DatabaseTransactionAbortedException.ThrowDocumentsChanged(collection.Name);
        }
        if (!database.Catalog.GetIndexes(collection.Id, operation.Context.Snapshot)
                .SequenceEqual(database.Catalog.GetIndexes(collection.Id, database.LatestSnapshot(operation.Context))))
        {
            DatabaseTransactionAbortedException.ThrowIndexesChanged(collection.Name);
        }
    }
}
