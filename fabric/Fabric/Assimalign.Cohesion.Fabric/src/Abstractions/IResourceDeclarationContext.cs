using System;
using System.Collections.Generic;
using System.ComponentModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Lets packages validate and record a resource declaration as its verb runs.
/// </summary>
/// <remarks>For use by provider, fabric or platform packages.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IResourceDeclarationContext
{
    /// <summary>
    /// Gets the identity of the resource being declared.
    /// </summary>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    ResourceIdentity Identity { get; }

    /// <summary>
    /// Creates a refusal that names the resource.
    /// </summary>
    /// <param name="message">The reason the declaration is refused.</param>
    /// <returns>The exception describing the refusal.</returns>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    InvalidOperationException Refuse(string message);

    /// <summary>
    /// Formats the rule when the declaration applies to the in-process platform.
    /// </summary>
    /// <param name="rule">The in-process rule to report.</param>
    /// <returns>The formatted platform rule, or an empty string when it does not apply.</returns>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    string InProcessRule(string rule);

    /// <summary>
    /// Validates that the referenced resource is available to this declaration.
    /// </summary>
    /// <param name="resource">The resource referenced by the declaration.</param>
    /// <exception cref="InvalidOperationException">The target is from another builder or is unavailable on a target platform.</exception>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    void Reference(Resource? resource);

    /// <summary>
    /// Validates that the referenced resource is available to this declaration.
    /// </summary>
    /// <typeparam name="T">The type of value carried by the declaration.</typeparam>
    /// <param name="value">The portable value whose source is being referenced.</param>
    /// <exception cref="InvalidOperationException">The target is from another builder or is unavailable on a target platform.</exception>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    void Reference<T>(PortableValue<T>? value) where T : notnull;

    /// <summary>
    /// Validates that the referenced resource is available to this declaration.
    /// </summary>
    /// <param name="target">The resource identity being referenced.</param>
    /// <exception cref="InvalidOperationException">The target is from another builder or is unavailable on a target platform.</exception>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    void Reference(ResourceIdentity? target);

    /// <summary>
    /// Validates a resource reference made from platform options.
    /// </summary>
    /// <param name="target">The resource identity being referenced.</param>
    /// <param name="site">The platform and location of the options.</param>
    /// <param name="member">The name of the declaration member.</param>
    /// <exception cref="InvalidOperationException">The target is from another builder or is unavailable on the block’s platform.</exception>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    void ReferenceFromPlatformOptions(ResourceIdentity? target, PlatformOptionsContext site, string member);

    /// <summary>
    /// Validates that the subject belongs to the current application and is available on the target platforms.
    /// </summary>
    /// <param name="subject">The resource the declaration acts on.</param>
    /// <param name="member">The name of the declaration member.</param>
    /// <exception cref="InvalidOperationException">The subject is external to the application or unavailable on a target platform.</exception>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    void Subject(Resource subject, string member);

    /// <summary>
    /// Reserves a key for a single resource in the application.
    /// </summary>
    /// <param name="key">The key for the entry.</param>
    /// <param name="refuse">A function that describes the conflict using the first resource name.</param>
    /// <exception cref="InvalidOperationException">A resource already claimed the key.</exception>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    void Once(string key, Func<string, string> refuse);

    /// <summary>Reserves a key under the supplied holder.</summary>
    /// <param name="key">The key to reserve.</param>
    /// <param name="holder">The holder to record for a new claim.</param>
    /// <returns>The previous holder, or null if this call reserved the key.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    string? Claim(string key, string holder);

    /// <summary>
    /// Attaches a value to the identity of the current resource.
    /// </summary>
    /// <param name="key">The key for the entry.</param>
    /// <param name="value">The portable value whose source is being referenced.</param>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    void Tag(string key, string value);

    /// <summary>
    /// Records names for use by platform options.
    /// </summary>
    /// <param name="kind">The category used to store the names.</param>
    /// <param name="names">The names to record.</param>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    void Remember(string kind, IEnumerable<string> names);

    /// <summary>
    /// Gets the names recorded for the specified category.
    /// </summary>
    /// <param name="kind">The category used to store the names.</param>
    /// <returns>The recorded names, or null when the category is absent.</returns>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    IReadOnlyList<string>? Remembered(string kind);

    /// <summary>
    /// Checks setting key uniqueness and the availability of resources referenced by settings.
    /// </summary>
    /// <param name="settings">The settings assigned to the declaration, if any.</param>
    /// <exception cref="InvalidOperationException">Two keys normalize to the same key, or a referenced resource is unavailable.</exception>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    void ReportSettings(Settings? settings);

    /// <summary>
    /// Validates and applies the attached platform options.
    /// </summary>
    /// <param name="options">The collection of options, if supplied.</param>
    /// <param name="prefix">The prefix for the reported value.</param>
    /// <param name="data">The declaration-specific data for the options, if supplied.</param>
    /// <exception cref="InvalidOperationException">The options target an unavailable platform or refuse the declaration.</exception>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    void ApplyPlatformOptions(PlatformOptionsCollection? options, string prefix = "", object? data = null);

    /// <summary>
    /// Adds a detail to the printed declaration.
    /// </summary>
    /// <param name="fact">The text to include in the resource description.</param>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    void Fact(string fact);

    /// <summary>Sets the hook that finalizes the kind-specific declaration.</summary>
    /// <param name="complete">The hook that validates the completed declaration and returns its description label.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    void CompleteWith(Func<IResourceDeclarationContext, string?> complete);
}
