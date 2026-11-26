using System;
using System.ComponentModel;
using System.Globalization;
using System.Threading;

using Assimalign.Cohesion.Fabric.Internal;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Executes and seals declaration inputs for provider packages.
/// </summary>
/// <remarks>For use by provider, fabric or platform packages.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
// Deviates from the repo interface-first rule per design decision: declaring verbs use static helpers to apply concrete declaration objects and synchronous callbacks.
public static class DeclarationCallback
{
    /// <summary>
    /// Closes the object supplied to the declaring verb.
    /// </summary>
    /// <typeparam name="T">The type of value carried by the declaration.</typeparam>
    /// <param name="name">The name to use.</param>
    /// <param name="declaration">The declaration to apply.</param>
    /// <returns>The sealed declaration.</returns>
    /// <exception cref="ArgumentException">The declaration is null.</exception>
    /// <exception cref="InvalidOperationException">The declaration already belongs to another verb invocation.</exception>
    public static T Object<T>(string name, T declaration) where T : Declaration
    {
        if (declaration is null)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.NullDeclaration, name));
        }
        declaration.Close(name);
        return declaration;
    }

    /// <summary>
    /// Executes the callback synchronously, then closes the declaration.
    /// </summary>
    /// <typeparam name="T">The type of value carried by the declaration.</typeparam>
    /// <param name="name">The name to use.</param>
    /// <param name="options">The options initialized by the verb.</param>
    /// <param name="configure">The optional synchronous callback that configures the declaration.</param>
    /// <returns>The sealed declaration.</returns>
    /// <exception cref="ArgumentException">The callback starts an async void operation.</exception>
    /// <exception cref="InvalidOperationException">The callback rewrites a member, writes one supplied by the verb, or attempts to close an already closed declaration.</exception>
    public static T Run<T>(string name, T options, Action<T>? configure) where T : Declaration
    {
        options.Given();
        if (configure is not null)
        {
            var previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new DeclarationCallbackContext(name, previousContext));
            try
            {
                configure(options);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousContext);
            }
        }

        options.Close(name);
        return options;
    }
}
