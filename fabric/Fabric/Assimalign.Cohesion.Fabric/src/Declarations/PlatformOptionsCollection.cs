using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Stores one typed options object per target until the enclosing declaration is sealed.
/// </summary>
public abstract class PlatformOptionsCollection : Declaration
{
    private readonly Dictionary<FabricApplicationTarget, IPlatformOptions> _options = new();
    private string? _sealedBecause;

    /// <summary>
    /// Attaches options for the specified target.
    /// </summary>
    /// <param name="platform">The target associated with the declaration.</param>
    /// <param name="options">The platform options to attach.</param>
    /// <exception cref="FabricDeclarationException">The options are null.</exception>
    /// <exception cref="InvalidOperationException">The target already has options or the collection is sealed.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void SetPlatformOptions(FabricApplicationTarget platform, IPlatformOptions options)
    {
        var word = platform.Word;
        if (_sealedBecause is not null)
        {
            throw new InvalidOperationException(
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.SealedPlatformBlock, _sealedBecause, word));
        }
        FabricDeclarationException.ThrowIfNullDeclarationMember(options, word);
        if (!_options.TryAdd(platform, options))
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicatePlatformBlock, word));
        }
    }

    /// <summary>
    /// Gets the options of the requested type for a target.
    /// </summary>
    /// <typeparam name="T">The type of value carried by the declaration.</typeparam>
    /// <param name="platform">The target associated with the declaration.</param>
    /// <returns>The options of the requested type, or null when absent.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public T? GetPlatformOptions<T>(FabricApplicationTarget platform) where T : class
        => _options.TryGetValue(platform, out var options) ? options as T : null;

    /// <summary>
    /// Prevents additional options from being attached.
    /// </summary>
    /// <param name="because">The reason the options are sealed.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void SealPlatformOptions(string because) => _sealedBecause ??= because;

    internal IEnumerable<KeyValuePair<FabricApplicationTarget, IPlatformOptions>> GetOptions() => _options;
}
