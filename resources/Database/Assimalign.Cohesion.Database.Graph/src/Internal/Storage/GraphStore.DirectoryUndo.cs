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
    private const int tokenSize = 16;
    private readonly DirectoryUndo _directoryUndo;

    // What publishing a version adds to the memory of the store: a definition, or the tokens of names
    // that the store does not know. Null when it adds nothing, as most writes do: the trees undo their
    // own entries. Undo takes the same away again, so the record is small and holds no copy of a
    // directory. The caller holds the lock.
    private byte[]? CaptureDirectoryChange(GraphRecord record)
    {
        if (record.Kind == 3)
        {
            var definition = new byte[sizeof(byte) + sizeof(ulong)];
            definition[0] = record.Kind;
            BinaryPrimitives.WriteUInt64LittleEndian(definition.AsSpan(1), record.Id);
            return definition;
        }

        List<(Guid Token, byte[] Name)>? added = null;
        int size = sizeof(byte);
        if (record.Node is { } node)
        {
            for (int i = 0; i < node.Labels.Count; i++) { AddName(_labelTokens, node.Labels[i], record.LabelIds![i]); }
        }
        if (record.Relationship is { } relationship) { AddName(_relationshipTypeTokens, relationship.Type, record.TypeId); }
        if (added is null) { return null; }

        var change = new byte[size];
        change[0] = record.Kind;
        var target = change.AsSpan(sizeof(byte));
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

    // Idempotent: a retry repeats the call.
    private void RestoreDirectory(ReadOnlySpan<byte> change)
    {
        lock (_sync)
        {
            if (change[0] == 3)
            {
                _definitions.Remove(BinaryPrimitives.ReadUInt64LittleEndian(change[1..]));
                return;
            }
            var directory = change[0] == 1 ? _labelTokens : _relationshipTypeTokens;
            for (var names = change[1..]; !names.IsEmpty;)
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

    // One adapter for every writer: an effect's key says all that its undo needs.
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
            => _store.RestoreDirectory(key.Span);

        protected override ValueTask EraseCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key,
            ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken)
        {
            _store.RestoreDirectory(key.Span);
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
