using System;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Documents.Tests;

internal sealed class DocumentFrameProbeAggregate : DocumentAggregateFunction
{
    private readonly Action<string> _observe;

    internal DocumentFrameProbeAggregate(Action<string> observe, params DocumentFunctionArgumentKind[] kinds)
        : base("frame_probe", kinds.Length, DatabaseType.Decimal, DocumentNullBehavior.PropagateMissingOrNull, kinds)
    {
        _observe = observe;
    }

    protected override DocumentAggregateAccumulator CreateAccumulatorCore(scoped in DocumentFunctionContext context)
    {
        _observe("start");
        return new ProbeAccumulator(_observe);
    }

    private sealed class ProbeAccumulator : DocumentAggregateAccumulator
    {
        private readonly Action<string> _observe;
        private decimal _sum;

        internal ProbeAccumulator(Action<string> observe)
        {
            _observe = observe;
        }

        protected override void AddCore(scoped in DocumentArguments arguments)
        {
            _observe("add");
            _sum += arguments.Count == 0 ? 1 : arguments.GetDecimal(0) * arguments.GetString(1).Length;
        }

        protected override DocumentValue FinishCore()
        {
            _observe("finish");
            return DocumentValue.FromDecimal(_sum);
        }
    }
}
