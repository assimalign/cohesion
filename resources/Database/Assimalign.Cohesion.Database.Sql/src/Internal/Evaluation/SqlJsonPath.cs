using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using System.Text.Json;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>An immutable expression in the SQL/JSON path language.</summary>
[System.Diagnostics.DebuggerDisplay("SQL/JSON path")]
[System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
internal sealed partial class SqlJsonPath
{
    private readonly Node _expression;
    private readonly bool _strict;
    private readonly bool _keyValue;

    private SqlJsonPath(Node expression, bool strict, bool keyValue)
    { _expression = expression; _strict = strict; _keyValue = keyValue; }

    internal List<JsonElement> Evaluate(JsonElement root, SqlJsonPathExecution work, bool exists)
        => Evaluate(root, work, exists, null, out _);

    internal List<JsonElement> Evaluate(JsonElement root, SqlJsonPathExecution work, bool exists,
        Dictionary<string, Variable>? variables, out object? firstTemporal, bool renderTemporal = true)
    {
        var result = new List<JsonElement>();
        var destination = new Destination(result, exists, stop: exists && !_strict, renderTemporal: renderTemporal);
        ObjectOrigins? origins = null;
        if (_keyValue)
        {
            work.Reserve(24);
            origins = new ObjectOrigins();
        }
        var evaluation = new Evaluation(root, _strict, work, variables, origins);
        evaluation.Run(_expression, default, ref destination);
        firstTemporal = destination.FirstTemporal;
        return result;
    }

    private readonly partial struct Evaluation
    {
        private readonly Item _root;
        private readonly bool _strict;
        private readonly SqlJsonPathExecution _work;
        private readonly Dictionary<string, Variable>? _variables;
        private readonly ObjectOrigins? _origins;

        internal Evaluation(JsonElement root, bool strict, SqlJsonPathExecution work,
            Dictionary<string, Variable>? variables, ObjectOrigins? origins)
        {
            _root = origins is null ? new Item(root) : origins.NewBase(root, work);
            _strict = strict;
            _work = work;
            _variables = variables;
            _origins = origins;
        }

        internal bool Run(Node expression, Context context, ref Destination destination)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            var steps = expression.Steps;
            if (steps is not null) { expression = expression.Left!; }
            if (steps is null || !expression.IsLeaf) { _work.Visit(); }
            if (expression.IsLeaf) { return Emit(Leaf(expression, context), steps, context, ref destination); }
            if (expression.IsPredicate)
            {
                var result = Predicate(expression, context);
                var item = result is true ? Node.True.Literal : result is false ? Node.False.Literal : Node.Null.Literal;
                return Emit(new Item(item), steps, context, ref destination);
            }
            if (expression.Op is Op.Plus or Op.Minus)
            {
                foreach (var item in Collect(expression.Left!, context, unwrap: true))
                {
                    if (item.Kind != JsonValueKind.Number)
                    {
                        // An existence probe in lax mode can skip nonnumeric unary outputs.
                        if (destination.IsProbe && steps is null) { continue; }
                        throw Cardinality();
                    }
                    var value = expression.Op == Op.Plus ? item : new Item(SqlJsonPathNumber.Negate(item.Json, _work));
                    if (Emit(value, steps, context, ref destination)) { return true; }
                }
                return false;
            }
            var left = Collect(expression.Left!, context, unwrap: true);
            var right = Collect(expression.Right!, context, unwrap: true);
            if (left.Count != 1 || left[0].Kind != JsonValueKind.Number || right.Count != 1 || right[0].Kind != JsonValueKind.Number)
            { throw Cardinality(); }
            var number = SqlJsonPathNumber.Calculate(expression.Op, left[0].Json, right[0].Json, _work);
            return Emit(new Item(number), steps, context, ref destination);
        }

        private bool Emit(Item item, Step[]? steps, Context context, ref Destination destination) => steps is null
            ? destination.Add(item, _work) : Walk(item, steps, 0, context, true, ref destination);

        private Item Leaf(Node node, Context context) => node.Op switch
        {
            Op.Root => _root,
            Op.Current => context.Current,
            Op.Last => new Item(JsonElement.Parse((context.Last - 1).ToString(CultureInfo.InvariantCulture))),
            Op.Variable => _variables is not null && _variables.TryGetValue(node.Name!, out var variable)
                ? variable.GetItem(_work, _origins)
                : throw new SqlExecutionException(SqlExecutionException.UndefinedObjectCode,
                    string.Format(CultureInfo.CurrentCulture, ErrorMessages.JsonPathVariableMissing, node.Name)),
            _ => new Item(node.Literal),
        };

        private bool Walk(Item item, Step[] steps, int index, Context context, bool unwrap, ref Destination destination)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            _work.Visit();
            if (index == steps.Length) { return destination.Add(item, _work); }

            var step = steps[index];
            bool array = item.Kind == JsonValueKind.Array;
            if (step.Kind == StepKind.Descend)
            {
                return Descend(item, steps, index + 1, step, context with { IgnoreStructuralErrors = true }, 0, ref destination);
            }
            if (step.Kind == StepKind.Method && step.Method is Method.Type or Method.Size)
            {
                return ApplyMethod(item, steps, index + 1, step, context, ref destination);
            }
            if (step.Kind is StepKind.AnyIndex or StepKind.Subscript)
            {
                if (!array && _strict)
                {
                    if (context.IgnoreStructuralErrors) { return false; }
                    throw Structural();
                }
                if (step.Kind == StepKind.AnyIndex)
                {
                    if (!array) { return Walk(item, steps, index + 1, context, true, ref destination); }
                    foreach (var child in item.Json.EnumerateArray())
                    {
                        if (Walk(item.Child(child), steps, index + 1, context, true, ref destination)) { return true; }
                    }
                    return false;
                }

                int size = array ? item.Json.GetArrayLength() : 1;
                var subscriptContext = context with { Last = size };
                foreach (var range in step.Indices!)
                {
                    int from = SubscriptIndex(range.From, subscriptContext);
                    int to = range.To is null ? from : SubscriptIndex(range.To, subscriptContext);
                    if (_strict && !context.IgnoreStructuralErrors && (from < 0 || from > to || to >= size)) { throw Structural(); }
                    from = Math.Max(0, from);
                    to = Math.Min(size - 1, to);
                    if (from > to) { continue; }
                    // JsonElement's variable-width indexed lookup scans from its
                    // first item. Enumerate once per range and charge inspected items.
                    if (!array) { if (Walk(item, steps, index + 1, context, true, ref destination)) { return true; } }
                    else
                    {
                        int offset = 0;
                        foreach (var child in item.Json.EnumerateArray())
                        {
                            if (offset > to) { break; }
                            _work.Visit();
                            if (offset++ >= from && Walk(item.Child(child), steps, index + 1, context, true, ref destination)) { return true; }
                        }
                    }
                }
                return false;
            }

            if (!_strict && unwrap && array)
            {
                foreach (var child in item.Json.EnumerateArray())
                {
                    if (Walk(item.Child(child), steps, index, context, false, ref destination)) { return true; }
                }
                return false;
            }
            if (step.Kind == StepKind.Method) { return ApplyMethod(item, steps, index + 1, step, context, ref destination); }
            if (step.Kind == StepKind.Filter)
            {
                return Predicate(step.Predicate!, context with { Current = item }) is true &&
                    Walk(item, steps, index + 1, context, true, ref destination);
            }
            if (item.Kind == JsonValueKind.Object)
            {
                if (step.Kind == StepKind.AnyMember)
                {
                    foreach (var property in SqlJsonSerialization.Members(item.Json, _work))
                    {
                        if (Walk(item.Child(property.Value), steps, index + 1, context, true, ref destination)) { return true; }
                    }
                    return false;
                }

                JsonElement? found = null;
                foreach (var property in item.Json.EnumerateObject())
                {
                    _work.Visit();
                    if (property.NameEquals(step.Name!)) { found = property.Value; }
                }
                if (found is { } value) { return Walk(item.Child(value), steps, index + 1, context, true, ref destination); }
            }
            if (_strict && !context.IgnoreStructuralErrors) { throw Structural(); }
            return false;
        }

        private bool Descend(Item item, Step[] steps, int next, Step step, Context context, uint level, ref Destination destination)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            _work.Visit();
            bool container = item.Kind is JsonValueKind.Array or JsonValueKind.Object;
            bool leaves = step.Lower == uint.MaxValue && step.Upper == uint.MaxValue;
            if ((level >= step.Lower || leaves && level != 0 && !container) &&
                Walk(item, steps, next, context, true, ref destination)) { return true; }
            if (!container || level >= step.Upper) { return false; }

            if (item.Kind == JsonValueKind.Array)
            {
                foreach (var child in item.Json.EnumerateArray())
                {
                    if (Descend(item.Child(child), steps, next, step, context, level + 1, ref destination)) { return true; }
                }
                return false;
            }

            long mark = _work.Reserved;
            var members = SqlJsonSerialization.Members(item.Json, _work);
            long memberBytes = _work.Reserved - mark;
            try
            {
                foreach (var property in members)
                {
                    if (Descend(item.Child(property.Value), steps, next, step, context, level + 1, ref destination)) { return true; }
                }
                return false;
            }
            finally { _work.Release(memberBytes); }
        }

        private int SubscriptIndex(Node expression, Context context)
        {
            if (expression.Op == Op.Last) { return context.Last - 1; }
            if (expression.Op == Op.Literal && expression.Literal.ValueKind == JsonValueKind.Number && expression.Literal.TryGetInt32(out int integer))
            { return integer; }
            long mark = _work.Reserved;
            try
            {
                var items = Collect(expression, context, unwrap: false);
                if (items.Count != 1 || items[0].Kind != JsonValueKind.Number) { throw Cardinality(); }
                return SqlJsonPathNumber.Subscript(items[0].Json, _work);
            }
            finally { _work.ReleaseTo(mark); }
        }

        private List<Item> Collect(Node node, Context context, bool unwrap)
        {
            _work.Reserve(32);
            var items = new List<Item>();
            var destination = new Destination(items, unwrap && !_strict);
            Run(node, context, ref destination);
            return items;
        }

        private bool? Predicate(Node predicate, Context context)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            _work.Visit();
            var left = predicate.Left!;
            switch (predicate.Op)
            {
                case Op.And:
                {
                    bool? first = Predicate(left, context);
                    if (first is false) { return false; }
                    bool? second = Predicate(predicate.Right!, context);
                    return second is true ? first : second;
                }
                case Op.Or:
                {
                    bool? first = Predicate(left, context);
                    if (first is true) { return true; }
                    bool? second = Predicate(predicate.Right!, context);
                    return second is false ? first : second;
                }
                case Op.Not: return !Predicate(left, context);
                case Op.IsUnknown: return Predicate(left, context) is null;
            }

            // Suppress errors at each primitive predicate, so IS UNKNOWN and
            // the other operand of AND/OR can observe the resulting truth value.
            long mark = _work.Reserved;
            try
            {
                if (predicate.Op == Op.Exists)
                {
                    var probe = new Destination(stop: !_strict);
                    Run(left, context, ref probe);
                    return probe.Found;
                }

                var leftItems = Collect(left, context, unwrap: true);
                var rightItems = predicate.Right is { } right
                    ? Collect(right, context, unwrap: predicate.Op != Op.StartsWith)
                    : null;
                bool found = false, unknown = false;
                foreach (var first in leftItems)
                {
                    int count = rightItems?.Count ?? 1;
                    for (int index = 0; index < count; index++)
                    {
                        _work.Visit();
                        bool? outcome = TestPair(predicate, first, rightItems is null ? default : rightItems[index]);
                        if (outcome is null && _strict) { return null; }
                        if (outcome is true && !_strict) { return true; }
                        found |= outcome is true;
                        unknown |= outcome is null;
                    }
                }
                return unknown ? null : found;
            }
            catch (DatabaseException failure) when (IsPredicateError(failure)) { return null; }
            finally { _work.ReleaseTo(mark); }
        }

        private bool? TestPair(Node predicate, Item first, Item second)
        {
            long mark = _work.Reserved;
            try
            {
                return predicate.Op switch
                {
                    Op.StartsWith => first.Kind == JsonValueKind.String && second.Kind == JsonValueKind.String
                        ? Text(first).StartsWith(Text(second), StringComparison.Ordinal) : null,
                    Op.LikeRegex => first.Kind == JsonValueKind.String ? Match(predicate.Regex!, Text(first)) : null,
                    _ => Compare(predicate.Op, first, second),
                };
            }
            finally { _work.ReleaseTo(mark); }
        }

        private string Text(Item item)
        {
            int length = JsonMarshal.GetRawUtf8Value(item.Json).Length;
            _work.Visit((length + 63L) / 64);
            _work.Reserve(24L + length * 2L);
            return item.Json.GetString()!;
        }

        private bool Match(SqlRegexPattern pattern, string text)
        {
            _work.Visit((text.Length + 1L) * pattern.WorkSize);
            _work.Reserve(24L + 2L * pattern.MatchBufferLength(text.Length));
            bool found = pattern.IsMatch(text);
            _work.CheckCancellation();
            return found;
        }

        private bool? Compare(Op op, Item first, Item second)
        {
            var left = first.Kind;
            var right = second.Kind;
            if (left != right && (left == JsonValueKind.Null || right == JsonValueKind.Null))
            { return op == Op.NotEqual; }
            int? order = left switch
            {
                JsonValueKind.Null when right == left => 0,
                JsonValueKind.True or JsonValueKind.False when right is JsonValueKind.True or JsonValueKind.False
                    => (left == JsonValueKind.True).CompareTo(right == JsonValueKind.True),
                JsonValueKind.Number when right == left => SqlJsonPathNumber.Compare(first.Json, second.Json, _work),
                JsonValueKind.String when right == left => SqlJsonSerialization.CompareCodePoints(Text(first), Text(second)),
                // Undefined is the internal discriminator for SQL datetime items.
                JsonValueKind.Undefined when right == left => CompareTemporal(first.Temporal!, second.Temporal!),
                _ => null,
            };
            if (order is not int comparison) { return null; }
            return op switch
            {
                Op.Equal => comparison == 0,
                Op.NotEqual => comparison != 0,
                Op.Less => comparison < 0,
                Op.LessEqual => comparison <= 0,
                Op.Greater => comparison > 0,
                _ => comparison >= 0,
            };
        }

        private static int? CompareTemporal(object first, object second)
        {
            if (first is SqlJsonPathDateTime || second is SqlJsonPathDateTime)
            {
                return SqlJsonPathDateTime.FromItem(first).Compare(SqlJsonPathDateTime.FromItem(second));
            }
            if (first is TimeOnly || second is TimeOnly)
            {
                return first is TimeOnly left && second is TimeOnly right ? left.CompareTo(right) : null;
            }
            // SQL's built-in cross-type temporal casts interpret a timestamp
            // without an offset in UTC. Offset timestamps compare as instants.
            return TemporalTicks(first).CompareTo(TemporalTicks(second));

            static long TemporalTicks(object value) => value switch
            {
                DateOnly date => date.DayNumber * TimeSpan.TicksPerDay,
                DateTime local => local.Ticks,
                _ => ((DateTimeOffset)value).UtcTicks,
            };
        }
    }

    private static bool IsPredicateError(DatabaseException failure) => failure.Diagnostics[0].Code is
        "CS02082" or "CS02084" or "CS02094" or "CS05093" or SqlEvaluationException.DivisionByZeroCode or SqlEvaluationException.NumericValueOutOfRangeCode;

    private static SqlExecutionException Structural() => new("CS02082", ErrorMessages.JsonPathStructural);
    private static SqlExecutionException Cardinality() => new("CS05093", ErrorMessages.JsonPathNumericOperand);
    internal static SqlExecutionException Budget() => new("CS05094", ErrorMessages.JsonPathBudget);

    private static JsonElement StringItem(string value)
        => JsonElement.Parse(StringLiteral(value));

    private static string StringLiteral(string value)
        => "\"" + JsonEncodedText.Encode(value, JavaScriptEncoder.UnsafeRelaxedJsonEscaping) + "\"";

    internal readonly record struct Item(JsonElement Json, object? Metadata = null)
    {
        internal object? Temporal => Metadata is ObjectOrigin ? null : Metadata;
        internal JsonValueKind Kind => Temporal is null ? Json.ValueKind : JsonValueKind.Undefined;
        internal Item Child(JsonElement value) => new(value, Metadata);
    }

    private readonly record struct Context(Item Current, int Last, bool IgnoreStructuralErrors = false);

    private struct Destination
    {
        private readonly List<JsonElement>? _result;
        private readonly List<Item>? _items;
        private readonly bool _stop;
        private readonly bool _exists;
        private readonly bool _unwrap;
        private readonly bool _renderTemporal;

        internal Destination(List<JsonElement> result, bool exists, bool stop, bool renderTemporal) : this()
        { _result = result; _exists = exists; _stop = stop; _renderTemporal = renderTemporal; }

        internal Destination(List<Item> items, bool unwrap) : this()
        { _items = items; _unwrap = unwrap; }

        internal Destination(bool stop) : this() { _exists = true; _stop = stop; }

        internal bool IsProbe => _exists && _stop;
        internal bool Found { get; private set; }
        internal object? FirstTemporal { get; private set; }

        internal bool Add(Item item, SqlJsonPathExecution work)
        {
            if (_items is not null)
            {
                if (_unwrap && item.Kind == JsonValueKind.Array)
                {
                    foreach (var child in item.Json.EnumerateArray())
                    {
                        work.Visit();
                        work.Reserve(64);
                        _items.Add(item.Child(child));
                    }
                }
                else { work.Reserve(64); _items.Add(item); }
            }
            else if (_result is not null && (!_exists || !Found))
            {
                work.Reserve(32);
                if (!Found) { FirstTemporal = item.Temporal; }
                if (_renderTemporal && !_exists && item.Temporal is SqlJsonPathDateTime datetime)
                {
                    work.Reserve(384);
                    _result.Add(StringItem(datetime.FormatJson()));
                }
                else { _result.Add(item.Json); }
            }
            Found = true;
            return _stop;
        }
    }

    internal enum Op
    {
        Root, Current, Last, Variable, Literal, Access, Plus, Minus, Add, Subtract, Multiply, Divide, Modulo,
        Equal, NotEqual, Less, LessEqual, Greater, GreaterEqual, And, Or, Not, Exists, IsUnknown, StartsWith, LikeRegex,
    }

    private enum StepKind { Member, AnyMember, AnyIndex, Subscript, Filter, Descend, Method }
    private sealed record Step(StepKind Kind, string? Name = null, Subscript[]? Indices = null, Node? Predicate = null,
        uint Lower = 0, uint Upper = 0, Method Method = default, long? Precision = null, long Scale = 0);
    private readonly record struct Subscript(Node From, Node? To);

    private sealed class Node
    {
        internal static readonly Node Root = new(Op.Root);
        internal static readonly Node Current = new(Op.Current);
        internal static readonly Node Last = new(Op.Last);
        internal static readonly Node True = new(Op.Literal, literal: JsonElement.Parse("true"));
        internal static readonly Node False = new(Op.Literal, literal: JsonElement.Parse("false"));
        internal static readonly Node Null = new(Op.Literal, literal: JsonElement.Parse("null"));

        internal Node(Op op, Node? left = null, Node? right = null, string? name = null, JsonElement literal = default,
            Step[]? steps = null, SqlRegexPattern? regex = null, int depth = 0)
        {
            if (depth > 256) { throw Budget(); }
            Op = op; Left = left; Right = right; Name = name; Literal = literal; Steps = steps; Regex = regex; Depth = depth;
        }

        internal bool IsPredicate => Op >= Op.Equal;
        internal bool IsLeaf => Op <= Op.Literal;
        internal Op Op { get; }
        internal Node? Left { get; }
        internal Node? Right { get; }
        internal int Depth { get; }
        internal string? Name { get; }
        internal JsonElement Literal { get; }
        internal Step[]? Steps { get; }
        internal SqlRegexPattern? Regex { get; }
    }

    private sealed class DebugView { public DebugView(SqlJsonPath value) { _ = value; } }
}
