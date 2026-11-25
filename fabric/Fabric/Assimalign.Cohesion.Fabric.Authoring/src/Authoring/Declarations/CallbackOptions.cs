using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;

using ErrorMessages = Assimalign.Cohesion.Fabric.Authoring.ErrorMessages;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Enforces single assignment and sealing for inputs to a declaring verb.
/// </summary>
public abstract class CallbackOptions
{
    private readonly HashSet<string> _written = new();
    private readonly HashSet<string> _given = new();
    private string? _closedAs;

    /// <summary>
    /// Records an assignment and checks that the member can be written.
    /// </summary>
    /// <param name="member">The name of the declaration member.</param>
    /// <exception cref="InvalidOperationException">The member was already assigned, was supplied by the verb, or belongs to a sealed declaration.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected void Wrote([CallerMemberName] string member = "")
    {
        if (_closedAs is not null)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ClosedDeclarationWrite, _closedAs, member));
        }
        if (_given.Contains(member))
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.RequiredCallbackArgumentRewrite, member));
        }
        if (!_written.Add(member))
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateDeclarationMember, member));
        }
    }

    internal void Given() => _given.UnionWith(_written);

    internal void Close(string name)
    {
        if (_closedAs is not null)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DeclarationObjectReused, _closedAs, name));
        }
        _closedAs = name;
    }
}
