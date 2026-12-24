using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Language;

/// <summary>
/// Configures the parse memory limit and the analyzers run after parsing.
/// </summary>
/// <remarks>Model options may derive from this non-virtual configuration carrier; SQL adds its expression nesting limit.</remarks>
public class QueryParserOptions
{
    /// <summary>
    /// Gets or sets the estimated bytes a parser may retain for one statement, including its
    /// source copy, tokens, syntax tree and working collections. Defaults to 64 MiB.
    /// SQL, OQL and GQL capture this positive limit when the parser is constructed.
    /// </summary>
    public long ParseMemoryLimit { get; set; } = 64L * 1024 * 1024;

    /// <summary>
    /// Gets the analyzers invoked in registration order after a statement is parsed.
    /// </summary>
    public List<QueryAnalyzer> Analyzers { get; } = new List<QueryAnalyzer>();

    /// <summary>
    /// Gets or sets the timeout shared by all analyzers. Defaults to five seconds; ignored when no analyzers are registered.
    /// </summary>
    public TimeSpan AnalyzerTimeout { get; set; } = TimeSpan.FromSeconds(5);
}
