using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Is a query of LINQ on one set.
/// </summary>
/// <typeparam name="T">The type of each result.</typeparam>
internal class EntityQuery<T> : IOrderedQueryable<T>
{
    public EntityQuery(EntityQueryProvider queries, Expression? expression = null)
    {
        Queries = queries;
        Expression = expression ?? Expression.Constant(this);
    }

    public Type ElementType => typeof(T);

    /// <summary>
    /// Gets the calls that made the query. It is the constant with the object itself for a set.
    /// </summary>
    public Expression Expression { get; }

    public IOrmQueryProvider Provider => Queries;

    IQueryProvider IQueryable.Provider => Queries;

    protected EntityQueryProvider Queries { get; }

    public IEnumerator<T> GetEnumerator() => throw EntityQueryProvider.RefuseBlocking();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>
    /// Writes the calls as C#, for the message that refuses one of them.
    /// </summary>
    /// <returns>The text, which starts with the entity class.</returns>
    public override string ToString() => Expression is ConstantExpression ? typeof(T).Name : Expression.ToString();
}
