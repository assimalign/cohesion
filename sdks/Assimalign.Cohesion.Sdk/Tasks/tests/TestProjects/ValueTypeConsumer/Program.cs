using System;
using System.Text.Json;

namespace ValueTypeConsumer;

internal static class Program
{
    private static int Main()
    {
        if (Quantity.Parse("1").Value != 1 || new Revision(2).Value != 2 ||
            new Sequence(3L).Value != 3L || new Batch(4U).Value != 4U ||
            new Port(5).Value != 5 || new Offset(6UL).Value != 6UL ||
            new Weight(7.5).Value != 7.5 || new Price(8.25m).Value != 8.25m ||
            ProductId.New() == ProductId.Empty)
        {
            return 1;
        }

        ProductCode code = "Blue";
        string original = code;
        if (original != "Blue" || code.ToString() != "[redacted]" ||
            ProductCode.TryCreate("", out _) || !ProductCode.TryCreate("blue", out var other) ||
            code != other || code.CompareTo(other) != 0 || code.GetHashCode() != other.GetHashCode())
        {
            return 2;
        }

        var metadata = CatalogJsonContext.Default.ProductCode;
        string json = JsonSerializer.Serialize(code, metadata);
        Console.WriteLine(json);
        return JsonSerializer.Deserialize(json, metadata) == code ? 0 : 3;
    }
}
