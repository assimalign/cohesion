namespace Assimalign.Cohesion.Database.Sql;

/// <summary>
/// The recorded progress of one named script when a database build invokes its script suppliers.
/// </summary>
public sealed class SqlScriptReceipt
{
    internal SqlScriptReceipt(string name, bool isComplete)
    {
        Name = name;
        IsComplete = isComplete;
    }

    /// <summary>
    /// Gets the case-sensitive name of the recorded script.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets whether every statement is recorded as committed. A value of <see langword="false"/>
    /// means execution was interrupted and only a prefix is recorded. The engine records a receipt
    /// before the first statement runs, so the committed prefix can be empty.
    /// </summary>
    public bool IsComplete { get; }
}
