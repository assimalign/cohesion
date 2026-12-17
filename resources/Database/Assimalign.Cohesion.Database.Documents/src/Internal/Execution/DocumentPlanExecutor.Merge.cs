using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Documents.Protocol;
using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal static partial class DocumentPlanExecutor
{
    private enum MergeActionKind { Update, Delete, Insert }

    private readonly record struct PendingMergeAction
    {
        public PendingMergeAction(MergeActionKind kind, byte[]? content, ReadOnlyMemory<byte> preImage, ulong version)
        {
            Kind = kind;
            Content = content;
            PreImage = preImage;
            Version = version;
        }

        public MergeActionKind Kind { get; }
        public byte[]? Content { get; }
        public ReadOnlyMemory<byte> PreImage { get; }
        public ulong Version { get; init; }
    }

    private static async ValueTask<DatabaseResult> ExecuteMergeAsync(DocumentDatabase database, DocumentOperation operation,
        DocumentMergePlan plan, IReadOnlyDictionary<string, object?>? parameters, CancellationToken cancellationToken, DocumentNestedExecutionContext nested)
    {
        var evaluator = CreateEvaluator();
        var insertEvaluator = plan.Statement.Insert is null ? null : CreateEvaluator("INSERT");
        var memory = operation.GetStatementMemory(cancellationToken);
        using var pendingMemory = memory.Reserve();
        // Ordinary RETURNING preflights projected parameters and callback JSON with
        // CD05019. Only a projection containing a subquery needs the nested evaluator.
        var returningContext = DocumentPlanner.HasSubquery(plan.Returning?.Query, cancellationToken) ? nested : null;
        using var returning = plan.Returning is null ? null : new ReturningRows(database, operation, plan.Returning, parameters, cancellationToken, returningContext);
        bool retainLookupContent = plan.Returning?.Projections is [{ Expression: OqlStarExpression }] && plan.Statement.Delete is not null;
        var pending = new OrderedDictionary<string, PendingMergeAction>(StringComparer.Ordinal);

        Observe(DocumentMergePhase.Source);
        await foreach (var source in SourceInputAsync(database, operation, plan.Source, evaluator, parameters, nested, cancellationToken).ConfigureAwait(false))
        {
            // The iterator lends this source and its metadata until its next MoveNext.
            // Only the selected destination and its mutation image outlive this iteration.
            using var active = memory.Reserve();
            bool chargeRow = database.SkipMergeCharge?.Invoke(DocumentMergeCharge.ActiveRow) != true;
            if (chargeRow) { active.Charge(256); } // Two lexical frames and their boxed row contexts.
            var row = source.Bind(plan.SourceName, source);
            string? lookupKey = await EvaluateKeyAsync(plan.Key, row, evaluator).ConfigureAwait(false);
            Observe(DocumentMergePhase.Lookup);
            DocumentEvaluationContext? target = null;
            if (lookupKey is not null)
            {
                if (chargeRow) { active.Retain(lookupKey); }
                try
                {
                    bool chargeWork = database.SkipMergeCharge?.Invoke(DocumentMergeCharge.LookupWork) != true;
                    target = nested.Lookup(plan.Collection.Id, lookupKey, active, cancellationToken, chargeWork, retainLookupContent);
                }
                catch (DocumentPlanningException error) when (error.Diagnostics[0].Start is null && plan.Key.Location is not null)
                { throw error.At(plan.Key.Location); }
            }
            Observe(DocumentMergePhase.Decision);
            if (target is { } matched)
            {
                row = row.Bind(plan.TargetName, matched);
                bool update = plan.Update is not null && await evaluator.MatchesAsync(plan.Update.Statement.Predicate, row, null, nested).ConfigureAwait(false);
                bool delete = plan.Statement.Delete is { } deletion && await evaluator.MatchesAsync(deletion.Predicate, row, null, nested).ConfigureAwait(false);
                if (!update && !delete) { continue; }
                string id = matched.Id!;
                if (update && delete) { throw RepeatedTarget(id); }
                var kind = update ? MergeActionKind.Update : MergeActionKind.Delete;
                ReserveKey(id, kind);
                byte[]? content = update ? await PatchAsync(matched, row).ConfigureAwait(false) : null;
                ReadOnlyMemory<byte> preImage = delete && returning is not null
                    ? retainLookupContent ? matched.RawContent : JsonMarshal.GetRawUtf8Value(matched.Content).ToArray()
                    : default;
                Add(id, kind, content, preImage, matched.Version);
            }
            else if (plan.Statement.Insert is { } insertion)
            {
                row = row.Bind(plan.TargetName, DocumentMissing.UnmatchedSource);
                if (!await evaluator.MatchesAsync(insertion.Predicate, row, null, nested).ConfigureAwait(false)) { continue; }
                string? key = insertion.Key is null ? lookupKey : await EvaluateKeyAsync(insertion.Key, row, insertEvaluator!).ConfigureAwait(false);
                string id = RequireWriteKey(key, "INSERT", plan.Statement.Location);
                ReserveKey(id, MergeActionKind.Insert);
                long before = memory.Bytes - nested.RetainedBytes;
                byte[] content;
                try
                {
                    var value = await insertEvaluator!.EvaluateAsync(insertion.Value, row, null, nested).ConfigureAwait(false);
                    ValidateWriteValue(value, "INSERT", plan.Statement.Location);
                    content = EncodeWriteValue(value, "INSERT", plan.Statement.Location);
                }
                finally { memory.Release(memory.Bytes - nested.RetainedBytes - before); }
                Add(id, MergeActionKind.Insert, content, default, 0);
            }
        }

        // Preflight all projected rows against the same snapshot. Reserved post-image
        // versions are passed to the actual writes, just as for nested DML RETURNING.
        if (returning is not null)
        {
            for (int index = 0; index < pending.Count; index++)
            {
                Observe(DocumentMergePhase.Returning);
                var (key, action) = pending.GetAt(index);
                if (action.Kind != MergeActionKind.Delete)
                {
                    action = action with { Version = (ulong)database.DataStorage.ReserveTransactionSequence() };
                    pending.SetAt(index, action);
                }
                var image = action.Kind == MergeActionKind.Delete ? action.PreImage : action.Content!;
                await returning.AddAsync(new Document(new DocumentId(key), new DocumentVersion(action.Version), image), returningContext).ConfigureAwait(false);
            }
        }
        Observe(DocumentMergePhase.BeforeApply);
        var collection = new DocumentCollection(database, plan.Collection, operation.Session);
        foreach (var (key, action) in pending)
        {
            Observe(DocumentMergePhase.Apply);
            var id = new DocumentId(key);
            if (action.Kind == MergeActionKind.Delete)
            {
                if (!await collection.DeleteAsync(operation.Context, id, null, cancellationToken, operation.RemainingStatementMemory).ConfigureAwait(false))
                { throw new InvalidOperationException(ErrorMessages.DeleteCountMismatch); }
            }
            else
            {
                await collection.WriteAsync(operation.Context, id, action.Content!, null, action.Kind == MergeActionKind.Insert,
                    cancellationToken, returning is null ? null : action.Version, operation.RemainingStatementMemory).ConfigureAwait(false);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return returning?.Complete(pending.Count) ?? (DatabaseResult)new DocumentCommandResult(pending.Count);

        DocumentExpressionEvaluator CreateEvaluator(string? writeVerb = null) => new(null, parameters, cancellationToken,
            writeVerb, operation.TransactionStart, functions: database.Engine.Functions, databaseName: database.Name, operation: operation, nested: nested);

        async ValueTask<string?> EvaluateKeyAsync(OqlExpression expression, DocumentEvaluationContext context, DocumentExpressionEvaluator reader)
        {
            long before = memory.Bytes - nested.RetainedBytes;
            try { return await reader.EvaluateAsync(expression, context, null, nested).ConfigureAwait(false) as string; }
            finally { memory.Release(memory.Bytes - nested.RetainedBytes - before); }
        }

        async ValueTask<byte[]> PatchAsync(DocumentEvaluationContext matched, DocumentEvaluationContext context)
        {
            long before = memory.Bytes - nested.RetainedBytes;
            try
            {
                var targets = plan.Update!.Targets;
                using var patchValues = memory.Reserve();
                bool chargeValues = database.SkipMergeCharge?.Invoke(DocumentMergeCharge.PatchValues) != true;
                if (chargeValues) { patchValues.Charge(32L + targets.Count * 8L); }
                var values = new object?[targets.Count];
                for (int i = 0; i < values.Length; i++)
                {
                    values[i] = targets[i].Value is { } expression
                        ? await evaluator.EvaluateAsync(expression, context, null, nested).ConfigureAwait(false) : DocumentMissing.Instance;
                    if (chargeValues) { patchValues.Retain(values[i]); }
                }
                return DocumentJsonPatcher.Patch(matched.Content, targets, values, plan.Statement.Location, cancellationToken);
            }
            finally { memory.Release(memory.Bytes - nested.RetainedBytes - before); }
        }

        void ReserveKey(string key, MergeActionKind kind)
        {
            if (pending.TryGetValue(key, out var previous))
            {
                if (previous.Kind == MergeActionKind.Insert && kind == MergeActionKind.Insert)
                {
                    throw new DocumentPlanningException("CD05023", string.Format(CultureInfo.CurrentCulture,
                        ErrorMessages.MergeInsertRepeated, key), plan.Statement.Location);
                }
                // An explicit ANSI insert key can name a different, existing target.
                // Even a staged deletion cannot make that INSERT admissible.
                if (previous.Kind == MergeActionKind.Insert || kind == MergeActionKind.Insert)
                { throw new DocumentDuplicateKeyException(plan.Collection.Name, new DocumentId(key)); }
                throw RepeatedTarget(key);
            }
            if (database.SkipMergeCharge?.Invoke(DocumentMergeCharge.PendingKey) != true)
            { pendingMemory.Charge(256L + key.Length * 2L); }
        }

        void Add(string key, MergeActionKind kind, byte[]? content, ReadOnlyMemory<byte> preImage, ulong originalVersion)
        {
            if ((content is not null || !preImage.IsEmpty) && database.SkipMergeCharge?.Invoke(DocumentMergeCharge.PendingContent) != true)
            { pendingMemory.Charge(32L + (content?.Length ?? preImage.Length)); }
            pending.Add(key, new PendingMergeAction(kind, content, preImage, originalVersion));
        }

        DocumentPlanningException RepeatedTarget(string key) => new("CD01046", string.Format(CultureInfo.CurrentCulture,
            ErrorMessages.MergeTargetRepeated, key), plan.Statement.Location);

        void Observe(DocumentMergePhase phase)
        {
            database.ObserveMergePhase?.Invoke(phase);
            cancellationToken.ThrowIfCancellationRequested();
            operation.EnsureActive();
        }
    }
}

internal enum DocumentMergeCharge { PendingKey, PendingContent, LookupWork, LookupContent, ActiveLookupContent, PatchValues, ActiveRow }
internal enum DocumentMergePhase { Source, Lookup, Decision, BeforeApply, Apply, Returning }
