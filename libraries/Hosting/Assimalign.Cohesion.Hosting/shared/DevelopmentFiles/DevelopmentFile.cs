using System;

// Deviates from the repo RootNamespace rule per design decision: linked source keeps the
// Hosting namespace in every consumer (general-rules.md, Shared source).
namespace Assimalign.Cohesion.Hosting.Internal;

/// <summary>
/// One file a host publishes into its development folder: a name such as <c>web.json</c> and its bytes.
/// </summary>
/// <remarks>
/// The host owns the content and its format. <see cref="DevelopmentFilePublisher{TContext}"/> owns
/// where the file goes and how it is written.
/// </remarks>
internal readonly record struct DevelopmentFile(string Name, byte[] Content)
{
    internal const int MaxNameLength = 64;
    internal const int MaxContentBytes = 1024 * 1024;

    /// <summary>
    /// Returns whether <paramref name="name"/> can be a file in a development folder: lowercase
    /// letters, digits, <c>-</c> and <c>.</c>, not starting with a dot, and not the manifest's own name.
    /// </summary>
    internal static bool IsValidName(string name)
    {
        return name is { Length: > 0 and <= MaxNameLength }
            && name[0] != '.'
            && !name.AsSpan().ContainsAnyExcept("abcdefghijklmnopqrstuvwxyz0123456789-.")
            && name != DevelopmentManifest.FileName;
    }
}
