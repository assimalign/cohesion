using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // Nothing counts the values of a column that is no unique key. A name has one for each row and a status has three, so the
    // square root of the rows lies between. These are the least numbers: the rows of a small table mostly have a name each, and
    // an index tells that a value of its first column finds few rows.
    private const double assumedValues = 32;
    private const double indexedValues = 200;

    // The rows of a table without an index.
    private const double assumedRows = 4096;

    // A join that runs for each enclosing row keeps the hash of a whole table from run to run, and it builds none while no row
    // reaches the step. So one run pays this part of the build.
    private const double repeatedBuild = 0.1;

    // Finds the order of a join whose conditions stand in the WHERE. A FROM list with commas says which tables take part, not
    // in which order they are read. Every table keeps the access path that its own conditions choose. The search decides which
    // table comes first and whether each other one is found by an index, by a hash or by a loop. The join as it is written runs
    // when no other order is cheaper, and also when a hash of the other order does not fit.
    private SqlJoinPlan? SearchWhereOrder(SqlJoinPlan plan,
        Func<SqlRelationSource, SqlAccessPath, SqlAccessPath> choose,
        Func<SqlCatalogTable, SqlIndexSeekPath?, BTreeRangeCount?> probe,
        Func<SqlJoinInput[], BTreeRangeCount?[], SqlJoinPlan> costBound, bool canSpill, CancellationToken cancellationToken)
    {
        int count = plan.Bindings.Count;
        if (plan.Tree is not null || count is < 2 or > SqlGreedyJoinSearch.RelationLimit ||
            plan.Bindings.Exists(binding => binding.Source.Table is null) ||
            plan.Steps.Exists(step => step.Kind is not (SqlJoinType.Inner or SqlJoinType.Cross)) ||
            Unique(plan.Inputs[plan.FirstBinding].Access) && (plan.Steps.TrueForAll(FindsOneRow) || LeadsToAWholeTable())) { return null; }

        // The same shortcut applies to a small list of complete unique points when
        // every step follows at most one row. No step multiplies that bound.
        if (plan.Inputs[plan.FirstBinding].Access is SqlIndexSeekPath { Keys.Count: <= SqlOuterSeekPath.AssumedRows } points &&
            points.Keys.AllUnique(points.Index) && plan.Steps.TrueForAll(FindsOneRow)) { return null; }

        // The conditions that can stand at any step. What else the WHERE has is checked for the joined rows.
        var terms = new List<(SqlBoundExpression Expression, ulong Inputs)>();
        List<SqlBoundExpression>? remaining = null;
        List<(SqlBoundExpression Expression, ulong Inputs)>? outer = null;
        var read = new HashSet<int>();
        foreach (var step in plan.Steps)
        {
            foreach (var term in SqlPredicateImplication.Conjuncts(step is SqlWhereJoinStep added ? added.Written.Condition : step.Condition))
            {
                if (term is SqlBoundConstant { Value: true }) { continue; }
                if (InputsOf(term) is not { } needed) { return null; }
                terms.Add((term, needed));
            }
        }
        int moved = terms.Count;
        foreach (var term in SqlPredicateImplication.Conjuncts(plan.Where))
        {
            if (InputsOf(term) is { } needed) { terms.Add((term, needed)); }
            else
            {
                (remaining ??= []).Add(term);
                if (OuterInputsOf(term) is { } compared) { (outer ??= []).Add((term, compared)); }
            }
        }
        var crossing = terms.FindAll(term => !IsLocal(term.Inputs));
        var equalities = new List<SqlBoundBinary>();
        foreach (var (expression, _) in crossing) { if (ColumnEquality(expression) is { } equality) { equalities.Add(equality); } }

        var inputs = plan.Inputs.MapToArray((input, i) => input with { Access = choose(plan.Bindings[i].Source, input.Access) });
        var boundInputs = inputs.CopyToArray();
        var estimates = new BTreeRangeCount?[count];
        var filters = new List<SqlBoundExpression>[count];
        var sizes = new double[count];
        var indexes = new SqlCatalogIndex[count][];
        for (int input = 0; input < count; input++)
        {
            var table = plan.Bindings[input].Source.Table!;
            var access = inputs[input].Access;
            estimates[input] = access switch
            {
                SqlIndexSeekPath { Cost.Estimate: { } observed } => observed,
                SqlScanPath { Cost.Estimate: { } observed } => observed,
                SqlEmptyPath => new(0, true, 0, 0),
                SqlIndexSeekPath seek when Unique(seek) => null,
                _ => probe(table, access as SqlIndexSeekPath),
            };
            HashSet<SqlBoundExpression>? known = null;
            filters[input] = DistinctConjuncts(inputs[input].Filter, ref known);
            foreach (var term in terms)
            {
                if (term.Inputs == 1ul << input || input == 0 && term.Inputs == 0) { AddDistinct(filters[input], ref known, term.Expression); }
            }
            if (filters[input].Count != 0) { inputs[input] = inputs[input] with { Filter = Combine(filters[input]) }; }
            sizes[input] = access.GetType() == typeof(SqlScanPath) && estimates[input] is { IsComplete: true } exact ? exact.Count : TableRows(table);
            indexes[input] = IndexesByName(plan.Bindings[input]);
        }

        // The number of values in each column that a condition compares, zero while nobody asked.
        var values = new double[plan.Columns.Count];
        var classes = new List<SqlLinearJoinClass>();
        foreach (var members in ConnectedColumns(equalities))
        {
            if (members.Count > 64) { return null; }
            classes.Add(DescribeClass(members));
        }
        var givers = new ulong[plan.Columns.Count];
        var partners = new ulong[count];
        foreach (var equality in equalities)
        {
            int left = ((SqlBoundColumn)equality.Left).Ordinal, right = ((SqlBoundColumn)equality.Right).Ordinal;
            Give(left, right, equality);
            Give(right, left, equality);
        }
        var conditions = new List<SqlLinearJoinCondition>();
        foreach (var (expression, needed) in crossing)
        {
            if (ColumnEquality(expression) is not null) { continue; }
            if (ComputedClass(expression) is { } computed) { classes.Add(computed); }
            else { conditions.Add(new(needed, Math.Log(Math.Max(1e-9, Share(expression))))); }
        }
        var provenPaths = PartialPaths(plan.Steps);
        var candidates = new List<(SqlCatalogIndex Index, int[] Ordinals, string? Proof)>[count];
        var described = new SqlLinearJoinInput[count];
        bool isRepeated = Array.Exists(inputs, static input => IsOuterKey(input.Access));
        for (int input = 0; input < count; input++) { described[input] = Describe(input); }

        // Only EXISTS ends a join early. A statement with a LIMIT checks the conditions for all rows.
        double limit = ReferenceEquals(plan.Limit, SqlRowCount.FirstRow) && plan.OrderBy.Count == 0 && !plan.IsDistinct
            ? 1 + CostCount(plan.Offset, 0) : double.PositiveInfinity;
        // DISTINCT writes nothing to temporary files. Without them the rows of the result have to fit beside the rows that the
        // join keeps, so those get half of the memory. When no order fits in that half, the best one for the whole memory may
        // still run.
        double memory = _definitions.StatementMemoryBudget;
        canSpill &= !plan.IsDistinct;
        var graph = new SqlLinearJoinGraph(described, [.. classes], [.. conditions], limit)
        { Memory = canSpill ? memory : memory / 2, Overflow = canSpill ? SqlLinearJoinSearch.Spills : SqlLinearJoinSearch.Fails };
        bool isGreedy = count > SqlJoinSearch.ExactRelationLimit || PreferGreedyJoinSearchForTest?.Invoke() == true;
        var found = SqlLinearJoinSearch.Find(graph, isGreedy, cancellationToken);
        graph = graph with { Memory = memory };
        if (!canSpill && KeptBytes(found.Steps) > memory / 2) { found = SqlLinearJoinSearch.Find(graph, isGreedy, cancellationToken); }
        var bound = costBound(boundInputs, estimates);
        if (bound.Tree is not null) { return bound; }
        var steps = StepsOf(bound);
        double foundCost = SqlLinearJoinSearch.Cost(graph, found.Steps), boundCost = steps is null ? 0 : SqlLinearJoinSearch.Cost(graph, steps);
        bool isAccepted = foundCost < boundCost &&
            (canSpill || KeptBytes(found.Steps) <= Math.Max(memory / 2, KeptBytes(steps!)));
        // A searched plan names the added table of each step, also after its first two tables changed places.
        var selected = isAccepted ? Build(found.Steps) : bound.FirstBinding != 1 ? bound
            : bound with { Steps = bound.Steps.MapToArray((step, i) => i == 0 ? step with { Binding = 0 } : step) };
        if (outer is not null) { selected = selected with { Steps = CheckOuterRow(selected, outer) }; }
        string order = new string('(', count - 1) + Name(selected.FirstBinding);
        bool isReordered = selected.FirstBinding != 0;
        for (int i = 0; i < selected.Steps.Count; i++)
        {
            order += "," + Name(selected.Steps[i].Binding) + ")";
            isReordered |= selected.Steps[i].Binding != i + 1;
        }
        var searched = isGreedy
            ? new SqlHeuristicJoinPlan(selected, found.States, found.Evaluations, found.Evaluations, boundCost, foundCost,
                FlatRetainedBytes(bound, true), isAccepted ? FlatRetainedBytes(selected, false) : 0, order, isReordered, isAccepted)
            : new SqlSearchedJoinPlan(selected, found.States, found.Evaluations, isAccepted ? foundCost : boundCost, order, isReordered);
        // The steps of the found order check every condition that moved out of the WHERE. Those of the written order may not.
        // The plan that stands in only joins rows: the output is made by the plan that it stands in for.
        var fallback = isAccepted
            ? bound with { Projections = [], Where = Combine(terms[moved..].ConvertAll(static term => term.Expression)) }
            : KeepsFirstInput(bound) ? StartAtFirstInput(bound, null) with { Projections = [], Where = null } : null;
        return searched with { Fallback = fallback, InputSizes = sizes };

        static bool FindsOneRow(SqlJoinStep step)
            => step.Access is { Index.IsUnique: true } access && access.OuterOrdinals.Count == access.Index.ColumnNames.Count;

        // One row leads by an index into a table that no other condition restricts by an index of its own.
        bool LeadsToAWholeTable() => count == 2 && plan.Steps[0].Access is not null && IsWholeScan(plan.Inputs[1 - plan.FirstBinding].Access);

        static bool IsLocal(ulong needed) => (needed & needed - 1) == 0;

        // The tables that a condition reads, or null when only the WHERE may check it.
        ulong? InputsOf(SqlBoundExpression term)
        {
            read.Clear();
            if (!SqlPlanner.JoinRestrictionColumns(term, read, plan.Columns)) { return null; }
            ulong needed = 0;
            bool hasArray = false;
            foreach (int ordinal in read)
            {
                needed |= 1ul << InputOf(ordinal);
                hasArray |= plan.Columns[ordinal].Type.Type == DatabaseType.Array;
            }
            // Two arrays with different types of elements do not compare, and only the comparison of two values says so.
            return hasArray && !IsLocal(needed) && ColumnEquality(term) is null ? null : needed;
        }

        // The tables whose values a condition compares with a value of an enclosing row, or null when the comparison can fail.
        ulong? OuterInputsOf(SqlBoundExpression term)
        {
            ulong needed = 0;
            return SqlPlanner.CannotFail(term, plan.Columns, CanFail) ? needed : null;

            // The comparison with an array can fail, see InputsOf.
            bool CanFail(int ordinal)
            {
                needed |= 1ul << InputOf(ordinal);
                return plan.Columns[ordinal].Type.Type == DatabaseType.Array;
            }
        }

        SqlBoundBinary? ColumnEquality(SqlBoundExpression term)
            => term is SqlBoundBinary { Operator: SqlBinaryOperator.Equal, Left: SqlBoundColumn left, Right: SqlBoundColumn right } equality &&
                plan.Columns[left.Ordinal].Type.ElementType?.Type == plan.Columns[right.Ordinal].Type.ElementType?.Type ? equality : null;

        int InputOf(int ordinal) => SqlPlanner.InputOf(plan.Bindings, ordinal);

        string Name(int input) => plan.Bindings[input].Reference.Alias ?? plan.Bindings[input].Source.Name;

        double TableRows(SqlCatalogTable table) => FullRangeIndex(_catalog.GetIndexes(table.ObjectId)) is { } index &&
            TryResolveSeekTree(table, index, out var tree) ? tree.EstimateRange(IndexKeyRange.All) : assumedRows;

        SqlLinearJoinClass DescribeClass(List<int> members)
        {
            // Every value of the class is one of the values of its smallest key.
            double domain = double.PositiveInfinity;
            foreach (int ordinal in members) { if (IsKey(ordinal)) { domain = Math.Min(domain, sizes[InputOf(ordinal)]); } }
            var owners = new int[members.Count];
            var distinct = new double[members.Count];
            var links = new ulong[members.Count];
            for (int i = 0; i < members.Count; i++)
            {
                int ordinal = members[i];
                owners[i] = InputOf(ordinal);
                values[ordinal] = ValuesOf(ordinal, domain);
                // A column that has to equal a constant has one value left.
                distinct[i] = filters[owners[i]].Exists(term => term is SqlBoundBinary { Operator: SqlBinaryOperator.Equal } && ComparedColumn(term) == ordinal)
                    ? 0 : Math.Log(values[ordinal]);
            }
            foreach (var equality in equalities)
            {
                int left = members.IndexOf(((SqlBoundColumn)equality.Left).Ordinal), right = members.IndexOf(((SqlBoundColumn)equality.Right).Ordinal);
                if (left < 0) { continue; }
                links[left] |= 1ul << right;
                links[right] |= 1ul << left;
            }
            return new(owners, distinct, links);
        }

        // The values that two tables compute for one equality, as two columns that nothing else compares. A hash finds them.
        SqlLinearJoinClass? ComputedClass(SqlBoundExpression term)
        {
            if (term is not SqlBoundBinary { Operator: SqlBinaryOperator.Equal } equality ||
                InputsOf(equality.Left) is not { } left || InputsOf(equality.Right) is not { } right ||
                !BitOperations.IsPow2(left) || !BitOperations.IsPow2(right)) { return null; }
            int first = BitOperations.TrailingZeroCount(left), second = BitOperations.TrailingZeroCount(right);
            partners[first] |= right;
            partners[second] |= left;
            return new([first, second], [LogValues(equality.Left, first), LogValues(equality.Right, second)], [2, 1]);

            double LogValues(SqlBoundExpression side, int input)
                => Math.Log(side is SqlBoundColumn column ? Values(column.Ordinal) : AssumedValues(sizes[input], assumedValues));
        }

        double Values(int ordinal) => values[ordinal] != 0 ? values[ordinal] : values[ordinal] = ValuesOf(ordinal, double.PositiveInfinity);

        double ValuesOf(int ordinal, double domain)
        {
            double size = Math.Max(1, sizes[InputOf(ordinal)]);
            return IsKey(ordinal) ? size
                : plan.Columns[ordinal].Type.Type == DatabaseType.Boolean ? Math.Min(size, 2)
                : !double.IsPositiveInfinity(domain) ? Math.Clamp(domain, 1, size)
                : AssumedValues(size, IsLeading(ordinal, static _ => true) ? indexedValues : assumedValues);
        }

        static double AssumedValues(double size, double least) => Math.Max(1, Math.Min(size, Math.Max(least, Math.Sqrt(size))));

        bool IsKey(int ordinal) => IsLeading(ordinal, static index => index is { IsUnique: true, ColumnNames.Count: 1 });

        bool IsLeading(int ordinal, Predicate<SqlCatalogIndex> isMeant)
        {
            int input = InputOf(ordinal);
            string name = plan.Bindings[input].Source.Columns[ordinal - plan.Bindings[input].Offset].Name;
            return Array.Exists(indexes[input], index => index is { Predicate: null, Posting: null } && isMeant(index) &&
                string.Equals(index.ColumnNames[0], name, StringComparison.OrdinalIgnoreCase));
        }

        void Give(int ordinal, int other, SqlBoundBinary equality)
        {
            ulong giver = 1ul << InputOf(other);
            partners[InputOf(ordinal)] |= giver;
            if (CanSeek(ordinal, other, equality)) { givers[ordinal] |= giver; }
        }

        bool CanSeek(int ordinal, int other, SqlBoundBinary equality)
        {
            var column = plan.Columns[ordinal];
            return SqlPlanner.CanSeekJoinEquality(column.Type.Type, plan.Columns[other].Type.Type) &&
                (column.Type.Type is not (DatabaseType.String or DatabaseType.Character or DatabaseType.Json) ||
                    equality.Collation.Resolve(null) == (column.Collation ?? _catalog.DefaultCollation));
        }

        SqlLinearJoinInput Describe(int input)
        {
            bool Covered(SqlCatalogIndex index) => Cover(plan.Bindings[input].Source, index, cancellationToken, out _) is not null;
            var table = plan.Bindings[input].Source.Table!;
            var definition = _definitions.Get(table, cancellationToken);
            int offset = plan.Bindings[input].Offset;
            double rows = sizes[input], cost = rows * SqlLinearJoinSearch.ScanCost;
            ReadOnlySpan<int> counted = [];
            bool isFiltered = false;
            switch (inputs[input].Access)
            {
                case SqlOuterSeekPath outerSeek:
                    counted = definition.GetKey(outerSeek.Index.ColumnNames).Ordinals.AsSpan(0, outerSeek.Keys.Count);
                    foreach (int ordinal in counted) { rows /= Values(offset + ordinal); }
                    rows = outerSeek.IsUniqueKey ? 1 : Math.Clamp(rows, 1, SqlOuterSeekPath.AssumedRows);
                    cost = SqlLinearJoinSearch.SeekCost + rows * (Covered(outerSeek.Index)
                        ? SqlLinearJoinSearch.ScanCost : SqlLinearJoinSearch.FetchCost);
                    break;
                case SqlKeyedRowsPath keyed:
                    if (keyed is SqlKeyedIndexPath indexed)
                    { rows = Math.Min(rows, estimates[input]?.Count ?? EstimateEntries(table, indexed.Seek, cancellationToken)); }
                    rows = Math.Min(rows, SqlOuterSeekPath.AssumedRows);
                    cost = rows * SqlLinearJoinSearch.ScanCost;
                    isFiltered = true;
                    break;
                case SqlEmptyPath:
                    rows = cost = 0;
                    break;
                case SqlIndexSeekPath seek:
                    rows = Unique(seek) ? 1 : estimates[input]?.Count ?? EstimateEntries(table, seek, cancellationToken);
                    cost = KeyWork(seek, rows, Covered(seek.Index));
                    counted = Counted(seek);
                    break;
                default:
                    // A seek that finds too large a part of the table is not used, but its range says how many rows are left.
                    if (plan.Inputs[input].Access is SqlIndexSeekPath refused)
                    {
                        rows = Math.Min(rows, EstimateEntries(table, refused, cancellationToken));
                        counted = Counted(refused);
                    }
                    break;
            }
            if (!isFiltered)
            {
                foreach (var term in filters[input])
                { if (ComparedColumn(term) is var ordinal && (ordinal < 0 || !counted.Contains(ordinal - offset))) { rows *= Share(term); } }
            }
            bool isSmall = estimates[input] is { IsComplete: true, Count: <= 4 } || Unique(inputs[input].Access);

            var paths = new List<SqlLinearJoinIndex>();
            candidates[input] = [];
            ulong corrected = 0;
            foreach (var index in indexes[input])
            {
                if (index.Posting is not null) { continue; }
                int[] ordinals = definition.GetKey(index.ColumnNames).Ordinals;
                int keys = 0;
                while (keys < ordinals.Length && givers[offset + ordinals[keys]] != 0) { keys++; }
                if (keys == 0) { continue; }
                string? proof = index.Predicate is null ? null
                    : provenPaths?.Find(path => path.InnerBinding == input && ReferenceEquals(path.Index, index))?.Proof ??
                        (inputs[input].Access is SqlPartialIndexSeekPath partial && ReferenceEquals(partial.Index, index) ? partial.Proof : null);
                if (index.Predicate is not null && proof is null) { continue; }
                var given = new ulong[keys];
                var fetched = new double[keys];
                double entries = sizes[input];
                ulong whole = ulong.MaxValue;
                for (int i = 0; i < keys; i++)
                {
                    given[i] = givers[offset + ordinals[i]];
                    whole &= given[i];
                    fetched[i] = entries /= Values(offset + ordinals[i]);
                }
                if (index.IsUnique && keys == ordinals.Length)
                {
                    // A table that holds the whole key refers to one row. A key that several tables put together need not exist.
                    fetched[^1] = whole != 0 ? 1 : Math.Min(1, entries);
                    if (keys > 1 && index.Predicate is null)
                    {
                        for (ulong rest = whole & ~corrected; rest != 0; rest &= rest - 1)
                        { conditions.Add(new(1ul << input | rest & (~rest + 1), LogKeyShare(input, ordinals, BitOperations.TrailingZeroCount(rest)))); }
                        corrected |= whole;
                    }
                }
                candidates[input].Add((index, ordinals, proof));
                paths.Add(new(given, fetched, Covered(index)));
            }
            return new(cost, rows, isSmall, JoinBuildBytes(rows, plan.Bindings[input].EstimatedRowBytes), partners[input], [.. paths])
            { BuildShare = isRepeated && inputs[input].Access.GetType() == typeof(SqlScanPath) ? repeatedBuild : 1 };

            ReadOnlySpan<int> Counted(SqlIndexSeekPath seek) => definition.GetKey(seek.Index.ColumnNames).Ordinals
                .AsSpan(0, seek.Keys.Depth);
        }

        // Several equalities on the columns of one key find one row together. Their shares alone would say that the columns
        // have nothing to do with each other.
        double LogKeyShare(int input, int[] ordinals, int giver)
        {
            double share = -Math.Log(Math.Max(1, sizes[input]));
            foreach (int local in ordinals)
            {
                int ordinal = plan.Bindings[input].Offset + local;
                double most = Values(ordinal);
                foreach (var equality in equalities)
                { if (Partner(equality, ordinal) is var other && other >= 0 && InputOf(other) == giver) { most = Math.Max(most, Values(other)); } }
                share += Math.Log(most);
            }
            return share;
        }

        // The rows that a condition keeps, as a part of all rows. Nothing is measured here, the numbers only rank the tables.
        double Share(SqlBoundExpression term)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            switch (term)
            {
                case SqlBoundConstant constant: return constant.Value is true ? 1 : 0;
                case SqlBoundColumn or SqlBoundBooleanTest: return 0.5;
                case SqlBoundUnary { Operator: SqlUnaryOperator.Not } not: return 1 - Share(not.Operand);
                case SqlBoundLogical logical:
                    double kept = 1;
                    foreach (var operand in logical.Operands) { kept *= logical.IsOr ? 1 - Share(operand) : Share(operand); }
                    return logical.IsOr ? 1 - kept : kept;
                case SqlBoundBinary { Operator: SqlBinaryOperator.Equal } equal: return EqualShare(equal.Left, equal.Right);
                case SqlBoundBinary { Operator: SqlBinaryOperator.NotEqual } different: return 1 - EqualShare(different.Left, different.Right);
                case SqlBoundDistinct distinct: return Negated(1 - EqualShare(distinct.Left, distinct.Right), distinct.IsNegated);
                case SqlBoundIn list: return Negated(Math.Min(1, list.Candidates.Length * EqualShare(list.Operand, list.Operand)), list.IsNegated);
                case SqlBoundBetween between: return Negated(1d / 9, between.IsNegated);
                case SqlBoundLike like: return Negated(0.05, like.IsNegated);
                case SqlBoundIsNull isNull: return Negated(EqualShare(isNull.Operand, isNull.Operand), isNull.IsNegated);
                default: return 1d / 3;
            }

            static double Negated(double share, bool isNegated) => isNegated ? 1 - share : share;
        }

        double EqualShare(SqlBoundExpression left, SqlBoundExpression right)
        {
            double most = Math.Max(left is SqlBoundColumn a ? Values(a.Ordinal) : 0, right is SqlBoundColumn b ? Values(b.Ordinal) : 0);
            return 1 / (most == 0 ? assumedValues : most);
        }

        // The memory for the rows that a join keeps, the first table and the ones behind an index are only read.
        double KeptBytes(SqlLinearJoinStep[] taken)
        {
            double kept = 0;
            for (int i = 1; i < count; i++) { if (taken[i].Method < 0) { kept += described[taken[i].Input].Bytes; } }
            return kept;
        }

        SqlLinearJoinStep[]? StepsOf(SqlJoinPlan written)
        {
            var taken = new SqlLinearJoinStep[count];
            taken[0] = new(written.FirstBinding, SqlLinearJoinSearch.Loop);
            for (int i = 0; i < count; i++) { if (!ReferenceEquals(written.Inputs[i].Access, inputs[i].Access)) { return null; } }
            for (int i = 1; i < count; i++)
            {
                var step = written.Steps[i - 1];
                int inner = i == 1 && written.FirstBinding == 1 ? 0 : step.Binding;
                int method = step.Hash is not null ? SqlLinearJoinSearch.Hash : step.Access is not { } access ? SqlLinearJoinSearch.Loop
                    : candidates[inner].FindIndex(path => ReferenceEquals(path.Index, access.Index));
                if (step is { Hash: null, Access: not null } && method < 0) { return null; }
                taken[i] = new(inner, method);
            }
            return taken;
        }

        SqlJoinPlan Build(SqlLinearJoinStep[] taken)
        {
            var added = new SqlJoinStep[count - 1];
            ulong before = 1ul << taken[0].Input;
            for (int i = 1; i < count; i++)
            {
                var (inner, method) = taken[i];
                var own = new List<SqlBoundExpression>();
                foreach (var (expression, needed) in crossing)
                { if ((needed >> inner & 1) != 0 && (needed & ~(before | 1ul << inner)) == 0) { own.Add(expression); } }
                var condition = Combine(own);
                var keys = method == SqlLinearJoinSearch.Hash ? HashKeys(condition, plan, inner) ?? HashKeys(condition, plan, inner, fullFrame: true) : null;
                var access = method >= 0 ? PathOf(inner, method, before) : null;
                added[i - 1] = new SqlJoinStep(inner, condition is null ? SqlJoinType.Cross : SqlJoinType.Inner, condition, access) { Hash = keys };
                before |= 1ul << inner;
            }
            return plan with
            {
                Inputs = inputs,
                InputEstimates = estimates,
                Steps = added,
                FirstBinding = taken[0].Input,
                Where = remaining is null ? null : Combine(remaining),
            };
        }

        // An index step finds the rows of every enclosing row, and a path knows only equalities. So a comparison with the enclosing
        // row is checked as soon as its tables are joined. The WHERE follows the last step and checks all of them.
        SqlJoinStep[] CheckOuterRow(SqlJoinPlan join, List<(SqlBoundExpression Expression, ulong Inputs)> comparisons)
        {
            var added = join.Steps.CopyToArray();
            ulong joined = 1ul << join.FirstBinding, seen = 0;
            for (int i = 0; i < added.Length - 1; i++)
            {
                joined |= 1ul << added[i].Binding;
                // A correlated join finds the rows that it keeps of its first table when the first step has equalities and nothing else.
                bool isKept = i == 0 && added[0].Hash is null && IsWholeScan(inputs[join.FirstBinding].Access) &&
                    IsOuterKey(inputs[added[0].Binding].Access) && HashKeys(added[0].Condition, join, added[0].Binding) is not null;
                if (isKept || added[i].Hash is SqlComputedHashJoinPath) { continue; }
                var ready = comparisons.FindAll(term => (term.Inputs & ~joined) == 0 && (seen == 0 || (term.Inputs & ~seen) != 0));
                seen = joined;
                if (ready.Count == 0) { continue; }
                added[i] = added[i] with
                { Condition = Combine([.. SqlPredicateImplication.Conjuncts(added[i].Condition), .. ready.ConvertAll(static term => term.Expression)]) };
            }
            return added;
        }

        SqlJoinIndexPath PathOf(int inner, int number, ulong before)
        {
            var (index, ordinals, proof) = candidates[inner][number];
            var outers = new List<int>();
            var columns = new List<SqlCatalogColumn>();
            foreach (int local in ordinals)
            {
                int ordinal = plan.Bindings[inner].Offset + local;
                int giver = -1;
                foreach (var equality in equalities)
                {
                    int other = Partner(equality, ordinal);
                    if (other >= 0 && (before >> InputOf(other) & 1) != 0 && CanSeek(ordinal, other, equality)) { giver = other; break; }
                }
                if (giver < 0) { break; }
                outers.Add(giver);
                columns.Add(plan.Columns[ordinal]);
            }
            return proof is null ? new SqlJoinIndexPath(inner, index, outers, columns) : new SqlPartialJoinIndexPath(inner, index, outers, columns, proof);
        }

        static int Partner(SqlBoundBinary equality, int ordinal)
        {
            int left = ((SqlBoundColumn)equality.Left).Ordinal, right = ((SqlBoundColumn)equality.Right).Ordinal;
            return left == ordinal ? right : right == ordinal ? left : -1;
        }
    }

    // The columns that equalities connect, directly or over other columns.
    private static IEnumerable<List<int>> ConnectedColumns(List<SqlBoundBinary> equalities)
    {
        var connected = new Dictionary<int, List<int>>();
        foreach (var equality in equalities)
        {
            var left = Of(((SqlBoundColumn)equality.Left).Ordinal);
            var right = Of(((SqlBoundColumn)equality.Right).Ordinal);
            if (ReferenceEquals(left, right)) { continue; }
            if (left.Count < right.Count) { (left, right) = (right, left); }
            foreach (int ordinal in right) { left.Add(ordinal); connected[ordinal] = left; }
        }
        foreach (var (ordinal, members) in connected) { if (members[0] == ordinal) { yield return members; } }

        List<int> Of(int ordinal)
        {
            if (!connected.TryGetValue(ordinal, out var members)) { connected.Add(ordinal, members = [ordinal]); }
            return members;
        }
    }

    // The column that a condition compares with something else than a column, or minus one.
    private static int ComparedColumn(SqlBoundExpression term) => term switch
    {
        SqlBoundBinary
        {
            Operator: SqlBinaryOperator.Equal or SqlBinaryOperator.NotEqual or SqlBinaryOperator.LessThan or SqlBinaryOperator.LessOrEqual or
                SqlBinaryOperator.GreaterThan or SqlBinaryOperator.GreaterOrEqual,
        } comparison => (comparison.Left, comparison.Right) switch
        {
            (SqlBoundColumn, SqlBoundColumn) => -1,
            (SqlBoundColumn column, _) => column.Ordinal,
            (_, SqlBoundColumn column) => column.Ordinal,
            _ => -1,
        },
        SqlBoundBetween { LowOperand: SqlBoundColumn column } => column.Ordinal,
        SqlBoundIn { Operand: SqlBoundColumn column } => column.Ordinal,
        SqlBoundInSubquery { Operand: SqlBoundColumn column } => column.Ordinal,
        SqlBoundQuantifiedComparison { Operand: SqlBoundColumn column } => column.Ordinal,
        SqlBoundQuantifiedArrayComparison { Operand: SqlBoundColumn column } => column.Ordinal,
        SqlBoundLike { Operand: SqlBoundColumn column } => column.Ordinal,
        SqlBoundIsNull { Operand: SqlBoundColumn column } => column.Ordinal,
        SqlBoundColumn column => column.Ordinal,
        SqlBoundBooleanTest test => ComparedColumn(test.Operand),
        SqlBoundUnary { Operator: SqlUnaryOperator.Not } unary => ComparedColumn(unary.Operand),
        _ => -1,
    };
}
