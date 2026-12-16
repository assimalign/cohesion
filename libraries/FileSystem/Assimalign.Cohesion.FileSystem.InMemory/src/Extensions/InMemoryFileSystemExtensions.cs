using System;

namespace Assimalign.Cohesion.FileSystem;

/// <summary>
/// Extends <see cref="FileSystemFactoryBuilder"/> with named <see cref="InMemoryFileSystem"/> registrations.
/// </summary>
public static partial class InMemoryFileSystemExtensions
{
    extension(FileSystemFactoryBuilder builder)
    {
        /// <summary>
        /// Registers an <see cref="InMemoryFileSystem"/> that the factory creates on first use.
        /// </summary>
        /// <param name="name">The case-insensitive registration key, also reported by <see cref="IFileSystem.Name"/>.</param>
        /// <param name="configure">The callback that sets the in-memory options, or <see langword="null"/> to use the defaults.</param>
        /// <returns>The same builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="name"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="name"/> is empty.</exception>
        /// <exception cref="InvalidOperationException">The name is already registered or the factory has been built.</exception>
        public FileSystemFactoryBuilder AddInMemoryFileSystem(
            string name,
            Action<InMemoryFileSystemOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(builder);

            return builder.AddFileSystem<InMemoryFileSystem>(name, () =>
            {
                var options = new InMemoryFileSystemOptions();
                configure?.Invoke(options);
                return new InMemoryFileSystem(name, options);
            });
        }
    }
}
