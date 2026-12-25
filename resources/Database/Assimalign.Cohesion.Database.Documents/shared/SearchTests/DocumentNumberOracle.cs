using System.Globalization;

// Deviates from the repo RootNamespace rule because both test assemblies compile
// this helper in the Documents test namespace.
namespace Assimalign.Cohesion.Database.Documents.Tests;

// The digits a number prints, read back as a decimal. No engine conversion is involved.
internal static class DocumentNumberOracle
{
    internal static decimal Printed(double value) => Read(value.ToString("R", CultureInfo.InvariantCulture));

    internal static decimal Printed(float value) => Read(value.ToString("R", CultureInfo.InvariantCulture));

    private static decimal Read(string digits) =>
        decimal.Parse(digits, NumberStyles.Float, CultureInfo.InvariantCulture);
}
