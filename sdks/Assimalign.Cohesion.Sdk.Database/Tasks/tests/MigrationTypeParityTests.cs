using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Schema;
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
                bool actual = CanAssign(null, source.Storage, target.Storage);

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
                var refusal = Should.Throw<DatabaseException>(() => ResolveColumnType(null, column, out _));
                refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05057");
                continue;
            }

            var storage = ResolveColumnType(null, column, out string? domain);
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
            DiagnosticTypeName(null, type).ShouldBe(names.GetValueOrDefault(type, "unknown"));
        }
    }

    // Compare the engine catalog with the schema package's lowering rules, including
    // storage pairs excluded from compiled documents, without linking a second copy.
    private const string lowering = "Assimalign.Cohesion.Database.Sql.Schema.Internal.SqlMigrationLowering, Assimalign.Cohesion.Database.Sql.Schema";

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod)]
    private static extern bool CanAssign([UnsafeAccessorType(lowering)] object? owner, DatabaseTypeInfo source, DatabaseTypeInfo target);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod)]
    private static extern DatabaseTypeInfo ResolveColumnType([UnsafeAccessorType(lowering)] object? owner, CompiledSchemaColumn column, out string? domain);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod)]
    private static extern string DiagnosticTypeName([UnsafeAccessorType(lowering)] object? owner, DatabaseType type);
}
