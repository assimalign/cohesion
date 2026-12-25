using System;
using System.Collections.Generic;
using System.Globalization;

using Assimalign.Cohesion.Database.KeyValuePair.Protocol;
using Assimalign.Cohesion.Database.Language.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.KeyValuePair.Internal;

/// <summary>
/// Parses the key-value command grammar (the contract in <c>docs/COMMANDS.md</c>)
/// into typed requests: <c>GET @k</c>, <c>PUT @k @v [IF ABSENT | IF @etag]</c>,
/// <c>DELETE @k [IF @etag]</c>, <c>WRITE</c> with several puts and deletes,
/// <c>EXISTS @k</c>, <c>SCAN [FROM @start] [TO @end] [PREFIX @p] [LIMIT n|@n]</c>, and
/// <c>KEYSPACES</c> and <c>CALL name @arg ...</c>. Keywords are
/// case-insensitive; every data operand is a named parameter (<c>@name</c>)
/// riding the session's parameter map — the grammar itself never carries values,
/// which is what keeps it trivially injection-proof and wire-compatible with the
/// protocol's Execute message.
/// </summary>
/// <remarks>
/// Grammar violations, missing parameters, and operand-type mismatches all throw
/// the root's <see cref="DatabaseParseException"/> — they are fix-the-command
/// failures (<c>ParseFailure</c> on the wire), not execution failures.
/// </remarks>
internal static class KeyValueCommandParser
{
    internal const long DefaultParseMemoryLimit = 64L * 1024 * 1024;

    /// <summary>
    /// Parses command text and its bound parameters into a typed request.
    /// </summary>
    /// <param name="statement">The command text.</param>
    /// <param name="parameters">Parameter values keyed by bare name.</param>
    /// <param name="parseMemoryLimit">Maximum estimated bytes for splitting and binding.</param>
    /// <returns>The typed request.</returns>
    /// <exception cref="DatabaseParseException">The text violates the grammar, references a missing parameter, or binds an operand of the wrong type.</exception>
    /// <exception cref="DatabaseException">A supplied parameter is a vector or spatial value (CV02017).</exception>
    internal static KeyValueRequest Parse(string statement, IReadOnlyDictionary<string, object?>? parameters,
        long parseMemoryLimit = DefaultParseMemoryLimit)
    {
        // Refuse unsupported wire components even when the command does not use them.
        if (parameters is not null)
        {
            foreach (var parameter in parameters)
            {
                if (parameter.Value is DatabaseVector or DatabaseGeometry or DatabaseGeography) { throw DatabaseException.CreateKeyValueVectorFailure(); }
            }
        }

        // A one-character word costs at most 64 bytes (two 24-byte strings and two
        // references). Each further character costs less. Skip the scan on short commands.
        if (64L * statement.Length > parseMemoryLimit) { CheckMemory(statement, parseMemoryLimit); }
        string[] tokens = statement.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (tokens.Length == 0)
        {
            throw Error("CV00001", ErrorMessages.CommandEmpty);
        }

        try
        {
            return tokens[0].ToUpperInvariant() switch
            {
                "GET" => ParseGet(tokens, parameters),
                "PUT" => ParsePut(tokens, parameters),
                "DELETE" => ParseDelete(tokens, parameters),
                "WRITE" => ParseWrite(tokens, parameters),
                "EXISTS" => ParseExists(tokens, parameters),
                "SCAN" => ParseScan(tokens, parameters),
                "KEYSPACES" => ParseKeySpaces(tokens),
                "CALL" => ParseCall(tokens, parameters),
                var verb => throw Error("CV00003", string.Format(CultureInfo.CurrentCulture, ErrorMessages.CommandUnknown, ParseMemory.Preview(verb))),
            };
        }
        catch (ArgumentException exception)
        {
            // Request-constructor validation (empty key, contradictory
            // conditions) is a command error at this boundary.
            throw Error("CV00004", exception.Message);
        }
    }

    private static void CheckMemory(string statement, long limit)
    {
        var memory = new ParseMemory(limit);
        bool isWrite = statement.AsSpan().TrimStart().StartsWith("WRITE", StringComparison.OrdinalIgnoreCase);
        int line = 1;
        int position = 0;
        while (position < statement.Length)
        {
            char current = statement[position];
            if (char.IsWhiteSpace(current))
            {
                if (current is '\r' or '\u0085' or '\u2028' or '\u2029' ||
                    current == '\n' && (position == 0 || statement[position - 1] != '\r')) { line++; }
                position++;
                continue;
            }

            int start = position++;
            while (position < statement.Length && !char.IsWhiteSpace(statement[position])) { position++; }
            // Split word, temporary parameter name, word slot and argument slot. Each put or
            // delete of a WRITE becomes a request, with a slot in two lists and in the set of keys.
            bool isRequest = isWrite && IsPutOrDelete(statement.AsSpan(start, position - start));
            if (!memory.TryCharge(2 * ParseMemory.StringBytes(position - start) + 16 + (isRequest ? 144 : 0)))
            {
                string message = string.Format(CultureInfo.CurrentCulture, ErrorMessages.ParseMemoryLimit, limit);
                throw new DatabaseParseException(message, [new Diagnostic
                {
                    Code = "CV05005", Message = message, Severity = DiagnosticSeverity.Error,
                    Start = start, End = position, Line = line, Location = DiagnosticLocation.Absolute,
                }]);
            }
        }
    }

    private static KeyValueFunctionRequest ParseCall(string[] tokens, IReadOnlyDictionary<string, object?>? parameters)
    {
        if (tokens.Length < 2) { throw Error("CV00019", ErrorMessages.CallFormInvalid); }
        var name = new KeyValueFunctionName(tokens[1]);
        var arguments = new object?[tokens.Length - 2];
        for (int index = 0; index < arguments.Length; index++)
        {
            arguments[index] = BindParameter(tokens[index + 2], parameters);
        }
        return new KeyValueFunctionRequest(name, arguments);
    }

    private static KeyValueKeySpacesRequest ParseKeySpaces(string[] tokens)
    {
        RequireTokenCount(tokens, 1, "KEYSPACES");
        return new KeyValueKeySpacesRequest();
    }

    private static KeyValueGetRequest ParseGet(string[] tokens, IReadOnlyDictionary<string, object?>? parameters)
    {
        RequireTokenCount(tokens, 2, "GET @key");
        return new KeyValueGetRequest(BindBytes(tokens[1], parameters));
    }

    private static KeyValueExistsRequest ParseExists(string[] tokens, IReadOnlyDictionary<string, object?>? parameters)
    {
        RequireTokenCount(tokens, 2, "EXISTS @key");
        return new KeyValueExistsRequest(BindBytes(tokens[1], parameters));
    }

    private static KeyValuePutRequest ParsePut(string[] tokens, IReadOnlyDictionary<string, object?>? parameters)
    {
        RefuseCatalogKey(tokens);

        if (tokens.Length is not (3 or 5))
        {
            throw Error("CV00005", ErrorMessages.PutFormInvalid);
        }

        var key = BindBytes(tokens[1], parameters);
        var value = BindBytes(tokens[2], parameters);
        KeyValuePutOptions? options = null;

        if (tokens.Length == 5)
        {
            if (!IsKeyword(tokens[3], "IF"))
            {
                throw Error("CV00006", string.Format(CultureInfo.CurrentCulture, ErrorMessages.PutIfExpected, ParseMemory.Preview(tokens[3])));
            }

            options = IsKeyword(tokens[4], "ABSENT")
                ? new KeyValuePutOptions { OnlyIfAbsent = true }
                : new KeyValuePutOptions { ExpectedETag = BindETag(tokens[4], parameters) };
        }

        return new KeyValuePutRequest(key, value, options);
    }

    private static KeyValueDeleteRequest ParseDelete(string[] tokens, IReadOnlyDictionary<string, object?>? parameters)
    {
        RefuseCatalogKey(tokens);

        if (tokens.Length is not (2 or 4))
        {
            throw Error("CV00007", ErrorMessages.DeleteFormInvalid);
        }

        var key = BindBytes(tokens[1], parameters);
        long? expectedETag = null;

        if (tokens.Length == 4)
        {
            if (!IsKeyword(tokens[2], "IF"))
            {
                throw Error("CV00008", string.Format(CultureInfo.CurrentCulture, ErrorMessages.DeleteIfExpected, ParseMemory.Preview(tokens[2])));
            }

            expectedETag = BindETag(tokens[3], parameters);
        }

        return new KeyValueDeleteRequest(key, expectedETag);
    }

    private static KeyValueWriteRequest ParseWrite(string[] tokens, IReadOnlyDictionary<string, object?>? parameters)
    {
        var writes = new List<KeyValueRequest>();
        int start = 1;

        while (start < tokens.Length && IsPutOrDelete(tokens[start]))
        {
            // The next verb ends this write. An operand starts with @, so it is never taken for one.
            int end = start + 1;
            while (end < tokens.Length && !IsPutOrDelete(tokens[end]))
            {
                end++;
            }

            string[] write = tokens[start..end];
            writes.Add(IsKeyword(write[0], "PUT") ? ParsePut(write, parameters) : ParseDelete(write, parameters));
            start = end;
        }

        // Only the first word can be another one. Every later write starts at a verb.
        return writes.Count > 0 ? new KeyValueWriteRequest(writes) : throw Error("CV00020", ErrorMessages.WriteFormInvalid);
    }

    private static KeyValueScanRequest ParseScan(string[] tokens, IReadOnlyDictionary<string, object?>? parameters)
    {
        var options = new KeyValueScanOptions();
        int index = 1;

        while (index < tokens.Length)
        {
            string clause = tokens[index].ToUpperInvariant();

            if (index + 1 >= tokens.Length)
            {
                throw Error("CV00009", string.Format(CultureInfo.CurrentCulture, ErrorMessages.ScanOperandMissing, ParseMemory.Preview(clause)));
            }

            string operand = tokens[index + 1];

            switch (clause)
            {
                case "FROM" when options.Start is null:
                    options.Start = BindBytes(operand, parameters);
                    break;

                case "TO" when options.End is null:
                    options.End = BindBytes(operand, parameters);
                    break;

                case "PREFIX" when options.Prefix is null:
                    options.Prefix = BindBytes(operand, parameters);
                    break;

                case "LIMIT" when options.Limit is null:
                    options.Limit = BindLimit(operand, parameters);
                    break;

                case "FROM" or "TO" or "PREFIX" or "LIMIT":
                    throw Error("CV00010", string.Format(CultureInfo.CurrentCulture, ErrorMessages.ScanClauseRepeated, ParseMemory.Preview(clause)));

                default:
                    throw Error("CV00011", string.Format(CultureInfo.CurrentCulture, ErrorMessages.ScanClauseUnknown, ParseMemory.Preview(tokens[index])));
            }

            index += 2;
        }

        return new KeyValueScanRequest(options);
    }

    // ── Operand binding ────────────────────────────────────────────────

    private static ReadOnlyMemory<byte> BindBytes(string token, IReadOnlyDictionary<string, object?>? parameters)
    {
        object? value = BindParameter(token, parameters);

        return value switch
        {
            byte[] bytes => bytes,
            _ => throw Error("CV02012", string.Format(CultureInfo.CurrentCulture, ErrorMessages.BytesOperandInvalid, ParseMemory.Preview(token), value?.GetType().Name ?? "null")),
        };
    }

    private static long BindETag(string token, IReadOnlyDictionary<string, object?>? parameters)
    {
        object? value = BindParameter(token, parameters);

        return value switch
        {
            long etag => etag,
            int etag => etag,
            _ => throw Error("CV02013", string.Format(CultureInfo.CurrentCulture, ErrorMessages.ETagOperandInvalid, ParseMemory.Preview(token), value?.GetType().Name ?? "null")),
        };
    }

    private static int BindLimit(string token, IReadOnlyDictionary<string, object?>? parameters)
    {
        // LIMIT accepts a non-negative integer literal or a parameter.
        if (token.Length > 0 && token[0] != '@')
        {
            if (!int.TryParse(token, out int literal) || literal < 0)
            {
                throw Error("CV02014", string.Format(CultureInfo.CurrentCulture, ErrorMessages.LimitLiteralInvalid, ParseMemory.Preview(token)));
            }

            return literal;
        }

        object? value = BindParameter(token, parameters);

        return value switch
        {
            int limit when limit >= 0 => limit,
            long limit when limit is >= 0 and <= int.MaxValue => (int)limit,
            _ => throw Error("CV02015", string.Format(CultureInfo.CurrentCulture, ErrorMessages.LimitOperandInvalid, ParseMemory.Preview(token), value?.GetType().Name ?? "null")),
        };
    }

    private static object? BindParameter(string token, IReadOnlyDictionary<string, object?>? parameters)
    {
        if (token.Length < 2 || token[0] != '@')
        {
            throw Error("CV00016", string.Format(CultureInfo.CurrentCulture, ErrorMessages.ParameterReferenceExpected, ParseMemory.Preview(token)));
        }

        string name = token[1..];

        if (parameters is null || !parameters.TryGetValue(name, out object? value))
        {
            throw Error("CV01017", string.Format(CultureInfo.CurrentCulture, ErrorMessages.ParameterMissing, ParseMemory.Preview(name)));
        }

        if (value is Array and not byte[]) { throw DatabaseException.CreateKeyValueVectorFailure(); }
        return value;
    }

    private static DatabaseParseException Error(string code, string message)
        => new(message, [new Diagnostic { Code = code, Message = message, Severity = DiagnosticSeverity.Error }]);

    private static bool IsKeyword(ReadOnlySpan<char> token, string keyword)
        => token.Equals(keyword, StringComparison.OrdinalIgnoreCase);

    private static bool IsPutOrDelete(ReadOnlySpan<char> token) => IsKeyword(token, "PUT") || IsKeyword(token, "DELETE");

    private static void RefuseCatalogKey(string[] tokens)
    {
        // KEYSPACES is a virtual command result, never an entry address. A
        // parameter-bound key containing those bytes remains ordinary data.
        if (tokens.Length > 1 && IsKeyword(tokens[1], "KEYSPACES"))
        {
            throw Error("CV03002", ErrorMessages.CatalogReadOnly);
        }
    }

    private static void RequireTokenCount(string[] tokens, int count, string form)
    {
        if (tokens.Length != count)
        {
            throw Error("CV00018", string.Format(CultureInfo.CurrentCulture, ErrorMessages.CommandArityInvalid, ParseMemory.Preview(tokens[0]).ToUpperInvariant(), form));
        }
    }
}
