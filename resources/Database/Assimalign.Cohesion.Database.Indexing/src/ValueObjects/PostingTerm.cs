using System;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Types.Text;

namespace Assimalign.Cohesion.Database.Indexing;

/// <summary>
/// One distinct, byte-ordered term of a document and its caller-encoded posting data.
/// </summary>
/// <param name="Term">The complete term in dictionary order.</param>
/// <param name="Payload">The positions, weights or other document-local data for this term.</param>
public readonly record struct PostingTerm(IndexKey Term, ReadOnlyMemory<byte> Payload)
{
    /// <summary>Encodes an already analyzed lexeme for a full-text posting index.</summary>
    /// <param name="lexeme">The vector lexeme with its retained positions and weights.</param>
    /// <returns>The UTF-8 key and its packed positions. A stripped lexeme has an empty payload.</returns>
    /// <exception cref="ArgumentNullException">The lexeme is null.</exception>
    /// <exception cref="IndexException">The UTF-8 key exceeds the dictionary limit (CK06107).</exception>
    public static PostingTerm Encode(TextLexeme lexeme)
    {
        ArgumentNullException.ThrowIfNull(lexeme);
        return new PostingTerm(EncodeKey(lexeme.Text), PostingTextCodec.EncodePositions(lexeme));
    }

    /// <summary>Encodes the exact spelling of a full-text term or prefix as a dictionary key.</summary>
    /// <param name="text">The nonempty lexeme without null characters. Analysis, when needed, precedes encoding.</param>
    /// <returns>The lexeme in strict UTF-8, ordered by Unicode scalar value.</returns>
    /// <exception cref="ArgumentNullException">The spelling is null.</exception>
    /// <exception cref="IndexException">The spelling is invalid or exceeds the dictionary limit (CK06107).</exception>
    public static IndexKey EncodeKey(string text) => PostingTextCodec.EncodeKey(text);

    /// <summary>Computes the document length to pass to the posting store for text ranking.</summary>
    /// <param name="vector">The complete document vector.</param>
    /// <returns>The sum of retained position counts, counting each stripped lexeme once.</returns>
    /// <exception cref="ArgumentNullException">The vector is null.</exception>
    public static int GetDocumentLength(TextVector vector)
    {
        ArgumentNullException.ThrowIfNull(vector);
        int count = 0;
        foreach (var lexeme in vector.Lexemes)
        {
            count += Math.Max(1, lexeme.Positions.Count);
        }
        return count;
    }
}
