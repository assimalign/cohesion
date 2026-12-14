using System.Collections.Generic;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Describes a single control in a tool form.
/// </summary>
/// <param name="Id">Argument name.</param>
/// <param name="Label">Display label.</param>
/// <param name="Kind">Control to render for this field.</param>
/// <param name="Required">Whether the user must supply a value.</param>
/// <param name="DefaultValue">Initial value as display text.</param>
/// <param name="Choices">Options for a choice control.</param>
/// <param name="Hint">Optional input guidance that the shell does not submit as a value.</param>
public sealed record FormField(
    string Id,
    string Label,
    FormFieldKind Kind,
    bool Required = false,
    string? DefaultValue = null,
    IReadOnlyList<string>? Choices = null,
    string? Hint = null);
