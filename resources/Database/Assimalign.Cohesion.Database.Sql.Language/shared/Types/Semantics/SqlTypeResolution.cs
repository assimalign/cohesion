using System;

using Assimalign.Cohesion.Database.Types;

// Deviates from the repo RootNamespace rule per shared-source design: these rules keep their
// owning SQL language namespace when compiled into other assemblies.
namespace Assimalign.Cohesion.Database.Sql.Language.Internal;

internal static class SqlTypeResolution
{
    internal static DatabaseTypeInfo? ResolveBuiltIn(string text, out string name, out string? error)
    {
        if (!SqlTypeModifiers.TrySplit(text, out name, out int? first, out int? second))
        {
            error = SqlTypeModifiers.ArgumentShape;
            return null;
        }
        error = SqlTypeModifiers.GetError(name, first, second, isDelimited: text.TrimStart().StartsWith('"'));
        return error is null && SqlTypeNames.TryResolve(name, first, null, second, out var storage) ? storage : null;
    }

    internal static void ValidateDomainName(string name)
    {
        if (name.Length == 0 || !(char.IsAsciiLetter(name[0]) || name[0] == '_'))
        {
            throw new ArgumentException(string.Format(System.Globalization.CultureInfo.CurrentCulture, SqlTypeModifierErrorMessages.TypeRulesValidateDomainNameArgument, name), nameof(name));
        }
        foreach (char character in name)
        {
            if (!(char.IsAsciiLetterOrDigit(character) || character == '_'))
            {
                throw new ArgumentException(
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, SqlTypeModifierErrorMessages.TypeRulesValidateDomainNameArgument2, name), nameof(name));
            }
        }
        ValidateSqlDomainName(name);
    }

    // SQL has already lexed a delimited name, so punctuation is part of its value.
    // Native registrations keep the ASCII name contract the typed schema consumes.
    internal static void ValidateSqlDomainName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.ToUpperInvariant() is "SERIAL" or "BIGSERIAL" or "SMALLSERIAL")
        {
            throw new ArgumentException(SqlTypeModifiers.GetError(name, null, null), nameof(name));
        }
        // LATERAL introduces a FROM item and remains usable as a domain name.
        foreach (string keyword in SqlLanguageProfile.Instance.Keywords)
        {
            if (keyword != "LATERAL" && string.Equals(keyword, name, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(string.Format(System.Globalization.CultureInfo.CurrentCulture, SqlTypeModifierErrorMessages.RulesValidateSqlDomainNameArgument, name), nameof(name));
            }
        }
        foreach (string reserved in (ReadOnlySpan<string>)["SOME", "LOCALTIME", "LOCALTIMESTAMP"])
        {
            if (string.Equals(reserved, name, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(string.Format(System.Globalization.CultureInfo.CurrentCulture, SqlTypeModifierErrorMessages.RulesValidateSqlDomainNameArgument2, name), nameof(name));
            }
        }
        foreach (string pseudo in (ReadOnlySpan<string>)["ANY", "ANYELEMENT", "ANYNUMERIC"])
        {
            if (string.Equals(pseudo, name, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(string.Format(System.Globalization.CultureInfo.CurrentCulture, SqlTypeModifierErrorMessages.RulesValidateSqlDomainNameArgument3, name), nameof(name));
            }
        }
        if (SqlTypeNames.TryResolve(name, out _) || SqlTypeModifiers.Rejection(name) is not null)
        {
            throw new ArgumentException(string.Format(System.Globalization.CultureInfo.CurrentCulture, SqlTypeModifierErrorMessages.RulesValidateSqlDomainNameArgument4, name), nameof(name));
        }
    }
}
