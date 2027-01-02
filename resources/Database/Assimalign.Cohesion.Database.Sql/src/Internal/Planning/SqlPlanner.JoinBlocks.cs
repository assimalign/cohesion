using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    // Reopening a group would repeat an application callback for each
    // enclosing row and keep its arguments alive across other callbacks.
    private static bool HasJoinCallback(SqlBoundExpression? expression)
    {
        if (expression is null or SqlBoundColumn or SqlBoundConstant or SqlBoundParameter) { return false; }
        if (expression is SqlBoundCall { Function: not SqlBuiltinScalarFunction }) { return true; }
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        if (expression is SqlBoundLogical logical) { return logical.Operands.Exists(HasJoinCallback); }
        if (expression is SqlBoundCoalesce keys) { return keys.Arguments.Exists(HasJoinCallback); }
        if (expression is SqlBoundCase choice)
        {
            if (HasJoinCallback(choice.Input) || HasJoinCallback(choice.ElseResult)) { return true; }
            foreach (var when in choice.Whens)
            { if (HasJoinCallback(when.Condition) || HasJoinCallback(when.Result)) { return true; } }
        }
        foreach (var child in SqlPlanExecutor.BoundChildren(expression))
        { if (HasJoinCallback(child)) { return true; } }
        return false;
    }

    // For equal keys the merged value is the key on either side, including
    // unmatched rows. Recheck above FULL. A different equality (notably another
    // collation) could turn a discarded partner into a visible extension.
    private SqlJoinPlan RestrictFullKeys(SqlJoinPlan plan)
    {
        if (plan.Where is null || plan.Tree is not { Step.Kind: SqlJoinType.FullOuter,
            Left.Step: null, Right.Step: null } root) { return plan; }
        foreach (var term in SqlPredicateImplication.Conjuncts(plan.Where))
        {
            if (term is not SqlBoundBinary { Collation.IsFixed: true } comparison ||
                (comparison.Left as SqlBoundCoalesce ?? comparison.Right as SqlBoundCoalesce)
                    is not { Arguments: [var x, var y] } merged ||
                Key(x, plan) is not { } first || Key(y, plan) is not { } second ||
                InputOf(plan.Bindings, first.Ordinal) == InputOf(plan.Bindings, second.Ordinal) ||
                !SameUsingType(plan.Columns[first.Ordinal].Type, plan.Columns[second.Ordinal].Type) ||
                !JoinRestrictionColumns(term, [], plan.Columns)) { continue; }
            bool onLeft = comparison.Left == merged;
            var other = onLeft ? comparison.Right : comparison.Left;
            if (other is not (SqlBoundConstant or SqlBoundParameter)) { continue; }
            foreach (var (a, b, collation) in ColumnEqualities(root.Step.Condition, true))
            {
                if (!(a == first.Ordinal && b == second.Ordinal || b == first.Ordinal && a == second.Ordinal) ||
                    comparison.Collation.Resolve(null) != collation) { continue; }
                var inputs = plan.Inputs.CopyToArray();
                foreach (var column in new[] { first, second })
                {
                    int input = InputOf(plan.Bindings, column.Ordinal);
                    var binding = plan.Bindings[input];
                    if (binding.Source.Table is not { } table) { continue; }
                    var filter = new SqlBoundBinary(comparison.Operator, onLeft ? column : other,
                        onLeft ? other : column, comparison.Collation);
                    inputs[input] = new(SelectAccessPath(table, filter, binding.Offset, restrictions: []), filter);
                }
                return plan with { Inputs = inputs };
            }
        }
        return plan;

        // COALESCE inserts casts even for alternatives of the same numeric type.
        static SqlBoundColumn? Key(SqlBoundExpression expression, SqlJoinPlan plan)
            => expression is SqlBoundCast { Operand: SqlBoundColumn column, Target.IsDomain: false } cast &&
                cast.Target.Storage.Type == plan.Columns[column.Ordinal].Type.Type ? column : expression as SqlBoundColumn;
    }

    // Common case with no group or additional ON term to place. The binder
    // has swapped RIGHT's children already. No range map or block is needed.
    private SqlJoinPlan? SimpleJoin(SqlJoinPlan plan)
    {
        if (plan.Tree is not { Left.Step: null, Right.Step: null, Step: { } step } node ||
            step.Condition is not SqlBoundBinary { Operator: SqlBinaryOperator.Equal,
                Left: SqlBoundColumn a, Right: SqlBoundColumn b } equality ||
            InputOf(plan.Bindings, a.Ordinal) == InputOf(plan.Bindings, b.Ordinal))
        { return null; }

        int left = node.Left.Binding, right = node.Right.Binding;
        var kind = ReducedKind(step.Kind,
            step.Kind == SqlJoinType.FullOuter && RejectsAddedRow(plan.Where, plan.Bindings[left]),
            RejectsAddedRow(plan.Where, plan.Bindings[right]));
        if (kind == SqlJoinType.FullOuter) { return plan; }
        if (kind == SqlJoinType.RightOuter) { (left, right) = (right, left); kind = SqlJoinType.LeftOuter; }
        var bindings = left == 0 ? plan.Bindings : new[] { plan.Bindings[left], plan.Bindings[right] };
        // A single existing probe needs only its new position. Alternative
        // probes also carry positions, so collect those in physical order.
        var access = kind == SqlJoinType.LeftOuter && step.Kind == SqlJoinType.RightOuter &&
            step.Access?.Alternatives is null
            ? step.Access is null ? null : step.Access with { InnerBinding = 1 }
            : SelectJoinAccessPath(bindings, plan.Columns, ColumnEqualities(equality, true), 1,
                maySwap: kind == SqlJoinType.Inner);
        return plan with { Tree = null, Bindings = bindings, Steps = new[] { new SqlJoinStep(1, kind, equality, access) } };
    }

    // Children are already in physical order. RightOuter as a result means
    // that FULL keeps only its right side and the children need exchanging.
    private static SqlJoinType ReducedKind(SqlJoinType kind, bool left, bool right)
        => kind switch
        {
            SqlJoinType.FullOuter when !left => right ? SqlJoinType.RightOuter : SqlJoinType.FullOuter,
            SqlJoinType.FullOuter or SqlJoinType.LeftOuter or SqlJoinType.RightOuter =>
                right ? SqlJoinType.Inner : SqlJoinType.LeftOuter,
            _ => kind,
        };

    // The condition that requires a partner may be one that can fail, as in
    // b.k = 1 / a.k. A row without a partner then never reaches it.
    private static SqlJoinPlan ReduceOuterJoins(SqlJoinPlan plan)
    {
        // The common short list needs no tree, work stack or sets.
        if (plan.Tree is null && plan.Steps.Count <= SqlLinearJoinSearch.RelationLimit)
        {
            SqlJoinStep[]? changed = null;
            for (int i = plan.Steps.Count - 1; i >= 0; i--)
            {
                var step = plan.Steps[i];
                if (step.Kind != SqlJoinType.LeftOuter) { continue; }
                var binding = plan.Bindings[step.Binding];
                bool required = RejectsAddedRow(plan.Where, binding);
                for (int j = i + 1; !required && j < plan.Steps.Count; j++)
                {
                    required = plan.Steps[j].Kind == SqlJoinType.Inner &&
                        RejectsAddedRow(plan.Steps[j].Condition, binding);
                }
                if (!required) { continue; }
                if (changed is null) { plan = plan with { Steps = changed = plan.Steps.CopyToArray() }; }
                changed[i] = step with { Kind = SqlJoinType.Inner };
            }
            return plan;
        }

        return ReduceJoinInputs(plan);
    }

    private static SqlJoinPlan ReduceJoinInputs(SqlJoinPlan plan)
    {
        // Visit parents before children. Once the kind is known its ON can add
        // requirements for its children. Siblings have disjoint column ranges.
        var requiredInputs = new bool[plan.Bindings.Count];
        var bindingOf = ColumnInputs(plan);
        var read = new HashSet<int>();
        // Each new requirement marks the path to its first marked ancestor.
        // Every edge is traversed at most once, even down a right-deep chain.
        var required = new HashSet<SqlJoinTree>(ReferenceEqualityComparer.Instance);
        var parents = new Dictionary<SqlJoinTree, SqlJoinTree>(ReferenceEqualityComparer.Instance);
        var leaves = new SqlJoinTree[plan.Bindings.Count];
        var ranges = plan.Tree is null ? null : InputRanges(plan.Tree);
        if (ranges is not null)
        {
            foreach (var node in ranges.Keys)
            {
                if (node.Step is null) { leaves[node.Binding] = node; }
                else { parents[node.Left!] = node; parents[node.Right!] = node; }
            }
        }
        Require(plan.Where, 0, requiredInputs.Length - 1);
        if (plan.Tree is null)
        {
            var steps = plan.Steps.CopyToArray();
            for (int i = steps.Length - 1; i >= 0; i--)
            {
                var step = steps[i];
                if (step.Kind == SqlJoinType.LeftOuter && requiredInputs[step.Binding])
                { steps[i] = step = step with { Kind = SqlJoinType.Inner }; }
                if (step.Kind == SqlJoinType.Inner) { Require(step.Condition, 0, i); }
            }
            return plan with { Steps = steps };
        }
        var pending = new Stack<(SqlJoinTree Node, bool Finish)>();
        var done = new Dictionary<SqlJoinTree, SqlJoinTree>(ReferenceEqualityComparer.Instance);
        var changedSteps = new Dictionary<SqlJoinStep, SqlJoinStep>(ReferenceEqualityComparer.Instance);
        pending.Push((plan.Tree, false));
        while (pending.TryPop(out var visit))
        {
            var node = visit.Node;
            if (node.Step is not { } step) { done[node] = node; continue; }
            var left = node.Left!;
            var right = node.Right!;
            if (visit.Finish)
            {
                var replacement = changedSteps[step];
                bool swap = replacement.Kind == SqlJoinType.RightOuter;
                if ((swap ? left : right).Step is null && (swap ? left : right).Binding != replacement.Binding)
                { replacement = replacement with { Binding = (swap ? left : right).Binding, Access = null }; }
                done[node] = new(-1, done[swap ? right : left], done[swap ? left : right],
                    swap ? replacement with { Kind = SqlJoinType.LeftOuter } : replacement);
                continue;
            }
            var kind = ReducedKind(step.Kind,
                step.Kind == SqlJoinType.FullOuter && required.Contains(left),
                step.Kind is SqlJoinType.LeftOuter or SqlJoinType.RightOuter or SqlJoinType.FullOuter &&
                    required.Contains(right));
            if (kind != SqlJoinType.FullOuter)
            {
                var range = ranges![kind == SqlJoinType.LeftOuter ? right : kind == SqlJoinType.RightOuter ? left : node];
                Require(step.Condition, range.Lowest, range.Highest);
            }
            changedSteps.Add(step, kind == step.Kind ? step : step with { Kind = kind, Hash = null, Access = null });
            pending.Push((node, true));
            pending.Push((right, false));
            pending.Push((left, false));
        }
        var root = done[plan.Tree];
        var ordered = new List<SqlJoinStep>();
        foreach (var node in done.Values) { if (node.Step is { } step) { ordered.Add(step); } }
        return plan with { Tree = root, Steps = ordered };

        void Require(SqlBoundExpression? predicate, int first, int last)
        {
            foreach (var term in SqlPredicateImplication.Conjuncts(predicate))
            {
                read.Clear();
                AddColumns(term, read);
                foreach (int ordinal in read)
                {
                    int input = bindingOf[ordinal];
                    if (input < first || input > last || requiredInputs[input] ||
                        !RejectsAddedRow(term, plan.Bindings[input])) { continue; }
                    requiredInputs[input] = true;
                    if (leaves[input] is not { } leaf) { continue; }
                    while (required.Add(leaf) && parents.TryGetValue(leaf, out var parent)) { leaf = parent; }
                }
            }
        }
    }

    // The columns of a term that can require a partner. CASE and COALESCE
    // hide a missing value, so BoundChildren need not list their operands.
    private static void AddColumns(SqlBoundExpression term, HashSet<int> columns)
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        if (term is SqlBoundColumn column) { columns.Add(column.Ordinal); }
        if (term is SqlBoundLogical logical) { foreach (var operand in logical.Operands) { AddColumns(operand, columns); } }
        foreach (var child in SqlPlanExecutor.BoundChildren(term)) { AddColumns(child, columns); }
    }

    private static int[] ColumnInputs(SqlJoinPlan plan)
    {
        var inputs = new int[plan.Columns.Count];
        for (int i = 0; i < plan.Bindings.Count; i++)
        {
            var binding = plan.Bindings[i];
            Array.Fill(inputs, i, binding.Offset, binding.FrameWidth);
        }
        return inputs;
    }

    // Plans a join without FULL. Its steps are one flat list, where keys from any table find the rows of a group in
    // parentheses. A second form computes each group once. The executor compares them when it knows the sizes of the tables.
    private SqlJoinPlan PlanJoinForms(SqlJoinPlan plan, bool isInner = false)
    {
        var groups = JoinGroups(plan, isInner);
        // The comparison needs the search, which ends at this number of tables.
        if (groups.Count != 0 && plan.Bindings.Count > SqlLinearJoinSearch.RelationLimit) { return PlanJoinInputs(plan); }
        var flat = PlanJoinInputs(FlattenJoin(plan));
        if (groups.Count == 0 || flat.IsEmpty || FollowsKeys(flat)) { return flat; }
        var whole = SplitJoin(plan, groups.Keys);
        return whole.IsEmpty ? whole : flat with { Groups = new(whole, [.. groups.Values]) };
    }

    // One row that leads to all others through indexes reads fewer rows than a whole group has.
    private static bool FollowsKeys(SqlJoinPlan flat)
        => flat.Inputs[flat.FirstBinding].Access is SqlIndexSeekPath { IsUniqueEquality: true } &&
            !flat.Steps.Exists(static step => step.Access is null);

    // The groups in parentheses that could be computed once, each with the inputs that it has in the flat join. That join has the
    // tables in written order, and it exchanges two of them only inside of a group. A locked row has to stay a stored one.
    // The search puts the tables of an INNER group among the others. Without a search such a group counts as well, but not in a
    // statement that is written with INNER joins only: no condition of the WHERE limits a group that is computed once.
    private static Dictionary<SqlJoinTree, ulong> JoinGroups(SqlJoinPlan plan, bool isInner)
    {
        var groups = new Dictionary<SqlJoinTree, ulong>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<(SqlJoinTree Node, bool IsGroup)>();
        pending.Push((plan.Tree!, false));
        bool? isWritten = null;
        int input = 0;
        while (pending.TryPop(out var visit))
        {
            var (node, isGroup) = visit;
            if (isGroup)
            {
                int width = node.Leaves().Count;
                groups.Add(node, ((1ul << width) - 1) << input);
                input += width;
                continue;
            }
            if (node.Step is not { } step) { input++; continue; }
            var right = node.Right!;
            pending.Push((right, right.Step is not null && !right.Leaves().Exists(leaf => plan.Bindings[leaf].IsTarget) &&
                (step.Kind == SqlJoinType.LeftOuter || HasOuter(right) || !isInner && (isWritten ??= KeepsWrittenOrder(plan)))));
            pending.Push((node.Left!, false));
        }
        return groups;
    }

    // The search for an order ends at an INNER join whose equality can fail.
    private static bool KeepsWrittenOrder(SqlJoinPlan plan)
    {
        var read = new HashSet<int>();
        foreach (var node in InputRanges(plan.Tree!).Keys)
        {
            if (node.Step is { Kind: SqlJoinType.Inner } step &&
                SqlPredicateImplication.Conjuncts(step.Condition, throughTrue: true).Exists(term =>
                    term is SqlBoundBinary { Operator: SqlBinaryOperator.Equal } && !JoinRestrictionColumns(term, read, plan.Columns)))
            { return true; }
        }
        return false;
    }

    private static bool HasOuter(SqlJoinTree root)
    {
        var pending = new Stack<SqlJoinTree>();
        pending.Push(root);
        while (pending.TryPop(out var node))
        {
            if (node.Step is not { } step) { continue; }
            if (step.Kind == SqlJoinType.LeftOuter) { return true; }
            pending.Push(node.Left!);
            pending.Push(node.Right!);
        }
        return false;
    }

    // Cuts at FULL boundaries.
    private SqlJoinPlan SplitFullJoins(SqlJoinPlan plan)
    {
        var root = plan.Tree!;
        var ranges = InputRanges(root);
        var boundaries = new HashSet<SqlJoinTree>(ReferenceEqualityComparer.Instance);
        foreach (var parent in ranges.Keys)
        {
            if (parent.Step is not { } step) { continue; }
            foreach (var child in new[] { parent.Left!, parent.Right! })
            {
                if (child.Step is { } added &&
                    (added.Kind == SqlJoinType.FullOuter) != (step.Kind == SqlJoinType.FullOuter))
                { boundaries.Add(child); }
            }
        }
        // A materialized operand starts a new query. Keep arbitrarily deep
        // alternating boundaries on the iterative postorder executor.
        if (boundaries.Count > SqlLinearJoinSearch.RelationLimit) { return PlanJoinInputs(plan); }
        return SplitJoin(plan, boundaries);
    }

    // Each boundary becomes an input with a query of its own. It projects its original column interval
    // into a single input. The parent's expressions already address that interval,
    // including both qualified columns of a merged key.
    private SqlJoinPlan SplitJoin(SqlJoinPlan plan, ICollection<SqlJoinTree> boundaries)
    {
        var root = plan.Tree!;
        var children = new Dictionary<SqlJoinTree, SqlRelationBinding>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<(SqlJoinTree Node, bool Finish)>();
        pending.Push((root, false));
        while (pending.TryPop(out var visit))
        {
            var node = visit.Node;
            if (node.Step is null) { continue; }
            if (!visit.Finish)
            {
                pending.Push((node, true));
                pending.Push((node.Right!, false));
                pending.Push((node.Left!, false));
                continue;
            }
            // A FULL operator and each composite operand form independent plans.
            // A chain of FULL operators can use one postorder stack.
            if (!ReferenceEquals(node, root) && !boundaries.Contains(node)) { continue; }
            var parts = new List<SqlRelationBinding>();
            var steps = new List<SqlJoinStep>();
            var stack = new Stack<(SqlJoinTree Node, bool Finish)>();
            var done = new Stack<SqlJoinTree>();
            stack.Push((node, false));
            while (stack.TryPop(out var item))
            {
                var part = item.Node;
                if (part.Step is null || children.ContainsKey(part))
                {
                    done.Push(new(parts.Count));
                    parts.Add(part.Step is null ? plan.Bindings[part.Binding] : children[part]);
                }
                else if (!item.Finish)
                {
                    stack.Push((part, true));
                    stack.Push((part.Right!, false));
                    stack.Push((part.Left!, false));
                }
                else
                {
                    var right = done.Pop();
                    var left = done.Pop();
                    var step = part.Step with { Binding = right.Step is null ? right.Binding : right.Step.Binding, Access = null };
                    steps.Add(step);
                    done.Push(new(-1, left, right, step));
                }
            }
            var tree = done.Pop();
            bool full = node.Step.Kind == SqlJoinType.FullOuter;
            var grouped = plan with { Tree = tree, Steps = steps, Bindings = parts };
            if (ReferenceEquals(node, root)) { return full ? PlanJoinInputs(grouped) : PlanJoinForms(grouped); }
            // RIGHT can place an input with higher column ordinals first.
            var binding = parts[0];
            int end = 0;
            foreach (var part in parts)
            {
                if (part.Offset < binding.Offset) { binding = part; }
                end = Math.Max(end, part.Offset + part.FrameWidth);
            }
            int width = end - binding.Offset;
            var columns = new SqlCatalogColumn[width];
            var projections = new SqlProjection[width];
            for (int i = 0; i < width; i++)
            {
                int slot = binding.Offset + i;
                var column = columns[i] = plan.Columns[slot];
                projections[i] = new(column.Name, slot, null, column.Type.Type)
                {
                    KeepsLargeValue = true, ElementType = column.Type.ElementType?.Type,
                    Collation = new(column.Collation ?? _catalog.DefaultCollation),
                };
            }
            // Without a residual, each left row of FULL supplies at least one
            // output. A known page therefore bounds this one-pass probe input.
            SqlRowCount? page = null;
            if (ReferenceEquals(node, root.Left) && root.Step!.Kind == SqlJoinType.FullOuter &&
                plan.Where is null && !plan.IsDistinct && plan.OrderBy.Count == 0 &&
                plan.Limit?.KnownCount is long take && (plan.Offset is null || plan.Offset.KnownCount.HasValue))
            {
                long skip = plan.Offset?.KnownCount ?? 0;
                if (take <= long.MaxValue - skip) { page = new(null, "LIMIT", null, take + skip); }
            }
            grouped = grouped with { Where = null, Limit = page, Offset = null, OrderBy = [],
                IsDistinct = false, Projections = new SqlFrameInterval(projections, binding.Offset), OrderByProjections = null };
            var query = full ? PlanJoinInputs(grouped) : PlanJoinForms(grouped);
            var relation = new SqlJoinOperand(full ? "FULL" : "Join", query, columns)
            {
                IsCorrelated = OuterScope is not null ||
                    parts.Exists(static item => item.Source.Derived is { IsCorrelated: true }),
                StoredInputs = parts.TrueForAll(static item => item.Source.Table is not null ||
                    item.Source.Derived is SqlJoinOperand { StoredInputs: true }),
            };
            children[node] = new(new SqlRelationSource(relation), binding.Reference, binding.Offset);
        }
        throw new System.Diagnostics.UnreachableException();
    }


    // Binding has already assigned column slots, names and nullability. Only the
    // order of the binding references changes. Every expression keeps its ordinals.
    private SqlJoinPlan FlattenJoin(SqlJoinPlan plan)
    {
        var root = plan.Tree!;
        var order = root.Leaves();
        var bindingOf = ColumnInputs(plan);
        var positions = new int[plan.Bindings.Count];
        var ranges = InputRanges(root);
        // Start an INNER pair on the added side with the input the outer row can
        // probe. In particular a RIGHT over (a JOIN b) can enter through b. An
        // equality inside the pair is no way in.
        foreach (var node in ranges.Keys)
        {
            if (node.Step?.Kind != SqlJoinType.LeftOuter || node.Right is not
                { Step.Kind: SqlJoinType.Inner or SqlJoinType.Cross, Left.Step: null, Right.Step: null } pair) { continue; }
            var keys = ColumnEqualities(node.Step.Condition, true);
            bool left = false, right = false;
            foreach (var (a, b, _) in keys)
            {
                int x = bindingOf[a], y = bindingOf[b];
                bool first = x == pair.Left.Binding || y == pair.Left.Binding;
                bool second = x == pair.Right.Binding || y == pair.Right.Binding;
                left |= first && !second;
                right |= second && !first;
            }
            if (!left && right)
            {
                int i = order.IndexOf(pair.Left.Binding);
                (order[i], order[i + 1]) = (order[i + 1], order[i]);
            }
        }
        for (int i = 0; i < order.Count; i++) { positions[order[i]] = i; }
        var bindings = order.ConvertAll(i => plan.Bindings[i]);
        var conditions = new List<SqlBoundExpression>?[bindings.Count];
        var opens = new SqlJoinBlock?[bindings.Count];
        var closes = new List<SqlJoinBlock>?[bindings.Count];
        var owners = new SqlJoinBlock?[bindings.Count];
        var pending = new Stack<(SqlJoinTree Node, SqlJoinBlock? Owner, int First, bool Finish)>();
        var read = new HashSet<int>();
        pending.Push((root, null, 0, false));
        while (pending.TryPop(out var visit))
        {
            var node = visit.Node;
            if (node.Step is not { } step) { owners[positions[node.Binding]] = visit.Owner; continue; }
            var left = ranges[node.Left!];
            var right = ranges[node.Right!];
            if (!visit.Finish)
            {
                var owner = visit.Owner;
                if (step.Kind == SqlJoinType.LeftOuter)
                {
                    int start = visit.First + left.Highest - left.Lowest + 1;
                    owner = opens[start] = new(start, start + right.Highest - right.Lowest, step.Condition!, owner);
                }
                pending.Push((node, owner, visit.First, true));
                pending.Push((node.Right!, owner, visit.First + left.Highest - left.Lowest + 1, false));
                pending.Push((node.Left!, visit.Owner, visit.First, false));
                continue;
            }
            var block = visit.Owner;
            bool outer = step.Kind == SqlJoinType.LeftOuter;
            if (outer) { (closes[block!.End] ??= []).Add(block); }
            foreach (var term in SqlPredicateImplication.Conjuncts(step.Condition))
            {
                read.Clear();
                bool safe = JoinRestrictionColumns(term, read, plan.Columns);
                int last = -1;
                foreach (int ordinal in read)
                {
                    int input = bindingOf[ordinal];
                    var type = plan.Columns[ordinal].Type;
                    // Arrays may compare incompatible element types. A derived
                    // string has not passed the storage codec's Unicode check.
                    if (type.ElementType is not null ||
                        plan.Bindings[input].Source.Derived is not null && IsText(type)) { safe = false; }
                    last = Math.Max(last, positions[input]);
                }
                if (!safe)
                {
                    if (outer)
                    {
                        // A single input still has its complete original ON. In
                        // particular, derived text can use a hash after validation.
                        if (block!.Width == 1) { (conditions[block.Start] ??= []).Add(term); }
                        else { block.Check = And(block.Check, term); }
                        continue;
                    }
                    var range = ranges[node];
                    last = visit.First + range.Highest - range.Lowest;
                }
                else if (outer && last < block!.Start)
                {
                    block.Guard = And(block.Guard, term);
                    continue;
                }
                // A constant or driver-only ON still guards higher joins.
                // A final WHERE would let a later failing ON run first.
                last = Math.Max(block?.Start ?? 1, last);
                // A condition above a nested LEFT sees the row it extends as well.
                if (!ReferenceEquals(owners[last], block) && owners[last] is { } nested)
                {
                    while (nested.Parent is { } parent && !ReferenceEquals(parent, block)) { nested = parent; }
                    if (!safe && nested.After is { } lower)
                    { nested.After = new SqlBoundBooleanTest(lower, SqlTruthValue.True, false); }
                    nested.After = And(nested.After, term);
                }
                else
                {
                    if (!safe && conditions[last] is { } earlier)
                    { conditions[last] = [new SqlBoundBooleanTest(Conjunction(earlier)!, SqlTruthValue.True, false)]; }
                    (conditions[last] ??= []).Add(term);
                }
            }
        }
        foreach (var term in SqlPredicateImplication.Conjuncts(plan.Where))
        {
            read.Clear();
            if (!JoinRestrictionColumns(term, read, plan.Columns)) { continue; }
            int last = -1;
            bool afterBlock = false;
            foreach (int ordinal in read)
            {
                int input = bindingOf[ordinal];
                afterBlock |= owners[positions[input]] is not null;
                var type = plan.Columns[ordinal].Type;
                if (type.ElementType is not null || IsText(type) && plan.Bindings[input].Source.Derived is not null)
                { last = -1; break; }
                last = Math.Max(last, positions[input]);
            }
            if (last < 0 || !afterBlock) { continue; }
            // A later INNER step that reads an extension must stay after
            // its block. Keep the dependency visible to the order search.
            if (owners[last] is not { } owner)
            {
                (conditions[last] ??= []).Add(term);
                continue;
            }
            while (owner.Parent is { } parent) { owner = parent; }
            if (owner.End < order.Count - 1) { owner.After = And(owner.After, term); }
        }
        var steps = new SqlJoinStep[bindings.Count - 1];
        for (int i = 1; i < bindings.Count; i++)
        {
            var condition = conditions[i] is { } terms ? Conjunction(terms) : null;
            var access = condition is null ? null : SelectJoinAccessPath(bindings, plan.Columns,
                ColumnEqualities(condition, true), i, maySwap: i == 1 && owners[i] is null);
            if (owners[i] is null)
            { steps[i - 1] = new(i, condition is null ? SqlJoinType.Cross : SqlJoinType.Inner, condition, access); }
            else if (opens[i] is { Width: 1, Parent: null, Guard: null, Check: null, After: null })
            { steps[i - 1] = new(i, SqlJoinType.LeftOuter, condition, access); }
            else { steps[i - 1] = new SqlBlockStep(i, condition, access, owners[i]!, opens[i], closes[i]); }
        }
        return plan with { Tree = null, Bindings = bindings, Steps = steps };

        static SqlBoundExpression And(SqlBoundExpression? first, SqlBoundExpression term)
            => first is null ? term : new SqlBoundLogical(false, [first, term]);
    }
}
