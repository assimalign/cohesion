using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

using Microsoft.Win32.SafeHandles;

// Deviates from RootNamespace because the model tests and the Blob fixture share this reader.
namespace Assimalign.Cohesion.Database.Tests;

internal static class HeldFile
{
    // A crash image copies bytes without participating in the engine's advisory lock.
    internal static FileStream Open(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        int descriptor = OpenRead(path, 0);
        if (descriptor < 0) { throw new Win32Exception(Marshal.GetLastPInvokeError()); }
        var handle = new SafeFileHandle(descriptor, ownsHandle: true);
        try { return new FileStream(handle, FileAccess.Read); }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenRead(string path, int flags);
}
