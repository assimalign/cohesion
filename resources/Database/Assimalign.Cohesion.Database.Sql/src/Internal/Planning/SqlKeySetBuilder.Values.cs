using System;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Unicode;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal static partial class SqlKeySetBuilder
{
    internal static bool IsComparison(SqlBinaryOperator op) => op is SqlBinaryOperator.Equal or SqlBinaryOperator.NotEqual
        or SqlBinaryOperator.LessThan or SqlBinaryOperator.LessOrEqual or SqlBinaryOperator.GreaterThan or SqlBinaryOperator.GreaterOrEqual;

    private static SqlBinaryOperator Flip(SqlBinaryOperator op) => op switch
    {
        SqlBinaryOperator.LessThan => SqlBinaryOperator.GreaterThan,
        SqlBinaryOperator.LessOrEqual => SqlBinaryOperator.GreaterOrEqual,
        SqlBinaryOperator.GreaterThan => SqlBinaryOperator.LessThan,
        SqlBinaryOperator.GreaterOrEqual => SqlBinaryOperator.LessOrEqual,
        _ => op,
    };

    // Equality propagation across a join needs the exact storage value, even for a column
    // that has no index on its own table.
    internal static bool Exact(SqlCatalogColumn column, object value, Collation collation, out object? stored)
    {
        stored = null;
        if (SqlPlanner.IsText(column.Type) && column.Collation is { } indexed && collation != indexed) { return false; }
        return Convert(column, value, collation, out stored, out int side) && side == 0;
    }

    // The value at the cut is the original comparand for variable-length types. In particular,
    // VARCHAR(n) and binary width restrictions apply to rows, never to the high end of a seek.
    private static bool Convert(SqlCatalogColumn column, object value, Collation collation,
        out object? stored, out int side)
    {
        stored = null;
        side = 0;
        try
        {
            var type = column.Type.Type;
            if (value is string text && !Utf16.IsValid(text) ||
                value is SqlCharacter character && !Utf16.IsValid(character.Value)) { return false; }
            if (type is DatabaseType.String or DatabaseType.Character or DatabaseType.Json && column.Enum is null)
            {
                if (value is SqlCharacter fixedText) { value = fixedText.Text; }
                if (value is not string input) { return false; }
                // A typed text operand retains its spaces when compared with a CHAR column.
                if (type == DatabaseType.Character && input.EndsWith(' ')) { return false; }
                stored = input;
                return true;
            }
            if (value is byte[] && type == DatabaseType.Binary) { stored = value; return true; }
            if (value is DateOnly date && type is DatabaseType.DateTime or DatabaseType.DateTimeOffset)
            { value = date.ToDateTime(TimeOnly.MinValue); }
            if (value is float or double && type == DatabaseType.Decimal)
            {
                // Convert.ToDecimal rounds to 15 significant digits. The exact binary rational
                // can lie several representable decimal values away from that approximation.
                if (!DecimalCut(System.Convert.ToDouble(value, CultureInfo.InvariantCulture), column.Type, out stored, out side))
                { return false; }
                return true;
            }
            stored = SqlPlanExecutor.CoerceComparand(value, column);
            if (stored is null) { return false; }
            if (value is string && stored is SqlArray or SqlEnumValue) { value = stored; }
            side = SqlValueComparer.Compare(stored, value, collation);
            if (side == 0) { return true; }
            // Conversion must land at an immediate neighbour. Decimal to IEEE can double-round.
            if (stored is double d)
            {
                double adjacent = side > 0 ? double.BitDecrement(d) : double.BitIncrement(d);
                int next = SqlValueComparer.Compare(adjacent, value);
                if (next == 0 || Math.Sign(next) == Math.Sign(side)) { stored = adjacent; side = next; }
            }
            else if (stored is float f)
            {
                float adjacent = side > 0 ? float.BitDecrement(f) : float.BitIncrement(f);
                int next = SqlValueComparer.Compare(adjacent, value);
                if (next == 0 || Math.Sign(next) == Math.Sign(side)) { stored = adjacent; side = next; }
            }
            return type is DatabaseType.Int8 or DatabaseType.Int16 or DatabaseType.Int32 or DatabaseType.Int64
                or DatabaseType.Decimal or DatabaseType.Float32 or DatabaseType.Float64 or DatabaseType.Date;
        }
        catch (DatabaseException)
        {
            // Only a numeric overflow proves that a value is outside the column's domain.
            if (value is not (sbyte or short or int or long or decimal or float or double) ||
                column.Type.Type is not (DatabaseType.Int8 or DatabaseType.Int16 or DatabaseType.Int32
                    or DatabaseType.Int64 or DatabaseType.Decimal)) { return false; }
            stored = null;
            side = SqlValueComparer.Compare(0, value);
            return side != 0;
        }
    }

    private static bool DecimalCut(double value, DatabaseTypeInfo type, out object? stored, out int side)
    {
        stored = null;
        side = SqlValueComparer.Compare(0, value);
        if (!double.IsFinite(value)) { return true; }
        var (numerator, denominator) = SqlValueComparer.BinaryFraction(value);
        int scale = Math.Min(28, (int?)type.Scale ?? (type.Precision is null ? 28 : 0));
        BigInteger coefficient = BigInteger.Abs(numerator) * BigInteger.Pow(10, scale) / denominator;
        while (scale > 0 && coefficient > (BigInteger)decimal.MaxValue) { scale--; coefficient /= 10; }
        if (coefficient > (BigInteger)decimal.MaxValue) { return true; }
        while (scale > 0 && coefficient % 10 == 0) { scale--; coefficient /= 10; }
        var number = new decimal((int)(uint)(coefficient & uint.MaxValue),
            (int)(uint)((coefficient >> 32) & uint.MaxValue), (int)(uint)(coefficient >> 64), value < 0, (byte)scale);
        stored = SqlCastConverter.ApplyModifiers(number, type);
        side = SqlValueComparer.Compare(stored, value);
        return true;
    }

    private readonly partial record struct Context
    {
        internal bool ConvertValue(SqlCatalogColumn column, object value, out object? stored, out int side)
            => Convert(column, value, column.Collation ?? DefaultCollation, out stored, out side);

        internal bool Comparison(SqlBoundBinary binary, int p, out SqlCatalogColumn column,
            out SqlBoundExpression operand, out SqlBinaryOperator op)
        {
            bool left = Here(binary.Left, p);
            operand = left ? binary.Right : binary.Left;
            op = left ? binary.Operator : Flip(binary.Operator);
            column = null!;
            if (!left && !Here(binary.Right, p) || !Compatible(binary.Collation, p)) { return false; }
            column = Table.Columns[Ordinal(p)];
            return true;
        }

        private bool Compatible(SqlBoundCollation collation, int p)
        {
            var column = Table.Columns[Ordinal(p)];
            return !SqlPlanner.IsText(column.Type) || collation.IsFixed &&
                collation.Resolve(null) == (column.Collation ?? DefaultCollation);
        }

        internal bool Value(SqlBoundExpression expression, out object? value)
        {
            switch (expression)
            {
                case SqlBoundConstant constant: value = constant.Value; return true;
                case SqlBoundParameter parameter: value = parameter.Value; return true;
                case SqlBoundSubquery scalar when Frame is not null && Frame.TryGet(scalar.Slot, out var values):
                    value = values[0];
                    return true;
            }
            value = null;
            if (!Independent(expression)) { return false; }
            try { value = Evaluator.Evaluate(expression, []); return true; }
            catch (DatabaseException) { return false; }
        }

        private static bool ArrayInput(SqlBoundExpression expression)
            => expression is SqlBoundArray or SqlBoundArrayCall or SqlBoundCast { Target.Storage.Type: DatabaseType.Array }
                or SqlBoundConstant { Value: SqlArray } or SqlBoundParameter { Value: SqlArray };

        // A value that planning can compute reads no column and needs no memory of the statement.
        // Deferred actions admit only written values and standard casts. Never run user code in
        // a skipped action.
        private bool Independent(SqlBoundExpression expression)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            switch (expression)
            {
                case SqlBoundConstant or SqlBoundParameter: return true;
                case SqlBoundSubquery scalar: return Frame is not null && Frame.TryGet(scalar.Slot, out _);
                case SqlBoundUnary unary: return Independent(unary.Operand);
                case SqlBoundBinary binary:
                    return !SqlJsonbOperators.IsContainmentOrExistence(binary.Operator) &&
                        binary.Operator != SqlBinaryOperator.DoubleAmpersand &&
                        (binary.Operator != SqlBinaryOperator.DoublePipe || !ArrayInput(binary.Left) && !ArrayInput(binary.Right)) &&
                        Independent(binary.Left) && Independent(binary.Right);
                case SqlBoundCast cast:
                    if (cast.TargetText.Equals("REGCLASS", StringComparison.OrdinalIgnoreCase) ||
                        Deferred && (cast.Target.IsDomain || Array.Exists(cast.Casts, static c => c is not null && !SqlStandardCasts.Contains(c))))
                    { return false; }
                    return Independent(cast.Operand);
                case SqlBoundCall call when call.Function.Volatility == SqlFunctionVolatility.Volatile ||
                    call.Function is SqlArrayFunction or SqlExpressionFunction { MayUseArrayOrJsonbOperators: true }:
                    return false;
                case SqlBoundCase choice when !Deferred:
                    if (choice.Input is not null && !Independent(choice.Input)) { return false; }
                    foreach (var when in choice.Whens)
                    { if (!Independent(when.Condition) || !Independent(when.Result)) { return false; } }
                    return choice.ElseResult is null || Independent(choice.ElseResult);
                case SqlBoundCoalesce coalesce when !Deferred:
                    foreach (var child in coalesce.Arguments) { if (!Independent(child)) { return false; } }
                    return true;
                case SqlBoundLogical logical when !Deferred:
                    foreach (var child in logical.Operands) { if (!Independent(child)) { return false; } }
                    return true;
                case SqlBoundCall or SqlBoundArray or SqlBoundIsNull or SqlBoundBooleanTest or SqlBoundBetween
                    or SqlBoundDistinct or SqlBoundIn or SqlBoundLike or SqlBoundSpecialForm or SqlBoundBitwise
                    or SqlBoundJsonAccess or SqlBoundIsJson or SqlBoundRegex when !Deferred:
                    foreach (var child in SqlPlanExecutor.BoundChildren(expression))
                    { if (!Independent(child)) { return false; } }
                    return true;
                default: return false;
            }
        }
    }
}
