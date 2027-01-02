using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Finds the order in which an inner join adds its tables, and how it finds the rows of each one.
/// </summary>
/// <remarks>
/// Few tables are compared in every order. For many tables the search follows the best next table from a few starts, and then
/// moves single tables. The rows that a set of tables joins to depend on the set alone, so no order looks better for its estimate.
/// </remarks>
internal static class SqlLinearJoinSearch
{
    internal const int ExactRelationLimit = 8;
    internal const int RelationLimit = 64;

    /// <summary>
    /// The method of a table that is read once and whose kept rows are compared with each row of the join so far.
    /// </summary>
    internal const int Loop = -2;

    /// <summary>
    /// The method of a table that is read once into a hash. A number from zero names an index of the table.
    /// </summary>
    internal const int Hash = -1;

    /// <summary>
    /// The weight of rows that go to a temporary file because the memory is full.
    /// </summary>
    internal const double Spills = 1;

    /// <summary>
    /// The weight of rows that fit nowhere. An order that does not keep them is taken when there is one.
    /// </summary>
    internal const double Fails = 1e6;

    // The work of the executor in tenths of a microsecond, measured over tables of 10,000 rows. Only the relation of
    // the numbers matters. A row of the first table is passed on as it was read, every step puts a new row together.
    internal const double ScanCost = 5;
    internal const double SeekCost = 11;
    internal const double FetchCost = 13;
    private const double pairCost = 3.5;
    private const double rowCost = 5;
    private const double firstRowCost = 1;
    private const double buildCost = 6;
    private const double probeCost = 4;

    // What a row costs more when the table does not fit in memory. A hash writes and reads the rows of both sides. A loop
    // reads its rows again for each row of the join so far. Both are three times what was measured, because the disk may be
    // slower and the numbers of rows are estimates.
    private const double hashSpillCost = 270;
    private const double loopSpillCost = 15;

    // The estimates are the least certain where few rows are left, and a loop multiplies the mistake with its other side. So it
    // counts at least this many rows on both sides, unless one of them is known to be small. EXISTS counts at least this
    // part of the join, because a missing match makes it read the whole input.
    private const double leastRows = 40;
    private const double leastFraction = 0.5;

    // A step does nothing when no row reaches it. The expected rows tell how often that happens, but they are estimates. So this
    // part of the work always counts.
    private const double leastChance = 0.5;

    // Two costs this close are equal, and then the written order stays.
    private const double tie = 1e-9;
    private const int tightWays = 4;
    private const int greedyStarts = 6;
    private const int greedyMoves = 8;

    /// <summary>
    /// Finds a cheap order for all tables of a join.
    /// </summary>
    internal static SqlLinearJoinResult Find(SqlLinearJoinGraph graph, bool isGreedy, CancellationToken cancellationToken,
        bool exists = false, int driver = -1)
        => isGreedy ? FindGreedy(graph, Fraction(graph, exists), cancellationToken, driver)
            : FindExact(graph, Fraction(graph, exists), cancellationToken, driver);

    /// <summary>
    /// Gets the cost of an order that was not found by the search, with the same estimates.
    /// </summary>
    internal static double Cost(SqlLinearJoinGraph graph, ReadOnlySpan<SqlLinearJoinStep> steps, bool exists = false)
        => Price(graph, steps, [], exists);

    // Keep the methods of the searched prefix and choose them for the rest. With an
    // empty prefix this prices the written order, including its optional steps.
    internal static double Price(SqlLinearJoinGraph graph, ReadOnlySpan<SqlLinearJoinStep> prefix, Span<SqlLinearJoinStep> rest, bool exists)
    {
        Span<double> starts = graph is SqlBlockJoinGraph ? stackalloc double[graph.Inputs.Length] : default;
        double fraction = Fraction(graph, exists), cost = 0, log = 0, kept = 0, filled = 1, chance = 1;
        ulong set = 0;
        for (int i = 0; i < prefix.Length + rest.Length; i++)
        {
            bool choose = i >= prefix.Length;
            var step = choose ? rest[i - prefix.Length] : prefix[i];
            ulong before = set, bit = 1ul << step.Input;
            set |= bit;
            double rows = Rows(log);
            // Group cardinality depends on the set alone. Each remaining step
            // contributes only its own matches, in either candidate order.
            double next = before == 0 ? graph.Inputs[step.Input].LogKept :
                log + graph.Inputs[step.Input].LogKept + LogChange(graph, before, set);
            double refused = Refused(graph, before, set, next);
            if ((graph.Optional & bit) != 0)
            {
                next = graph is SqlBlockJoinGraph blocks ? blocks.Extend(step.Input, log, next, starts)
                    : Math.Max(log, next);
            }
            else { filled *= graph.Inputs[step.Input].Chance; }
            log = next;
            if (before == 0) { cost = fraction * (graph.Inputs[step.Input].ReadCost + Rows(log) * firstRowCost); }
            else
            {
                double work;
                if (choose)
                {
                    step = Cheapest(graph, step.Input, before, kept, fraction, rows, refused, keepsRows: true, out work);
                    rest[i - prefix.Length] = step;
                }
                else { work = StepCost(graph, step.Input, step.Method, before, kept, fraction, rows, refused); }
                cost += chance * (work + fraction * Rows(log) * rowCost);
                kept = Kept(graph, step, kept);
            }
            chance = Chance(log, filled);
        }
        return cost;
    }

    /// <summary>
    /// Gets the rows that all tables of a join give together.
    /// </summary>
    internal static double JoinedRows(SqlLinearJoinGraph graph)
    {
        ulong all = ulong.MaxValue >> (64 - graph.Inputs.Length);
        ulong set = graph.Optional == 0 ? all : graph.Group;
        double log = LogRows(graph, set);
        Span<double> starts = graph is SqlBlockJoinGraph ? stackalloc double[graph.Inputs.Length] : default;
        // The fixed steps follow the group in written order. As in Price, an
        // optional step preserves every incoming row, even with an empty inner.
        for (ulong rest = all & ~set; rest != 0; rest &= rest - 1)
        {
            ulong bit = rest & (~rest + 1);
            int input = BitOperations.TrailingZeroCount(bit);
            double change = graph.Inputs[input].LogKept + LogChange(graph, set, set | bit);
            if ((graph.Optional & bit) != 0 && graph is SqlBlockJoinGraph blocks)
            { log = blocks.Extend(input, log, log + change, starts); }
            else { log += (graph.Optional & bit) == 0 ? change : Math.Max(0, change); }
            set |= bit;
        }
        return Rows(log);
    }

    private static double LogChange(SqlLinearJoinGraph graph, ulong before, ulong after)
    {
        double share = 0;
        foreach (var columns in graph.Classes) { share += LogShare(columns, after) - LogShare(columns, before); }
        foreach (var condition in graph.Conditions) { if (condition.Joins(before, after)) { share += condition.LogShare; } }
        return share;
    }

    private static SqlLinearJoinResult FindExact(SqlLinearJoinGraph graph, double fraction, CancellationToken cancellationToken, int driver)
    {
        int count = BitOperations.PopCount(graph.Group), sets = 1 << count, evaluations = 0;
        // The memo has 2^count entries even when the last member is binding 63.
        Span<int> members = stackalloc int[count];
        ulong group = graph.Group;
        for (int i = 0; i < count; i++, group &= group - 1) { members[i] = BitOperations.TrailingZeroCount(group); }
        Span<ulong> masks = stackalloc ulong[sets];
        masks[0] = 0;
        double bytes = 0;
        foreach (var input in graph.Inputs) { bytes += input.Bytes; }
        // While all tables fit in memory, the cheapest way to a set of tables is the best one for every table that follows.
        // Otherwise a dearer way that keeps fewer rows can be the better one, so a few ways to each set are compared.
        bool isTight = bytes > graph.Memory;
        int ways = isTight ? tightWays : 1;
        Span<double> logs = stackalloc double[sets], filled = stackalloc double[sets], chances = stackalloc double[sets];
        filled[0] = 1;
        Span<int> counts = stackalloc int[sets];
        Span<Way> found = isTight ? new Way[sets * ways] : stackalloc Way[sets], here = stackalloc Way[ways + 1];
        for (int set = 1; set < sets; set++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int first = members[BitOperations.TrailingZeroCount(set)];
            masks[set] = masks[set & (set - 1)] | 1ul << first;
            logs[set] = LogRows(graph, masks[set]);
            filled[set] = filled[set & (set - 1)] * graph.Inputs[first].Chance;
            chances[set] = Chance(logs[set], filled[set]);
            // A pinned start cannot reach a subset that omits its driver.
            if (driver >= 0 && (masks[set] & 1ul << driver) == 0) { counts[set] = 0; continue; }
            double joined = fraction * Rows(logs[set]);
            if (BitOperations.IsPow2(set))
            {
                found[set * ways] = new(fraction * graph.Inputs[first].ReadCost + joined * firstRowCost, 0, new(first, Loop), 0);
                counts[set] = 1;
                continue;
            }
            // From the last table to the first one, so that of equal orders the written one stays.
            int number = 0;
            for (int index = count - 1; index >= 0; index--)
            {
                int before = set & ~(1 << index), inner = members[index];
                if (before == set || counts[before] == 0 || !isTight && number > 0 && found[before].Cost >= here[0].Cost) { continue; }
                double rows = Rows(logs[before]), chance = chances[before], refused = Refused(graph, masks[before], masks[set], logs[set]);
                for (int way = before * ways, end = way + counts[before]; way < end; way++)
                {
                    var (last, kept) = (found[way].Cost, found[way].Kept);
                    var step = Cheapest(graph, inner, masks[before], kept, fraction, rows, refused, keepsRows: true, out double cost);
                    evaluations++;
                    number = Add(here, number, new(last + chance * (cost + joined * rowCost), isTight ? Kept(graph, step, kept) : 0, step, way));
                    if (!isTight || step.Method >= 0) { continue; }
                    step = Cheapest(graph, inner, masks[before], kept, fraction, rows, refused, keepsRows: false, out cost);
                    evaluations++;
                    if (double.IsFinite(cost)) { number = Add(here, number, new(last + chance * (cost + joined * rowCost), kept, step, way)); }
                }
            }
            here[..number].CopyTo(found[(set * ways)..]);
            counts[set] = number;
        }
        var steps = new SqlLinearJoinStep[count];
        for (int position = count - 1, way = (sets - 1) * ways; position >= 0; position--) { (steps[position], way) = (found[way].Step, found[way].Before); }
        return new(steps, found[(sets - 1) * ways].Cost, sets - 1, evaluations);

        // The ways stand in the order of their cost, and each one keeps less than the one before. When one is too many, the last
        // but one goes, because the last one leaves the most memory for the tables that follow.
        static int Add(Span<Way> ways, int number, Way added)
        {
            int place = 0;
            for (; place < number && ways[place].Cost * (1 - tie) <= added.Cost; place++) { if (ways[place].Kept <= added.Kept) { return number; } }
            int next = place;
            while (next < number && ways[next].Kept >= added.Kept) { next++; }
            ways[next..number].CopyTo(ways[(place + 1)..]);
            ways[place] = added;
            number += 1 - (next - place);
            if (number < ways.Length) { return number; }
            ways[number - 2] = ways[number - 1];
            return number - 1;
        }
    }

    private static SqlLinearJoinResult FindGreedy(SqlLinearJoinGraph graph, double fraction, CancellationToken cancellationToken, int driver)
    {
        int count = BitOperations.PopCount(graph.Group), states = 0, evaluations = 0;
        var classes = ByInput(graph.Inputs.Length, graph.Classes.Length, number =>
        {
            ulong inputs = 0;
            foreach (int input in graph.Classes[number].Inputs) { inputs |= 1ul << input; }
            return inputs;
        });
        var conditions = ByInput(graph.Inputs.Length, graph.Conditions.Length, number => graph.Conditions[number].Inputs);
        SqlLinearJoinStep[] best = new SqlLinearJoinStep[count], steps = new SqlLinearJoinStep[count];
        double least = double.PositiveInfinity;
        ulong started = ~graph.Group;
        for (int number = 0; number < (driver < 0 ? Math.Min(count, greedyStarts) : 1); number++)
        {
            int start = driver < 0 ? Start(number) : driver;
            started |= 1ul << start;
            for (int rule = 0; rule < 2; rule++)
            {
                double cost = Follow(start, byRate: rule == 1, steps, least);
                if (cost < least * (1 - tie)) { least = cost; (best, steps) = (steps, best); }
            }
        }
        // The moves look at one table at a time. What the tables keep together is compared afterwards.
        steps = [.. best];
        Improve(steps);
        double cheapest = Cost(graph, best), improved = Cost(graph, steps);
        return improved <= cheapest ? new(steps, improved, states, evaluations) : new(best, cheapest, states, evaluations);

        // The first table of the statement, the one with the most rows, and then those with the fewest.
        int Start(int number)
        {
            int start = -1;
            for (int input = 0; input < graph.Inputs.Length; input++)
            {
                if ((started >> input & 1) != 0) { continue; }
                if (start < 0 || number == 1 && graph.Inputs[input].Kept > graph.Inputs[start].Kept ||
                    number > 1 && graph.Inputs[input].Kept < graph.Inputs[start].Kept) { start = input; }
            }
            return start;
        }

        // Adds one table after the other until the order is complete or dearer than the limit. The next one is the table after
        // which the least work is left, which finds the way along a chain. By rate it is the table that adds the fewest rows for
        // its own work, which is better for a large table among many small ones.
        double Follow(int start, bool byRate, SqlLinearJoinStep[] order, double limit)
        {
            ulong set = 1ul << start;
            double log = Add(start, 0, 0, 1, 0, out order[0], out double total), kept = 0, filled = graph.Inputs[start].Chance;
            states++;
            for (int position = 1; position < count; position++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                double lowest = double.PositiveInfinity, added = 0, next = 0, before = fraction * Rows(log);
                for (int inner = 0; inner < graph.Inputs.Length; inner++)
                {
                    if (((set | ~graph.Group) >> inner & 1) != 0) { continue; }
                    double found = Add(inner, set, log, 1, kept, out var step, out double cost), after = fraction * Rows(found);
                    // Each later step works on every row that this one leaves. The rate leaves out what the step costs at any place.
                    double rank = byRate ? 1 + (after - before) / Math.Max(tie, cost - StepCost(graph, inner, step.Method, set, kept, fraction, 0, 0))
                        : cost + after * probeCost * (count - position - 1);
                    if (rank < lowest * (1 - tie)) { lowest = rank; added = cost; next = found; order[position] = step; }
                }
                set |= 1ul << order[position].Input;
                kept = Kept(graph, order[position], kept);
                total += Chance(log, filled) * added;
                filled *= graph.Inputs[order[position].Input].Chance;
                log = next;
                if (total >= limit) { return double.PositiveInfinity; }
                states++;
            }
            return total;
        }

        // Moves single tables to the place where the order is cheapest. The rows depend on the joined tables alone, so a move
        // changes only the steps between its two places.
        void Improve(SqlLinearJoinStep[] order)
        {
            // What is joined before each place: its rows, the chance that no table is empty, the chance of a row and the cost.
            var sets = new ulong[count + 1];
            double[] logs = new double[count + 1], filled = new double[count + 1], chances = new double[count + 1], costs = new double[count + 1];
            (filled[0], chances[0]) = (1, 1);
            Fill(0);
            for (int position = 0, idle = 0, left = count * greedyMoves; idle < count && left > 0; idle++, left--, position = (position + 1) % count)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (driver >= 0 && position == 0) { continue; }
                int moved = order[position].Input, target = position;
                double gain = costs[count] * tie, cost = costs[position], log = logs[position], full = filled[position], chance = chances[position];
                ulong set = sets[position];
                // To a later place, and the tables between go one place forward.
                for (int other = position + 1; other < count; other++)
                {
                    int next = order[other].Input;
                    log = Add(next, set, log, chance, 0, out _, out double work);
                    cost += work;
                    set |= 1ul << next;
                    full *= graph.Inputs[next].Chance;
                    chance = Chance(log, full);
                    _ = Add(moved, set, log, chance, 0, out _, out double own);
                    if (costs[other + 1] - cost - own > gain) { gain = costs[other + 1] - cost - own; target = other; }
                }
                // To an earlier place, and the tables between go one place back.
                cost = costs[position + 1];
                for (int other = position - 1; other >= (driver < 0 ? 0 : 1); other--)
                {
                    log = Add(moved, sets[other], logs[other], chances[other], 0, out _, out double own);
                    chance = Chance(log, filled[other] * graph.Inputs[moved].Chance);
                    _ = Add(order[other].Input, sets[other] | 1ul << moved, log, chance, 0, out _, out double work);
                    cost -= work;
                    if (cost - costs[other] - own > gain) { gain = cost - costs[other] - own; target = other; }
                }
                if (target == position) { continue; }
                Array.Copy(order, Math.Min(position + 1, target), order, Math.Min(position, target + 1), Math.Abs(target - position));
                order[target] = new(moved, Loop);
                Fill(Math.Min(position, target));
                idle = -1;
            }

            void Fill(int first)
            {
                for (int position = first; position < count; position++)
                {
                    int added = order[position].Input;
                    logs[position + 1] = Add(added, sets[position], logs[position], chances[position], 0, out order[position], out double cost);
                    sets[position + 1] = sets[position] | 1ul << added;
                    filled[position + 1] = filled[position] * graph.Inputs[added].Chance;
                    chances[position + 1] = Chance(logs[position + 1], filled[position + 1]);
                    costs[position + 1] = costs[position] + cost;
                }
            }
        }

        // Adds a table to a set whose rows are known. Only what relates the table with the set changes them.
        double Add(int inner, ulong set, double log, double chance, double kept, out SqlLinearJoinStep step, out double cost)
        {
            evaluations++;
            ulong joined = set | 1ul << inner;
            double found = log + graph.Inputs[inner].LogKept;
            foreach (int number in classes[inner]) { found += LogShare(graph.Classes[number], joined) - LogShare(graph.Classes[number], set); }
            double left = found;
            foreach (int number in conditions[inner])
            {
                var condition = graph.Conditions[number];
                if (!condition.Joins(set, joined)) { continue; }
                left += condition.LogShare;
                if (condition.LogShare > 0 || condition.HashInput == (1ul << inner)) { found += condition.LogShare; }
            }
            if (set == 0) { step = new(inner, Loop); cost = fraction * (graph.Inputs[inner].ReadCost + Rows(left) * firstRowCost); }
            else
            {
                step = Cheapest(graph, inner, set, kept, fraction, Rows(log), Rows(found) - Rows(left), keepsRows: true, out cost);
                cost = chance * (cost + fraction * Rows(left) * rowCost);
            }
            return left;
        }
    }

    // The numbers of the classes or conditions that each table takes part in.
    private static int[][] ByInput(int count, int length, Func<int, ulong> inputs)
    {
        var numbers = new List<int>[count];
        for (int input = 0; input < count; input++) { numbers[input] = []; }
        for (int number = 0; number < length; number++)
        {
            for (ulong rest = inputs(number); rest != 0; rest &= rest - 1) { numbers[BitOperations.TrailingZeroCount(rest)].Add(number); }
        }
        return Array.ConvertAll(numbers, static list => list.ToArray());
    }

    private static SqlLinearJoinStep Cheapest(SqlLinearJoinGraph graph, int inner, ulong before, double kept, double fraction, double rows,
        double refused, bool keepsRows, out double cost)
    {
        ref readonly var input = ref graph.Inputs[inner];
        bool hashes = keepsRows && (input.Partners & before) != 0;
        if (keepsRows && !hashes)
        {
            ulong bit = 1ul << inner;
            foreach (var condition in graph.Conditions)
            {
                if (condition.HashInput == bit && condition.Joins(before, before | bit)) { hashes = true; break; }
            }
        }
        int method = Loop;
        cost = double.PositiveInfinity;
        // A hash stays good when more rows come than expected. A loop does not, so it needs a proof that one of its sides is small.
        if (keepsRows && (!hashes || input.IsSmall || AreSmall(graph, before)))
        { cost = StepCost(graph, inner, Loop, before, kept, fraction, rows, refused); }
        for (int other = hashes ? Hash : 0; other < input.Indexes.Length; other++)
        {
            double candidate = StepCost(graph, inner, other, before, kept, fraction, rows, refused);
            if (candidate < cost) { cost = candidate; method = other; }
        }
        return new(inner, method);
    }

    // A table that is kept is read whole. The work on each row of the join so far ends with the statement.
    private static double StepCost(SqlLinearJoinGraph graph, int inner, int method, ulong before, double kept, double fraction, double rows,
        double refused)
    {
        ref readonly var input = ref graph.Inputs[inner];
        double weight = kept + input.Bytes <= graph.Memory ? 0 : graph.Overflow, overflow = input.Kept * weight;
        switch (method)
        {
            case Loop:
                double least = input.IsSmall || AreSmall(graph, before) ? 1 : leastRows;
                return input.ReadCost + fraction * Math.Max(least, rows) * Math.Max(least, input.Kept) * pairCost +
                    (1 + fraction * rows) * overflow * loopSpillCost;
            case Hash:
                return (input.ReadCost + input.Kept * buildCost) * input.BuildShare + overflow * hashSpillCost +
                    fraction * (rows * (probeCost + weight * hashSpillCost) + refused * pairCost);
            default: return input.Indexes[method].ProbeCost(before, fraction * rows, rows);
        }
    }

    private static bool AreSmall(SqlLinearJoinGraph graph, ulong set) => (set & ~graph.Small) == 0;

    // The memory that is taken after a step. Rows that do not fit are in a file and take none. Where they fit nowhere, no table
    // that follows fits either.
    private static double Kept(SqlLinearJoinGraph graph, SqlLinearJoinStep step, double kept)
    {
        double sum = kept + graph.Inputs[step.Input].Bytes;
        return step.Method < 0 && (sum <= graph.Memory || graph.Overflow == Fails) ? sum : kept;
    }

    // The share of the join that the statement reads.
    private static double Fraction(SqlLinearJoinGraph graph, bool exists)
    {
        if (double.IsPositiveInfinity(graph.Limit)) { return 1; }
        return Math.Clamp(graph.Limit / JoinedRows(graph), exists ? leastFraction : 0, 1);
    }

    // The chance that a row reaches the step after a set of tables. The join is empty when one of its tables is, however many
    // rows the others add.
    private static double Chance(double log, double filled)
        => leastChance + (1 - leastChance) * Math.Min(filled, 1 - Math.Exp(-Math.Exp(log)));

    // Estimates below one row would make every later step look free.
    private static double Rows(double log) => Math.Max(1, Math.Exp(Math.Min(log, 230)));

    // The estimates are products of up to 64 tables, so they are added as logarithms.
    private static double LogRows(SqlLinearJoinGraph graph, ulong set)
    {
        double log = 0;
        for (ulong rest = set; rest != 0; rest &= rest - 1) { log += graph.Inputs[BitOperations.TrailingZeroCount(rest)].LogKept; }
        foreach (var columns in graph.Classes) { log += LogShare(columns, set); }
        foreach (var condition in graph.Conditions) { if (condition.Joins(0, set)) { log += condition.LogShare; } }
        return log;
    }

    // Columns that equalities inside the set connect have one value in each joined row. The column with the fewest values
    // finds each of its values in the other columns, so it alone does not divide the rows.
    private static double LogShare(in SqlLinearJoinClass columns, ulong set)
    {
        ulong open = 0;
        for (int member = 0; member < columns.Inputs.Length; member++)
        { if ((set >> columns.Inputs[member] & 1) != 0) { open |= 1ul << member; } }
        double share = 0;
        while (open != 0)
        {
            ulong reached = open & (~open + 1);
            open &= ~reached;
            double fewest = double.PositiveInfinity;
            while (reached != 0)
            {
                int member = BitOperations.TrailingZeroCount(reached);
                reached &= reached - 1;
                fewest = Math.Min(fewest, columns.LogDistinct[member]);
                share -= columns.LogDistinct[member];
                ulong linked = columns.Links[member] & open;
                open &= ~linked;
                reached |= linked;
            }
            share += fewest;
        }
        return share;
    }

    // The pairs that equal keys find and another condition of the step refuses.
    private static double Refused(SqlLinearJoinGraph graph, ulong before, ulong set, double log)
    {
        double share = 0;
        foreach (var condition in graph.Conditions) { if (condition.LogShare < 0 && condition.HashInput != (set ^ before) && condition.Joins(before, set)) { share += condition.LogShare; } }
        return share < 0 ? Rows(log - share) - Rows(log) : 0;
    }

    // The cheapest known way to join a set of tables with the memory that it takes. It adds a table to the way of a smaller set.
    private readonly record struct Way(double Cost, double Kept, SqlLinearJoinStep Step, int Before);
}
