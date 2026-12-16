using System;

namespace Assimalign.Cohesion.FileSystem;

/// <summary>
/// Extends <see cref="FileSystemFactoryBuilder"/> with named <see cref="PhysicalFileSystem"/> registrations.
/// </summary>
public static partial class PhysicalFileSystemExtensions
{
    extension(FileSystemFactoryBuilder builder)
    {
        /// <summary>
        /// Registers a <see cref="PhysicalFileSystem"/> that the factory creates on first use.
        /// </summary>
        /// <param name="name">The case-insensitive registration key, also reported by <see cref="IFileSystem.Name"/>.</param>
        /// <param name="configure">The callback that sets the physical options, or <see langword="null"/> to use <see cref="PhysicalFileSystemOptions.Default"/>.</param>
        /// <returns>The same builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="name"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="name"/> is empty.</exception>
        /// <exception cref="InvalidOperationException">The name is already registered or the factory has been built.</exception>
        public FileSystemFactoryBuilder AddPhysicalFileSystem(
            string name,
            Action<PhysicalFileSystemOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(builder);

            return builder.AddFileSystem<PhysicalFileSystem>(name, () =>
            {
                if (configure is null)
                {
                    return new PhysicalFileSystem(name, PhysicalFileSystemOptions.Default);
                }

                var options = new PhysicalFileSystemOptions();
                configure(options);
                return new PhysicalFileSystem(name, options);
            });
        }
    }
}
