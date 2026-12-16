using System.Collections.Generic;
using System.IO;

using Assimalign.Cohesion.FileSystem.Internal;

namespace Assimalign.Cohesion.FileSystem;

/// <summary>
/// Configures the mounted providers and read-only behavior of an <see cref="AggregateFileSystem"/>.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("AggregateFileSystemOptions IsReadOnly = {IsReadOnly}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
public sealed class AggregateFileSystemOptions
{
    /// <summary>
    /// When <see langword="true"/> every mutating operation is rejected with a
    /// <see cref="FileSystemException"/> whose code is
    /// <see cref="FileSystemErrorCode.ReadOnly"/>, regardless of whether individual mounted
    /// providers would have accepted the call.
    /// </summary>
    public bool IsReadOnly { get; set; }

    /// <summary>
    /// The mount table. Each entry binds a virtual <see cref="FileSystemPath"/> prefix to a
    /// concrete <see cref="IFileSystem"/>. Resolution uses longest-prefix matching.
    /// </summary>
    internal List<AggregateMount> Mounts { get; } = new();

    private sealed class DebugView
    {
        private readonly AggregateFileSystemOptions _target;

        public DebugView(AggregateFileSystemOptions value)
        {
            _target = value;
        }

        public bool IsReadOnly => _target.IsReadOnly;
    }
}
