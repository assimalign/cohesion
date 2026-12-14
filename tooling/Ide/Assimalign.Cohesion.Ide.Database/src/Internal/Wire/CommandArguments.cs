using System;
using System.Globalization;
using System.Text.Json;

namespace Assimalign.Cohesion.Ide.Database.Internal;

// A form can submit numbers and booleans either as JSON scalars or as field text.
// Reject malformed condition fields instead of silently doing an unconditional write.
internal readonly struct CommandArguments
{
    private readonly JsonElement _fields;

    public CommandArguments(JsonElement fields)
    {
        if (fields.ValueKind != JsonValueKind.Object)
        {
            throw ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.ArgumentsInvalid);
        }

        _fields = fields;
    }

    public string Required(string field)
    {
        string? text = Text(field);
        return string.IsNullOrWhiteSpace(text) ? throw Invalid(field) : text;
    }

    public string? Text(string field)
    {
        if (!_fields.TryGetProperty(field, out JsonElement value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.String ? value.GetString() : throw Invalid(field);
    }

    public JsonElement? Array(string field)
    {
        if (!_fields.TryGetProperty(field, out JsonElement value))
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.Array ? value : throw Invalid(field);
    }

    public long? Number(string field)
    {
        if (!_fields.TryGetProperty(field, out JsonElement value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            string? text = value.GetString();
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }

            if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
            {
                return number;
            }
        }

        throw Invalid(field);
    }

    public bool Flag(string field)
    {
        if (!_fields.TryGetProperty(field, out JsonElement value))
        {
            return false;
        }

        return value.ValueKind switch
        {
            JsonValueKind.False or JsonValueKind.True => value.GetBoolean(),
            JsonValueKind.String when bool.TryParse(value.GetString(), out bool flag) => flag,
            _ => throw Invalid(field),
        };
    }

    public static ToolException Invalid(string field) => ToolException.Create(ToolErrorCode.InvalidParams,
        string.Format(CultureInfo.CurrentCulture, ErrorMessages.FieldInvalid, field));
}
