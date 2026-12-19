using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed partial class DocumentExpressionEvaluator
{
    private object? Call(OqlCallExpression call, DocumentEvaluationContext document, IReadOnlyList<DocumentEvaluationContext>? group)
    {
        // These SQL++ grammar forms retain lazy argument evaluation, like SQL CASE.
        if (call.Name is "COALESCE" or "IFMISSING" or "IFNULL" or "IFMISSINGORNULL")
        {
            foreach (var argument in call.Arguments)
            {
                var value = Evaluate(argument, document, group);
                bool skip = SkipConditional(call.Name, value);
                if (!skip) { return value; }
            }
            return null;
        }
        var function = ResolveFunction(call);
        if (function is DocumentAggregateFunction aggregate)
        {
            return Aggregate(call, aggregate, group ?? throw new DocumentPlanningException("CD05001", ErrorMessages.AggregateContextMissing));
        }
        if (DocumentGeoShape.IsFunction(call.Name))
        {
            var stored = Evaluate(call.Arguments[0], document, group);
            if (TryFixedGeoShape(call, out var geo))
            { return geo.Evaluate(call.Name, stored, _cancellationToken, Memory); }
            return DynamicGeo(call, stored, Evaluate(call.Arguments[1], document, group),
                call.Arguments.Count == 3 ? Evaluate(call.Arguments[2], document, group) : null);
        }
        if (TryFixedPlanarShape(call, out var shape))
        { return shape.Evaluate(Evaluate(call.Arguments[0], document, group), _cancellationToken, Memory); }
        if (DocumentVectors.IsDistance(call.Name))
        {
            return InvokeScalar((DocumentScalarFunction)function, [
                VectorOperand(call.Arguments[0], document, group), VectorOperand(call.Arguments[1], document, group),
                Evaluate(call.Arguments[2], document, group)]);
        }
        var values = call.Arguments.Select(argument => Evaluate(argument, document, group)).ToArray();
        return DocumentPlanarShape.IsFunction(call.Name) ? DynamicPlanar(call, values)
            : InvokeScalar((DocumentScalarFunction)function, values);
    }

    private bool TryFixedPlanarShape(OqlCallExpression call, out DocumentPlanarShape shape)
    {
        shape = default;
        if (!DocumentPlanarShape.IsFunction(call.Name)) { return false; }
        if (Memory.SpatialShapes?.TryGetValue(call, out var cached) == true) { shape = (DocumentPlanarShape)cached; return true; }
        if (!DocumentPlanarShape.FixedArguments(call)) { return false; }
        shape = PlanarShape(call);
        return true;
    }

    private object? DynamicPlanar(OqlCallExpression call, object?[] values)
    {
        using var scratch = Memory.Reserve();
        int count = values[1] is JsonElement { ValueKind: JsonValueKind.Array } json ? json.GetArrayLength() : 1;
        scratch.Charge(DocumentPlanarShape.Workspace(count));
        var shape = DocumentPlanarShape.Create(call.Name, values[1], values.Length == 3 ? values[2] : null, _cancellationToken);
        return shape.Evaluate(values[0], _cancellationToken, Memory);
    }

    internal DocumentPlanarShape PlanarShape(OqlCallExpression call)
    {
        var memory = Memory;
        if (memory.SpatialShapes?.TryGetValue(call, out var cached) == true) { return (DocumentPlanarShape)cached; }
        DocumentPlanarShape shape;
        using var retained = memory.Reserve();
        using var scratch = memory.Reserve();
        // Admit construction, the ring and exact arithmetic workspace before
        // materializing literal arrays or walking parameter vertices.
        try
        {
            int count = call.Arguments[1] switch
            {
                OqlArrayExpression array => array.Elements.Count,
                OqlParameterExpression parameter when ParameterValue(parameter.Name) is JsonElement { ValueKind: JsonValueKind.Array } json
                    => json.GetArrayLength(),
                _ => throw DocumentPlanarShape.Invalid()
            };
            if (call.Name == "PLANAR_WITHIN_POLYGON" ? count is < 3 or > 65_536 : count != 2)
            { throw DocumentPlanarShape.Invalid(); }
            if (call.Arguments.Count == 3 && call.Arguments[2] is OqlArrayExpression literal &&
                (literal.Elements.Count != 2 || call.Name != "PLANAR_WITHIN_BOX"))
            { throw DocumentPlanarShape.Invalid(); }
            retained.Charge(1024L + 96L * count);
            scratch.Charge(DocumentPlanarShape.Workspace(count));
            object? first = Argument(call.Arguments[1]);
            object? second = call.Arguments.Count == 3 ? Argument(call.Arguments[2]) : null;
            shape = DocumentPlanarShape.Create(call.Name, first, second, _cancellationToken);
        }
        catch (DocumentPlanningException error) when (error.Diagnostics[0].Code is "CD02007" or "CD02008" or "CD02033")
        { throw DocumentPlanarShape.Invalid().At(call.Location); }
        (memory.SpatialShapes ??= new(ReferenceEqualityComparer.Instance)).Add(call, shape);
        retained.Detach();
        return shape;

        // Read JSON coordinates directly. Generic normalization would build
        // a stack of every nested value even for a malformed two-item pair.
        object? Argument(OqlExpression argument) => argument switch
        {
            OqlParameterExpression parameter when ParameterValue(parameter.Name) is JsonElement
                { ValueKind: JsonValueKind.Array or JsonValueKind.Object } json => json,
            OqlObjectExpression => throw DocumentPlanarShape.Invalid(),
            _ => Evaluate(argument, default)
        };
    }

    internal object? VectorOperand(OqlExpression operand, DocumentEvaluationContext document,
        IReadOnlyList<DocumentEvaluationContext>? group)
        => TryVectorInput(operand, out var value) ? value : Evaluate(operand, document, group);

    // Validate array parameters in the float reader. Normalizing the entire
    // JSON value first would turn an invalid coordinate into a statement error.
    private bool TryVectorInput(OqlExpression operand, out object? value)
    {
        value = null;
        if (operand is OqlParameterExpression parameter &&
            ParameterValue(parameter.Name) is JsonElement { ValueKind: JsonValueKind.Array } array)
        {
            value = array;
            return true;
        }
        if (operand is OqlArrayExpression literal)
        {
            foreach (var item in literal.Elements)
            {
                var number = item is OqlUnaryExpression { Operator: "+" or "-" } sign ? sign.Operand : item;
                if (number is OqlLiteralExpression { Value: JsonElement { ValueKind: JsonValueKind.Number } json } &&
                    !json.TryGetDecimal(out _)) { return true; }
            }
        }
        return false;
    }

    private static bool SkipConditional(string name, object? value) => name switch
    {
        "IFMISSING" => value is DocumentMissing,
        "IFNULL" => value is null,
        _ => value is null or DocumentMissing,
    };

    private object? InvokeScalar(DocumentScalarFunction function, object?[] values)
    {
        var context = new DocumentFunctionContext(_databaseName, _cancellationToken, _transactionStart);
        var arguments = new DocumentArguments(values, in context);
        return function.Invoke(in arguments).Value;
    }

    private DocumentFunction ResolveFunction(OqlCallExpression call)
    {
        if (_resolvedFunctions is not null && _resolvedFunctions.TryGetValue(call, out var cached)) { return cached; }
        int count = call.Arguments.Count == 1 && call.Arguments[0] is OqlStarExpression ? 0 : call.Arguments.Count;
        var function = _functions.Find(call.Name, count) ?? throw new DocumentPlanningException("CD05001", ErrorMessages.FunctionArgumentsInvalid, call.Location);
        (_resolvedFunctions ??= new(ReferenceEqualityComparer.Instance)).Add(call, function);
        return function;
    }

    internal static JsonValueKind FunctionKind(object? value) => DocumentBuiltinCall.FunctionKind(value);
}
