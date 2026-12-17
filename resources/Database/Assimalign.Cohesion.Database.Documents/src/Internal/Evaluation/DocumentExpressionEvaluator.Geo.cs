using System.Buffers;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.Json;

using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed partial class DocumentExpressionEvaluator
{
    private object? DynamicGeo(OqlCallExpression call, object? stored, object? query, object? metres)
    {
        using var scratch = Memory.Reserve();
        var shape = DocumentGeoShape.Create(call.Name, query, metres, _cancellationToken, scratch.Charge);
        return shape.Evaluate(call.Name, stored, _cancellationToken, Memory);
    }

    private bool TryFixedGeoShape(OqlCallExpression call, out DocumentGeoShape shape)
    {
        if (Memory.SpatialShapes?.TryGetValue(call, out var cached) == true) { shape = (DocumentGeoShape)cached; return true; }
        if (!DocumentGeoShape.FixedArguments(call)) { shape = null!; return false; }
        shape = GeoShape(call);
        return true;
    }

    internal DocumentGeoShape GeoShape(OqlCallExpression call)
    {
        var memory = Memory;
        if (memory.SpatialShapes?.TryGetValue(call, out var cached) == true) { return (DocumentGeoShape)cached; }
        using var retained = memory.Reserve();
        using var scratch = memory.Reserve();
        try
        {
            var operand = call.Arguments[1];
            object? metres = call.Arguments.Count == 3 ? Threshold(call.Arguments[2]) : null;
            DocumentGeoShape shape;
            if (operand is OqlParameterExpression parameter)
            {
                shape = DocumentGeoShape.Create(call.Name, ParameterValue(parameter.Name), metres,
                    _cancellationToken, scratch.Charge, retained.Charge);
            }
            else
            {
                scratch.Charge(8192);
                var buffer = new ArrayBufferWriter<byte>();
                using (var writer = new Utf8JsonWriter(buffer)) { WriteLiteral(writer, operand, scratch); }
                shape = DocumentGeoShape.FromJson(call.Name, buffer.WrittenSpan, metres,
                    _cancellationToken, scratch.Charge, retained.Charge);
            }
            (memory.SpatialShapes ??= new(ReferenceEqualityComparer.Instance)).Add(call, shape);
            retained.Detach();
            return shape;
        }
        catch (DocumentPlanningException error) when (error.Diagnostics[0].Code is "CD02007" or "CD02008" or "CD02034")
        { throw DocumentGeoShape.Invalid().At(call.Location); }
    }

    private object? Threshold(OqlExpression expression)
    {
        // Do not round a binary64 threshold to decimal and back before an inclusive comparison.
        if (expression is OqlUnaryExpression { Operator: "-" or "+" } unary)
        {
            double value = DocumentGeoShape.Number(Threshold(unary.Operand));
            return unary.Operator == "-" ? -value : value;
        }
        if (expression is OqlParameterExpression parameter)
        {
            var raw = ParameterValue(parameter.Name);
            if (raw is double or float or JsonElement) { return raw; }
        }
        if (expression is OqlLiteralExpression { Value: JsonElement number }) { return number; }
        return Evaluate(expression, default);
    }

    // Serialize OQL literal tokens without interpreting any geometry members.
    // Ordinary object construction collapses duplicate names and converts every
    // number to decimal, obscuring inputs the shared reader needs to see.
    private void WriteLiteral(Utf8JsonWriter writer, OqlExpression expression, DocumentAggregateMemory.Reservation grant)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        grant.Charge(128);
        switch (expression)
        {
            case OqlObjectExpression obj:
                writer.WriteStartObject();
                foreach (var member in obj.Members)
                {
                    if (member.Value is OqlMissingExpression) { continue; }
                    grant.Charge(32L * member.Key.Length);
                    writer.WritePropertyName(member.Key);
                    WriteLiteral(writer, member.Value, grant);
                }
                writer.WriteEndObject();
                break;
            case OqlArrayExpression array:
                writer.WriteStartArray();
                foreach (var item in array.Elements) { WriteLiteral(writer, item, grant); }
                writer.WriteEndArray();
                break;
            case OqlUnaryExpression { Operand: OqlLiteralExpression { Value: JsonElement number } } unary
                when number.ValueKind == JsonValueKind.Number:
                grant.Charge(16L * JsonMarshal.GetRawUtf8Value(number).Length);
                if (unary.Operator == "-") { writer.WriteRawValue("-" + number.GetRawText()); }
                else { number.WriteTo(writer); }
                break;
            default:
                object? value = expression switch
                {
                    OqlMissingExpression => null,
                    OqlLiteralExpression literal => literal.Value,
                    OqlParameterExpression parameter when ParameterValue(parameter.Name) is JsonElement json => json,
                    _ => Evaluate(expression, default)
                };
                if (value is string text) { grant.Charge(32L * text.Length); }
                if (value is JsonElement element && element.ValueKind != JsonValueKind.Undefined)
                { grant.Charge(16L * JsonMarshal.GetRawUtf8Value(element).Length); }
                DocumentJsonValue.Write(writer, value);
                break;
        }
    }
}
