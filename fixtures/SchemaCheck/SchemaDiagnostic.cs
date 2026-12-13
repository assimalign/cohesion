namespace Assimalign.Cohesion.SchemaCheck;

/// <summary>
/// A problem the check found in one file of the schema folder.
/// </summary>
/// <param name="FilePath">The full path of the file.</param>
/// <param name="Message">What is wrong, and where in the file when that is known.</param>
internal readonly record struct SchemaDiagnostic(string FilePath, string Message);
