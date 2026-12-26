using System;
using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using System.Threading;

namespace Assimalign.Cohesion.Database.Documents.Internal;

// The content of one version of a document. It is read and parsed when somebody asks for its values,
// and everybody who asks later reads the same JSON. Its user disposes it and then holds no value of it.
[DebuggerDisplay("Length = {Length}, IsParsed = {IsParsed}")]
[DebuggerTypeProxy(typeof(DocumentImage.DebugView))]
internal sealed class DocumentImage : IDisposable
{
    private readonly DocumentStorage? _storage;
    private readonly DocumentContentReference _reference;
    private ReadOnlyMemory<byte> _content;
    private JsonDocument? _json;
    private bool _isReserved;

    // A version in the storage.
    internal DocumentImage(DocumentStorage storage, DocumentContentReference reference)
    {
        _storage = storage;
        _reference = reference;
    }

    // Content that a writer holds. DocumentStorage.ValidateContent has accepted it.
    internal DocumentImage(ReadOnlyMemory<byte> content)
        : this(content, null)
    {
    }

    private DocumentImage(ReadOnlyMemory<byte> content, JsonDocument? json)
    {
        _content = content;
        _json = json;
    }

    public long Length => _storage is null ? _content.Length : _reference.Length;

    public bool IsParsed => _json is not null;

    internal ReadOnlyMemory<byte> Content => _content.IsEmpty ? _content = _storage!.ReadContent(_reference) : _content;

    // Checks content that nobody has checked yet, and keeps the JSON of the check.
    internal static DocumentImage Validate(ReadOnlyMemory<byte> content)
        => new(content, DocumentStorage.ParseValidContent(content));

    // Pays for the JsonDocument of a content before it is parsed.
    internal static void ReserveJson(ReadOnlyMemory<byte> content, CancellationToken cancellationToken, Action<long> reserve)
    {
        // Count without allocating. DOM metadata has 12-byte token rows and
        // pooled arrays grow by powers of two; include the old growth buffer.
        // Large unindexed strings must not be charged as millions of tokens.
        long tokens = 0;
        int depth = 0;
        var reader = new Utf8JsonReader(content.Span, new JsonReaderOptions { MaxDepth = 128 });
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            tokens++;
            if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
            { depth = Math.Max(depth, reader.CurrentDepth + 1); }
        }
        long initial = content.Length + 12L;
        if (initial is > 1024 * 1024 and <= 4 * 1024 * 1024) { initial = 1024 * 1024; }
        long metadataBytes = (long)BitOperations.RoundUpToPowerOf2((ulong)Math.Max(16L, initial));
        long metadataLive = metadataBytes;
        long rows = tokens * 12L;
        while (metadataBytes < rows)
        {
            long grown = metadataBytes * 2;
            // Returned growth buffers can remain resident in ArrayPool while
            // parsing continues. Include those buffers in a cold-pool bound.
            metadataLive += grown;
            metadataBytes = grown;
        }
        if (rows <= metadataBytes / 2)
        {
            long trimmed = (long)BitOperations.RoundUpToPowerOf2((ulong)Math.Max(16L, rows));
            metadataLive += trimmed;
        }
        // JsonDocument starts with 64 eight-byte stack rows even for a shallow
        // document; include the old buffer while a deeper stack grows.
        long stackBytes = (long)BitOperations.RoundUpToPowerOf2((ulong)Math.Max(512, depth * 8));
        long stackPeak = stackBytes == 512 ? stackBytes : stackBytes + stackBytes / 2;
        reserve(320L + metadataLive + stackPeak);
    }

    // Whether the reservation of an image with this length can be beyond a limit. Each byte is one token at
    // most, a token takes 12 bytes, and the buffers that grow for them take up to four times that.
    internal static bool MayExceed(long length, long limit) => length > (limit - 2048) / 49;

    // The reservation, when there is one, pays once for the bytes and the parsed document. It pays for both
    // whoever holds them, so that a document that fits into a write also fits when it is deleted.
    internal JsonElement Read(Action<long>? reserve, CancellationToken cancellationToken)
    {
        if (reserve is not null && !_isReserved)
        {
            reserve(32L + Length);
            ReserveJson(Content, cancellationToken, reserve);
            _isReserved = true;
        }
        _json ??= JsonDocument.Parse(Content, new JsonDocumentOptions { MaxDepth = 128 });
        return _json.RootElement;
    }

    public void Dispose()
    {
        _json?.Dispose();
        _json = null;
    }

    private sealed class DebugView
    {
        private readonly DocumentImage _image;

        public DebugView(DocumentImage image)
        {
            _image = image;
        }

        public long Length => _image.Length;

        public bool IsParsed => _image.IsParsed;
    }
}
