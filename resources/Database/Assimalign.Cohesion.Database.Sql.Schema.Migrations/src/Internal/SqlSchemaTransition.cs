using System;
using System.Globalization;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

/// <summary>Identifies an occurrence of a transition, including repeated A to B deployments.</summary>
internal readonly record struct SqlSchemaTransition(long Revision, string? Source, string Target)
{
    internal const string Prefix = "cs1.";

    internal string Name => string.Create(CultureInfo.InvariantCulture,
        $"{Prefix}{Revision}.{(Source is null ? "-" : Encode(Source))}.{Encode(Target)}");

    internal static SqlSchemaTransition Parse(string name)
    {
        string[] fields = name.Split('.');
        if (fields.Length == 4 && fields[0] == "cs1" &&
            long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out long revision) &&
            revision < long.MaxValue && Decode(fields[3]) is { } target)
        {
            string? source = Decode(fields[2]);
            var result = new SqlSchemaTransition(revision, source, target);
            if ((revision == 0) == (source is null) && source != target && result.Name == name) { return result; }
        }
        throw Invalid(name);
    }

    private static string Encode(string digest)
        => Convert.ToBase64String(Convert.FromHexString(digest)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string? Decode(string value)
    {
        Span<byte> buffer = stackalloc byte[32];
        return value.Length == 43 && Convert.TryFromBase64String(value.Replace('-', '+').Replace('_', '/') + "=", buffer, out int bytes)
            && bytes == buffer.Length ? Convert.ToHexStringLower(buffer) : null;
    }

    internal static SqlSchemaMigrationException Invalid(string name)
        => Failure("CS03201", ErrorMessages.SchemaReceiptInvalid, name);

    internal static SqlSchemaMigrationException Failure(string code, string format, params object[] values)
    {
        string message = values.Length == 0 ? format : string.Format(CultureInfo.CurrentCulture, format, values);
        return new SqlSchemaMigrationException(message,
            [new Diagnostic { Code = code, Message = message, Severity = DiagnosticSeverity.Error }]);
    }
}
