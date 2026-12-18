using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

using Assimalign.Cohesion.Hosting.Internal;

namespace Assimalign.Cohesion.Hosting.Tests;

internal sealed class TestDevelopmentFilePublisher : DevelopmentFilePublisher<DevelopmentFile[]>
{
    internal TestDevelopmentFilePublisher(string root, string host = "test", long sequence = 0)
        : base(root, host, sequence)
    {
        Folder = Path.Combine(root, FolderName);
    }

    internal string Folder { get; }
    internal Lock CommitGate => Gate;
    internal int FileCount { get; private set; }
    internal int Removals { get; private set; }
    internal List<(string Operation, Exception Exception)> Failures { get; } = [];

    protected override Lock Gate { get; } = new();
    protected override string DirectoryLinkMessage => "Linked directory";
    protected override string FileTooLargeMessage => "Format limits";
    protected override (string? Environment, DevelopmentFile[] Files) Collect(DevelopmentFile[] context)
        => ("Local", context);

    protected override void Published(DirectoryInfo folder, int fileCount) => FileCount = fileCount;
    protected override void Removed(DirectoryInfo folder) => Removals++;
    protected override void Failed(string operation, Exception exception, string root) => Failures.Add((operation, exception));
}
