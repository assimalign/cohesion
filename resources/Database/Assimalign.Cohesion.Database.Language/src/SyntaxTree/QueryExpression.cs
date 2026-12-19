using System;
using System.Threading;

namespace Assimalign.Cohesion.Database.Language;

/// <summary>
/// Provides the base node for model-specific query expressions, with optional source text and location.
/// </summary>
public abstract class QueryExpression
{
    private readonly Location? _location;
    private string? _text;

    /// <summary>
    /// Initializes an expression with its source location and any text already known.
    /// </summary>
    /// <param name="text">The expression text, or null to allow a later call to <see cref="SetText"/>.</param>
    /// <param name="location">The source span, or null when unavailable.</param>
    protected QueryExpression(string? text, Location? location)
    {
        _text = text;
        _location = location;
    }

    /// <summary>
    /// Gets the expression text, or null when no text has been supplied.
    /// </summary>
    public string? Text => _text;

    /// <summary>
    /// Gets the source location supplied at construction, or null when unavailable.
    /// </summary>
    public Location? Location => _location;

    /// <summary>
    /// Sets the expression text once when it was unavailable at construction.
    /// </summary>
    /// <param name="text">The text to retain for this expression.</param>
    /// <exception cref="ArgumentNullException"><paramref name="text"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The constructor or an earlier call already supplied text.</exception>
    protected void SetText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (Interlocked.CompareExchange(ref _text, text, null) is not null)
        {
            throw new InvalidOperationException(ErrorMessages.ExpressionTextAlreadySet);
        }
    }
}
