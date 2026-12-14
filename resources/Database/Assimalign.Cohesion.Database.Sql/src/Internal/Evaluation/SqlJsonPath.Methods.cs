using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlJsonPath
{
    internal enum Method
    {
        Type, Size, Double, Ceiling, Floor, Abs, KeyValue, Bigint, Boolean, Decimal, Integer, Number, String,
        DateTime, Date, Time, TimeTz, Timestamp, TimestampTz,
    }

    private readonly partial struct Evaluation
    {
        private bool ApplyMethod(Item item, Step[] steps, int next, Step step, Context context, ref Destination destination)
        {
            if (step.Method == Method.KeyValue) { return KeyValue(item, steps, next, context, ref destination); }

            Item result;
            switch (step.Method)
            {
                case Method.Type:
                    result = StringResult(TypeName(item));
                    break;
                case Method.Size:
                    if (_strict && item.Kind != JsonValueKind.Array)
                    {
                        if (context.IgnoreStructuralErrors) { return false; }
                        throw Structural();
                    }
                    int size = item.Kind == JsonValueKind.Array ? item.Json.GetArrayLength() : 1;
                    _work.Reserve(128);
                    result = new Item(JsonElement.Parse(size.ToString(CultureInfo.InvariantCulture)));
                    break;
                case Method.String:
                    result = item.Kind switch
                    {
                        JsonValueKind.String => item,
                        JsonValueKind.True => StringResult("true"),
                        JsonValueKind.False => StringResult("false"),
                        JsonValueKind.Number => StringResult(SqlJsonPathNumber.Format(item.Json, _work)),
                        JsonValueKind.Undefined => StringResult(item.Temporal is SqlJsonPathDateTime datetime ? datetime.FormatJson() : Text(item)),
                        _ => throw MethodOperand(),
                    };
                    break;
                case >= Method.DateTime:
                    if (item.Kind != JsonValueKind.String) { throw SqlJsonPathDateTime.Invalid(); }
                    var time = SqlJsonPathDateTime.Parse(Text(item)).Convert(step.Method, step.Precision);
                    _work.Reserve(64);
                    result = new Item(default, time);
                    break;
                case Method.Boolean:
                    bool flag = item.Kind switch
                    {
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        JsonValueKind.Number => SqlJsonPathNumber.ToBoolean(item.Json, _work),
                        JsonValueKind.String when SqlJsonPathNumber.TryParseBoolean(Text(item), out bool value) => value,
                        _ => throw MethodOperand(),
                    };
                    result = new Item((flag ? Node.True : Node.False).Literal);
                    break;
                default:
                    string? text = item.Kind == JsonValueKind.String &&
                        step.Method is Method.Double or Method.Bigint or Method.Decimal or Method.Integer or Method.Number
                        ? Text(item) : null;
                    result = new Item(SqlJsonPathNumber.Apply(step.Method, item.Json, item.Kind, text, step.Precision, step.Scale, _work));
                    break;
            }
            return Walk(result, steps, next, context, true, ref destination);
        }

        private Item StringResult(string value)
        {
            _work.Reserve(128L + 16L * value.Length);
            return new Item(StringItem(value));
        }

        private static string TypeName(Item item) => item.Kind switch
        {
            JsonValueKind.Array => "array",
            JsonValueKind.Object => "object",
            JsonValueKind.Null => "null",
            JsonValueKind.Number => "number",
            JsonValueKind.String => "string",
            JsonValueKind.True or JsonValueKind.False => "boolean",
            _ => SqlJsonPathDateTime.FromItem(item.Temporal!).TypeName,
        };

        private bool KeyValue(Item item, Step[] steps, int next, Context context, ref Destination destination)
        {
            if (item.Kind != JsonValueKind.Object)
            { throw new SqlExecutionException("CS02082", ErrorMessages.JsonPathKeyValueObject); }

            var origin = (ObjectOrigin)item.Metadata!;
            string id = origin.Id(item.Json).ToString(CultureInfo.InvariantCulture);
            long mark = _work.Reserved;
            var members = SqlJsonSerialization.Members(item.Json, _work);
            long memberBytes = _work.Reserved - mark;
            try
            {
                foreach (var property in members)
                {
                    if (destination.IsProbe && next == steps.Length) { return destination.Add(item, _work); }
                    int length = JsonMarshal.GetRawUtf8Value(property.Value).Length;
                    string name = property.Name;
                    _work.Visit(1 + (length + (long)name.Length + 63) / 64);
                    _work.Reserve(256L + 12L * length + 16L * name.Length);
                    var entry = JsonElement.Parse("{\"id\":" + id + ",\"key\":" + StringLiteral(name) +
                        ",\"value\":" + property.Value.GetRawText() + "}", new JsonDocumentOptions { MaxDepth = 128 + 256 });
                    if (Walk(_origins!.NewBase(entry, _work), steps, next, context, true, ref destination)) { return true; }
                }
                return false;
            }
            finally { _work.Release(memberBytes); }
        }
    }

    internal static SqlExecutionException MethodOperand() => new("CS05093", ErrorMessages.JsonPathMethodOperand);

    internal sealed class ObjectOrigins
    {
        private long _next;

        internal Item NewBase(JsonElement root, SqlJsonPathExecution work)
        {
            if (root.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)) { return new Item(root); }
            work.Reserve(48);
            return new Item(root, new ObjectOrigin(root, _next++));
        }
    }

    private sealed record ObjectOrigin(JsonElement Root, long Ordinal)
    {
        internal long Id(JsonElement item)
        {
            // Descendants share their base's UTF-8 buffer. Each generated object
            // or mapped variable starts a separate base, even for equal JSON.
            JsonMarshal.GetRawUtf8Value(Root).Overlaps(JsonMarshal.GetRawUtf8Value(item), out int offset);
            return (Ordinal << 32) + offset;
        }
    }
}
