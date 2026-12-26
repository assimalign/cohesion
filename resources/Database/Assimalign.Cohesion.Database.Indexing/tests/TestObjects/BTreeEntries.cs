using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Indexing.Internal;

namespace Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;

/// <summary>
/// Reads every stored entry of a tree in its order, whatever its writer and deleter are.
/// </summary>
internal static class BTreeEntries
{
    internal static List<(string Key, ulong Reference, ulong Writer, ulong Deleter, string Payload)> Read(
        IndexTestHarness harness, BTreeIndex index)
    {
        var entries = new List<(string Key, ulong Reference, ulong Writer, ulong Deleter, string Payload)>();
        long page = index.RootPageId;
        while (page != -1)
        {
            using var handle = harness.Storage.PageManager.GetPage(page);
            var node = new BTreeNode(handle.Page.AsBodySpan());
            if (!node.IsLeaf)
            {
                page = node.LeftmostChild;
                continue;
            }
            for (int i = 0; i < node.EntryCount; i++)
            {
                entries.Add((Convert.ToHexString(node.GetKey(i)), node.GetEntryReference(i), node.GetWriter(i),
                    node.GetDeleter(i), Convert.ToHexString(node.GetPayload(i))));
            }
            page = node.NextLeaf;
        }
        return entries;
    }
}
