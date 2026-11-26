using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Declares the environment values and external applications an application needs.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the authoring API exposes a concrete section to provide its typed verbs.
public sealed class EnvironmentSection
{
    private readonly FabricApplicationResourceCollection _app;
    private readonly List<ExternalApplication> _applications = new();
    private readonly Dictionary<string, string> _values = new();

    /// <summary>Creates the environment section for the application.</summary>
    /// <param name="app">The application's resource collection.</param>
    internal EnvironmentSection(FabricApplicationResourceCollection app)
    {
        this._app = app;
    }


    /// <summary>
    /// Declares a dependency on an environment parameter.
    /// </summary>
    /// <param name="name">The name to use.</param>
    /// <returns>The parameter handle.</returns>
    /// <exception cref="ArgumentException">The nonempty parameter name does not follow the name grammar.</exception>
    /// <exception cref="FabricDeclarationException">The parameter name is empty.</exception>
    /// <exception cref="InvalidOperationException">A secret already uses the name.</exception>
    public Parameter Parameter(string name) => new(Value(name, "parameter"));

    /// <summary>
    /// Declares a dependency on an environment secret.
    /// </summary>
    /// <param name="name">The name to use.</param>
    /// <returns>The secret handle.</returns>
    /// <exception cref="ArgumentException">The nonempty secret name does not follow the name grammar.</exception>
    /// <exception cref="FabricDeclarationException">The secret name is empty.</exception>
    /// <exception cref="InvalidOperationException">A parameter already uses the name.</exception>
    public Secret Secret(string name) => new(Value(name, "secret"));

    private ResourceName Value(string name, string kind)
    {
        _app.RefuseAfterBuild($"The {kind} '{name}'");
        FabricDeclarationException.ThrowIfNameEmpty(name, $"A {kind}'s name");
        if (!ResourceName.TryCreateEnvironmentValue(name, out var resourceName))
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.EnvironmentValueNameInvalid, name, kind));
        }
        if (_values.TryGetValue(name, out var other) && other != kind)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.EnvironmentValueKindConflict, name, other, kind));
        }
        _values[name] = kind;
        return resourceName;
    }

    /// <summary>
    /// Declares a dependency on another application and supplies its local stand-in.
    /// </summary>
    /// <param name="name">The name to use.</param>
    /// <param name="localStandIn">The AppHost project applied for a local run.</param>
    /// <returns>The external application handle.</returns>
    /// <exception cref="ArgumentException">The local stand-in is null.</exception>
    /// <exception cref="FabricDeclarationException">The application name is invalid.</exception>
    /// <exception cref="InvalidOperationException">The application references itself, repeats a reference, or reuses the same stand-in project.</exception>
    public ExternalApplication Application(string name, AppHostProject localStandIn)
    {
        _app.RefuseAfterBuild($"The application reference '{name}'");
        if (name == _app.ApplicationName)
        {
            throw new InvalidOperationException(
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.ApplicationSelfReference, name));
        }
        if (_applications.Exists(other => other.Name == name))
        {
            throw new InvalidOperationException(
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateApplicationReference, name));
        }
        if (localStandIn is null)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.MissingAppHostStandIn, name));
        }
        if (_applications.Find(other => other.LocalStandIn.Path == localStandIn.Path) is { } taken)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateAppHostStandIn, taken.Name, name));
        }
        var application = new ExternalApplication(_app, FabricDeclarationException.ThrowIfInvalidName(name, "an application name"), localStandIn);
        _applications.Add(application);
        return application;
    }

    internal IEnumerable<string> Reads() => _applications.SelectMany(application => application.Reads);
}
