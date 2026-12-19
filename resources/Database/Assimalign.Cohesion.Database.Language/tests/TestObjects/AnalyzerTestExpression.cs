namespace Assimalign.Cohesion.Database.Language.Tests;

internal sealed class AnalyzerTestExpression : QueryExpression
{
    internal AnalyzerTestExpression(string? text = null, Location? location = null) : base(text, location) { }

    internal void SetStatementText(string text) => SetText(text);
}
