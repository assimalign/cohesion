using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq.Expressions;

namespace Assimalign.Cohesion.Orm;

/// <summary>
/// Completes a relationship by declaring its inverse.
/// </summary>
/// <typeparam name="TEntity">The declaring entity class.</typeparam>
/// <typeparam name="TRelated">The related entity class.</typeparam>
/// <typeparam name="TRelationship">The database's builder for the completed relationship.</typeparam>
[DebuggerDisplay("OrmRelationshipBuilder")]
[DebuggerTypeProxy(typeof(OrmRelationshipBuilder<,,>.DebugView))]
public sealed class OrmRelationshipBuilder<TEntity, TRelated, TRelationship>
{
    private readonly Func<LambdaExpression?, bool, TRelationship> _complete;

    internal OrmRelationshipBuilder(Func<LambdaExpression?, bool, TRelationship> complete)
    {
        _complete = complete;
    }

    /// <summary>
    /// Declares that the inverse leads to one entity.
    /// </summary>
    /// <remarks>
    /// In a one-to-one relationship the reference is in the class that the database's verb names, as in
    /// <c>HasForeignKey&lt;TDependent&gt;</c>. Without it, the reference is in the class whose key contains the
    /// relationship, or else in the class with a stored property named after its relationship (<c>AccountId</c>
    /// for <c>Account</c>), or else in the class with one named after the other entity. When that is true for
    /// both classes or for neither, it is in the class that <c>HasOne</c> leads to, and in a relationship of a
    /// class with itself it is the property given to <c>HasOne</c>.
    /// When the related key has several values, stored properties count only if there is one for each of them.
    /// </remarks>
    /// <param name="navigation">The property leading back, or <see langword="null"/> for an inverse without a property.</param>
    /// <returns>The database's builder for the relationship.</returns>
    /// <exception cref="ArgumentException">The selector does not name a writable relationship property of the declared target type.</exception>
    /// <exception cref="InvalidOperationException">The model is already built.</exception>
    public TRelationship WithOne(Expression<Func<TRelated, TEntity?>>? navigation = null)
        => _complete(navigation, false);

    /// <summary>
    /// Declares that the inverse leads to a collection of entities.
    /// </summary>
    /// <param name="navigation">The property leading back, or <see langword="null"/> for an inverse without a property.</param>
    /// <returns>The database's builder for the relationship.</returns>
    /// <exception cref="ArgumentException">The selector does not name a writable relationship property of the declared target type.</exception>
    /// <exception cref="InvalidOperationException">The model is already built.</exception>
    public TRelationship WithMany(Expression<Func<TRelated, IEnumerable<TEntity>?>>? navigation = null)
        => _complete(navigation, true);

    private sealed class DebugView
    {
        public DebugView(OrmRelationshipBuilder<TEntity, TRelated, TRelationship> builder)
        {
            _ = builder;
        }
    }
}
