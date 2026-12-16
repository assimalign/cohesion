using System.IO;
using System.Text;

using Assimalign.Cohesion.FileSystem;

namespace Assimalign.Cohesion.Web.Rewrite.Tests.TestObjects;

/// <summary>
/// Builds populated <see cref="InMemoryFileSystem"/> mounts for the static-file scenarios.
/// </summary>
internal static class StaticSite
{
    /// <summary>
    /// Creates an in-memory site for rewrite tests.
    /// </summary>
    /// <param name="files">Paths and UTF-8 text to store in the site.</param>
    /// <returns>The populated file system, owned by the caller.</returns>
    public static InMemoryFileSystem Create(params (string Path, string Content)[] files)
    {
        InMemoryFileSystem fileSystem = new(new InMemoryFileSystemOptions());

        foreach ((string path, string content) in files)
        {
            IFileSystemFile file = fileSystem.CreateFile(path);
            using Stream stream = file.Open(FileMode.Open, FileAccess.Write);
            byte[] payload = Encoding.UTF8.GetBytes(content);
            stream.Write(payload, 0, payload.Length);
        }

        return fileSystem;
    }
}
