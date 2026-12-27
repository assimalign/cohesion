using System.Diagnostics;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// EXPLAIN needs no reference to the syntax tree or the login material.
[DebuggerDisplay("{Operator,nq} {Name,nq}")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed record SqlUserPlan(string Operator, string Name) : SqlPlan
{
    private sealed class DebugView
    {
        private readonly SqlUserPlan _plan;
        public DebugView(SqlUserPlan plan) { _plan = plan; }
        public string Operator => _plan.Operator;
        public string Name => _plan.Name;
    }
}
