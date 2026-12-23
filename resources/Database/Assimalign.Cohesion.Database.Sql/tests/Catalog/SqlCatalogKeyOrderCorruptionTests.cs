
using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Catalog.Tests;

public sealed class SqlCatalogKeyOrderCorruptionTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Catalog] - Directed index codec: invalid orders, missing fields and unknown versions are refused")]
    [InlineData(4, 0, "CS06059", false)]
    [InlineData(4, 4, "CS06059", true)]
    [InlineData(4, -1, "CS06059", true)]
    [InlineData(4, -2, "CS06059", true)]
    [InlineData(3, 0, "CS06060", true)]
    public void Open_InvalidKeyOrderRecord_ShouldRefuseWithCatalogCode(int extension, int order, string code, bool includeCount)
    {
        // Arrange: a complete index header; -2 deliberately omits the mandatory order byte.
        using var storage = SqlTestCatalog.CreateStorage("key-order-codec");
        var writer = new DatabaseKeyWriter().AppendInt32(5).AppendInt64(1).AppendString("ix", Collation.Binary)
            .AppendBoolean(false).AppendInt32(1).AppendString("a", Collation.Binary)
            .AppendInt8((sbyte)DatabaseObjectOwner.Adhoc).AppendNull().AppendInt32(extension).AppendBoolean(false)
            .AppendNull().AppendInt32(0).AppendInt32(0);
        if (order != -2)
        {
            writer.AppendInt8((sbyte)order);
            if (includeCount) { writer.AppendInt32(0); }
        }
        using (var bracket = storage.BeginTransaction())
        {
            SqlTestCatalog.Insert(storage, bracket, writer.ToArray());
            bracket.Commit();
        }

        // Act
        var failure = Should.Throw<SqlCatalogException>(() => SqlTestCatalog.Open(storage));

        // Assert
        failure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == code);
    }
}
