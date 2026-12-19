namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// The recorded call that prevents a stored definition from binding, and the reason its
/// registration is unavailable or incompatible. The original signature pins the overload.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlUnresolvedDefinition")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlUnresolvedDefinition.DebugView))]
internal sealed class SqlUnresolvedDefinition
{
    /// <summary>Initializes an unresolved definition.</summary>
    /// <param name="subject">Names the definition, its table included, for example <c>CHECK constraint 'ck' on table 'dbo.t'</c>.</param>
    /// <param name="signature">The call as the definition makes it: the name and the arguments' types, for example <c>slugify(TEXT)</c>.</param>
    /// <param name="reason">Why it does not resolve, completing "calls function 'f(TEXT)', ...".</param>
    internal SqlUnresolvedDefinition(string subject, string signature, string reason)
    {
        Subject = subject;
        Signature = signature;
        Reason = reason;
    }

    /// <summary>Gets the name of the definition, its table included, for a message.</summary>
    internal string Subject { get; }

    /// <summary>Gets the call as the definition makes it, for example <c>slugify(TEXT)</c>.</summary>
    internal string Signature { get; }

    /// <summary>Gets why the call does not resolve, for example <c>which this engine does not register</c>.</summary>
    internal string Reason { get; }

    /// <summary>Describes the definition and its call: <c>CHECK constraint 'ck' on table 'dbo.t' calls function 'f(TEXT)', which ...</c>.</summary>
    /// <returns>The description.</returns>
    internal string Describe() => string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.UnresolvedFunctionDescription, Subject, Signature, Reason);

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlUnresolvedDefinition value)
        {
            _ = value;
        }
    }
}
