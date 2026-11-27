using System.ComponentModel;
using System.Globalization;
using System.Linq;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// The exception thrown when a shared Fabric declaration rule rejects a value.
/// </summary>
public sealed class FabricDeclarationException : FabricException
{
    private FabricDeclarationException(string message) : base(message)
    {
    }

    /// <summary>
    /// Refuses a literal that contains the rendered text of a reference.
    /// </summary>
    /// <typeparam name="T">The type of value carried by the declaration.</typeparam>
    /// <param name="literal">The literal value.</param>
    /// <returns>The validated literal.</returns>
    /// <exception cref="FabricDeclarationException">The literal contains the marked text of a reference.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static T ThrowIfLiteralContainsReference<T>(T literal)
    {
        if (literal is string text && DeclarationTextMarker.IsMarked(text, out var reference))
        {
            throw new FabricDeclarationException(
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.ReferenceTextUsedAsLiteral, reference));
        }

        return literal;
    }

    /// <summary>
    /// Refuses an explicit null assigned to a declaration member.
    /// </summary>
    /// <typeparam name="T">The type of value carried by the declaration.</typeparam>
    /// <param name="value">The value to check or record.</param>
    /// <param name="member">The name of the declaration member.</param>
    /// <returns>The validated value.</returns>
    /// <exception cref="FabricDeclarationException">The value is null.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static T ThrowIfNullDeclarationMember<T>(T? value, string member) where T : class
        => value ?? throw new FabricDeclarationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.NullDeclarationMember, member));

    /// <summary>
    /// Requires a declaration list whose items are all non-null.
    /// </summary>
    /// <typeparam name="T">The type of value carried by the declaration.</typeparam>
    /// <param name="list">The declaration list to check.</param>
    /// <param name="member">The name of the declaration member.</param>
    /// <returns>The validated items.</returns>
    /// <exception cref="FabricDeclarationException">The list or one of its items is null.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static T[] ThrowIfInvalidList<T>(DeclarationList<T>? list, string member)
    {
        var items = ThrowIfNullDeclarationMember(list, member).Items;
        return !items.Any(item => item is null) ? items : throw new FabricDeclarationException(
            string.Format(CultureInfo.CurrentCulture, ErrorMessages.NullDeclarationListItem, member));
    }

    /// <summary>
    /// Requires a name that follows the application declaration grammar.
    /// </summary>
    /// <param name="name">The name to use.</param>
    /// <param name="what">A phrase naming the input.</param>
    /// <returns>The validated name.</returns>
    /// <exception cref="FabricDeclarationException">The name is invalid.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static string ThrowIfInvalidName(string name, string what)
        => DeclarationName.TryCreate(name, out var valid)
            ? valid.Value
            : throw new FabricDeclarationException(DeclarationName.FormatRefusal(name, what));

    internal static string ThrowIfNameEmpty(string name, string what)
        => string.IsNullOrWhiteSpace(name)
            ? throw new FabricDeclarationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.MissingDeclarationName, what))
            : name;

    /// <summary>
    /// Requires a literal host to follow the declaration host grammar.
    /// </summary>
    /// <param name="host">The value that supplies the host.</param>
    /// <param name="context">The context receiving the declaration.</param>
    /// <param name="wildcard">Whether a leading wildcard is allowed.</param>
    /// <exception cref="FabricDeclarationException">The literal is not a host name.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void ThrowIfInvalidHost(PortableValue<string>? host, IResourceDeclarationContext context, bool wildcard = false)
    {
        if (host?.Value.Literal is not { } text)
        {
            return;
        }

        var name = wildcard && text.StartsWith("*.") ? text[2..] : text;
        if (!DeclarationHostName.TryCreate(name, out _))
        {
            throw new FabricDeclarationException(context.Refuse(DeclarationHostName.FormatRefusal(text)).Message);
        }
    }
}
