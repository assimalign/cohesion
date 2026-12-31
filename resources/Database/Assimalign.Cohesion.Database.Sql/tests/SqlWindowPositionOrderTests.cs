using System;
using System.Linq;
using System.Threading;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlWindowPositionOrderTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Every pair of encoded keys has SQL comparison and peer order")]
    public void Sort_AllDirectionsAndNullPlacements_ShouldMatchComparison()
    {
        // Arrange
        var instant = DateTimeOffset.UnixEpoch;
        string prefix = new string('È', 90) + "\0𐐀";
        (DatabaseType Type, object?[] Values)[] columns =
        [
            (DatabaseType.Int8, [null, sbyte.MinValue, (sbyte)0, sbyte.MaxValue]),
            (DatabaseType.Int16, [null, short.MinValue, (short)0, short.MaxValue]),
            (DatabaseType.Int32, [null, int.MaxValue, -1, 0, int.MinValue]),
            (DatabaseType.Int64, [null, long.MaxValue, -1L, 0L, long.MinValue]),
            (DatabaseType.Boolean, [null, true, false]),
            (DatabaseType.Float32, [null, 0f, -0f, float.NaN, float.NegativeInfinity, -1f, float.PositiveInfinity]),
            (DatabaseType.Float64, [null, 0d, -0d, double.NaN, double.NegativeInfinity, -1d, double.Epsilon, double.PositiveInfinity]),
            (DatabaseType.Decimal, [null, decimal.MinValue, -0.01m, 0m, 1.230m, 1.23m, decimal.MaxValue]),
            (DatabaseType.Guid, [null, Guid.Empty, Guid.Parse("f0112233-4455-6677-8899-aabbccddeeff"),
                Guid.Parse("00112233-4455-6677-8899-aabbccddeeff")]),
            (DatabaseType.Date, [null, DateOnly.MaxValue, DateOnly.MinValue]),
            (DatabaseType.Time, [null, TimeOnly.MaxValue, TimeOnly.MinValue]),
            (DatabaseType.TimeSpan, [null, TimeSpan.MinValue, TimeSpan.Zero, TimeSpan.MaxValue]),
            (DatabaseType.DateTime, [null, DateTime.MaxValue, DateTime.MinValue]),
            (DatabaseType.DateTimeOffset, [null, instant, instant.ToOffset(TimeSpan.FromHours(4)), instant.AddTicks(1)]),
            (DatabaseType.String, [null, "", "A", "é", "E", prefix, prefix + "ß", prefix + "☀"]),
            (DatabaseType.Character, [null, new SqlCharacter(" "), new SqlCharacter(prefix), new SqlCharacter(prefix + "  "),
                new SqlCharacter(prefix + "e")]),
            (DatabaseType.Binary, [null, Array.Empty<byte>(), new byte[] { 1, 0, 255 }, new byte[] { 1, 0 }, new byte[40]]),
            (DatabaseType.Json, [null, "1", "[2]", "{}", "true"]),
            (DatabaseType.Array, [null, SqlArray.FromParameter(Array.Empty<double>()),
                SqlArray.FromParameter(new[] { -0d }), SqlArray.FromParameter(new[] { 0d }),
                SqlArray.FromParameter(new[] { 0d, double.NaN }), SqlArray.FromParameter(new[] { 0d, double.PositiveInfinity }),
                SqlArray.Create(new DatabaseTypeInfo(DatabaseType.Float64), new object?[] { 0d, null })]),
            (DatabaseType.Array, [null, SqlArray.FromParameter(new[] { prefix, "" }),
                SqlArray.FromParameter(new[] { prefix, "é" }), SqlArray.FromParameter(new[] { prefix, "e" })]),
            (DatabaseType.JsonBinary, [null, SqlJsonbValue.Normalize("1.00"), SqlJsonbValue.Normalize("1"), SqlJsonbValue.Normalize("[2]")]),
        ];
        var collations = new[] { Collation.Binary, Collation.CaseInsensitive, Collation.CaseAccentInsensitive };
        bool[] directions = [false, true];
        var cases = from column in columns
                    from comparison in collations
                    from desc in directions
                    from nullsFirst in directions
                    from left in column.Values
                    from right in column.Values
                    select (column.Type, comparison, desc, nullsFirst, left, right);
        foreach (var (type, collation, descending, first, a, b) in cases)
        {
            var key = new SqlBoundOrdering(new SqlBoundSlot(0), descending, first, new SqlBoundCollation(collation));
            int expected = SqlPlanExecutor.CompareWindowKey(a, b, key, collation);
            var order = new SqlPositionOrder([type], 2, _ => { }, _ => { }, CancellationToken.None);

            // Act
            order.Append(0, a, key).ShouldBeTrue();
            order.Finish(0);
            order.Append(0, b, key).ShouldBeTrue();
            order.Finish(1);
            order.Sort();

            // Assert
            order.Row(0).ShouldBe(expected > 0 ? 1 : 0, type.ToString());
            order.Same(1, order.Prefix(1)).ShouldBe(expected == 0, type.ToString());
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Key growth holds both buffers and rejects malformed or mistyped input")]
    public void Append_GrowingKeys_ShouldChargeBeforeReplacement()
    {
        // Arrange
        long live = 0, peak = 0;
        var key = new SqlBoundOrdering(new SqlBoundSlot(0), false, true, new SqlBoundCollation(Collation.Binary));
        var order = new SqlPositionOrder([DatabaseType.String], 2,
            bytes => { live += bytes; peak = Math.Max(peak, live); }, bytes => live -= bytes, CancellationToken.None);

        // Act
        order.Append(0, new string('x', 128), key).ShouldBeTrue();
        order.Finish(0);
        order.Append(0, new string('x', 128), key).ShouldBeTrue();
        order.Finish(1);
        long final = live;
        order.Release();

        // Assert
        live.ShouldBe(0);
        peak.ShouldBeGreaterThanOrEqualTo(final + 128 + 24);
        foreach (object value in new object[] { "\uD800", 1, new SqlCharacter("x") })
        {
            var invalid = new SqlPositionOrder([DatabaseType.String], 1, _ => { }, _ => { }, CancellationToken.None);
            invalid.Append(0, value, key).ShouldBeFalse();
        }
    }
}
