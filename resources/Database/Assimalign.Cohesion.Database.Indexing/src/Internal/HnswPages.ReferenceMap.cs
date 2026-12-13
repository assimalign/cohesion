using System;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

internal sealed partial class HnswPages
{
    private const int mapEnabledOffset = 80;
    private const int mapRootOffset = 84;
    private const int mapNodeBytes = 12;
    // With height one at a leaf, the smallest AVL tree of height 46 has
    // F(48)-1 nodes, already above the unsigned 32-bit address limit.
    private const int maxMapHeight = 45;

    internal long ReadLatest(ulong reference)
    {
        var value = _dictionary.ReadDictionaryValue(IndexKey.FromUInt64(reference));
        if (value.Data is not null)
        {
            if (value.Data.Length != sizeof(uint)) { throw ReportCorruption(value.PageId); }
            long id = ReadUInt32(value.Data, 0);
            if (id != 0)
            {
                using var pin = Read(GetPageId(id));
                if (ReadUInt64(GetRecord(pin, id), 0) != reference) { throw ReportCorruption(value.PageId); }
            }
            return id;
        }

        using var metadata = Read(Registration.RootPageId);
        long root = ReadUInt32(GetMetadataBody(metadata), mapRootOffset);
        for (int depth = 0; root != 0; depth++)
        {
            var node = ReadMapNode(root, depth);
            if (reference == node.Reference) { return root; }
            root = reference < node.Reference ? node.Left : node.Right;
        }
        return 0;
    }

    internal void SetLatest(StorageTransaction bracket, ulong reference, long id)
    {
        var key = IndexKey.FromUInt64(reference);
        var previous = _dictionary.ReadDictionaryValue(key, bracket);
        if (previous.Data is null)
        {
            using var metadata = Write(bracket, Registration.RootPageId);
            var header = GetMetadataBody(metadata);
            if (ReadUInt32(header, mapEnabledOffset) != 0)
            {
                long root = ReadUInt32(header, mapRootOffset);
                long updated = SetMapValue(bracket, root, reference, id, 0);
                if (updated != root)
                {
                    WriteAddress(header, mapRootOffset, updated);
                    metadata.MarkDirty();
                }
                return;
            }
        }
        var value = new byte[sizeof(uint)];
        WriteAddress(value, 0, id);
        _dictionary.WriteDictionaryValue(bracket, key, previous, value);
    }

    // Each new key after the first reclamation owns its lookup node in the latest element
    // itself. Replacing a version or undoing a replacement transfers that node atomically.
    // Removing a key with two children promotes its successor without moving any graph data.
    private long SetMapValue(StorageTransaction bracket, long root, ulong reference, long id, int depth)
    {
        if (root == 0)
        {
            if (id != 0) { WriteMapNode(bracket, id, 0, 0, 1); }
            return id;
        }
        var node = ReadMapNode(root, depth);
        long left = node.Left, right = node.Right;
        if (reference < node.Reference) { left = SetMapValue(bracket, left, reference, id, depth + 1); }
        else if (reference > node.Reference) { right = SetMapValue(bracket, right, reference, id, depth + 1); }
        else
        {
            if (root == id) { return id; }
            WriteMapNode(bracket, root, 0, 0, 0);
            if (id != 0)
            {
                WriteMapNode(bracket, id, left, right, node.Height);
                return id;
            }
            if (left == 0 || right == 0) { return left == 0 ? right : left; }
            right = ExtractMinimum(bracket, right, depth + 1, out root);
        }
        return BalanceMapNode(bracket, root, left, right);
    }

    private long ExtractMinimum(StorageTransaction bracket, long root, int depth, out long minimum)
    {
        var node = ReadMapNode(root, depth);
        if (node.Left == 0)
        {
            minimum = root;
            return node.Right;
        }
        long left = ExtractMinimum(bracket, node.Left, depth + 1, out minimum);
        return BalanceMapNode(bracket, root, left, node.Right);
    }

    private long BalanceMapNode(StorageTransaction bracket, long root, long left, long right)
    {
        int difference = MapHeight(left) - MapHeight(right);
        if (difference > 1)
        {
            var child = ReadMapNode(left, 0);
            if (MapHeight(child.Left) < MapHeight(child.Right))
            {
                left = RotateMapLeft(bracket, left, child.Left, child.Right);
            }
            return RotateMapRight(bracket, root, left, right);
        }
        if (difference < -1)
        {
            var child = ReadMapNode(right, 0);
            if (MapHeight(child.Right) < MapHeight(child.Left))
            {
                right = RotateMapRight(bracket, right, child.Left, child.Right);
            }
            return RotateMapLeft(bracket, root, left, right);
        }
        WriteMapChildren(bracket, root, left, right);
        return root;
    }

    private long RotateMapLeft(StorageTransaction bracket, long root, long left, long right)
    {
        var pivot = ReadMapNode(right, 0);
        WriteMapChildren(bracket, root, left, pivot.Left);
        WriteMapChildren(bracket, right, root, pivot.Right);
        return right;
    }

    private long RotateMapRight(StorageTransaction bracket, long root, long left, long right)
    {
        var pivot = ReadMapNode(left, 0);
        WriteMapChildren(bracket, root, pivot.Right, right);
        WriteMapChildren(bracket, left, pivot.Left, root);
        return left;
    }

    private int MapHeight(long id) => id == 0 ? 0 : ReadMapNode(id, 0).Height;

    private (ulong Reference, long Left, long Right, int Height) ReadMapNode(long id, int depth)
    {
        using var pin = Read(GetPageId(id));
        var record = GetRecord(pin, id);
        var fields = record[^mapNodeBytes..];
        long left = ReadUInt32(fields, 0), right = ReadUInt32(fields, 4);
        uint height = ReadUInt32(fields, 8);
        if (depth >= maxMapHeight || height is 0 or > maxMapHeight || left == id || right == id || left != 0 && left == right)
        {
            throw ReportCorruption((long)pin.Id);
        }
        return (ReadUInt64(record, 0), left, right, (int)height);
    }

    private void WriteMapChildren(StorageTransaction bracket, long id, long left, long right)
        => WriteMapNode(bracket, id, left, right, 1 + Math.Max(MapHeight(left), MapHeight(right)));

    private void WriteMapNode(StorageTransaction bracket, long id, long left, long right, int height)
    {
        using var pin = Write(bracket, GetPageId(id));
        var fields = GetRecord(pin, id)[^mapNodeBytes..];
        WriteAddress(fields, 0, left);
        WriteAddress(fields, 4, right);
        WriteAddress(fields, 8, height);
        pin.MarkDirty();
    }
}
