using System.Diagnostics;

namespace ValueTypeConsumer;

[DebuggerDisplay("[redacted]")]
internal sealed partial class ProductCode
{
    public static partial bool IsValid(string value, out string? message)
    {
        message = value.Length == 0 ? "A product code is required." : null;
        return message is null;
    }

    /// <inheritdoc/>
    public override string ToString() => "[redacted]";
}
