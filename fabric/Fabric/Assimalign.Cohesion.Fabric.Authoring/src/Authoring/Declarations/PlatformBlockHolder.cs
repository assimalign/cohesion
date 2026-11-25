using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;

using ErrorMessages = Assimalign.Cohesion.Fabric.Authoring.ErrorMessages;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Stores one typed block per platform until the enclosing declaration is sealed.
/// </summary>
public abstract class PlatformBlockHolder : CallbackOptions
{
    private readonly Dictionary<Platform, IPlatformBlock> _blocks = new();
    private string? _sealedBecause;

    /// <summary>
    /// Attaches a block for the specified platform.
    /// </summary>
    /// <param name="platform">The platform associated with the declaration.</param>
    /// <param name="block">The platform block to attach.</param>
    /// <exception cref="ArgumentException">The block is null.</exception>
    /// <exception cref="InvalidOperationException">The platform already has a block or the holder is sealed.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void SetPlatformBlock(Platform platform, IPlatformBlock block)
    {
        var word = platform.Word;
        if (_sealedBecause is not null)
        {
            throw new InvalidOperationException(
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.SealedPlatformBlock, _sealedBecause, word));
        }
        Declared.NotNull(block, word);
        if (!_blocks.TryAdd(platform, block))
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicatePlatformBlock, word));
        }
    }

    /// <summary>
    /// Gets the block of the requested type for a platform.
    /// </summary>
    /// <typeparam name="T">The type of value carried by the declaration.</typeparam>
    /// <param name="platform">The platform associated with the declaration.</param>
    /// <returns>The block of the requested type, or null when it is absent.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public T? GetPlatformBlock<T>(Platform platform) where T : class
        => _blocks.TryGetValue(platform, out var block) ? block as T : null;

    /// <summary>
    /// Prevents additional blocks from being attached.
    /// </summary>
    /// <param name="because">The reason the blocks are sealed.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void SealBlocks(string because) => _sealedBecause ??= because;

    internal IEnumerable<KeyValuePair<Platform, IPlatformBlock>> Blocks() => _blocks;
}
