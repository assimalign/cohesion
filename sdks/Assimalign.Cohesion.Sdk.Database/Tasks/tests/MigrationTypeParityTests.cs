using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Sql.Schema.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Sdk.Database.Tests;

public sealed class MigrationTypeParityTests
{
    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - Built-in assignments match the SQL cast catalog for every scalar and array pair")]
    public async Task CanAssign_AllStoragePairs_ShouldMatchStandardCatalog()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("casts", new());
        var types = engine.Types.Select(type => (Scalar: type, Storage: type.Storage))
            .Concat(engine.Types.Where(type => type.Storage.Type is not (DatabaseType.Geometry or DatabaseType.Geography))
                .Select(type => (Scalar: type, Storage: new DatabaseTypeInfo(DatabaseType.Array, elementType: type.Storage))))
            .ToArray();
        int refused = 0;
        foreach (var target in types)
        {
            foreach (var source in types)
            {
                // Array assignment compares elements, with a separate array-to-text conversion.
                var cast = engine.Types.FindCast(source.Scalar, target.Scalar);
                bool expected = (source.Storage.ElementType, target.Storage.ElementType) switch
                {
                    (not null, null) => target.Storage.Type is DatabaseType.String or DatabaseType.Character,
                    (null, not null) => false,
                    _ => cast is null ? source.Scalar == target.Scalar : cast.Context != SqlCastContext.Explicit,
                };

                // Act
                bool actual = SqlMigrationLowering.CanAssign(source.Storage, target.Storage);

                // Assert
                actual.ShouldBe(expected, $"{source.Storage} -> {target.Storage}");
                if (!expected) { refused++; }
            }
        }
        (types.Length * types.Length, refused).ShouldBe((1600, 1339));
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - Compiled columns preserve every supported built-in and refuse spatial storage")]
    public async Task ResolveColumnType_BuiltInNames_ShouldPreserveStorage()
    {
        await using var engine = SqlDatabaseEngine.Create("builtins", new());
        foreach (var type in engine.Types)
        {
            // Arrange
            var expected = type.Storage;
            var column = new CompiledSchemaColumn("Value", expected.Type, true, CustomType: type.Name);

            // Act / Assert
            if (expected.Type is DatabaseType.Geometry or DatabaseType.Geography)
            {
                var refusal = Should.Throw<DatabaseException>(() => SqlMigrationLowering.ResolveColumnType(column, out _));
                refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05057");
                continue;
            }

            var storage = SqlMigrationLowering.ResolveColumnType(column, out string? domain);
            domain.ShouldBeNull(type.Name);
            (storage.Type, storage.MaxLength, storage.Precision, storage.Scale).ShouldBe(
                (expected.Type, expected.MaxLength, expected.Precision, expected.Scale), type.Name);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - Migration diagnostics name supported storage and mark unsupported types unknown")]
    public async Task DiagnosticTypeName_StorageTypes_ShouldUseSqlNames()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("names", new());
        var names = engine.Types.Where(type => type.Storage.Type is not (DatabaseType.Geometry or DatabaseType.Geography))
            .ToDictionary(type => type.Storage.Type, type => type.Name);
        names.Add(DatabaseType.Array, "ARRAY");

        // Act / Assert
        foreach (DatabaseType type in Enum.GetValues<DatabaseType>().Append((DatabaseType)byte.MaxValue))
        {
            SqlMigrationLowering.DiagnosticTypeName(type).ShouldBe(names.GetValueOrDefault(type, "unknown"));
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - Lowering refuses raw array columns before assignment")]
    public void Generate_RawArrayColumn_ShouldKeepUnsupportedTypeDiagnostic()
    {
        // Arrange
        var array = new CompiledSchemaColumn("Value", DatabaseType.Array, true, CustomType: "BOOLEAN[]");
        var plan = MigrationAlterColumnCases.Plan(array, new("Value", DatabaseType.String, true));

        // Act
        var failure = Should.Throw<SqlSchemaMigrationException>(() => SqlMigrationLowering.RenderAlterColumns(
            plan.Operations.Single(), static (_, _, _) => { }, SqlMigrationDefaultLiteral.CanonicalDefault));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05057");
    }
}
