namespace Assimalign.Cohesion.Database.Documents.Internal;

/// <summary>
/// Identifies one immutable chunk chain and its content integrity metadata.
/// </summary>
/// <param name="Head">The packed location of the first chunk, or zero for empty content.</param>
/// <param name="Length">The total content length in bytes.</param>
/// <param name="Checksum">
/// The CRC-32C of the complete content bytes (Castagnoli, reflected polynomial
/// <c>0x82F63B78</c>, initial value <c>0xFFFFFFFF</c>, final XOR <c>0xFFFFFFFF</c>).
/// </param>
internal readonly record struct DocumentContentReference(ulong Head, long Length, uint Checksum);

