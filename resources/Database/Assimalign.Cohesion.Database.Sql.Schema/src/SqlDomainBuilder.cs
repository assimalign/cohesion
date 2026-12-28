using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Schema.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Schema;

/// <summary>
/// Declares the storage of a named SQL domain.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlDomainBuilder")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
public sealed class SqlDomainBuilder
{
    private readonly string _name;
    private int _count;
    private int? _precision;
    private int? _scale;

    internal SqlDomainBuilder(string name) => _name = name;

    /// <summary>
    /// Stores domain values as fixed precision decimals.
    /// </summary>
    /// <param name="precision">Total number of digits.</param>
    /// <param name="scale">Number of fractional digits.</param>
    public void DecimalType(int precision, int scale)
    {
        _count++;
        _precision = precision;
        _scale = scale;
    }

    internal CompiledSchemaType Snapshot(List<SqlSchemaValidationError> errors)
    {
        SqlSchemaCompiler.RequireOne(_count, $"types.{_name}", ErrorMessages.SqlSchemaCompilerCompileTypesFailure3, errors);
        return new CompiledSchemaType(_name, DatabaseType.Decimal, _precision, _scale);
    }

    private sealed class DebugView
    {
        public DebugView(SqlDomainBuilder value) => _ = value;
    }
}
