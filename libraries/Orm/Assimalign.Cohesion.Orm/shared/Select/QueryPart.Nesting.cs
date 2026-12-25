using System.Linq;
using System.Linq.Expressions;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class QueryPart
{
    private partial void ClosePage() => Nest(keepsColumns: false);

    /// <summary>
    /// Continues with the rows of the page.
    /// </summary>
    /// <param name="keepsColumns">Whether all columns stay, and not only those that lead to a parent.</param>
    private void Nest(bool keepsColumns)
    {
        int count = keepsColumns ? Select.Columns.Count : Select.Keys.Count;
        QuerySelect outer = Select.Nest();
        (ParameterExpression item, EntitySource source, var copy) = Items.Rows[0];
        Items = new QueryTranslator(outer);
        Items.Rows.Add((item, source.Import(outer), copy));
        outer.Columns.AddRange(Enumerable.Range(0, count).Select(i => $"t0.c{i}"));
    }
}
