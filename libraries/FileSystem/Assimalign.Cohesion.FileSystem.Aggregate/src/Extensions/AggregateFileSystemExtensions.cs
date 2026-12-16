using System;

namespace Assimalign.Cohesion.FileSystem;

/// <summary>
/// Extends <see cref="FileSystemFactoryBuilder"/> with named <see cref="AggregateFileSystem"/> registrations.
/// </summary>
public static partial class AggregateFileSystemExtensions
{
    extension(FileSystemFactoryBuilder builder)
    {
        /// <summary>
        /// Registers an <see cref="AggregateFileSystem"/> that the factory creates on first use.
        /// </summary>
        /// <param name="name">The case-insensitive registration key, also reported by <see cref="IFileSystem.Name"/>.</param>
        /// <param name="configure">The callback that configures the aggregate and its mounts.</param>
        /// <returns>The same builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/>, <paramref name="name"/>, or <paramref name="configure"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="name"/> is empty.</exception>
        /// <exception cref="InvalidOperationException">The name is already registered or the factory has been built.</exception>
        public FileSystemFactoryBuilder AddAggregateFileSystem(
            string name,
            Action<AggregateFileSystemBuilder> configure)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(configure);

            return builder.AddFileSystem<AggregateFileSystem>(name, () =>
            {
                var aggregateBuilder = new AggregateFileSystemBuilder();
                configure(aggregateBuilder);
                return aggregateBuilder.Build(name);
            });
        }
    }
}
