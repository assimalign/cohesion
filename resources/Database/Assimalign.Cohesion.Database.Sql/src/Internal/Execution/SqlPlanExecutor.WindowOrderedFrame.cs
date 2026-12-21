using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // Aggregate-local ORDER BY is independent of the window order. Keep evaluated
    // arguments and keys together; switching to a run never repeats FILTER or a call.
    private sealed class SpilledOrderedFrame : GroupAggregateState, IDisposable
    {
        private readonly SqlPlanExecutor _executor;
        private readonly SqlWindowInputSpool _output;
        private readonly SqlWindowGroup _group;
        private readonly SqlStatementContext _statement;
        private readonly SqlExpressionEvaluator _evaluator;
        private readonly CancellationToken _token;
        private readonly SqlGroupAggregate _aggregate;
        private readonly SqlWindowMemory _memory;
        private readonly long _budget;
        private readonly long _bufferLimit;
        private SqlWindowInputSpool? _run;
        private long _reserved;
        private long _writerBytes;
        private long _ordinal;

        internal SpilledOrderedFrame(SqlPlanExecutor executor, SqlWindowInputSpool output, SqlWindowGroup group,
            SqlStatementContext statement, SqlExpressionEvaluator evaluator, CancellationToken token,
            SqlAggregateAccumulator accumulator, SqlGroupAggregate aggregate, SqlWindowMemory memory)
            : base(accumulator, aggregate, executor._subqueryValues)
        {
            _executor = executor;
            _output = output;
            _group = group;
            _statement = statement;
            _evaluator = evaluator;
            _token = token;
            _aggregate = aggregate;
            _memory = memory;
            _budget = executor._definitions.StatementMemoryBudget;
            // Leave room for the native accumulator and the sort handoff.
            _bufferLimit = statement.Metrics.AvailableWithSeenWorkspace(_budget) / 2;
        }

        internal void Add(object?[] tuple)
        {
            Array.Resize(ref tuple, tuple.Length + 1);
            tuple[^1] = _ordinal++;
            long bytes = 48L + SqlTempRowCodec.DecodedBytes(tuple);
            if (_run is null && bytes <= _bufferLimit - _reserved)
            {
                _memory.Reserve(bytes);
                _reserved += bytes;
                Inputs!.Add(tuple);
                return;
            }
            if (_run is null)
            {
                // More quota cannot encode a tuple already in the refused prefix.
                // All these expressions have run; inspecting cells does not replay them.
                foreach (var prior in Inputs!) { Validate(prior); }
                Validate(tuple);
                long bytesForWriter = StorageTempSpace.PageSize + SqlTempRowCodec.InitialBufferBytes + 256L;
                _memory.Reserve(bytesForWriter);
                _writerBytes = bytesForWriter;
                _run = new SqlWindowInputSpool(_statement.Metrics, _budget, _output.Statement, _token);
                SqlRowCollector.ObserveSpill?.Invoke("window-frame");
                foreach (var prior in Inputs) { Append(prior); }
                ClearBuffer();
            }
            Append(tuple);
        }

        private void Validate(object?[] tuple)
        {
            _token.ThrowIfCancellationRequested();
            if (!SqlTempRowCodec.TryGetSpillLength(tuple, _statement.Metrics, _budget, out int length)) { throw SqlTempRowCodec.EncodingRefusal(_budget); }
            if (SqlTempRowCodec.ReaderBytes(length, SqlTempRowCodec.DecodedBytes(tuple)) > _budget)
            { throw SqlExecutionException.SpillRowBudget(length, _budget); }
        }

        private void Append(object?[] tuple)
        {
            int arguments = _aggregate.Arguments.Length;
            int keys = _aggregate.OrderBy.Count;
            var record = new object?[tuple.Length];
            record[0] = tuple[^1];
            Array.Copy(tuple, arguments, record, 1, keys);
            Array.Copy(tuple, 0, record, 1 + keys, arguments);
            _run!.Append(record, _token);
        }

        internal async Task FinishAsync(Collation collation)
        {
            if (_run is null)
            {
                try
                {
                    Inputs!.Sort((left, right) =>
                    {
                        int order = CompareAggregateInputs(left, right, _aggregate, _evaluator, _token);
                        return order != 0 ? order : ((long)left[^1]!).CompareTo((long)right[^1]!);
                    });
                }
                catch (InvalidOperationException failure) when (failure.InnerException is DatabaseException or OperationCanceledException)
                { ExceptionDispatchInfo.Throw(failure.InnerException); throw; }
                foreach (var tuple in Inputs!)
                { AddAggregateValues(Accumulator, _aggregate, collation, tuple, _token, _statement.TransactionStart); }
                return;
            }
            _run.Seal(_token, releaseWriter: true);
            _memory.Release(_writerBytes);
            _writerBytes = 0;
            int keys = _aggregate.OrderBy.Count;
            using var sorted = await _executor.SortWindowSpoolAsync(_run, _aggregate.Arguments.Length, keys,
                _aggregate.OrderBy, false, _group, _statement, _evaluator, _token).ConfigureAwait(false);
            foreach (var record in sorted.Read(_token))
            { AddAggregateValues(Accumulator, _aggregate, collation, record[(1 + keys)..], _token, _statement.TransactionStart); }
        }

        private void ClearBuffer()
        {
            Inputs!.Clear();
            Inputs.Capacity = 0;
            _memory.Release(_reserved);
            _reserved = 0;
        }

        public void Dispose()
        {
            ClearBuffer();
            _run?.Dispose();
            _memory.Release(_writerBytes);
            _writerBytes = 0;
        }
    }
}
