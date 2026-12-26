using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal sealed partial class GraphStore
{
    private const int directoryHeaderSize = 2 * sizeof(byte) + sizeof(ulong);
    private const int tokenSize = 16;
    private readonly DirectoryUndo _directoryUndo;

    // What publishing a version adds to the directories: the version, a new definition id, and the
    // tokens of names that the directories do not know. Undo takes the same away again, so the
    // record is small and holds no copy of a directory. The caller holds the lock.
    private byte[] CaptureDirectoryChange(GraphRecord record)
    {
        List<(Guid Token, byte[] Name)>? added = null;
        int size = directoryHeaderSize;
        if (record.Node is { } node)
        {
            for (int i = 0; i < node.Labels.Count; i++) { AddName(_labelTokens, node.Labels[i], record.LabelIds![i]); }
        }
        if (record.Relationship is { } relationship) { AddName(_relationshipTypeTokens, relationship.Type, record.TypeId); }

        var change = new byte[size];
        change[0] = record.Kind;
        change[1] = record.Kind == 3 && !_definitionIds.Contains(record.Id) ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt64LittleEndian(change.AsSpan(2), record.Id);
        if (added is null) { return change; }
        var target = change.AsSpan(directoryHeaderSize);
        foreach (var (token, name) in added)
        {
            token.TryWriteBytes(target);
            BinaryPrimitives.WriteInt32LittleEndian(target[tokenSize..], name.Length);
            name.CopyTo(target[(tokenSize + sizeof(int))..]);
            target = target[(tokenSize + sizeof(int) + name.Length)..];
        }
        return change;

        void AddName(Dictionary<string, HashSet<Guid>> directory, string name, Guid token)
        {
            if (directory.TryGetValue(name, out var tokens) && tokens.Contains(token)) { return; }
            var bytes = Encoding.UTF8.GetBytes(name);
            (added ??= []).Add((token, bytes));
            size += tokenSize + sizeof(int) + bytes.Length;
        }
    }

    // Idempotent: a reader may have dropped the version already, and a retry repeats the call.
    private void RestoreDirectory(ReadOnlySpan<byte> change, ulong location, TransactionSequence writer)
    {
        byte kind = change[0];
        ulong id = BinaryPrimitives.ReadUInt64LittleEndian(change[2..]);
        lock (_sync)
        {
            RemoveVersion((kind, id), location, writer);
            if (change[1] != 0) { _definitionIds.Remove(id); }
            var directory = kind == 1 ? _labelTokens : _relationshipTypeTokens;
            for (var names = change[directoryHeaderSize..]; !names.IsEmpty;)
            {
                int length = BinaryPrimitives.ReadInt32LittleEndian(names[tokenSize..]);
                string name = Encoding.UTF8.GetString(names.Slice(tokenSize + sizeof(int), length));
                if (directory.TryGetValue(name, out var tokens))
                {
                    tokens.Remove(new Guid(names[..tokenSize]));
                    if (tokens.Count == 0) { directory.Remove(name); }
                }
                names = names[(tokenSize + sizeof(int) + length)..];
            }
        }
    }

    private void RemoveVersion((byte Kind, ulong Id) key, ulong location, TransactionSequence writer)
    {
        if (!_records.TryGetValue(key, out var versions)) { return; }
        if (IsVersion(versions.Head))
        {
            if (versions.Older is null)
            {
                _records.Remove(key);
                return;
            }
            versions.Head = versions.Older.Reference;
            versions.Older = versions.Older.Next;
        }
        else
        {
            History? previous = null, current = versions.Older;
            while (current is not null && !IsVersion(current.Reference))
            {
                previous = current;
                current = current.Next;
            }
            if (current is null) { return; }
            if (previous is null) { versions.Older = current.Next; }
            else { previous.Next = current.Next; }
        }
        versions.SweepPrevious = null;
        _records[key] = versions;

        bool IsVersion(Reference reference) => reference.Location == location && reference.Writer == writer;
    }

    // One adapter for every writer: an effect's key and reference say all that its undo needs.
    [DebuggerDisplay("DirectoryUndo")]
    [DebuggerTypeProxy(typeof(DirectoryUndo.DebugView))]
    private sealed class DirectoryUndo : RecordVersionIndex
    {
        private readonly GraphStore _store;

        internal DirectoryUndo(GraphStore store) : base(restoresEntries: true)
        {
            _store = store;
        }

        protected override void OnEntryRolledBackCore(ReadOnlyMemory<byte> key, ulong entryReference, TransactionSequence writer)
            => _store.RestoreDirectory(key.Span, entryReference, writer);

        protected override ValueTask EraseCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key,
            ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken)
        {
            _store.RestoreDirectory(key.Span, entryReference, writer);
            return default;
        }

        protected override ValueTask ClearDeleterCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key,
            ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken) => default;

        private sealed class DebugView
        {
            public DebugView(DirectoryUndo value) { _ = value; }
        }
    }
}
