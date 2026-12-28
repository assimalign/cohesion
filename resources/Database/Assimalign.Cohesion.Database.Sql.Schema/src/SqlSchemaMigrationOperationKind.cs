namespace Assimalign.Cohesion.Database.Sql.Schema;

/// <summary>Identifies the semantic change performed by a migration step.</summary>
public enum SqlSchemaMigrationOperationKind : byte
{
    /// <summary>Adds a table.</summary>
    AddTable = 0,
    /// <summary>Alters table key or constraint metadata.</summary>
    AlterTable,
    /// <summary>Drops a table.</summary>
    DropTable,
    /// <summary>Adds a column.</summary>
    AddColumn,
    /// <summary>Alters a column.</summary>
    AlterColumn,
    /// <summary>Drops a column.</summary>
    DropColumn,
    /// <summary>Adds an index.</summary>
    AddIndex,
    /// <summary>Drops an index.</summary>
    DropIndex,
    /// <summary>Adds a foreign-key or check constraint.</summary>
    AddConstraint,
    /// <summary>Drops a foreign-key or check constraint.</summary>
    DropConstraint,
    /// <summary>Creates a domain before dependent tables in a migration script.</summary>
    AddDomain,
    /// <summary>Drops a domain after its last dependent object has been removed.</summary>
    DropDomain,
    /// <summary>
    /// Creates a named SQL schema.
    /// </summary>
    AddSchema,
    /// <summary>
    /// Drops an empty SQL schema.
    /// </summary>
    DropSchema,
}
